using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// What becomes of an upload when something goes wrong on its way, with real
/// rclone against a WebDAV server that can be made to misbehave; and, through
/// the engine on a real drive, that no local change is lost by it.
/// </summary>
public sealed class UploadContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A connection lost half way: the file is sent again at once, twice at
    /// most, each time after a look at what the server has; rclone by itself
    /// would send it without. After that it waits as any that failed.
    /// </summary>
    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AConnectionLostHalfWay_IsTriedAgain(int times)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.LoseConnections(times);
        var ends = drive.Next(times > 2 ? "Upload failed for" : "Uploaded 'big.txt'");
        var content = new string('x', 2_000_000);
        File.WriteAllText(drive.PathOf("big.txt"), content);
        await ends.WaitAsync(Timeout);

        Assert.Equal(Math.Min(times + 1, 3), server.Uploads.Count);
        Assert.True(server.Lookups("/big.txt") >= server.Uploads.Count, "It was sent again without a look at the server.");
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        if (times <= 2)
        {
            Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "big.txt"));
            Assert.Equal(TransferState.Done, line.State);
            Assert.Empty(drive.Problems);
            return;
        }

        Assert.Equal(TransferState.Failed, line.State);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);
        Assert.Single(drive.Problems);
        Assert.True(drive.Engine.IsOnline);
    }

    /// <summary>
    /// Another PC's version lands while a file lost on its way is about to be
    /// sent again: it is found first, and both are kept.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud")]
    [InlineData("other")]
    public async Task AnotherPcsVersion_BeforeAFileIsSentAgain_IsKept(string vendor)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.LoseConnections(1);
        server.ReplaceNextUpload("another PC's");
        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await copySent.WaitAsync(Timeout);

        AssertBothAreKept(env, drive);
    }

    /// <summary>
    /// Another PC's version lands while a failed upload waits for its retry
    /// (the server refused it, or what arrived was cut off): both are kept.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", "refused")]
    [InlineData("owncloud", "cut")]
    [InlineData("other", "refused")]
    [InlineData("other", "cut")]
    public async Task AnotherPcsVersion_WhileARetryWaits_IsKept(string vendor, string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        if (how == "refused")
        {
            server.RefuseUploads(1000);
        }
        else
        {
            server.KeepOfNextUpload(bytes => bytes[..6]);
        }

        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "another PC's"u8.ToArray());

        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await copySent.WaitAsync(Timeout);

        AssertBothAreKept(env, drive);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.All((await drive.Engine.GetTransfersAsync()).Recent, t => Assert.Equal(TransferState.Done, t.State));
    }

    private static void AssertBothAreKept(RcloneTestEnvironment env, Drive drive)
    {
        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("this PC's edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy).Trim());
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(drive.PathOf("note.txt")));
    }

    /// <summary>
    /// A file made here and on another PC under one name, while a program here
    /// has it open: the server's version cannot take its place yet, and until
    /// it has, nothing sent from here goes over it, whatever is synced or
    /// saved meanwhile. (A listing took the file for the server's version
    /// then, and the next save was uploaded over that.)
    /// </summary>
    [SkippableFact]
    public async Task AFileNewOnBothSides_OpenInAProgram_IsNeverSentOverTheOthers()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "another PC's"u8.ToArray());
        var inUse = drive.Next("Server changed 'note.txt', but the local copy could not be updated");
        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        File.WriteAllText(path, "this PC's edit");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await inUse.WaitAsync(Timeout);
            await copySent.WaitAsync(Timeout);
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // lists the folder
            Assert.Contains(drive.Engine.NotSynced(), item => item.Path == "note.txt");
            Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
            Assert.Equal("this PC's edit", File.ReadAllText(path));
        }

        copySent = drive.Next("Uploaded 'note (conflicted copy");
        Edit(path, "saved again");
        await copySent.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Empty(drive.GivenUp);

        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Run($"/c type \"{path}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(path));
        Assert.Equal(
            ["saved again", "this PC's edit"],
            Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>().Where(ConflictCopies.IsConflictCopy)
                .Select(copy => RcloneTestEnvironment.GetFile(env.WebDavUrl, copy).Trim()).Order());
    }

    /// <summary>
    /// A file that failed and is deleted here, alone or with its folder, is no
    /// line any more, and nothing of it is sent; renamed, it is sent under its
    /// new name.
    /// </summary>
    [SkippableTheory]
    [InlineData("deleted")]
    [InlineData("folder deleted")]
    [InlineData("renamed")]
    public async Task AFailedFileThatIsGone_IsNoLine(string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        Directory.CreateDirectory(drive.PathOf("folder"));

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf(@"folder\new.txt"), "new");
        await failed.WaitAsync(Timeout);
        Assert.Equal(TransferState.Failed, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);
        server.RefuseUploads(0);

        if (how == "renamed")
        {
            var sent = drive.Next("Uploaded 'folder/other.txt'");
            File.Move(drive.PathOf(@"folder\new.txt"), drive.PathOf(@"folder\other.txt"));
            await sent.WaitAsync(Timeout);
            Assert.Equal(("folder/other.txt", TransferState.Done), Assert.Single((await drive.Engine.GetTransfersAsync()).Recent) is var line ? (line.Path, line.State) : default);
            return;
        }

        var uploads = server.Uploads.Count;
        var deleted = drive.Next(" 1 delete(s)");
        Run(how == "deleted" ? $"/c del \"{drive.PathOf(@"folder\new.txt")}\"" : $"/c rmdir /s /q \"{drive.PathOf("folder")}\"");
        await deleted.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Empty((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.Equal(uploads, server.Uploads.Count);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// An edit that failed, of a file renamed here before it is tried again,
    /// or just when it is: it is sent under the new name. One added to the
    /// file (not a file written anew) was not sent before its next change,
    /// and nothing in Explorer said so. (Due only where Cloud Files reports
    /// the rename, before it is done: the rename of a file written anew comes
    /// from the file watcher, maybe after the run that is asked for here.)
    /// </summary>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AFailedEditOfAFileRenamed_IsSentUnderTheNewName(bool added, bool due)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Run($"/c echo second version{(added ? ">>" : ">")} \"{drive.PathOf("note.txt")}\"");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);

        sent = drive.Next("Uploaded 'other.txt'");
        Run($"/c ren \"{drive.PathOf("note.txt")}\" other.txt");
        if (due)
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        await sent.WaitAsync(Timeout);
        Assert.Equal(added ? "firstsecond version" : "second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "other.txt").Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Assert.Equal(["other.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.DoesNotContain((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
    }

    /// <summary>
    /// A file that failed, in a folder renamed here: it stays a failed one,
    /// and does not say that it is tried again. The next start sends it.
    /// </summary>
    [SkippableFact]
    public async Task AFailedFileInAFolderRenamed_StaysAFailedOne_UntilTheNextStart()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'folder/fine.txt'");
        Directory.CreateDirectory(drive.PathOf("folder"));
        File.WriteAllText(drive.PathOf(@"folder\fine.txt"), "fine");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf(@"folder\new.txt"), "new");
        await failed.WaitAsync(Timeout);
        await drive.RestAsync();
        server.RefuseUploads(0);

        var renamed = drive.Next("Renamed remote folder");
        Run($"/c ren \"{drive.PathOf("folder")}\" other");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
        Assert.Equal(("folder/new.txt", null), (line.Path, line.RetryAt));

        sent = drive.Next("Uploaded 'other/new.txt'");
        await drive.StopAsync();
        await drive.StartAsync();
        await sent.WaitAsync(Timeout);
        Assert.DoesNotContain((await drive.Engine.GetTransfersAsync()).Recent, t => t.State == TransferState.Failed);
    }

    /// <summary>
    /// The server keeps the file's own time, where it keeps times, as
    /// Nextcloud's and OneDrive's clients have it; a stream got the time of
    /// its upload.
    /// </summary>
    [SkippableFact]
    public async Task TheFilesTime_GoesWithIt()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        var file = MakeFile(env.TempRoot, "old.txt", 100);
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, time);

        using var rc = new RcloneRcClient(env.RcUrl);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);

        var item = Assert.Single(await rc.ListDirectoryAsync("probe:", ""));
        Assert.Equal(time, item.ModifiedTime?.UtcDateTime);
    }

    /// <summary>
    /// Whatever rclone finds on the server after an upload, it deletes
    /// nothing: its own check would, whoever wrote what is there.
    /// </summary>
    [SkippableFact]
    public async Task AnUploadThatArrivesWrong_IsNotDeletedByRclone()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        var file = MakeFile(env.TempRoot, "wrong.bin", 5000);
        using var rc = new RcloneRcClient(env.RcUrl);

        server.MisreportNextUpload();
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        server.KeepOfNextUpload(bytes => bytes[..100]);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        Assert.Equal(new string('x', 100), RcloneTestEnvironment.GetFile(env.WebDavUrl, "wrong.bin"));

        // As many bytes, but others: rclone would tell by the server's hash.
        server.KeepOfNextUpload(bytes => [.. bytes.Select(_ => (byte)'y')]);
        await rc.UploadFileAsync("probe:", "", file).WaitAsync(Timeout);
        var item = await rc.StatAsync("probe:", "wrong.bin", new ListingOptions("sha1"));
        Assert.Equal("sha1:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(new string('y', 5000)))), item?.Hash);

        Assert.Empty(server.Deletes);
        Assert.Equal(new string('y', 5000), RcloneTestEnvironment.GetFile(env.WebDavUrl, "wrong.bin"));
    }

    /// <summary>
    /// An edit that arrived wrong (cut off; changed by the server, longer or
    /// in as many bytes): what the server has stays there, the edit stays
    /// here, and it is sent again over that, which is no conflict. The looks
    /// at the server meanwhile take nothing from it, nor does a restart.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", "cut", false)]
    [InlineData("owncloud", "longer", false)]
    [InlineData("owncloud", "other bytes", false)]
    [InlineData("owncloud", "nothing", false)]
    [InlineData("owncloud", "cut", true)]
    [InlineData("other", "cut", false)]
    [InlineData("other", "nothing", false)]
    [InlineData("other", "cut", true)]
    public async Task AnEditThatArrivesWrong_IsSentAgain(string vendor, string how, bool restart)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = how == "other bytes" };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.KeepOfNextUpload(bytes => how switch
        {
            "cut" => bytes[..6],
            "longer" => [.. bytes, .. "and more"u8],
            "other bytes" => [.. bytes.Select(_ => (byte)'y')],
            _ => [],
        });
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        Assert.Contains("is not what was sent", await failed.WaitAsync(Timeout));
        var left = RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt");
        Assert.Equal(how switch { "cut" => "second", "longer" => "second version\r\nand more", "nothing" => "", _ => new string('y', 16) }, left);

        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Equal(left, RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(2, server.Uploads.Count);

        var again = drive.Next("Uploaded 'note.txt'");
        if (restart)
        {
            await drive.StopAsync();
            await drive.StartAsync();
        }
        else
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        await again.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Empty(server.Deletes);
        Assert.Equal(0, drive.Engine.Activity.Failing);

        // And that is the end of it.
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(3, server.Uploads.Count);
    }

    /// <summary>
    /// Another PC's version lands between the upload and the look at what
    /// arrived: it stays on the server under the name, and this PC's is kept
    /// and sent as a conflict copy, as for any conflict. rclone's own check
    /// deleted the other PC's. Found by the retry, or by a look at the folder
    /// before it.
    /// </summary>
    [SkippableTheory]
    [InlineData("owncloud", true, true)]
    [InlineData("owncloud", true, false)]
    [InlineData("owncloud", false, true)]
    [InlineData("other", true, true)]
    [InlineData("other", true, false)]
    [InlineData("other", false, true)]
    public async Task AnotherPcsVersionThatLandsRightAfter_IsKept(string vendor, bool edit, bool retry)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, vendor);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        if (edit)
        {
            var first = drive.Next("Uploaded 'note.txt'");
            File.WriteAllText(drive.PathOf("note.txt"), "first");
            await first.WaitAsync(Timeout);
        }

        server.ReplaceNextUpload("another PC's");
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await failed.WaitAsync(Timeout);
        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        await (retry ? drive.Engine.SyncNowAsync() : drive.Engine.ScheduledSyncAsync()).WaitAsync(Timeout);
        await copySent.WaitAsync(Timeout);

        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("this PC's edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy).Trim());
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(drive.PathOf("note.txt")));
        Assert.Empty(server.Deletes);

        // Nothing is left to send.
        var uploads = server.Uploads.Count;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(uploads, server.Uploads.Count);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// Known, and not ours to prevent: rclone's WebDAV deletes the file on the
    /// server after an upload that failed, the version that was there before
    /// it included (rclone/rclone#3274). The edit is still here, and is sent
    /// once the server takes it.
    /// When this fails because the file is still there, rclone does it no
    /// more: say so in docs/architecture.md, and let the test server pass on
    /// every delete.
    /// </summary>
    [SkippableFact]
    public async Task AfterARefusedUpload_RclonesWebDavDeletesTheOldVersion_AndTheEditIsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { PassesOnDeletes = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        await failed.WaitAsync(Timeout);
        Assert.Equal(["/note.txt"], server.Deletes);
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));

        server.RefuseUploads(0);
        sent = drive.Next("Uploaded 'note.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
    }

    /// <summary>
    /// A delete that the server does not do (403: not allowed; 409: a lock,
    /// say) is told, and not tried again. The file is not lost: the server
    /// keeps it, and it comes back here.
    /// </summary>
    [SkippableTheory]
    [InlineData(403)]
    [InlineData(409)]
    public async Task ADeleteTheServerRefuses_IsTold_AndTheFileComesBack(int answer)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefusalStatus = answer;
        server.Refuses = "DELETE";
        var failed = drive.Next("Delete propagation failed for 'note.txt'");
        Run($"/c del \"{drive.PathOf("note.txt")}\"");
        await failed.WaitAsync(Timeout);
        server.Refuses = null;
        Assert.Single(drive.Problems);
        Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(drive.Problems, drive.GivenUp); // nobody tries it again: worth a notification
        Assert.True(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Run($"/c type \"{drive.PathOf("note.txt")}\" > nul"); // downloads it
        Assert.Equal("first", File.ReadAllText(drive.PathOf("note.txt")));
    }

    /// <summary>
    /// A file saved again under the name of one whose delete failed goes over
    /// the version the server kept: that is the one deleted here, not another
    /// PC's, so there is no conflict.
    /// </summary>
    [SkippableFact]
    public async Task AFileSavedAgain_AfterItsDeleteFailed_ReplacesTheOldOne()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefusalStatus = 409;
        server.Refuses = "DELETE";
        var failed = drive.Next("Delete propagation failed for 'note.txt'");
        Run($"/c del \"{drive.PathOf("note.txt")}\"");
        await failed.WaitAsync(Timeout);

        sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "second version");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Equal("second version", File.ReadAllText(drive.PathOf("note.txt")));
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Single(drive.Problems);
    }

    /// <summary>
    /// A rename that the server does not do (403: not allowed; 409: a lock,
    /// say) is told and undone here, and not tried again. The file has its old
    /// name on both sides, an edit made just before the rename goes up under
    /// it, and deleting it later deletes that one.
    /// </summary>
    [SkippableTheory]
    [InlineData(false, 403)]
    [InlineData(true, 403)]
    [InlineData(false, 409)]
    [InlineData(true, 409)]
    public async Task ARenameTheServerRefuses_IsTold_AndUndoneHere(bool edited, int answer)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);

        server.RefusalStatus = answer;
        server.Refuses = "MOVE";
        sent = drive.Next("Uploaded 'note.txt'");
        var failed = drive.Next("Rename propagation failed for 'note.txt'");
        Run(edited
            ? $"/c echo second>\"{drive.PathOf("note.txt")}\"&ren \"{drive.PathOf("note.txt")}\" other.txt"
            : $"/c ren \"{drive.PathOf("note.txt")}\" other.txt");
        await failed.WaitAsync(Timeout);
        Assert.Contains("Rename propagation failed for 'note.txt'", Assert.Single(drive.Problems));
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        if (edited)
        {
            await sent.WaitAsync(Timeout);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        var text = edited ? "second" : "first";
        Assert.Equal(text, RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(text, File.ReadAllText(drive.PathOf("note.txt")).Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "other.txt"));
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.Equal(drive.Problems, drive.GivenUp);

        server.Refuses = null;
        var deleted = drive.Next("Deleted remote 'probe:note.txt'");
        Run($"/c del \"{drive.PathOf("note.txt")}\"");
        await deleted.WaitAsync(Timeout);
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
    }

    /// <summary>
    /// A refused rename that cannot be undone here, as something else has the
    /// old name by now, is told once and waits: the server gets it once it
    /// takes it. Until then nothing in the folder is sent as new, and nothing
    /// comes back here.
    /// </summary>
    [SkippableFact]
    public async Task ARefusedRename_ThatCannotBeUndoneHere_WaitsForTheServer()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'docs/note.txt'");
        Directory.CreateDirectory(drive.PathOf("docs"));
        File.WriteAllText(drive.PathOf(@"docs\note.txt"), "first");
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();

        server.RefusalStatus = 409;
        server.Refuses = "MOVE";
        var failed = drive.Next("Rename propagation failed for 'docs/'");
        Run($"/c ren \"{drive.PathOf("docs")}\" papers&md \"{drive.PathOf("docs")}\"");
        await failed.WaitAsync(Timeout);
        Assert.Single(drive.Problems);

        // Refused again: logged, not told again.
        var again = drive.Next("Rename propagation failed for 'docs/', again");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await again.WaitAsync(Timeout);
        Assert.Single(drive.Problems);
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "papers/note.txt"));
        Assert.Empty(Directory.GetFileSystemEntries(drive.PathOf("docs")));

        server.Refuses = null;
        var renamed = drive.Next("Renamed remote folder 'probe:docs' -> 'papers'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, "papers/note.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/note.txt"));
        Assert.Equal("first", File.ReadAllText(drive.PathOf(@"papers\note.txt")));
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.Empty(drive.GivenUp);
    }

    /// <summary>
    /// A rename the server refuses, with more done after it. Nothing is lost
    /// and nothing is stuck: undone here, unless that would put the item in the
    /// way of what was done since. Then a file is sent as a new one, and
    /// a folder waits with it until the server takes the rename.
    /// </summary>
    /// <param name="commands">Done offline, with docs\note.txt, docs\other.txt and docs\sub\a.txt in the drive.</param>
    /// <param name="refused">The files and their text with the server refusing, here and there, by then.</param>
    /// <param name="taken">And once it takes the rename.</param>
    [SkippableTheory]
    // Put back into docs, the file would be deleted with it; so would the folder.
    [InlineData(@"move docs\note.txt . & rd /s /q docs & md docs", "note.txt:note", "note.txt:note")]
    [InlineData(@"move docs\sub . & rd /s /q docs & md docs", null, "sub/a.txt:a")]
    // Saved with a backup of the old one.
    [InlineData(@"echo new> docs\new.tmp & ren docs\note.txt note.bak & ren docs\new.tmp note.txt",
        "docs/note.bak:note docs/note.txt:new docs/other.txt:other docs/sub/a.txt:a",
        "docs/note.bak:note docs/note.txt:new docs/other.txt:other docs/sub/a.txt:a")]
    // Another file moved over the renamed one: it does not go back in its place.
    [InlineData(@"ren docs\note.txt b.txt & move /y docs\other.txt docs\b.txt",
        "docs/note.txt:note docs/other.txt:other docs/sub/a.txt:a", "docs/note.txt:note docs/other.txt:other docs/sub/a.txt:a")]
    // What was deleted in the folder comes back, as after any delete that failed.
    [InlineData(@"ren docs papers & del papers\other.txt",
        "docs/note.txt:note docs/other.txt:other docs/sub/a.txt:a", "docs/note.txt:note docs/other.txt:other docs/sub/a.txt:a")]
    [InlineData(@"ren docs papers & ren papers\other.txt more.txt", null, "papers/more.txt:other papers/note.txt:note papers/sub/a.txt:a")]
    public async Task ARefusedRename_WithMoreDoneAfter_LosesNothing(string commands, string? refused, string taken)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        string[] files = ["docs/note.txt", "docs/other.txt", "docs/sub/a.txt"];
        var sent = Task.WhenAll(files.Select(file => drive.Next($"Uploaded '{file}'")));
        Directory.CreateDirectory(drive.PathOf("docs/sub"));
        Array.ForEach(files, file => File.WriteAllText(drive.PathOf(file), Path.GetFileNameWithoutExtension(file)));
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();

        // Offline, so that all of it goes in one run.
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        Run($"/c cd /d \"{drive.Root}\" & {commands}");
        server.RefusalStatus = 409;
        server.Refuses = "MOVE";
        var failed = drive.Next("Rename propagation failed for");
        server.ComeBack();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await failed.WaitAsync(Timeout);
        await SettleAsync();
        if (refused is not null)
        {
            Assert.Equal((refused, refused), (Here(), OnServer()));
        }

        server.Refuses = null;
        await SettleAsync();
        Assert.Equal((taken, taken), (Here(), OnServer()));
        Assert.Equal(0, drive.Engine.Activity.Failing);

        async Task SettleAsync()
        {
            await drive.RestAsync();
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await drive.RestAsync();
        }

        string Here() => FilesIn(drive.Root);
        string OnServer() => FilesIn(Path.Combine(env.TempRoot, "server-data"));
        string FilesIn(string root) => string.Join(' ', Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => $"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{File.ReadAllText(file).Trim()}")
            .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A rename that changes only the case of a name goes through another one.
    /// If the server refuses the second half, it goes on from there: undone
    /// here, the server would keep the file under the name in between.
    /// </summary>
    [SkippableFact]
    public async Task ARenameThatChangesOnlyTheCase_RefusedHalfway_GoesOnFromThere()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();

        server.RefusalStatus = 409;
        server.RefusesOnlyTo = "/NOTE.txt";
        server.Refuses = "MOVE";
        var failed = drive.Next("Rename propagation failed for");
        Run($"/c ren \"{drive.PathOf("note.txt")}\" NOTE.txt");
        await failed.WaitAsync(Timeout);
        failed = drive.Next("Rename propagation failed for");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await failed.WaitAsync(Timeout);
        Assert.Equal(["NOTE.txt"], NamesIn(drive.Root));

        server.Refuses = null;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.RestAsync();
        Assert.Equal(["NOTE.txt"], NamesIn(drive.Root));
        Assert.Equal(["NOTE.txt"], NamesIn(Path.Combine(env.TempRoot, "server-data")));
        Assert.Equal(0, drive.Engine.Activity.Failing);

        static string[] NamesIn(string folder) => [.. Directory.GetFileSystemEntries(folder).Select(path => Path.GetFileName(path))];
    }

    /// <summary>
    /// A rename that changes only the case of a name reaches the server, and
    /// edits after it go on doing so. A server can ignore case (as the one
    /// here does, on Windows' own file system): the item itself is then what
    /// is at the new name, and rclone, asked to move it there, deletes it.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenameThatChangesOnlyTheCase_IsMadeOnTheServer(bool folder)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var (old, renamed) = folder ? ("photos/note.txt", "Photos/note.txt") : ("note.txt", "NOTE.txt");
        var sent = drive.Next($"Uploaded '{old}'");
        if (folder)
        {
            Directory.CreateDirectory(drive.PathOf("photos"));
        }

        File.WriteAllText(drive.PathOf(old), "first");
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();

        var moved = drive.Next(folder ? "-> 'Photos'" : "-> 'NOTE.txt'");
        Run(folder ? $"/c ren \"{drive.PathOf("photos")}\" Photos" : $"/c ren \"{drive.PathOf("note.txt")}\" NOTE.txt");
        await moved.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        string[] Names(string root) => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        string[] expected = folder ? ["Photos", "Photos/note.txt"] : ["NOTE.txt"];
        var server = Path.Combine(env.TempRoot, "server-data");
        Assert.Equal(expected, Names(server));
        Assert.Equal(expected, Names(drive.Root));

        foreach (var text in new[] { "second version", "a third one" })
        {
            sent = drive.Next($"Uploaded '{renamed}'");
            File.WriteAllText(drive.PathOf(renamed), text);
            await sent.WaitAsync(Timeout);
            Assert.Equal(text, RcloneTestEnvironment.GetFile(env.WebDavUrl, renamed));
        }

        Assert.Equal(expected, Names(server));
        Assert.Equal(expected, Names(drive.Root));

        // An edit and the old name back, in one go: the edit was reported
        // under the other case.
        await drive.RestAsync();
        Run($"/c cd /d \"{drive.Root}\"&echo edited>{renamed.Replace('/', '\\')}&ren {(folder ? "Photos photos" : "NOTE.txt note.txt")}");
        expected = folder ? ["photos", "photos/note.txt"] : ["note.txt"];
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline && !(Names(server).SequenceEqual(expected) && RcloneTestEnvironment.GetFile(env.WebDavUrl, old).Trim() == "edited"))
        {
            await Task.Delay(200);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(expected, Names(server));
        Assert.Equal(expected, Names(drive.Root));
        Assert.Equal("edited", RcloneTestEnvironment.GetFile(env.WebDavUrl, old).Trim());
        Assert.Equal("edited", File.ReadAllText(drive.PathOf(old)).Trim());
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Changes made in a row are made on the server in that order: two files
    /// that swap their names through a third one, and a file saved as many
    /// programs do (the old one put aside, the new one put in its place, the
    /// old one deleted). Sent as moves first and deletes last, that delete
    /// took the file just saved.
    /// </summary>
    [SkippableFact]
    public async Task ChangesMadeInARow_AreMadeOnTheServerInTheirOrder()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        foreach (var (name, text) in new[] { ("a.txt", "one"), ("b.txt", "two"), ("doc.txt", "old"), ("new.tmp", "saved") })
        {
            var sent = drive.Next($"Uploaded '{name}'");
            File.WriteAllText(drive.PathOf(name), text);
            await sent.WaitAsync(Timeout);
        }

        Run($"/c cd /d \"{drive.Root}\"&ren a.txt c.txt&ren b.txt a.txt&ren c.txt b.txt&ren doc.txt doc.old&ren new.tmp doc.txt&del doc.old");
        var expected = new Dictionary<string, string> { ["a.txt"] = "two", ["b.txt"] = "one", ["doc.txt"] = "saved" };
        var server = Path.Combine(env.TempRoot, "server-data");
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline && !Directory.GetFiles(server).Select(Path.GetFileName).Order().SequenceEqual(expected.Keys))
        {
            await Task.Delay(200);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        foreach (var root in new[] { server, drive.Root })
        {
            Assert.Equal(expected, Directory.GetFiles(root).ToDictionary(path => Path.GetFileName(path), File.ReadAllText));
        }

        Assert.Empty(drive.Problems);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// A folder's move is made on the server, but its answer is lost. The
    /// folder holds a file this PC has not seen yet, so what is at the new
    /// name is more than it knew: it is known for the move all the same, not
    /// for another device's folder, and is not sent a second time.
    /// </summary>
    [SkippableFact]
    public async Task AFoldersMoveWhoseAnswerIsLost_IsKnownForTheOneMade()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var sent = drive.Next("Uploaded 'folder/note.txt'");
        Directory.CreateDirectory(drive.PathOf("folder"));
        File.WriteAllText(drive.PathOf(@"folder\note.txt"), "first");
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "folder/theirs.txt", "from another device"u8.ToArray());

        server.LoseNextAnswer("MOVE");
        var renamed = drive.Next("Renamed remote folder");
        Run($"/c ren \"{drive.PathOf("folder")}\" other");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(["other"], Directory.GetFileSystemEntries(drive.Root).Select(Path.GetFileName));
        Assert.Equal(["other"], Directory.GetFileSystemEntries(Path.Combine(env.TempRoot, "server-data")).Select(Path.GetFileName));
        foreach (var (name, text) in new[] { ("note.txt", "first"), ("theirs.txt", "from another device") })
        {
            Assert.Equal(text, RcloneTestEnvironment.GetFile(env.WebDavUrl, "other/" + name));
            Assert.Equal(text, File.ReadAllText(drive.PathOf(@"other\" + name)));
        }

        Assert.Empty(drive.Problems);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// A file moved here over another one (Explorer's "Replace the file in the
    /// destination"), where the server has the version this client last saw:
    /// the server's is replaced too, as an upload would replace it. No
    /// conflict: the user replaced it.
    /// </summary>
    [SkippableFact]
    public async Task AFileMovedOverAnother_ReplacesItOnTheServer()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        foreach (var (name, text) in new[] { ("b.txt", "replaced"), ("a.txt", "moved") })
        {
            var sent = drive.Next($"Uploaded '{name}'");
            File.WriteAllText(drive.PathOf(name), text);
            await sent.WaitAsync(Timeout);
        }

        var renamed = drive.Next("Renamed remote 'probe:a.txt' -> 'b.txt'");
        Run($"/c move /y \"{drive.PathOf("a.txt")}\" \"{drive.PathOf("b.txt")}\"");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.Equal("moved", RcloneTestEnvironment.GetFile(env.WebDavUrl, "b.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "a.txt"));
        Assert.Equal(["b.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal("moved", File.ReadAllText(drive.PathOf("b.txt")));
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// The same, but another PC changed the file on the server since: both
    /// are kept. The moved file takes a conflict name, here and on the
    /// server, and the server's version keeps the name and comes back here.
    /// </summary>
    [SkippableFact]
    public async Task AFileMovedOverAnotherTheServerChanged_KeepsBoth()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        foreach (var (name, text) in new[] { ("b.txt", "replaced"), ("a.txt", "moved") })
        {
            var sent = drive.Next($"Uploaded '{name}'");
            File.WriteAllText(drive.PathOf(name), text);
            await sent.WaitAsync(Timeout);
        }

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "b.txt", "another PC's"u8.ToArray());
        var conflict = drive.Next("Conflict: 'b.txt' was moved here onto a name the server has something else at");
        var back = drive.Next("Server added in '': b.txt");
        Run($"/c move /y \"{drive.PathOf("a.txt")}\" \"{drive.PathOf("b.txt")}\"");
        await conflict.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await back.WaitAsync(Timeout);

        Assert.Equal("another PC's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "b.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "a.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.StartsWith("b (conflicted copy ", copy, StringComparison.Ordinal);
        Assert.Equal("moved", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy));
        Assert.Equal("moved", File.ReadAllText(drive.PathOf(copy)));
        Run($"/c type \"{drive.PathOf("b.txt")}\" > nul"); // downloads it
        Assert.Equal("another PC's", File.ReadAllText(drive.PathOf("b.txt")));
        Assert.Equal((0, 1), (drive.Engine.Activity.Failing, drive.Engine.Activity.Conflicts));
        Assert.Equal([new ConflictItem(copy)], drive.Engine.Conflicts());
    }

    /// <summary>
    /// A conflict is a problem of the drive's until the user settles it: it
    /// is told, counted and listed, also after the service starts again, and
    /// no more once the copy is renamed or deleted, here or on another PC.
    /// </summary>
    [SkippableTheory]
    [InlineData("renamed")]
    [InlineData("deleted")]
    [InlineData("deleted on another PC")]
    public async Task AConflict_IsAProblem_UntilItIsSettled(string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);
        Assert.Equal(0, drive.Engine.Activity.Conflicts);
        Assert.Empty(drive.Engine.Conflicts());

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "another PC's"u8.ToArray());
        var copySent = drive.Next("Uploaded 'note (conflicted copy");
        Edit(drive.PathOf("note.txt"), "this PC's edit");
        await copySent.WaitAsync(Timeout);
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.StartsWith("Conflict: 'note.txt' changed here and on the server", Assert.Single(drive.Problems), StringComparison.Ordinal);
        Assert.Equal(1, drive.Engine.Activity.Conflicts);
        Assert.Equal([new ConflictItem(copy)], drive.Engine.Conflicts());

        // Sent, and still to be settled: also for a service that starts now.
        await drive.StopAsync();
        await drive.StartAsync();
        Assert.Equal((0, 1), (drive.Engine.Activity.Failing, drive.Engine.Activity.Conflicts));
        Assert.Equal([new ConflictItem(copy)], drive.Engine.Conflicts());
        Assert.Single(drive.Problems); // told once

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.Engine.ActivityChanged += () =>
        {
            if (drive.Engine.Activity.Conflicts == 0)
            {
                settled.TrySetResult();
            }
        };
        switch (how)
        {
            case "renamed":
                Run($"/c ren \"{drive.PathOf(copy)}\" mine.txt");
                break;
            case "deleted":
                Run($"/c del \"{drive.PathOf(copy)}\"");
                break;
            default:
                RcloneTestEnvironment.DeleteFile(env.WebDavUrl, copy);
                await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
                break;
        }

        await settled.Task.WaitAsync(Timeout);
        Assert.Empty(drive.Engine.Conflicts());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(new SyncActivity(), drive.Engine.Activity with { Unsent = false }); // the watcher may tell of the delete only now
        Assert.Empty(drive.GivenUp); // the icon and the app show it: no notification
    }

    /// <summary>
    /// A conflict stays one while its folder is renamed: where the server
    /// refuses the rename at first, so that the folder gets its old name back,
    /// and where the copy itself is not on the server (too large for it). It
    /// is listed where it is, also by a service that starts then, until the
    /// copy is renamed.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConflict_InAFolderRenamed_StaysAProblem(bool copySent)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'docs/note.txt'");
        Directory.CreateDirectory(drive.PathOf("docs"));
        File.WriteAllText(drive.PathOf(@"docs\note.txt"), "first");
        await first.WaitAsync(Timeout);

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/note.txt", "another PC's"u8.ToArray());
        var copyDone = drive.Next(copySent ? "Uploaded 'docs/note (conflicted copy" : "Upload failed for");
        if (!copySent)
        {
            server.RefuseUploads(100);
        }

        Edit(drive.PathOf(@"docs\note.txt"), "this PC's edit");
        await copyDone.WaitAsync(Timeout);
        var copy = Assert.Single(Directory.GetFiles(drive.PathOf("docs")).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal([new ConflictItem("docs/" + copy)], drive.Engine.Conflicts());
        await drive.RestAsync();

        if (copySent)
        {
            server.RefusalStatus = 409;
            server.Refuses = "MOVE";
        }

        var counts = new ConcurrentQueue<int>();
        drive.Engine.ActivityChanged += () => counts.Enqueue(drive.Engine.Activity.Conflicts);
        var renamed = drive.Next(copySent ? "Rename propagation failed for" : "Renamed remote folder");
        Run($"/c ren \"{drive.PathOf("docs")}\" papers");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        var folder = copySent ? "docs" : "papers";
        Assert.Equal([new ConflictItem($"{folder}/{copy}")], drive.Engine.Conflicts());
        Assert.NotEmpty(counts);
        Assert.All(counts, count => Assert.Equal(1, count));

        await drive.StopAsync();
        await drive.StartAsync();
        Assert.Equal([new ConflictItem($"{folder}/{copy}")], drive.Engine.Conflicts());

        // The server takes it: the same one, until it is settled.
        var taken = drive.Next(copySent ? "Renamed remote folder" : "Uploaded 'papers/note (conflicted copy");
        server.Refuses = null;
        server.RefuseUploads(0);
        if (copySent)
        {
            Run($"/c ren \"{drive.PathOf("docs")}\" papers");
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await taken.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal([new ConflictItem("papers/" + copy)], drive.Engine.Conflicts());
        Assert.True(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "papers/" + copy));

        Run($"/c ren \"{drive.PathOf(Path.Combine("papers", copy))}\" mine.txt");
        Assert.Empty(drive.Engine.Conflicts());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(0, drive.Engine.Activity.Conflicts);
    }

    /// <summary>
    /// A conflict in a file another program keeps to itself: no copy can be
    /// made of it, so it is listed as not synced, and why, until it can be;
    /// then both are kept, as in any conflict.
    /// </summary>
    [SkippableFact]
    public async Task AConflict_InAFileThatCannotBeCopied_IsNotSynced_UntilItCanBe()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        Task<string> copySent;
        using (var held = new FileStream(drive.PathOf("note.txt"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            held.Write("this PC's"u8);
            held.Flush(flushToDisk: true);
            RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "another PC's"u8.ToArray());
            var cannot = drive.Next("could not be copied aside");
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await cannot.WaitAsync(Timeout);
            var item = Assert.Single(drive.Engine.NotSynced());
            Assert.Equal("note.txt", item.Path);
            Assert.StartsWith("Changed here and on the server, and this PC's version could not be copied aside.", item.Problem, StringComparison.Ordinal);
            Assert.Equal((1, 0), (drive.Engine.Activity.Failing, drive.Engine.Activity.Conflicts));

            // Saved as it is closed: a change, which is sent without waiting
            // for the next look at the server.
            copySent = drive.Next("Uploaded 'note (conflicted copy");
            held.Write(" edit"u8);
        }

        await copySent.WaitAsync(Timeout);
        AssertBothAreKept(env, drive);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal((0, 1), (drive.Engine.Activity.Failing, drive.Engine.Activity.Conflicts));
    }

    /// <summary>
    /// Known: when the server cannot be asked right after an upload, there is
    /// nothing to compare, and the upload counts as fine. It is told, the file
    /// is not sent again for it, and is no conflict later.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatCannotBeAskedAfterAnUpload_IsTold_AndTheFileCountsAsSent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.RefuseLookupsAfterNextUpload();
        var sent = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await sent.WaitAsync(Timeout);
        Assert.True(server.RefusedLookups > 0, "The server was not asked.");
        Assert.Contains("Could not read server metadata for 'note.txt'", Assert.Single(drive.Problems));
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);

        server.AnswerLookups();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        sent = drive.Next("Uploaded 'note.txt'");
        Edit(drive.PathOf("note.txt"), "second version");
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(2, server.Uploads.Count);
    }

    /// <summary>
    /// A server that changes every file it takes, and keeps no times: the
    /// conflict copy that the first edit becomes is only sent again, and does
    /// not become a conflict copy of its own.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatChangesEveryFile_MakesOneConflictCopy()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, "other");
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.KeepOfNextUpload(bytes => [.. "stamped "u8, .. bytes]);
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("note.txt"), "new");
        await failed.WaitAsync(Timeout);

        server.KeepOfNextUpload(bytes => [.. "stamped "u8, .. bytes]);
        failed = drive.Next("Upload failed for");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Contains("(conflicted copy", await failed.WaitAsync(Timeout));

        var sent = drive.Next("Uploaded 'note (conflicted copy");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("new", RcloneTestEnvironment.GetFile(env.WebDavUrl, copy));
        Assert.Equal("stamped new", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Empty(server.Deletes);
    }

    /// <summary>
    /// The service stops while a file is on its way: the upload ends with it,
    /// nothing of it is on the server, and the file goes up when the service
    /// is back.
    /// </summary>
    [SkippableFact]
    public async Task AServiceStoppedMidUpload_SendsTheFileWhenItIsBack()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.Hold();
        var content = new string('x', 2_000_000);
        File.WriteAllText(drive.PathOf("big.txt"), content);
        await server.Held.Task.WaitAsync(Timeout);
        await drive.StopAsync();
        server.Release();
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "big.txt"));

        var sent = drive.Next("Uploaded 'big.txt'");
        await drive.StartAsync();
        await sent.WaitAsync(Timeout);
        Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "big.txt"));
    }

    /// <summary>
    /// A new file whose upload failed is sent again, once its wait is over or
    /// on "sync now"; the user is told of it once.
    /// </summary>
    [SkippableFact]
    public async Task ANewFileThatFails_IsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        server.MisreportNextUpload();
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("new.txt"), "new");
        await failed.WaitAsync(Timeout);
        Assert.Single(drive.Problems);
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.Equal(TransferState.Failed, line.State);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);

        // Listed for the user: what went wrong, and when it is sent again.
        var notSynced = Assert.Single(drive.Engine.NotSynced());
        Assert.Equal(("new.txt", line.RetryAt), (notSynced.Path, notSynced.RetryAt));
        Assert.StartsWith("Upload failed. ", notSynced.Problem);

        // Not before its wait is over.
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Single(server.Uploads);

        // It fails the same way: not told again.
        server.MisreportNextUpload();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(2, server.Uploads.Count);
        Assert.Single(drive.Problems);

        var sent = drive.Next("Uploaded 'new.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("new", RcloneTestEnvironment.GetFile(env.WebDavUrl, "new.txt"));
        Assert.Equal(0, drive.Engine.Activity.Failing);
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);

        // And that is the end of it.
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(3, server.Uploads.Count);

        // Failing again later, for the same reason (as many bytes as before),
        // is news, and waits as a first time.
        server.MisreportNextUpload();
        failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("new.txt"), "x");
        await failed.WaitAsync(Timeout);
        Assert.Equal(2, drive.Problems.Count);
        Assert.Single(drive.Problems.Distinct());
        line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 1, 25);
        Assert.Empty(drive.GivenUp); // tried again by itself: no notification
    }

    /// <summary>
    /// An edit the server refuses, and whose old version it still has: nothing
    /// there says so later, so it was never sent again. A day for one too
    /// large, on "sync now", and at once when it is edited.
    /// </summary>
    [SkippableFact]
    public async Task AnEditTheServerRefuses_IsSentAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(drive.PathOf("note.txt"), "first");
        await first.WaitAsync(Timeout);

        server.RefuseUploads(1000);
        var failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "second version");
        Assert.Contains("413", await failed.WaitAsync(Timeout));
        var line = Assert.Single((await drive.Engine.GetTransfersAsync()).Recent);
        Assert.InRange((line.RetryAt!.Value - DateTimeOffset.UtcNow).TotalHours, 23.9, 24);
        var notSynced = Assert.Single(drive.Engine.NotSynced());
        Assert.Equal(("note.txt", line.RetryAt), (notSynced.Path, notSynced.RetryAt));
        Assert.StartsWith("Upload failed. ", notSynced.Problem);
        Assert.Contains("413", notSynced.Problem);
        Assert.Equal(2, server.Uploads.Count); // what the server refuses is not sent again at once
        Assert.Contains("413", Assert.Single(drive.GivenUp)); // not before a day is over: worth a notification
        Assert.Equal("first", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));

        server.RefuseUploads(0);
        var tries = server.Uploads.Count;
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Equal(tries, server.Uploads.Count);

        var sent = drive.Next("Uploaded 'note.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());

        // An edit goes at once, whatever it waits for.
        server.RefuseUploads(1000);
        failed = drive.Next("Upload failed for");
        Edit(drive.PathOf("note.txt"), "third version");
        await failed.WaitAsync(Timeout);
        server.RefuseUploads(0);
        sent = drive.Next("Uploaded 'note.txt'");
        Edit(drive.PathOf("note.txt"), "fourth version");
        await sent.WaitAsync(Timeout);
        Assert.Equal("fourth version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// What was changed before the start counts as soon as it is known, not
    /// only once it is sent, which may take hours.
    /// </summary>
    [SkippableFact]
    public async Task AChangeFromBeforeTheStart_IsCounted_WhileItIsSent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");

        var held = server.HoldUploadOf("before.txt");
        var started = drive.StartAsync(connected: () => File.WriteAllText(drive.PathOf("before.txt"), "from before the start"));
        await held.WaitAsync(Timeout);
        Assert.Equal((1, false), (drive.Engine.Activity.Sending, drive.Engine.Activity.Looking));

        server.ReleaseUploadOf("before.txt");
        await started;
        Assert.Equal((0, false), (drive.Engine.Activity.Sending, drive.Engine.Activity.Looking));
    }

    /// <summary>
    /// A file that another program holds open waits for it: no problem is
    /// told, nothing is asked of the server meanwhile, and it is sent once it
    /// is closed, even if nothing is written to it then.
    /// </summary>
    [SkippableFact]
    public async Task AFileOpenElsewhere_IsSentOnceItIsClosed()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync(connected: () => Assert.True(drive.Engine.Activity.Looking)); // nothing is counted yet
        Assert.False(drive.Engine.Activity.Looking);

        var waits = drive.Next("'open.txt' is open in another program");
        using (var held = new FileStream(drive.PathOf("open.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
        {
            held.Write("held open"u8);
            held.Flush(flushToDisk: true);
            await waits.WaitAsync(Timeout);
            Assert.Equal(TransferState.Waiting, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);
            Assert.Equal(1, drive.Engine.Activity.HeldOpen);

            var lookups = server.Lookups("/open.txt");
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            Assert.Equal(lookups, server.Lookups("/open.txt"));
            Assert.Empty(server.Uploads);
        }

        var sent = drive.Next("Uploaded 'open.txt'");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("held open", RcloneTestEnvironment.GetFile(env.WebDavUrl, "open.txt"));
        Assert.Equal(0, drive.Engine.Activity.HeldOpen);
        Assert.Empty(drive.Problems);
        Assert.Equal(TransferState.Done, Assert.Single((await drive.Engine.GetTransfersAsync()).Recent).State);
    }

    /// <summary>
    /// While a file is on its way, a program cannot write into it: that is
    /// refused, and the server gets the file as it was sent. It can save over
    /// it from another file as Word does (the file renamed away, the new one
    /// renamed to its name): the server gets the version that was on its way
    /// first, then the saved one, which is not marked in sync before its own
    /// upload. (Nextcloud lets the program write too, and sends the file
    /// again: "Local file changed during sync", propagateuploadng.cpp. Here
    /// rclone would stop the upload, and its WebDAV would delete the server's
    /// copy.) A rename that replaces the file in one step (cmd's move /y) is
    /// refused while it is sent: Windows does not replace a file that is open.
    /// </summary>
    [SkippableFact]
    public async Task AFileOnItsWay_CannotBeWrittenInto_ButCanBeSavedOver_WhichIsSentNext()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        server.Hold();
        var second = drive.Next("Uploaded 'note.txt'");
        Edit(path, "second version");
        await server.Held.Task.WaitAsync(Timeout);
        var sending = File.ReadAllText(path);
        Assert.NotEqual(0, TryRun($"/c echo third version> \"{path}\""));
        Assert.Equal(sending, File.ReadAllText(path));

        // Saved as Word saves, from another process: the new version is
        // written aside (here outside the drive), the file renamed away, the
        // new one renamed to its name, and the old one deleted.
        var saved = Path.Combine(Path.GetDirectoryName(drive.Root)!, "saved.tmp");
        File.WriteAllText(saved, "third version");
        var (exit, said) = RunAndRead(
            $"/c ren \"{path}\" ~WRL0001.tmp && move \"{saved}\" \"{path}\" && del \"{drive.PathOf("~WRL0001.tmp")}\"");
        Assert.True(exit == 0, $"Saving over the file was refused while it was sent: {said}");
        Assert.Equal("third version", File.ReadAllText(path));

        server.Release(holdTheNext: true);
        await second.WaitAsync(Timeout);
        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());

        // The saved version, on its way in turn, was not taken for the one sent.
        await server.Held.Task.WaitAsync(Timeout);
        Assert.False(new CloudPlaceholderService().QueryState(path).InSync, "The saved version was marked in sync before it was sent.");
        var third = drive.Next("Uploaded 'note.txt'");
        server.Release();
        await third.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that marks it

        Assert.Equal("third version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Equal(3, server.Uploads.Count);
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "~WRL0001.tmp"));
        AssertInSync(path);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A new file renamed while its first upload is on its way, as when
    /// Explorer's New makes it (empty) and the name is typed a moment later.
    /// The rename was refused as "in use". Now it is not, the file is sent
    /// once, under the name it had, and renamed on the server after, as
    /// Nextcloud does: the server ends up with the new name only, and the
    /// file is in sync.
    /// </summary>
    [SkippableTheory]
    [InlineData("")]
    [InlineData("typed")]
    public async Task ANewFileOnItsWay_CanBeRenamed(string content)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("New Text Document.txt");

        server.Hold();
        File.WriteAllText(path, content);
        await server.Held.Task.WaitAsync(Timeout);

        var (exit, said) = RunAndRead($"/c ren \"{path}\" renamed.txt");
        Assert.True(exit == 0, $"The rename was refused while the file was sent: {said}");
        var renamed = drive.Next("Renamed remote");
        server.Release();
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that renamed it

        Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, "renamed.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "New Text Document.txt"));
        Assert.Single(server.Uploads);
        Assert.Equal(content, File.ReadAllText(drive.PathOf("renamed.txt")));
        AssertInSync(drive.PathOf("renamed.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// An edit renamed while it is on its way: it is sent under the old name,
    /// then renamed on the server, and the file is in sync under its new name
    /// (it showed as waiting to upload).
    /// </summary>
    [SkippableFact]
    public async Task AnEditOnItsWay_CanBeRenamed()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        server.Hold();
        Edit(path, "second version");
        await server.Held.Task.WaitAsync(Timeout);
        var (exit, said) = RunAndRead($"/c ren \"{path}\" other.txt");
        Assert.True(exit == 0, $"The rename was refused while the file was sent: {said}");
        var renamed = drive.Next("Renamed remote");
        server.Release();
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that renamed it

        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "other.txt").Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Assert.Equal(2, server.Uploads.Count);
        AssertInSync(drive.PathOf("other.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// An edit renamed while it is on its way, which arrives as other bytes
    /// of the same size: that is found where the file is now, under its new
    /// name, and the edit is sent again there. The server's wrong copy is not
    /// taken for it, nor is the file marked in sync over it.
    /// </summary>
    [SkippableFact]
    public async Task AnEditOnItsWayThatArrivesWrong_IsSentAgainUnderItsNewName()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url, "owncloud");
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        server.KeepOfNextUpload(bytes => [.. bytes.Select(_ => (byte)'y')]);
        server.Hold();
        var failed = drive.Next("Upload failed for");
        Edit(path, "second version");
        await server.Held.Task.WaitAsync(Timeout);
        var (exit, said) = RunAndRead($"/c ren \"{path}\" other.txt");
        Assert.True(exit == 0, $"The rename was refused while the file was sent: {said}");
        var again = drive.Next("Uploaded 'other.txt'");
        server.Release();
        Assert.Contains("is not what was sent", await failed.WaitAsync(Timeout));
        await again.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that sent it

        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "other.txt").Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Assert.Equal(3, server.Uploads.Count);
        AssertInSync(drive.PathOf("other.txt"));
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    /// <summary>
    /// An edit made in place that keeps the file's size and write time (a
    /// program may set the time back), renamed before it is sent: the rename
    /// does not take it for the version the server has, though the file is
    /// the same one, and the edit is sent under the new name. Only a file
    /// whose upload ended while it was renamed is marked in sync by the
    /// rename alone. (Written in place, it stays a placeholder that is not in
    /// sync; a program that writes it anew makes it a plain file, which a
    /// rename takes by its size and time.)
    /// </summary>
    [SkippableFact]
    public async Task AnEditThatKeepsSizeAndTime_RenamedBeforeItIsSent_IsSent()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first\r\n");
        await first.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that sent it, which then makes it a placeholder
        AssertInSync(path);
        var written = File.GetLastWriteTimeUtc(path);

        var renamed = drive.Next("Renamed remote");
        using (var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            RandomAccess.Write(file, "other"u8, 0); // as many bytes
        }

        File.SetLastWriteTimeUtc(path, written);
        Assert.True(new CloudPlaceholderService().QueryState(path) is { IsPlaceholder: true, InSync: false }, "The edit did not leave a placeholder that is not in sync.");
        Run($"/c ren \"{path}\" other.txt");
        await renamed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that renamed it

        Assert.Equal("other", RcloneTestEnvironment.GetFile(env.WebDavUrl, "other.txt").Trim());
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        AssertInSync(drive.PathOf("other.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A new file, or an edit, deleted while it is on its way: it is sent
    /// whole, under its name, and deleted on the server after. (Nextcloud
    /// stops the upload instead; for rclone that is a failed upload, after
    /// which its WebDAV deletes the server's copy.)
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileOnItsWay_CanBeDeleted(bool edit)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        if (edit)
        {
            var first = drive.Next("Uploaded 'note.txt'");
            File.WriteAllText(path, "first");
            await first.WaitAsync(Timeout);
        }

        server.Hold();
        if (edit)
        {
            Edit(path, "second version");
        }
        else
        {
            File.WriteAllText(path, "new");
        }

        await server.Held.Task.WaitAsync(Timeout);
        TryRun($"/c del \"{path}\""); // its exit code says nothing either way
        Assert.False(File.Exists(path), "The file was not deleted while it was sent.");
        var deleted = drive.Next("Deleted remote 'probe:note.txt'");
        server.Release();
        await deleted.WaitAsync(Timeout);

        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        Assert.Equal(edit ? 2 : 1, server.Uploads.Count);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// An edit that reaches the server while its answer is lost, and that is
    /// renamed, deleted or saved over here before that: the server's version
    /// is known for the one sent, by its hash where the file is now, or by
    /// its size and time once it is gone from here. So it is not sent twice
    /// and no conflict copy is made of it, and the change made meanwhile goes
    /// next, as after any upload.
    /// </summary>
    [SkippableTheory]
    [InlineData("renamed")]
    [InlineData("deleted")]
    [InlineData("saved over")]
    public async Task AnEditWhoseAnswerIsLost_IsKnownForTheOneSent_WhateverIsDoneToTheFileMeanwhile(string how)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl) { SaysChecksums = true };
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        server.LoseNextAnswer();
        server.Hold();
        var second = drive.Next("Uploaded 'note.txt'");
        Edit(path, "second version");
        await server.Held.Task.WaitAsync(Timeout);

        Task<string> next;
        switch (how)
        {
            case "renamed":
                next = drive.Next("Renamed remote 'probe:note.txt' -> 'other.txt'");
                Run($"/c ren \"{path}\" other.txt");
                break;
            case "deleted":
                next = drive.Next("Deleted remote 'probe:note.txt'");
                TryRun($"/c del \"{path}\""); // its exit code says nothing either way
                break;
            default:
                next = drive.Next("Uploaded 'note.txt' (13 bytes)");
                var saved = Path.Combine(Path.GetDirectoryName(drive.Root)!, "saved.tmp");
                File.WriteAllText(saved, "third version");
                Run($"/c ren \"{path}\" ~WRL0001.tmp && move \"{saved}\" \"{path}\" && del \"{drive.PathOf("~WRL0001.tmp")}\"");
                break;
        }

        server.Release();
        await second.WaitAsync(Timeout);
        await next.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that sent that

        var (name, content) = how switch
        {
            "renamed" => ("other.txt", "second version"),
            "deleted" => (null, null),
            _ => ((string?)"note.txt", "third version"),
        };
        Assert.Equal(name is null ? [] : [name], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(how == "saved over" ? 3 : 2, server.Uploads.Count);
        Assert.Equal(name == "note.txt", RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "note.txt"));
        if (name is not null)
        {
            Assert.Equal(content, RcloneTestEnvironment.GetFile(env.WebDavUrl, name).Trim());
            AssertInSync(drive.PathOf(name));
        }

        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// An edit whose answer is lost, on a server that keeps no hashes and
    /// cannot be asked right then (the network is gone): the next try knows
    /// what is there for the version it sent, or for the beginning of it that
    /// got there, which it goes over. Neither is taken for another PC's.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUploadLeftInDoubt_IsKnownForThisPcs_AtTheNextTry(bool cutOff)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var path = drive.PathOf("note.txt");
        var first = drive.Next("Uploaded 'note.txt'");
        File.WriteAllText(path, "first");
        await first.WaitAsync(Timeout);

        if (cutOff)
        {
            server.KeepOfNextUpload(bytes => bytes[..6]);
        }

        server.LoseNextAnswer();
        server.RefuseLookupsAfterNextUpload();
        var failed = drive.Next("Upload failed for");
        Edit(path, "second version");
        await failed.WaitAsync(Timeout);
        Assert.True(server.RefusedLookups > 0, "The server was not asked.");

        var done = drive.Next(cutOff ? "Uploaded 'note.txt'" : "'note.txt' is on the server already");
        server.AnswerLookups();
        await done.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // after the run that sent it

        Assert.Equal("second version", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt").Trim());
        Assert.Equal(["note.txt"], Directory.GetFiles(drive.Root).Select(Path.GetFileName));
        Assert.Equal(cutOff ? 3 : 2, server.Uploads.Count);
        AssertInSync(path);
        Assert.Equal(0, drive.Engine.Activity.Failing);
    }

    private static void AssertInSync(string path)
    {
        var state = new CloudPlaceholderService().QueryState(path);
        Assert.True(state is { IsPlaceholder: true, InSync: true }, $"'{Path.GetFileName(path)}' is not an in-sync placeholder: {state}");
    }

    /// <summary>
    /// What the app lists: an upload on its way with how far it really is, a
    /// download, what ended (kept for the next run), and why one failed.
    /// </summary>
    [SkippableFact]
    public async Task TheTransfers_SayWhatIsOnItsWay_AndWhatWasLately()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["seeded.txt"] = new byte[5000] });
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        // Held half way: rclone has sent half of it, and not all.
        const int Size = 40_000_000;
        server.Hold();
        var sent = drive.Next("Uploaded 'big.bin'");
        File.WriteAllBytes(drive.PathOf("big.bin"), new byte[Size]);
        await server.Held.Task.WaitAsync(Timeout);
        var active = Assert.Single((await drive.Engine.GetTransfersAsync()).Active);
        Assert.Equal((TransferKind.Upload, "big.bin", (long)Size), (active.Kind, active.Path, active.Size));
        Assert.NotNull(active.Bytes);
        Assert.InRange(active.Bytes.Value, Size / 2, Size - 1);
        server.Release();
        await sent.WaitAsync(Timeout);

        Run($"/c type \"{drive.PathOf("seeded.txt")}\" > nul");
        server.MisreportNextUpload();
        var failed = drive.Next("Upload failed for");
        File.WriteAllText(drive.PathOf("wrong.txt"), "wrong");
        await failed.WaitAsync(Timeout);

        var list = await drive.Engine.GetTransfersAsync();
        Assert.Empty(list.Active);
        Assert.Equal(
            [("wrong.txt", TransferKind.Upload, TransferState.Failed), ("seeded.txt", TransferKind.Download, TransferState.Done), ("big.bin", TransferKind.Upload, TransferState.Done)],
            list.Recent.Select(t => (t.Path, t.Kind, t.State)));
        Assert.Equal("What the server has is not what was sent: 1 bytes instead of 5.", list.Recent[0].Problem);
        Assert.Equal((5000L, 5000L), (list.Recent[1].Size, list.Recent[1].Bytes));

        await drive.StopAsync();
        await drive.StartAsync();
        Assert.Equal(["seeded.txt", "big.bin"], (await drive.Engine.GetTransfersAsync()).Recent.Select(t => t.Path).Where(p => p != "wrong.txt"));
    }

    /// <summary>
    /// A file the server adds is put in its folder by the background sync, and
    /// Explorer is told the folder changed: a window open on it shows the file
    /// without a refresh.
    /// </summary>
    [SkippableFact]
    public async Task AFileTheServerAdds_IsToldToExplorer()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        await AddRemoteAsync(env.RcUrl, "probe", env.WebDavUrl);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "added.txt", "from the server"u8.ToArray());
        var added = drive.Next("Server added in '': added.txt");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await added.WaitAsync(Timeout);

        Assert.True(File.Exists(drive.PathOf("added.txt")), "The file the server added is not in the folder.");
        Assert.Equal([drive.Root], drive.Told);
    }

    /// <summary>
    /// A file that becomes empty on the server is empty here too, and is left
    /// alone there. It kept its old size once: that looked like an edit, whose
    /// upload could not be read, and the server's file was gone after it.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileEmptiedOnTheServer_IsEmptyHere_AndStaysOnTheServer(bool downloaded)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", "old"u8.ToArray());
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        var file = drive.PathOf("note.txt");
        if (downloaded)
        {
            Run($"/c type \"{file}\"");
        }

        var applied = drive.Next("Server changed 'note.txt' (0 bytes)");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "note.txt", []);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // sends what looks changed here

        Assert.Equal(0, new FileInfo(file).Length);
        Assert.Equal("", File.ReadAllText(file));
        Assert.Equal("", RcloneTestEnvironment.GetFile(env.WebDavUrl, "note.txt"));
        Assert.Empty(server.Uploads);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Explorer keeps showing a file as syncing after its upload, in a window
    /// opened from the navigation pane, and the folder it is in, until it is
    /// told to look again. It is told of each file once that is in sync, and
    /// of the folder once, after the last of them.
    /// </summary>
    [SkippableFact]
    public async Task EachFileSent_IsToldToExplorer_OnceInSync_AndItsFolderAfterTheLast()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();

        // Moved in whole, so that one run sends both files.
        var outside = Path.Combine(Path.GetDirectoryName(drive.Root)!, "made");
        Directory.CreateDirectory(outside);
        MakeFile(outside, "a.txt", 1000);
        MakeFile(outside, "b.txt", 1000);
        var folder = drive.PathOf("made");
        server.Hold();
        Run($"/c move \"{outside}\" \"{folder}\"");
        await server.Held.Task.WaitAsync(Timeout);

        // The server has the folder, which was all there was to send from the
        // one above; its files are on their way.
        Assert.Equal([folder, drive.Root], drive.ItemsTold.Select(told => told.Path));
        Assert.True(drive.ItemsTold.First().InSync, "The new folder was told before it was in sync.");

        server.Release();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // starts after the run that sends them

        var told = drive.ItemsTold.Skip(2).ToList();
        Assert.Equal(
            [(Path.Combine(folder, "a.txt"), true), (Path.Combine(folder, "b.txt"), true)],
            told.Take(2).Select(item => (item.Path, item.InSync)).Order());
        Assert.Equal([folder], told.Skip(2).Select(item => item.Path));
        Assert.Empty(drive.Problems);
    }

    /// <summary>The engine through the rclone the service starts for itself, as the installed app runs.</summary>
    [SkippableFact]
    public async Task TheEngine_UploadsThroughTheRcloneItRunsItself()
    {
        Skip.IfNot(Prerequisites.RcloneAvailable, "rclone is not on PATH.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        var folder = Path.Combine(Path.GetTempPath(), "opencfdrive-upload", Guid.NewGuid().ToString("N"));
        var data = Path.Combine(folder, "server");
        Directory.CreateDirectory(data);
        var config = Path.Combine(folder, "rclone.conf");
        File.WriteAllText(config, $"[files]\ntype = alias\nremote = {data}\n");
        await using (var daemon = await RcloneDaemon.StartAsync(
            new RcloneProgram(Prerequisites.RcloneExe, RcloneSource.Chosen), config, Path.Combine(folder, "rclone.log"), null, CancellationToken.None))
        await using (var drive = new Drive(output, daemon.Endpoint, "files:"))
        {
            await drive.StartAsync();
            var sent = drive.Next("Uploaded 'what？.txt'");
            File.WriteAllText(drive.PathOf("what？.txt"), "through its own rclone");
            await sent.WaitAsync(Timeout);
            var arrived = Assert.Single(Directory.GetFiles(data));
            Assert.Equal("through its own rclone", File.ReadAllText(arrived));
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>Through another process: what a program does to a file of the drive.</summary>
    private static void Edit(string path, string content) => Run($"/c echo {content}> \"{path}\"");

    internal static void Run(string arguments) => Assert.Equal(0, TryRun(arguments));

    /// <summary>Through another process, as <see cref="Run"/>, which may fail: its exit code.</summary>
    internal static int TryRun(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", arguments) { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Through another process, as <see cref="TryRun"/>: its exit code and what it wrote.</summary>
    internal static (int Exit, string Said) RunAndRead(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var said = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (said.Result + error).Trim());
    }

    private static string MakeFile(string folder, string name, int size)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, new string('x', size));
        return path;
    }

    /// <summary>A WebDAV remote that takes streams and keeps times (ownCloud's kind), unlike the environment's own; or a plain one ("other").</summary>
    internal static async Task AddRemoteAsync(string rcUrl, string name, string url, string vendor = "owncloud")
    {
        using var client = new HttpClient();
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            name,
            type = "webdav",
            parameters = new { url, vendor, user = "demo", pass = "demo" },
            opt = new { obscure = true },
        });
        using var response = await client.PostAsync($"{rcUrl}/config/create", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A drive of its own, run by the engine in this process.</summary>
    internal sealed class Drive(ITestOutputHelper output, RcloneEndpoint endpoint, string remote) : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-upload", Guid.NewGuid().ToString("N"));
        private readonly ConcurrentDictionary<TaskCompletionSource<string>, string> _awaited = new();

        public string Root => Path.Combine(_folder, "drive");

        public CloudSyncEngine Engine { get; private set; } = null!;

        /// <summary>The windows open on its folders; none unless a test gives them.</summary>
        public TestWindows? Windows { get; init; }

        /// <summary>What tells it of the folders programs read; nothing unless a test gives it. Needs <see cref="Windows"/>.</summary>
        public FolderReads? Reads { get; init; }

        /// <summary>What is logged as a problem.</summary>
        public ConcurrentQueue<string> Problems { get; } = new();

        /// <summary>What the user is notified of: the problems nothing gets over by itself.</summary>
        public ConcurrentQueue<string> GivenUp { get; } = new();

        /// <summary>Every message, problems too.</summary>
        public ConcurrentQueue<string> Logged { get; } = new();

        /// <summary>Called with every message; the engine goes on when it returns.</summary>
        public Action<string>? OnLogged { get; set; }

        /// <summary>The folders Explorer was told changed.</summary>
        public ConcurrentQueue<string> Told { get; } = new();

        /// <summary>The files and folders whose sync state Explorer was told to look at again, and whether they were in sync by then.</summary>
        public ConcurrentQueue<(string Path, bool InSync)> ItemsTold { get; } = new();

        public string PathOf(string name) => Path.Combine(Root, name);

        /// <param name="started">Waited for before the first run that is asked for here.</param>
        /// <param name="connected">Done once the drive can be used, before the sync starts.</param>
        /// <param name="watched">The same, once the drive is also watched.</param>
        public async Task StartAsync(Task? started = null, Action? connected = null, Action? watched = null)
        {
            Directory.CreateDirectory(_folder);
            Engine = new CloudSyncEngine(Root, remote, endpoint, Path.Combine(_folder, "state.db"), Log, folderChanged: FolderTold, itemChanged: ItemTold, windows: Windows, windowsTime: Windows?.Time, reads: Reads);
            Engine.ProblemReported += message =>
            {
                Problems.Enqueue(message);
                Log(message);
            };
            Engine.GivenUp += GivenUp.Enqueue;
            var status = await Engine.InitializeAsync().WaitAsync(Timeout);
            Assert.True(status.Registered && status.Connected, "the drive was not registered and connected");
            connected?.Invoke();
            Engine.StartWatcher();
            watched?.Invoke();
            Engine.StartBackgroundSync();

            // Opened by another program, as Explorer does: from then on the
            // background sync looks at it.
            Run($"/c dir /b \"{Root}\"");
            await (started ?? Task.CompletedTask).WaitAsync(Timeout);
            await Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        private void FolderTold(string path)
        {
            Told.Enqueue(path);
            Log($"Explorer was told that '{path}' changed.");
        }

        private void ItemTold(string path) =>
            ItemsTold.Enqueue((path, new CloudPlaceholderService().QueryState(path).InSync));

        /// <summary>
        /// Until the drive has none of its files open. It says "Uploaded"
        /// before it marks the file in sync and shows its state, which both
        /// open it, and Windows renames no folder with an open file in it.
        /// What failed is not tried again, and what is changed next is left
        /// alone for <see cref="SyncScheduler.LocalChangeDelay"/>.
        /// </summary>
        public async Task RestAsync()
        {
            await Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            await Engine.WhenItemStatesShownAsync(Timeout);
        }

        public Task StopAsync() => Engine.DisposeAsync().AsTask();

        /// <summary>Changes its database, beside the engine.</summary>
        public void Sql(string command)
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_folder, "state.db")}");
            connection.Open();
            using var change = connection.CreateCommand();
            change.CommandText = command;
            change.ExecuteNonQuery();
        }

        /// <summary>The engine's next message with this in it.</summary>
        public Task<string> Next(string text)
        {
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited[source] = text;
            return source.Task;
        }

        private void Log(string message)
        {
            Logged.Enqueue(message);
            OnLogged?.Invoke(message);
            foreach (var (source, text) in _awaited)
            {
                if (message.Contains(text, StringComparison.Ordinal) && _awaited.TryRemove(source, out _))
                {
                    source.TrySetResult(message);
                }
            }

            try
            {
                output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // After the test.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            new SyncRootRegistrar().Unregister(Root);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: LeftoverTestDrives clears it later.
            }
        }
    }
}
