using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>Tests that change a setting of the whole process: they run when no other does.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SettingsCollection
{
    public const string Name = "Settings of the process";
}

/// <summary>
/// A folder a window shows, on a real drive: what changed on the server turns
/// up when the folder is opened or refreshed, whatever it holds, and nothing
/// the user does meanwhile is undone by it. The sync runs of the interval are
/// off here, so what turns up does so by the look alone; those that send local
/// changes are not.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class ShownFoldersContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper output;
    private readonly Dictionary<string, string?> _settings = [];

    public ShownFoldersContractTests(ITestOutputHelper output)
    {
        this.output = output;
        Set(SyncScheduler.IntervalVariable, "86400");
    }

    private void Set(string variable, string value)
    {
        _settings.TryAdd(variable, Environment.GetEnvironmentVariable(variable));
        Environment.SetEnvironmentVariable(variable, value);
    }

    public void Dispose()
    {
        foreach (var (variable, before) in _settings)
        {
            Environment.SetEnvironmentVariable(variable, before);
        }
    }

    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private const FileAttributes ListedWhenRead = (FileAttributes)0x00400000;

    public enum Holding
    {
        NothingLocal,
        ADownloadedFile,
        KeptFiles,
    }

    /// <summary>A file added, one changed and one deleted on the server, in a folder opened, then refreshed.</summary>
    [SkippableTheory]
    [InlineData(Holding.NothingLocal)]
    [InlineData(Holding.ADownloadedFile)]
    [InlineData(Holding.KeptFiles)]
    public async Task WhatChangedOnTheServer_ShowsInAFolderThatIsOpened_AndRefreshed(Holding holding)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        if (holding == Holding.ADownloadedFile)
        {
            Assert.Equal("y", Run($"/c type \"{docs}\\y.txt\""));
        }
        else if (holding == Holding.KeptFiles)
        {
            var kept = drive.Next("Always keep on this device: downloaded 'docs/y.txt'");
            File.SetAttributes(docs, File.GetAttributes(docs) | Pinned);
            await kept.WaitAsync(Timeout);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        windows.Time.Pass(TimeSpan.FromSeconds(10));

        // Added, and then Explorer told of it: a window does not see it by itself.
        var told = drive.Next($"Explorer was told that '{docs}' changed");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        windows.Open(docs);
        await told.WaitAsync(Timeout);
        Assert.Equal("new", Run($"/c type \"{docs}\\new.txt\""));

        var deleted = drive.Next("Server deleted 'docs/x.txt'");
        told = drive.Next($"Explorer was told that '{docs}' changed");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/y.txt", "longer than before"u8.ToArray());
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/x.txt");
        windows.Time.Pass(TimeSpan.FromSeconds(2));
        var changed = drive.Next(holding == Holding.KeptFiles ? "the new version is on this PC" : "Server changed 'docs/y.txt'");
        windows.Refresh(docs);
        await deleted.WaitAsync(Timeout);
        await changed.WaitAsync(Timeout);
        await told.WaitAsync(Timeout);
        Assert.False(File.Exists(Path.Combine(docs, "x.txt")));
        Assert.Equal("longer than before", Run($"/c type \"{docs}\\y.txt\""));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// An online-only folder is left to Windows to list when it is next read,
    /// but not while a window shows it: nothing reads it then, so nothing new
    /// would turn up. Here every run marks such a folder, as 30 s after its
    /// last listing otherwise.
    /// </summary>
    [SkippableFact]
    public async Task AnOnlineOnlyFolder_IsMarkedToBeListed_OnlyOnceNoWindowShowsIt()
    {
        SkipIfUnavailable();
        Set(SyncScheduler.RelistVariable, "0");
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        windows.Open(docs);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.False(MarkedToBeListed(docs), "Marked though a window shows it.");

        // The window was open before the service started: found by asking for
        // it, and before the first run.
        windows.Close(docs);
        await drive.StopAsync();
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        windows.Finding = () =>
        {
            windows.Finding = () => { };
            windows.OpenSilently(docs);
            found.SetResult();
        };
        await drive.StartAsync(found.Task);
        Assert.False(MarkedToBeListed(docs), "Marked at the start though a window shows it.");

        windows.Close(docs);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.True(MarkedToBeListed(docs), "Not marked once its window is closed.");
    }

    /// <summary>With the app stopped, a folder that was open can still be read, and its downloaded file opened.</summary>
    [SkippableFact]
    public async Task AFolderThatWasOpen_CanBeReadWhileTheAppIsStopped()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        Assert.Equal("y", Run($"/c type \"{docs}\\y.txt\""));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var added = drive.Next("Server added in 'docs': new.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await added.WaitAsync(Timeout);
        windows.Close(docs);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.StopAsync();

        Assert.False(MarkedToBeListed(docs));
        Assert.False(MarkedToBeListed(drive.Root));
        Assert.Equal("docs", Run($"/c dir /b \"{drive.Root}\""));
        Assert.Equal(["new.txt", "x.txt", "y.txt"], Run($"/c dir /b /on \"{docs}\"").Split("\r\n"));
        Assert.Equal("y", Run($"/c type \"{docs}\\y.txt\""));
    }

    /// <summary>
    /// What the user deletes or renames while the folder is being listed: the
    /// listing is from before, and must not bring it back. So it is sent once
    /// the listing is done with.
    /// </summary>
    [SkippableTheory]
    [InlineData("del \"{0}\\x.txt\"", "Deleted remote '")]
    [InlineData("ren \"{0}\\x.txt\" x2.txt", "Renamed remote '")]
    [InlineData("ren \"{0}\" docs2", "Renamed remote folder")]
    public async Task WhatTheUserDoes_WhileTheFolderIsListed_IsNotUndone(string command, string sentMessage)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        Assert.Equal("y", Run($"/c type \"{docs}\\y.txt\""));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        server.HoldNextListing("docs");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await server.ListingHeld.Task.WaitAsync(Timeout);

        var waits = drive.Next("are sent once it is listed");
        var sent = drive.Next(sentMessage);
        Run("/c " + string.Format(command, docs));
        Assert.Same(waits, await Task.WhenAny(waits, sent).WaitAsync(Timeout));
        var local = LocalFiles(drive);
        server.ReleaseListing();
        await sent.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.Equal(local, LocalFiles(drive));
        Assert.Equal(
            local.Select(path => path.Replace('\\', '/')),
            new[] { "docs/x.txt", "docs/x2.txt", "docs/y.txt", "docs2/x.txt", "docs2/y.txt" }.Where(path => RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, path)));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A file saved and a folder made while the folder is being listed: the
    /// listing has the file as it was, and does not know the folder.
    /// </summary>
    [SkippableFact]
    public async Task WhatTheUserSavesOrMakes_WhileTheFolderIsListed_Stays()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        Assert.Equal("y", Run($"/c type \"{docs}\\y.txt\""));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        server.HoldNextListing("docs");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await server.ListingHeld.Task.WaitAsync(Timeout);

        // Files do not wait for a listing; folders do.
        var uploaded = drive.Next("Uploaded 'docs/y.txt'");
        Run($"/c (echo saved here)>\"{docs}\\y.txt\"");
        await uploaded.WaitAsync(Timeout);
        var waits = drive.Next("are sent once it is listed");
        var made = drive.Next("Created folder 'docs/made'");
        Run($"/c md \"{docs}\\made\"");
        await waits.WaitAsync(Timeout);
        server.ReleaseListing();
        await made.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.Equal("saved here", Run($"/c type \"{docs}\\y.txt\""));
        Assert.Equal("saved here", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/y.txt").TrimEnd());
        Assert.True(Directory.Exists(Path.Combine(docs, "made")));
        Assert.Equal(["docs\\x.txt", "docs\\y.txt"], LocalFiles(drive));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder moved in is reported alone: the files in it have no change of
    /// their own. While the first is being sent, a listing that does not have
    /// the folder (a server that keeps no empty ones, or it was deleted there)
    /// takes nothing of it away here, nor are its files sent twice.
    /// </summary>
    [SkippableFact]
    public async Task AFolderMovedIn_IsLeftAlone_WhileItsFilesAreSent()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(drive.Root)!, "trip")).FullName;
        Directory.CreateDirectory(Path.Combine(outside, "empty"));
        File.WriteAllBytes(Path.Combine(outside, "film.bin"), new byte[300_000]);

        server.Hold();
        var uploaded = drive.Next("Uploaded 'docs/trip/film.bin'");
        Run($"/c move \"{outside}\" \"{docs}\\trip\" >nul");
        await server.Held.Task.WaitAsync(Timeout);
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/trip/");

        var left = drive.Next("'docs/trip/film.bin' is still being sent");
        var deleted = drive.Next("Server deleted folder 'docs/trip/', but 'docs/trip/film.bin' has local changes");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        Assert.Same(left, await Task.WhenAny(left, deleted).WaitAsync(Timeout));
        Assert.True(Directory.Exists(Path.Combine(docs, "trip", "empty")));

        // The folder itself is looked at, with some of the file there by now.
        var added = drive.Next("Server added in 'docs/trip': other.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/trip/other.txt", "other"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/trip/film.bin", new byte[100]);
        windows.Open(Path.Combine(docs, "trip"));
        await added.WaitAsync(Timeout);
        server.Release();
        await uploaded.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Single(server.Uploads, path => path == "/docs/trip/film.bin");
        Assert.Equal(300_000, new FileInfo(Path.Combine(docs, "trip", "film.bin")).Length);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder moved in where the server got one of that name: a look before
    /// the run leaves it to that, which sends its files. (Made a placeholder
    /// by the look, it would count as the server's, and they would stay here.)
    /// </summary>
    [SkippableFact]
    public async Task AFolderMovedIn_ThatTheServerHasToo_IsStillSent()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(drive.Root)!, "trip")).FullName;
        File.WriteAllText(Path.Combine(outside, "mine.txt"), "mine");

        // A run is busy with a large file, so the folder waits for the next.
        server.Hold();
        File.WriteAllBytes(Path.Combine(docs, "big.bin"), new byte[300_000]);
        await server.Held.Task.WaitAsync(Timeout);
        Run($"/c move \"{outside}\" \"{docs}\\trip\" >nul");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/trip/theirs.txt", "theirs"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        var looked = drive.Next("Server added in 'docs': new.txt");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await looked.WaitAsync(Timeout);

        var uploaded = drive.Next("Uploaded 'docs/trip/mine.txt'");
        server.Release();
        await uploaded.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(["mine.txt", "theirs.txt"], Run($"/c dir /b /on \"{docs}\\trip\"").Split("\r\n"));
        Assert.True(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/trip/mine.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder is looked at while a file of its own is being sent, however
    /// long that takes; the file is left alone, though the server has some of
    /// it already or an older one.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderIsLookedAt_WhileAFileInItIsSent(bool sentBefore)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        var mine = Path.Combine(docs, "mine.bin");
        if (sentBefore)
        {
            var first = drive.Next("Uploaded 'docs/mine.bin'");
            File.WriteAllText(mine, "first");
            await first.WaitAsync(Timeout);
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        server.Hold();
        var uploaded = drive.Next("Uploaded 'docs/mine.bin'");
        File.WriteAllBytes(mine, new byte[300_000]);
        await server.Held.Task.WaitAsync(Timeout);

        var added = drive.Next("Server added in 'docs': new.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        if (!sentBefore)
        {
            // Some of it is on the server, as where uploads are written in place.
            RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/mine.bin", new byte[100]);
        }

        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await added.WaitAsync(Timeout);
        Assert.False(uploaded.IsCompleted);
        server.Release();
        await uploaded.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.Equal(["docs\\mine.bin", "docs\\new.txt", "docs\\x.txt", "docs\\y.txt"], LocalFiles(drive));
        Assert.Equal(300_000, new FileInfo(mine).Length);
        Assert.True(new CloudPlaceholderService().QueryState(mine).InSync);
        Assert.Equal(sentBefore ? 2 : 1, server.Uploads.Count(path => path == "/docs/mine.bin"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// rclone can send a large file under a temporary name and rename it at
    /// the end. A look at the open folder meanwhile shows that one as any
    /// file. Once the upload is over, or failed, the folder is looked at
    /// again, with no F5 and no interval: the temporary file goes, and
    /// Explorer is told.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTemporaryFileOfAnUpload_GoesFromAnOpenFolder_OnceTheUploadIsOver(bool refused)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        const string temporary = "big.bin.k3x9q2ab.partial";
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        server.Hold();
        server.RefuseUploads(refused ? 1 : 0);
        var over = drive.Next(refused ? "'docs/big.bin' is tried again in" : "Uploaded 'docs/big.bin'");
        File.WriteAllBytes(Path.Combine(docs, "big.bin"), new byte[300_000]);
        await server.Held.Task.WaitAsync(Timeout);

        var told = drive.Next($"Explorer was told that '{docs}' changed");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, $"docs/{temporary}", new byte[100_000]);
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await told.WaitAsync(Timeout);
        Assert.True(File.Exists(Path.Combine(docs, temporary)));

        // The rename is seen by nothing but a listing.
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, $"docs/{temporary}");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        told = drive.Next($"Explorer was told that '{docs}' changed");
        server.Release();
        await over.WaitAsync(Timeout);
        await told.WaitAsync(Timeout);

        Assert.Equal(["docs\\big.bin", "docs\\x.txt", "docs\\y.txt"], LocalFiles(drive));
        Assert.Equal(300_000, new FileInfo(Path.Combine(docs, "big.bin")).Length);
        Assert.Equal(refused ? 1 : 0, drive.Problems.Count);
    }

    /// <summary>
    /// Not every server lists a file from the moment it has it. The look once
    /// the uploads are over does not take what was sent only now for deleted,
    /// nor a folder made with a file in it.
    /// </summary>
    [SkippableTheory]
    [InlineData("docs/mine.txt", "'docs/mine.txt' was sent only now")]
    [InlineData("docs/trip", "Server deleted folder 'docs/trip/', but 'docs/trip/mine.txt' was sent only now")]
    public async Task WhatWasSentOnlyNow_StaysHere_WhereTheServerDoesNotListItYet(string unlisted, string left)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        server.LeaveOutOfListings("/" + unlisted);
        var isFolder = !unlisted.EndsWith(".txt");
        var mine = isFolder ? "docs/trip/mine.txt" : unlisted;
        var uploaded = drive.Next($"Uploaded '{mine}'");
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(drive.Root)!, "trip")).FullName;
        File.WriteAllText(Path.Combine(outside, "mine.txt"), "mine");
        Run(isFolder ? $"/c move \"{outside}\" \"{docs}\\trip\" >nul" : $"/c copy \"{outside}\\mine.txt\" \"{docs}\" >nul");
        await uploaded.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var stays = drive.Next(left);
        var deleted = drive.Next("; removed the local");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        Assert.Same(stays, await Task.WhenAny(stays, deleted).WaitAsync(Timeout));

        // Listed again: nothing was lost, and nothing is sent twice.
        server.LeaveOutOfListings(null);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal([mine.Replace('/', '\\'), "docs\\x.txt", "docs\\y.txt"], LocalFiles(drive));
        Assert.Equal("mine", File.ReadAllText(drive.PathOf(mine)));
        Assert.Single(server.Uploads, path => path == "/" + mine);
        Assert.False(deleted.IsCompleted);
        Assert.Empty(drive.Problems);
    }

    /// <summary>For 30 s after it was sent. After that a listing without it says it was deleted.</summary>
    [Theory]
    [InlineData(-1, true)]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public void WhatWasSentOnlyNow_MayNotBeListedYet(int secondsBeforeTheListing, bool expected)
    {
        var listedAt = DateTimeOffset.UtcNow;
        Assert.Equal(expected, CloudSyncEngine.MayNotBeListedYet(listedAt - TimeSpan.FromSeconds(secondsBeforeTheListing), listedAt));
    }

    /// <summary>
    /// A file the server refused waits longer before each try. A look at its
    /// folder, which comes every 30 s while a window shows it, does not have it
    /// sent sooner, though the server has some of it.
    /// </summary>
    [SkippableFact]
    public async Task AFileThatCouldNotBeSent_WaitsForItsNextTry_ThoughItsFolderIsLookedAt()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        server.RefuseUploads(1);
        var waits = drive.Next("'docs/mine.bin' is tried again in");
        File.WriteAllBytes(Path.Combine(docs, "mine.bin"), new byte[300_000]);
        await waits.WaitAsync(Timeout);

        var added = drive.Next("Server added in 'docs': new.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/mine.bin", new byte[100]);
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await added.WaitAsync(Timeout);
        var plan = drive.Next("Local changes: ");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);

        Assert.False(plan.IsCompleted, "It was sent before its time.");
        Assert.Equal(300_000, new FileInfo(Path.Combine(docs, "mine.bin")).Length);
    }

    /// <summary>
    /// A large upload keeps the run busy, and what is renamed or deleted here
    /// waits for the next. The folder is looked at all the same, and the
    /// listing, which has both as they were, undoes neither.
    /// </summary>
    [SkippableFact]
    public async Task AFolderWithARenameAndADeleteToSend_IsLookedAt_AndNeitherIsUndone()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        server.Hold();
        var uploaded = drive.Next("Uploaded 'docs/big.bin'");
        File.WriteAllBytes(Path.Combine(docs, "big.bin"), new byte[300_000]);
        await server.Held.Task.WaitAsync(Timeout);
        var (renamed, deleted) = (drive.Next("Renamed remote '"), drive.Next("Deleted remote '"));
        Run($"/c ren \"{docs}\\x.txt\" x2.txt");
        Run($"/c del \"{docs}\\y.txt\"");

        var added = drive.Next("Server added in 'docs': new.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await added.WaitAsync(Timeout);
        Assert.Equal(["docs\\big.bin", "docs\\new.txt", "docs\\x2.txt"], LocalFiles(drive));
        Assert.False(uploaded.IsCompleted || renamed.IsCompleted || deleted.IsCompleted);

        server.Release();
        await Task.WhenAll(uploaded, renamed, deleted).WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(["docs\\big.bin", "docs\\new.txt", "docs\\x2.txt"], LocalFiles(drive));
        Assert.True(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/x2.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/x.txt"));
        Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, "docs/y.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The folder is gone from the server while a change made here waits for a
    /// large upload: one in it, or the rename of the folder itself. It is left
    /// until that is sent, and that the server does not have it is not said to
    /// be a problem at each look.
    /// </summary>
    [SkippableTheory]
    [InlineData("ren \"{0}\\trip\\a.txt\" b.txt", "docs\\trip\\b.txt")]
    [InlineData("ren \"{0}\\trip\" journey", "docs\\journey\\a.txt")]
    public async Task AFolderTheServerNoLongerHas_IsLeft_WhileAChangeInItIsNotSent(string command, string after)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start(new Dictionary<string, byte[]> { ["docs/trip/a.txt"] = "a"u8.ToArray() });
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        Assert.Equal("a", Run($"/c type \"{docs}\\trip\\a.txt\""));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        server.Hold();
        var uploaded = drive.Next("Uploaded 'docs/big.bin'");
        File.WriteAllBytes(Path.Combine(docs, "big.bin"), new byte[300_000]);
        await server.Held.Task.WaitAsync(Timeout);
        Run("/c " + string.Format(command, docs));
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/trip/");

        foreach (var opened in new[] { docs, Path.Combine(docs, "trip"), Path.Combine(docs, "trip") })
        {
            if (!Directory.Exists(opened))
            {
                continue; // renamed itself
            }

            var left = drive.Next("Server deleted folder 'docs/trip/', but a rename or delete of it, or in it, is not sent yet");
            var gone = drive.Next("Server deleted folder 'docs/trip/'; removed");
            windows.Time.Pass(TimeSpan.FromSeconds(10));
            windows.Open(opened);
            Assert.Same(left, await Task.WhenAny(left, gone).WaitAsync(Timeout));
            windows.Close(opened);
        }

        Assert.Contains(after, LocalFiles(drive));
        Assert.Empty(drive.Problems);
        server.Release();
        await uploaded.WaitAsync(Timeout);
    }

    /// <summary>
    /// The server cannot be reached as a folder is opened. Once it answers
    /// again the folder is looked at, though it is online-only and the run
    /// then leaves it out.
    /// </summary>
    [SkippableFact]
    public async Task AFolderOpenedWhileTheServerIsGone_IsLookedAtOnceItIsBack()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var offline = drive.Next("working offline until it answers");
        server.FallSilent();
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(docs);
        await offline.WaitAsync(Timeout);

        // Back, and found to be by the next run; the window is not touched.
        var added = drive.Next("Server added in 'docs': new.txt");
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        server.Answer();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await added.WaitAsync(Timeout);
        Assert.Equal(["docs\\new.txt", "docs\\x.txt", "docs\\y.txt"], LocalFiles(drive));
    }

    /// <summary>The folder was deleted on the server: it goes here too, though no run comes to the folder above.</summary>
    [SkippableFact]
    public async Task AnOpenFolderTheServerNoLongerHas_Goes()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var gone = drive.Next("Server deleted folder 'docs/'");
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/");
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        windows.Open(drive.PathOf("docs"));
        await gone.WaitAsync(Timeout);
        Assert.False(Directory.Exists(drive.PathOf("docs")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>A drive with docs\x.txt and docs\y.txt on the server, both folders opened once.</summary>
    private async Task<Drive> StartDriveAsync(RcloneTestEnvironment env, TamperingServer server, TestWindows windows)
    {
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/x.txt", "x"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/y.txt", "y"u8.ToArray());
        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:") { Windows = windows };
        await drive.StartAsync();
        Run($"/c dir /b \"{drive.PathOf("docs")}\"");
        return drive;
    }

    private static bool MarkedToBeListed(string folder) => (File.GetAttributes(folder) & ListedWhenRead) != 0;

    /// <summary>What the drive holds, seen from this process: it has the provider list nothing.</summary>
    private static List<string> LocalFiles(Drive drive) =>
        Directory.EnumerateFiles(drive.Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(drive.Root, path))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static void SkipIfUnavailable()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
    }

    private static string Run(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal("", error.Result);
        return text.TrimEnd('\r', '\n');
    }
}
