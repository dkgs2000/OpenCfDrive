using System.Security.AccessControl;
using System.Security.Principal;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// "Always keep on this device" and the server: a kept file takes the
/// server's new version, and is on this PC all the while.
/// </summary>
public sealed class KeptFilesContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private const FileAttributes Unpinned = (FileAttributes)0x00100000;

    /// <summary>Marked itself, or only the folder it is in (as <c>attrib +P</c> on a folder does).</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerChange_ReachesAKeptFile_WhichStaysOnThisPC(bool byItsFolder)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive, byItsFolder);

        // More than one 4 MB chunk, and an odd size.
        var version = new byte[9 * 1024 * 1024 + 123];
        Random.Shared.NextBytes(version);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", version);
        var applied = drive.Next("the new version is on this PC");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);

        Assert.True(CloudPlaceholderService.HasLocalData(file), "The kept file is online-only now.");
        Assert.True(version.AsSpan().SequenceEqual(File.ReadAllBytes(file)), "The kept file does not hold the server's version.");
        Assert.Equal(!byItsFolder, (File.GetAttributes(file) & Pinned) != 0);
        Assert.True(new CloudPlaceholderService().QueryState(file).InSync, "The kept file is not in sync.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>A file the server adds to a kept folder is downloaded too, as OneDrive does.</summary>
    [SkippableFact]
    public async Task AFileTheServerAdds_ToAKeptFolder_IsDownloaded()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        await KeepAsync(drive, byItsFolder: true);

        var downloaded = drive.Next("Always keep on this device: downloaded 'docs/added.txt'");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/added.txt", "added"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await downloaded.WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(Path.Combine(drive.PathOf("docs"), "added.txt")));
    }

    /// <summary>
    /// Until the new version is here, the old one is, whole: as offline, a
    /// program never finds a kept file missing or half replaced.
    /// </summary>
    [SkippableFact]
    public async Task AKeptFile_IsTheOldVersion_UntilTheNewOneIsHere()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);

        Assert.True(CloudPlaceholderService.HasLocalData(file), "The old version is gone before the new one is here.");
        Assert.Equal("old", File.ReadAllText(file));
        var coming = Assert.Single((await drive.Engine.GetTransfersAsync()).Active);
        Assert.Equal("docs/kept.txt", coming.Path);
        Assert.Equal(1, drive.Engine.Activity.Downloading);

        // Nor does the download keep another sync run waiting, or start again in it.
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var applied = drive.Next("the new version is on this PC");
        server.ReleaseDownloads();
        await applied.WaitAsync(Timeout);
        Assert.Equal("new version", File.ReadAllText(file));
        Assert.Equal(2, server.Downloads.Count); // the old version, and the new one once
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The server changed it, and so did the user, before or while the new
    /// version is on its way: both versions are kept, and the user's is on the
    /// server without waiting for that download.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeptFileEditedHereToo_KeepsBothVersions(bool whileDownloading)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "the server's"u8.ToArray());
        if (whileDownloading)
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await server.DownloadHeld.Task.WaitAsync(Timeout);
        }

        var copied = drive.Next("Uploaded 'docs/kept (conflicted copy");
        File.WriteAllText(file, "this PC's edit");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);
        await copied.WaitAsync(Timeout);
        Assert.Equal("this PC's edit", File.ReadAllText(file));

        var applied = drive.Next("the new version is on this PC");
        server.ReleaseDownloads();
        await applied.WaitAsync(Timeout);
        Assert.Equal("the server's", File.ReadAllText(file));
        Assert.Equal("the server's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/kept.txt"));
        var copy = Assert.Single(Directory.GetFiles(drive.PathOf("docs"), "kept (conflicted copy*"));
        Assert.Equal("this PC's edit", File.ReadAllText(copy));
    }

    /// <summary>
    /// Added here and on the server at the same path, in a kept folder: both
    /// are kept, and the server's is on this PC too.
    /// </summary>
    [SkippableFact]
    public async Task AFileAddedOnBothSides_ToAKeptFolder_KeepsBothHere()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        await KeepAsync(drive, byItsFolder: true);
        var file = Path.Combine(drive.PathOf("docs"), "both.txt");

        var copied = drive.Next("Uploaded 'docs/both (conflicted copy");
        var downloaded = drive.Next("Server changed 'docs/both.txt' (12 bytes); the new version is on this PC");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/both.txt", "the server's"u8.ToArray());
        File.WriteAllText(file, "this PC's");
        await copied.WaitAsync(Timeout);
        await downloaded.WaitAsync(Timeout);

        Assert.True(CloudPlaceholderService.HasLocalData(file));
        Assert.Equal("the server's", File.ReadAllText(file));
        Assert.Equal("the server's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/both.txt"));
        Assert.Equal("this PC's", File.ReadAllText(Assert.Single(Directory.GetFiles(drive.PathOf("docs"), "both (conflicted copy*"))));
    }

    /// <summary>A download that fails leaves the old version, is told once, and is tried again.</summary>
    [SkippableFact]
    public async Task ANewVersionThatCannotBeDownloaded_LeavesTheOldOne_AndComesLater()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.Refuses = "GET";
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        var failed = drive.Next("could not be downloaded");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await failed.WaitAsync(Timeout);
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Single(drive.Problems);
        Assert.Equal((0, 1), (drive.Engine.Activity.Failing, drive.Engine.Activity.NotReceived));
        var notSynced = Assert.Single(drive.Engine.NotSynced());
        Assert.Equal("docs/kept.txt", notSynced.Path);
        Assert.NotNull(notSynced.RetryAt);

        server.Refuses = null;
        var applied = drive.Next("the new version is on this PC");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        Assert.Equal("new version", File.ReadAllText(file));
        Assert.Single(drive.Problems);
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(0, drive.Engine.Activity.NotReceived);
        Assert.Empty(drive.GivenUp); // the icon showed it: no notification
    }

    /// <summary>
    /// An edit of a file the server changed too is not left waiting for a
    /// version that can't be downloaded: it is uploaded as a conflict copy,
    /// and the file says that it isn't synced. One copy, not one for each
    /// save until the next try.
    /// </summary>
    [SkippableTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AnEdit_WhoseServerVersionCannotBeDownloaded_IsUploadedAsACopy(bool editedFirst, bool editedAgain)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.Refuses = "GET";
        var copied = drive.Next("Uploaded 'docs/kept (conflicted copy");
        var failed = drive.Next("could not be downloaded");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "the server's"u8.ToArray());
        if (editedFirst)
        {
            File.WriteAllText(file, "first edit");
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await failed.WaitAsync(Timeout);
        if (!editedFirst)
        {
            File.WriteAllText(file, "first edit");
        }

        await copied.WaitAsync(Timeout);
        var copy = Assert.Single(Directory.GetFiles(drive.PathOf("docs"), "kept (conflicted copy*"));
        Assert.Equal("first edit", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/" + Path.GetFileName(copy)));
        Assert.Equal("first edit", File.ReadAllText(file));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(1, drive.Engine.Activity.Failing);

        // Cleared by the run after the one that replaces the file, which is a
        // change the watcher reports too.
        var clean = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.Engine.ActivityChanged += () =>
        {
            if (drive.Engine.Activity.Failing == 0)
            {
                clean.TrySetResult();
            }
        };

        // The server's version can be had again: what was saved since is kept
        // too, and what has its copy is not copied again.
        string[] edits = editedAgain ? ["first edit", "second edit, longer"] : ["first edit"];
        if (editedAgain)
        {
            File.WriteAllText(file, edits[^1]);
        }

        server.Refuses = null;
        var applied = drive.Next("the new version is on this PC");
        var copiedToo = editedAgain ? drive.Next("Uploaded 'docs/kept (conflicted copy") : Task.CompletedTask;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        await copiedToo.WaitAsync(Timeout);
        Assert.Equal("the server's", File.ReadAllText(file));
        Assert.Equal("the server's", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/kept.txt"));
        Assert.Equal(
            edits,
            Directory.GetFiles(drive.PathOf("docs"), "kept (conflicted copy*").Select(File.ReadAllText).Order());
        await clean.Task.WaitAsync(Timeout);
    }

    /// <summary>The server's file changes again while it is downloaded: the newest is taken at once, and that is no failure to tell.</summary>
    [SkippableFact]
    public async Task AKeptFileThatChangesAgain_WhileItIsDownloaded_TakesTheNewest()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "version two"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "version three, longer"u8.ToArray());

        var applied = drive.Next("the new version is on this PC");
        server.ReleaseDownloads();
        await applied.WaitAsync(Timeout);
        Assert.Equal("version three, longer", File.ReadAllText(file));
        Assert.Empty(drive.Problems);
        Assert.Equal(0, drive.Engine.Activity.Downloading);
    }

    /// <summary>A version that could not be downloaded waits; the one the server has after it does not.</summary>
    [SkippableFact]
    public async Task AnotherVersion_DoesNotWaitForTheOneThatFailed()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        server.Refuses = "GET";
        var failed = drive.Next("It is tried again in 25 s");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "version two"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await failed.WaitAsync(Timeout);

        // Looked at for an edit here, not by "Sync now", which waits for nothing.
        server.Refuses = null;
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "version three, longer"u8.ToArray());
        var applied = drive.Next("the new version is on this PC");
        File.WriteAllText(file, "this PC's edit");
        await applied.WaitAsync(TimeSpan.FromSeconds(20)); // sooner than the first one's next try
        Assert.Equal("version three, longer", File.ReadAllText(file));
    }

    /// <summary>
    /// The server's version can be here before the run is done with the edit
    /// that found it: it is put in place right after, not at the folder's next
    /// turn, which can be half an hour later.
    /// </summary>
    [SkippableFact]
    public async Task AVersionThatIsHereBeforeTheEditsOwnStepIsOver_IsPutInPlaceRightAfter()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        var downloading = false;
        using var isHere = new ManualResetEventSlim();
        drive.Engine.ActivityChanged += () =>
        {
            var now = drive.Engine.Activity.Downloading > 0;
            if (downloading && !now)
            {
                isHere.Set();
            }

            downloading = now;
        };
        drive.OnLogged = message =>
        {
            // The edit's step goes on once its version is downloaded.
            if (message.StartsWith("Conflict: 'docs/kept.txt'", StringComparison.Ordinal))
            {
                Assert.True(isHere.Wait(Timeout));
            }
        };

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "the server's"u8.ToArray());
        var applied = drive.Next("the new version is on this PC");
        File.WriteAllText(file, "this PC's edit");
        await applied.WaitAsync(TimeSpan.FromSeconds(20)); // sooner than the folder's next turn
        Assert.True(isHere.IsSet);
        Assert.Equal("the server's", File.ReadAllText(file));
    }

    /// <summary>A new version that would fill the disk is not downloaded, told once, and comes once there is room.</summary>
    [SkippableFact]
    public async Task ANewVersion_ThatWouldFillTheDisk_WaitsForRoom()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        drive.Engine.NewVersions.RoomOf = _ => new DiskSpace.Room(@"X:\", DiskSpace.Reserve + 5);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        var refused = drive.Next("Not enough space on X:");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await refused.WaitAsync(Timeout);

        // Every run looks again, and says nothing more.
        var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.Engine.NewVersions.RoomOf = _ =>
        {
            looked.TrySetResult();
            return new DiskSpace.Room(@"X:\", DiskSpace.Reserve + 5);
        };
        var said = drive.Next("Not enough space on X:");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await looked.Task.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.False(said.IsCompleted, "The same want of space was told or logged again.");
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Single(server.Downloads); // the old version
        Assert.Single(drive.Problems);

        drive.Engine.NewVersions.RoomOf = DiskSpace.Of;
        var applied = drive.Next("the new version is on this PC");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        Assert.Equal("new version", File.ReadAllText(file));
    }

    /// <summary>A program has the file open: it keeps the old version, and the new one is not downloaded again for the next try.</summary>
    [SkippableFact]
    public async Task AKeptFileInUse_TakesTheNewVersionLater_FromTheSameDownload()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
            var inUse = drive.Next("the local copy could not be updated");
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await inUse.WaitAsync(Timeout);
        }

        Assert.Equal("docs/kept.txt", Assert.Single(drive.Engine.NotSynced()).Path);
        Assert.Equal("old", File.ReadAllText(file));
        var applied = drive.Next("the new version is on this PC");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        Assert.Equal("new version", File.ReadAllText(file));
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(2, server.Downloads.Count); // the old version, and the new one once
    }

    /// <summary>Kept while the server could not send it: a later run downloads it. Told once, by its name, not at each try.</summary>
    [SkippableFact]
    public async Task AFileKeptWhileItCannotBeDownloaded_ComesLater()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = Path.Combine(drive.PathOf("docs"), "kept.txt");

        server.Refuses = "GET";
        var failed = drive.Next("Always keep on this device: could not download");
        File.SetAttributes(file, File.GetAttributes(file) | Pinned);
        await failed.WaitAsync(Timeout);
        var again = drive.Next("'docs/kept.txt' is always kept on this device, but could not be downloaded");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await again.WaitAsync(Timeout);
        Assert.Contains("'docs/kept.txt'", Assert.Single(drive.Problems));

        server.Refuses = null;
        var downloaded = drive.Next("Always keep on this device: downloaded 'docs/kept.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await downloaded.WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(file));
        Assert.Equal("old", File.ReadAllText(file));
    }

    /// <summary>
    /// Added by the server to a kept folder, and gone there before its turn
    /// (another PC's temporary file): it goes here too, and is no failure to tell.
    /// </summary>
    [SkippableFact]
    public async Task AFileTheServerRemoves_BeforeItIsDownloaded_IsNoProblem()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        await KeepAsync(drive, byItsFolder: true);

        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/passing.tmp", "for a moment"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/passing.tmp");
        var changed = drive.Next("'docs/passing.tmp' changed on the server before it was downloaded");
        server.ReleaseDownloads();
        await changed.WaitAsync(Timeout);

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.False(File.Exists(Path.Combine(drive.PathOf("docs"), "passing.tmp")), "It is still here.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>A kept folder whose files could not be found: the next sync downloads them, so there is no notification.</summary>
    [SkippableFact]
    public async Task AFolderThatCouldNotBeReadToKeepIt_IsDownloadedByTheNextSync()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var kept = drive.Next("Always keep on this device: downloaded 'docs/kept.txt'");

        // No program may list what is in the folder.
        var docs = new DirectoryInfo(drive.PathOf("docs"));
        var noListing = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var access = docs.GetAccessControl();
        access.AddAccessRule(noListing);
        docs.SetAccessControl(access);
        try
        {
            var failed = drive.Next("\"Always keep on this device\" failed for 'docs'");
            Mark(docs.FullName, Pinned);
            await failed.WaitAsync(Timeout);
        }
        finally
        {
            access.RemoveAccessRule(noListing);
            docs.SetAccessControl(access);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await kept.WaitAsync(Timeout);
        Assert.Empty(drive.GivenUp);
    }

    /// <summary>A file freed up on its own in a kept folder stays online-only, also after the server changes it.</summary>
    [SkippableFact]
    public async Task AFileFreedInAKeptFolder_StaysOnlineOnly_WhenTheServerChangesIt()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive, byItsFolder: true);
        var freed = drive.Next("Free up space: removed the local copy of 'docs/kept.txt'");
        File.SetAttributes(file, (File.GetAttributes(file) & ~Pinned) | Unpinned);
        await freed.WaitAsync(Timeout);

        var changed = drive.Next("Server changed 'docs/kept.txt'");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await changed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        // The next file of the folder comes; had this one been asked for, it would have been first.
        var next = drive.Next("Always keep on this device: downloaded 'docs/next.txt'");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/next.txt", "next"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await next.WaitAsync(Timeout);
        Assert.Equal("new version".Length, new FileInfo(file).Length);
        Assert.False(CloudPlaceholderService.HasLocalData(file), "The freed file was downloaded again.");
        Assert.Equal(["/docs/kept.txt", "/docs/next.txt"], server.Downloads);
    }

    /// <summary>"Free up space" on a folder with an edit on its way in it: the edit stays until it is sent, and is freed by the next sync then.</summary>
    [SkippableFact]
    public async Task AnEditInAFolderThatIsFreed_IsFreedOnceItIsSent()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var docs = drive.PathOf("docs");
        var file = Path.Combine(docs, "edited.txt");
        server.Hold();
        File.WriteAllText(file, "edited");
        await server.Held.Task.WaitAsync(Timeout);

        var stays = drive.Next("Free up space: kept 'docs/edited.txt'");
        Free(docs);
        await stays.WaitAsync(Timeout);
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(file), "The edit was freed.");
        Assert.True(IsMarked(file), "The mark was taken off a file that is still to be freed.");

        var freed = drive.Next("Free up space: removed the local copy of 'docs/edited.txt'");
        server.Release();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.RestAsync();
        await freed.WaitAsync(Timeout);
        Assert.False(CloudPlaceholderService.HasLocalData(file));
        Assert.Equal("edited", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/edited.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// ...and it is for what is in it then: a file opened later stays here,
    /// whatever changes in the folder, which stays marked.
    /// </summary>
    [SkippableFact]
    public async Task AFolderIsFreedOnce_AndAFileOpenedLater_StaysOnThisPC()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var docs = drive.PathOf("docs");
        var file = Path.Combine(docs, "kept.txt");
        Run($"/c type \"{file}\" > nul");
        var freed = drive.Next("Free up space: removed the local copy of 'docs/kept.txt'");
        Free(docs);
        await freed.WaitAsync(Timeout);

        Run($"/c type \"{file}\" > nul");
        Assert.True(CloudPlaceholderService.HasLocalData(file));
        Directory.SetLastWriteTimeUtc(docs, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // as a file saved in it does
        await SyncAndFreeAsync(drive);
        Assert.True(CloudPlaceholderService.HasLocalData(file), "The file opened later was freed.");
        Assert.True(IsMarked(docs), "The mark was taken off the folder.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A file another program has open stays, whatever that lets others do with
    /// it, and keeps its mark; the first sync after it was closed frees it.
    /// </summary>
    [SkippableTheory]
    [InlineData(false, FileShare.Read)]
    [InlineData(true, FileShare.Read)]
    [InlineData(true, FileShare.ReadWrite | FileShare.Delete)]
    public async Task AFileInUse_IsFreedByTheSyncAfterItWasClosed(bool byItsFolder, FileShare share)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var docs = drive.PathOf("docs");
        var file = Path.Combine(docs, "kept.txt");
        Run($"/c type \"{file}\" > nul");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, share))
        {
            var stays = drive.Next("Free up space: kept 'docs/kept.txt'");
            Free(byItsFolder ? docs : file);
            await stays.WaitAsync(Timeout);
            await SyncAndFreeAsync(drive);
            await SyncAndFreeAsync(drive);
            Assert.True(CloudPlaceholderService.HasLocalData(file), "The file in use was freed.");
            Assert.True(IsMarked(file), "The mark was taken off a file that is still to be freed.");
        }

        await SyncAndFreeAsync(drive);
        Assert.False(CloudPlaceholderService.HasLocalData(file), "The file was not freed once it was closed.");
        Assert.Single(drive.Logged, message => message.Contains("Free up space: kept", StringComparison.Ordinal));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Marked while nothing told the drive of it (it was not running, or too
    /// much was marked at once): the next sync frees the files that are marked
    /// themselves. A folder's own mark frees none, and stays on.
    /// </summary>
    [SkippableFact]
    public async Task MarksSetWhileTheServiceWasStopped_AreActedOnByTheFirstSync()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        foreach (var name in new[] { "docs/sub/deep/a.txt", "other/b.txt", "folder/only.txt" })
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, name, "1"u8.ToArray());
        }

        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        string[] files = [drive.PathOf(@"docs\kept.txt"), drive.PathOf(@"docs\sub\deep\a.txt"), drive.PathOf(@"other\b.txt")];
        var (folder, only) = (drive.PathOf("folder"), drive.PathOf(@"folder\only.txt"));
        Run($"/c dir /s /b \"{drive.Root}\" > nul");
        Assert.All(files.Append(only), file => Run($"/c type \"{file}\" > nul"));
        await drive.RestAsync();
        await drive.StopAsync();
        Free(drive.PathOf("docs"));
        Free(files[2]);
        Mark(folder, Unpinned);

        await drive.StartAsync();
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.DoesNotContain(files, CloudPlaceholderService.HasLocalData);
        Assert.True(CloudPlaceholderService.HasLocalData(only), "A file was freed for the mark of its folder.");
        string[] folders = [drive.PathOf("docs"), drive.PathOf(@"docs\sub"), drive.PathOf(@"docs\sub\deep"), folder];
        Assert.All(files.Concat(folders), path => Assert.True(IsMarked(path), $"The mark was taken off '{path}'."));

        // Opened again, they stay, though their folders are marked.
        Assert.All(files, file => Run($"/c type \"{file}\" > nul"));
        await SyncAndFreeAsync(drive);
        Assert.All(files, file => Assert.True(CloudPlaceholderService.HasLocalData(file), "A file opened later was freed."));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Many files marked, and the service stopped at the first it frees: the
    /// others keep their marks, and the next start goes on, until all are freed.
    /// </summary>
    [SkippableFact]
    public async Task ManyMarkedFiles_AreAllFreed_AlsoWhenTheServiceIsStoppedPartway()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start(Enumerable.Range(0, 60).ToDictionary(i => $"many/folder{i % 20}/f{i}.txt", _ => new byte[10]));
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var many = drive.PathOf("many");
        Run($"/c dir /s /b \"{many}\" > nul");
        Run($"/c for /r \"{many}\" %f in (*.txt) do @type \"%f\" > nul");
        await drive.RestAsync();
        await drive.StopAsync();
        var files = Directory.GetFiles(many, "*", SearchOption.AllDirectories);
        Assert.Equal(60, files.Count(CloudPlaceholderService.HasLocalData));
        Free(many);

        using var stopped = new ManualResetEventSlim();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        drive.OnLogged = message =>
        {
            if (message.Contains("Free up space: removed the local copy of", StringComparison.Ordinal))
            {
                first.TrySetResult();
                stopped.Wait(Timeout);
            }
        };
        await drive.StartAsync();
        await first.Task.WaitAsync(Timeout);
        await drive.StopAsync();
        drive.OnLogged = null;
        stopped.Set();
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.Equal(59, files.Count(CloudPlaceholderService.HasLocalData));
        Assert.All(files, file => Assert.True(IsMarked(file), "A file lost its mark."));

        await drive.StartAsync();
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.DoesNotContain(files, CloudPlaceholderService.HasLocalData);
        Assert.Empty(drive.Problems);
    }

    /// <summary>A file whose state could not be read when it was to be freed keeps its mark, and is freed later. The user is not told.</summary>
    [SkippableFact]
    public async Task AFileThatFailed_KeepsItsMark_AndIsFreedByALaterSync()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = drive.PathOf(@"docs\kept.txt");
        Run($"/c type \"{file}\" > nul");
        await drive.RestAsync();

        drive.Sql("ALTER TABLE Files RENAME TO FilesAway");
        try
        {
            var stays = drive.Next("Free up space: kept 'docs/kept.txt' for now (SQLite");
            Free(file);
            await stays.WaitAsync(Timeout);
            Assert.Equal((true, true), (IsMarked(file), CloudPlaceholderService.HasLocalData(file)));
            Assert.DoesNotContain(drive.Problems, problem => problem.Contains("kept.txt", StringComparison.Ordinal));
            Assert.Empty(drive.GivenUp);
        }
        finally
        {
            drive.Sql("ALTER TABLE FilesAway RENAME TO Files");
        }

        await SyncAndFreeAsync(drive);
        Assert.False(CloudPlaceholderService.HasLocalData(file), "The file was not freed by the next sync.");
    }

    /// <summary>
    /// A copy of an online-only file is a file made here, for which nobody
    /// asked to free up space: Windows copies the mark with it.
    /// </summary>
    [SkippableTheory]
    [InlineData(3)]
    [InlineData(20 * 1024 * 1024)]
    public async Task ACopyOfAnOnlineOnlyFile_StaysOnThisPC(int size)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/source.bin", new byte[size]);
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var (source, copy) = (drive.PathOf(@"docs\source.bin"), drive.PathOf(@"docs\copy.bin"));
        Mark(source, Unpinned);

        var uploaded = drive.Next("Uploaded 'docs/copy.bin'");
        Run($"/c copy \"{source}\" \"{copy}\" > nul");
        output.WriteLine($"copied: source {File.GetAttributes(source):X}, copy {File.GetAttributes(copy):X}");
        await uploaded.WaitAsync(Timeout);
        await drive.RestAsync();
        await SyncAndFreeAsync(drive);
        Assert.True(CloudPlaceholderService.HasLocalData(copy), "The copy was freed.");
        Assert.True(CloudPlaceholderService.HasLocalData(source), "The file that was read for it was freed.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>A folder freed inside a kept one stays freed.</summary>
    [SkippableFact]
    public async Task AFolderFreedInAKeptOne_StaysFreed()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/sub/a.txt", "a"u8.ToArray());
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        Run($"/c dir /s /b \"{drive.PathOf("docs")}\"");
        var kept = drive.Next("Always keep on this device: downloaded 'docs/sub/a.txt'");
        await KeepAsync(drive, byItsFolder: true);
        await kept.WaitAsync(Timeout);

        var freed = drive.Next("Free up space: removed the local copy of 'docs/sub/a.txt'");
        Free(drive.PathOf(@"docs\sub"));
        await freed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        // The next file of the folder comes; had this one been asked for, it would have been first.
        var next = drive.Next("Always keep on this device: downloaded 'docs/next.txt'");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/next.txt", "next"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await next.WaitAsync(Timeout);
        Assert.Single(server.Downloads, "/docs/sub/a.txt");
        Assert.False(CloudPlaceholderService.HasLocalData(drive.PathOf(@"docs\sub\a.txt")), "The freed file was downloaded again.");
        Assert.True(CloudPlaceholderService.HasLocalData(drive.PathOf(@"docs\kept.txt")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder kept (<c>attrib +P</c>, which marks only the folder) in one
    /// that is marked stays here, also where all of the drive is kept.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeptFolder_InOneThatIsFreed_StaysOnThisPC(bool driveIsKept)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/sub/a.txt", "a"u8.ToArray());
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        Run($"/c dir /s /b \"{drive.PathOf("docs")}\" & type \"{drive.PathOf(@"docs\kept.txt")}\" > nul");
        var kept = drive.Next("Always keep on this device: downloaded 'docs/sub/a.txt'");
        var sub = drive.PathOf(@"docs\sub");
        File.SetAttributes(sub, File.GetAttributes(sub) | Pinned);
        await kept.WaitAsync(Timeout);
        if (driveIsKept)
        {
            File.SetAttributes(drive.Root, File.GetAttributes(drive.Root) | Pinned);
        }

        var freed = drive.Next("Free up space: removed the local copy of 'docs/kept.txt'");
        Mark(drive.PathOf("docs"), Unpinned);
        Free(drive.PathOf(@"docs\kept.txt"));
        await freed.WaitAsync(Timeout);
        await SyncAndFreeAsync(drive);
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(drive.PathOf(@"docs\sub\a.txt")), "The kept folder was freed.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>A folder freed and then kept is downloaded again: the one mark takes the place of the other.</summary>
    [SkippableFact]
    public async Task AFolderFreed_AndThenKept_IsDownloadedAgain()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        Run($"/c type \"{drive.PathOf(@"docs\kept.txt")}\" > nul");
        var freed = drive.Next("Free up space: removed the local copy of 'docs/kept.txt'");
        Free(drive.PathOf("docs"));
        await freed.WaitAsync(Timeout);

        var kept = drive.Next("Always keep on this device: downloaded 'docs/kept.txt'");
        MarkAll(drive.PathOf("docs"), Pinned);
        await kept.WaitAsync(Timeout);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The whole drive freed. Its mark stays, and Windows gives it to every
    /// folder made in it, but not to a file, which stays here once it is sent.
    /// </summary>
    [SkippableFact]
    public async Task TheWholeDriveFreed_IsForWhatIsInItThen()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        Run($"/c type \"{drive.PathOf(@"docs\kept.txt")}\" > nul");

        var freed = drive.Next("Free up space: removed the local copy of 'docs/kept.txt'");
        Free(drive.Root);
        await freed.WaitAsync(Timeout);

        var (made, file) = (drive.PathOf("made"), drive.PathOf(@"made\new.txt"));
        var uploaded = drive.Next("Uploaded 'made/new.txt'");
        Run($"/c md \"{made}\" & echo new> \"{file}\"");
        await uploaded.WaitAsync(Timeout);
        await drive.RestAsync();
        await SyncAndFreeAsync(drive);
        Assert.Equal((true, true), (IsMarked(drive.Root), IsMarked(made)));
        Assert.True(CloudPlaceholderService.HasLocalData(file), "A file made later was freed.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>An empty file added to a kept folder is here at once: not asked for at every run.</summary>
    [SkippableFact]
    public async Task AnEmptyFileInAKeptFolder_IsNotDownloadedAgainAndAgain()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        await KeepAsync(drive, byItsFolder: true);

        var next = drive.Next("Always keep on this device: downloaded 'docs/next.txt'");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/empty.txt", []);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/next.txt", "next"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await next.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var again = drive.Next("'docs/empty.txt'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.False(again.IsCompleted, "The empty file was asked for again.");
        Assert.True(CloudPlaceholderService.HasLocalData(Path.Combine(drive.PathOf("docs"), "empty.txt")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>Files waiting for their turn are not downloaded once their folder isn't kept any more.</summary>
    [SkippableFact]
    public async Task AFolderNotKeptAnyMore_StopsTheDownloadsStillToCome()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start(Enumerable.Range(0, 30).ToDictionary(i => $"many/f{i:00}.txt", i => new byte[10]));
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var folder = drive.PathOf("many");
        Run($"/c dir /b \"{folder}\"");
        server.HoldDownloads();
        File.SetAttributes(folder, File.GetAttributes(folder) | Pinned);
        await server.DownloadHeld.Task.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout); // all of them are waiting

        File.SetAttributes(folder, File.GetAttributes(folder) & ~Pinned);
        server.ReleaseDownloads();

        // One that has its turn after them all.
        var kept = await KeepAsync(drive);
        var applied = drive.Next("the new version is on this PC");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(kept));
        Assert.True(server.Downloads.Count < 10, $"{server.Downloads.Count} files were downloaded.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>Renamed here, itself or its folder, while its new version is on its way: the server gets the name, and this PC the version.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AKeptFileRenamed_WhileItsNewVersionComes_TakesItUnderTheNewName(bool itsFolder)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = await KeepAsync(drive);
        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);

        // By another program: Windows does not report the drive's own.
        var renamed = drive.Next("Renamed remote");
        Run(itsFolder ? $"/c ren \"{drive.PathOf("docs")}\" docs2" : $"/c ren \"{file}\" renamed.txt");
        await renamed.WaitAsync(Timeout);
        var applied = drive.Next("the new version is on this PC");
        server.ReleaseDownloads();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);

        var now = itsFolder ? "docs2/kept.txt" : "docs/renamed.txt";
        Assert.Equal("new version", File.ReadAllText(drive.PathOf(now.Replace('/', '\\'))));
        Assert.Equal("new version", RcloneTestEnvironment.GetFile(env.WebDavUrl, now));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/kept.txt"));
        Assert.Empty(server.Uploads);
        Assert.Empty(drive.Problems);
    }

    /// <summary>Files that are not kept sync as ever while a kept one's download hangs, and none of them is downloaded unasked.</summary>
    [SkippableFact]
    public async Task OtherFiles_SyncAsEver_WhileAKeptFilesDownloadHangs()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        foreach (var name in new[] { "opened", "online", "edited", "both", "goes" })
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, $"docs/{name}.txt", "1"u8.ToArray());
        }

        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        await KeepAsync(drive);
        string Local(string name) => Path.Combine(drive.PathOf("docs"), name + ".txt");
        foreach (var name in new[] { "opened", "edited", "both", "goes" })
        {
            Assert.Equal("1", File.ReadAllText(Local(name)));
        }

        server.HoldDownloads();
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "new version"u8.ToArray());
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);

        Task<string>[] done =
        [
            drive.Next("Server changed 'docs/opened.txt'"),
            drive.Next("Server changed 'docs/online.txt'"),
            drive.Next("Server changed 'docs/both.txt'"),
            drive.Next("Server deleted 'docs/goes.txt'"),
            drive.Next("Uploaded 'docs/edited.txt'"),
            drive.Next("Uploaded 'docs/made.txt'"),
            drive.Next("Uploaded 'docs/both (conflicted copy"),
        ];
        foreach (var name in new[] { "opened", "online", "both" })
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, $"docs/{name}.txt", "the server's"u8.ToArray());
        }

        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/goes.txt");
        File.WriteAllText(Local("edited"), "edited here");
        File.WriteAllText(Local("both"), "edited here too");
        File.WriteAllText(Local("made"), "made here");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await Task.WhenAll(done).WaitAsync(Timeout);

        foreach (var name in new[] { "opened", "online", "both" })
        {
            Assert.Equal("the server's".Length, new FileInfo(Local(name)).Length);
            Assert.False(CloudPlaceholderService.HasLocalData(Local(name)), $"'{name}' was downloaded, though nobody asked for it.");
        }

        Assert.False(File.Exists(Local("goes")));
        Assert.Equal("edited here", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/edited.txt"));
        Assert.Equal("made here", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/made.txt"));
        Assert.Equal("old", File.ReadAllText(Local("kept")));
        Assert.StartsWith("Conflict: 'docs/both.txt' changed here and on the server", Assert.Single(drive.Problems), StringComparison.Ordinal);
        server.ReleaseDownloads();
    }

    private static void SkipIfUnavailable()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
    }

    private async Task<Drive> StartDriveAsync(RcloneTestEnvironment env, TamperingServer server)
    {
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/kept.txt", "old"u8.ToArray());
        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        Run($"/c dir /b \"{drive.PathOf("docs")}\"");
        return drive;
    }

    /// <summary>"Free up space" on a file or folder, as Explorer does it: also on all that is in it.</summary>
    private static void Free(string path) => MarkAll(path, Unpinned);

    private static void MarkAll(string path, FileAttributes mark)
    {
        Mark(path, mark);
        if (Directory.Exists(path))
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).ToList())
            {
                Mark(item, mark);
            }
        }
    }

    /// <summary>A sync, and what it frees.</summary>
    private static async Task SyncAndFreeAsync(Drive drive)
    {
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
    }

    /// <summary>One mark takes the place of the other, as with <c>attrib</c>.</summary>
    private static void Mark(string path, FileAttributes mark) =>
        File.SetAttributes(path, (File.GetAttributes(path) & ~(Pinned | Unpinned)) | mark);

    private static bool IsMarked(string path) => (File.GetAttributes(path) & Unpinned) != 0;

    /// <summary>docs\kept.txt, set to "Always keep on this device" as Explorer does, and downloaded by that.</summary>
    private static async Task<string> KeepAsync(Drive drive, bool byItsFolder = false)
    {
        var file = Path.Combine(drive.PathOf("docs"), "kept.txt");
        var downloaded = drive.Next("Always keep on this device: downloaded 'docs/kept.txt'");
        var marked = byItsFolder ? drive.PathOf("docs") : file;
        File.SetAttributes(marked, File.GetAttributes(marked) | Pinned);
        await downloaded.WaitAsync(Timeout);
        Assert.True(CloudPlaceholderService.HasLocalData(file));
        return file;
    }
}
