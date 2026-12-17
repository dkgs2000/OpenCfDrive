using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// A folder a window shows, on a real drive: what changed on the server turns
/// up when the folder is opened or refreshed, whatever it holds, and nothing
/// the user does meanwhile is undone by it. No sync run comes to the folder in
/// these tests: the ones every 30 s leave it out, as nothing changed in it at
/// the last ones.
/// </summary>
public sealed class ShownFoldersContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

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
        await using var drive = await StartDriveAsync(env, server, windows, output);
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
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/y.txt", "longer than before"u8.ToArray());
        RcloneTestEnvironment.DeleteFile(env.WebDavUrl, "docs/x.txt");
        windows.Time.Pass(TimeSpan.FromSeconds(2));
        var changed = drive.Next(holding == Holding.KeptFiles ? "the new version is on this PC" : "Server changed 'docs/y.txt'");
        windows.Refresh(docs);
        await deleted.WaitAsync(Timeout);
        await changed.WaitAsync(Timeout);
        Assert.False(File.Exists(Path.Combine(docs, "x.txt")));
        Assert.Equal("longer than before", Run($"/c type \"{docs}\\y.txt\""));
        Assert.Empty(drive.Problems);
    }

    /// <summary>With the app stopped, a folder that was open can still be read, and its downloaded file opened.</summary>
    [SkippableFact]
    public async Task AFolderThatWasOpen_CanBeReadWhileTheAppIsStopped()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows, output);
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
        await using var drive = await StartDriveAsync(env, server, windows, output);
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
        await using var drive = await StartDriveAsync(env, server, windows, output);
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
        await using var drive = await StartDriveAsync(env, server, windows, output);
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

    /// <summary>Renamed here and refreshed before that is sent: looked at once it is.</summary>
    [SkippableFact]
    public async Task AFolderWithARenameToSend_IsLookedAtAfterThat()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows, output);
        var docs = drive.PathOf("docs");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        var order = new List<string>();
        var renamed = drive.Next("Renamed remote '").ContinueWith(_ => order.Add("renamed"), TaskContinuationOptions.ExecuteSynchronously);
        var added = drive.Next("Server added in 'docs': new.txt").ContinueWith(_ => order.Add("added"), TaskContinuationOptions.ExecuteSynchronously);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/new.txt", "new"u8.ToArray());
        windows.Time.Pass(TimeSpan.FromSeconds(10));
        Run($"/c ren \"{docs}\\x.txt\" x2.txt");
        windows.Open(docs);
        await Task.WhenAll(renamed, added).WaitAsync(Timeout);

        Assert.Equal(["renamed", "added"], order);
        Assert.Equal(["docs\\new.txt", "docs\\x2.txt", "docs\\y.txt"], LocalFiles(drive));
        Assert.Empty(drive.Problems);
    }

    /// <summary>The folder was deleted on the server: it goes here too, though the folder above is not due.</summary>
    [SkippableFact]
    public async Task AnOpenFolderTheServerNoLongerHas_Goes()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var windows = new TestWindows();
        await using var drive = await StartDriveAsync(env, server, windows, output);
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
    internal static async Task<Drive> StartDriveAsync(RcloneTestEnvironment env, TamperingServer server, TestWindows windows, ITestOutputHelper output)
    {
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/x.txt", "x"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "docs/y.txt", "y"u8.ToArray());
        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:") { Windows = windows };
        await drive.StartAsync();
        Run($"/c dir /b \"{drive.PathOf("docs")}\"");
        return drive;
    }

    internal static bool MarkedToBeListed(string folder) => (File.GetAttributes(folder) & ListedWhenRead) != 0;

    /// <summary>What the drive holds, seen from this process: it has the provider list nothing.</summary>
    private static List<string> LocalFiles(Drive drive) =>
        Directory.EnumerateFiles(drive.Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(drive.Root, path))
            .Order(StringComparer.Ordinal)
            .ToList();

    internal static void SkipIfUnavailable()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
    }

    internal static string Run(string arguments)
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
