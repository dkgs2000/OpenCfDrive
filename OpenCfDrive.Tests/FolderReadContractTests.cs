using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// A folder a program reads, on a real drive, with no window on it: it is
/// looked at on the server, and the program notices nothing. The sync runs of
/// the interval are off, so what turns up does so by the look alone.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class FolderReadContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string? _interval = Environment.GetEnvironmentVariable(SyncScheduler.IntervalVariable);
    private readonly RcloneTestEnvironment? _env;
    private readonly TestWindows _windows = new();
    private readonly ManualTime _readsTime = new();
    private readonly FolderReads _reads;

    /// <summary>The folders told as read, by their name.</summary>
    private readonly ConcurrentQueue<string> _read = new();
    private readonly TaskCompletionSource<string> _firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FolderReadContractTests(ITestOutputHelper output)
    {
        _output = output;
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, "86400");
        _env = Prerequisites.RcloneEnvironmentAvailable && Prerequisites.CloudFilesAvailable ? RcloneTestEnvironment.Start() : null;
        _reads = new FolderReads(output.WriteLine, _readsTime, whileScreenIsOff: true);
        _reads.Read += folder =>
        {
            _read.Enqueue(Path.GetFileName(folder));
            _firstRead.TrySetResult(Path.GetFileName(folder));
        };
    }

    public void Dispose()
    {
        _reads.Dispose();
        _env?.Dispose();
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, _interval);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatChangedOnTheServer_ShowsAfterAProgramReadTheFolder(bool withADownload)
    {
        using var server = StartServer();
        await using var drive = await StartAsync(server);
        var docs = drive.PathOf("docs");
        if (withADownload)
        {
            // What Explorer shows for the file is written after the program has it.
            var shown = drive.Next("Cleared Explorer state");
            Assert.Equal("y", Cmd($"type \"{docs}\\y.txt\""));
            await shown.WaitAsync(Timeout);
        }

        await HoldAsync(drive, docs);
        Put("docs/new.txt");
        RcloneTestEnvironment.DeleteFile(_env!.WebDavUrl, "docs/x.txt");

        // The program gets what is here, and does not wait for the server.
        server.HoldNextListing("docs");
        var told = drive.Next($"Explorer was told that '{docs}' changed");
        Assert.Equal("x.txt\r\ny.txt", Cmd($"dir /b /on \"{docs}\""));
        await server.ListingHeld.Task.WaitAsync(Timeout);
        server.ReleaseListing();
        await told.WaitAsync(Timeout);
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.Equal("new.txt\r\ny.txt", Cmd($"dir /b /on \"{docs}\""));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// What the drive itself does with a folder is no read: a look, what it
    /// changes and the runs do not have the folder looked at again and again.
    /// </summary>
    [SkippableFact]
    public async Task OneRead_IsOneLook()
    {
        using var server = StartServer();
        await using var drive = await StartAsync(server);
        var docs = drive.PathOf("docs");
        await HoldAsync(drive, docs);
        Put("docs/new.txt");
        var told = drive.Next($"Explorer was told that '{docs}' changed");
        Cmd($"dir /b \"{docs}\"");
        await told.WaitAsync(Timeout);
        Assert.Equal(["docs"], _read);

        // Held again while runs look at it, find it as it was, and change it.
        for (var run = 0; run < 3; run++)
        {
            await HoldAsync(drive, docs);
            if (run == 1)
            {
                Put("docs/newer.txt");
            }

            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        Assert.True(File.Exists(Path.Combine(docs, "newer.txt")));
        Assert.Equal(["docs"], _read);
    }

    /// <summary>
    /// "Always keep" on a folder has the drive go through it once, which is no
    /// read. What is saved in it later does not have that done again.
    /// </summary>
    [SkippableFact]
    public async Task AKeptFolder_IsGoneThroughOnce_AndThatIsNoRead()
    {
        using var server = StartServer();
        Put("kept/a.txt", "kept/sub/b.txt");
        await using var drive = await StartAsync(server);
        Cmd($"dir /s /b \"{drive.Root}\"");
        var (kept, sub) = (drive.PathOf("kept"), drive.PathOf(@"kept\sub"));
        await HoldAsync(drive, sub);
        _read.Clear();
        var downloaded = drive.Next("Always keep on this device: downloaded 'kept/sub/b.txt'");
        await KeepAsync("kept");
        await downloaded.WaitAsync(Timeout);

        await HoldAsync(drive, sub);
        Cmd($"echo c>\"{kept}\\c.txt\"");
        Directory.SetLastWriteTimeUtc(kept, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // Windows need not report the folder at the first change in it
        await KeepAsync("docs");
        Assert.Single(drive.Logged, message => message.Contains("'kept' was marked", StringComparison.Ordinal));
        Assert.DoesNotContain("sub", _read);
        Assert.Empty(drive.Problems);

        async Task KeepAsync(string folder)
        {
            var marked = drive.Next($"Always keep on this device: '{folder}' was marked");
            File.SetAttributes(drive.PathOf(folder), File.GetAttributes(drive.PathOf(folder)) | CloudSyncEngine.PinnedAttribute);
            await marked.WaitAsync(Timeout);
        }
    }

    /// <summary>A folder the server deleted goes here at once, with its read-only files, and that is no read: nothing asks for it again.</summary>
    [SkippableFact]
    public async Task AFolderTheServerDeleted_Goes_AndThatIsNoRead()
    {
        using var server = StartServer();
        Put("old/a.txt", "old/sub/b.txt", "old/sub/deep/c.txt");
        await using var drive = await StartAsync(server);
        Cmd($"dir /s /b \"{drive.Root}\"");
        Cmd($"attrib +r \"{drive.PathOf(@"old\sub\b.txt")}\"");
        await HoldAsync(drive, [.. new[] { "old", @"old\sub", @"old\sub\deep" }.Select(drive.PathOf)]);
        _read.Clear();
        RcloneTestEnvironment.DeleteFile(_env!.WebDavUrl, "old/");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.False(Directory.Exists(drive.PathOf("old")));
        Assert.Empty(_read);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The state Explorer shows for a file is written through the shell, which
    /// lists the folder the file is in to find it.
    /// </summary>
    [SkippableFact]
    public async Task ShowingTheStateOfAFile_IsNoRead()
    {
        using var server = StartServer();
        Put("trip/sub/b.txt");
        await using var drive = await StartAsync(server);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await HoldAsync(drive, drive.PathOf(@"trip\sub"));

        var shown = drive.Next("Explorer state for");
        drive.Engine.ItemStates.WaitingToUpload(drive.PathOf(@"trip\sub\b.txt"));
        await shown.WaitAsync(Timeout);
        _readsTime.Pass(FolderReads.AfterAChange);
        _readsTime.Fire();
        Assert.True(_reads.IsHeld(drive.PathOf(@"trip\sub")));

        // The first that is told is a program's.
        Cmd($"dir /b \"{drive.PathOf(@"trip\sub")}\"");
        Assert.Equal("sub", await _firstRead.Task.WaitAsync(Timeout));
    }

    /// <summary>All folders are held: they are renamed and deleted, here and on the server, as if they were not.</summary>
    [SkippableFact]
    public async Task FoldersThatAreHeld_CanBeRenamedAndDeleted()
    {
        using var server = StartServer();
        Put("trip/a.txt", "trip/sub/b.txt", "trip/sub/deep/c.txt", "old/a.txt", "old/sub/b.txt");
        await using var drive = await StartAsync(server);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await HoldAsync(drive, [.. new[] { "trip", @"trip\sub", @"trip\sub\deep", "old", @"old\sub" }.Select(drive.PathOf)]);

        Assert.Equal([0], ShellDelete.Run(drive.PathOf("trip")));
        Assert.Equal(string.Empty, Cmd($"ren \"{drive.PathOf("old")}\" renamed 2>&1"));
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.Equal(
            ["docs", "renamed", @"renamed\sub"],
            Directory.EnumerateDirectories(drive.Root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(drive.Root, path)).Order(StringComparer.Ordinal));
        Assert.Equal((false, false, true), (OnServer("trip"), OnServer("old"), OnServer("renamed/sub/b.txt")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>With the server gone, a program still reads the folder at once.</summary>
    [SkippableFact]
    public async Task Offline_AProgramReadsTheFolder_AndNothingIsAProblem()
    {
        using var server = StartServer();
        await using var drive = await StartAsync(server);
        var docs = drive.PathOf("docs");
        await HoldAsync(drive, docs);
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        Assert.Equal("x.txt\r\ny.txt", Cmd($"dir /b /on \"{docs}\""));
        await offline.WaitAsync(Timeout);
        Assert.Equal("x.txt\r\ny.txt", Cmd($"dir /b /on \"{docs}\""));
        Assert.Empty(drive.Problems);
    }

    private TamperingServer StartServer()
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        Put("docs/x.txt", "docs/y.txt");
        return new TamperingServer(_env.WebDavUrl);
    }

    /// <summary>A drive with docs\x.txt and docs\y.txt on the server, both folders opened once.</summary>
    private async Task<Drive> StartAsync(TamperingServer server)
    {
        await AddRemoteAsync(_env!.RcUrl, "probe", server.Url);
        var drive = new Drive(_output, new RcloneEndpoint(_env.RcUrl), "probe:") { Windows = _windows, Reads = _reads };
        await drive.StartAsync();
        Cmd($"dir /b \"{drive.PathOf("docs")}\"");
        return drive;
    }

    /// <summary>The time a read folder is left alone, on both clocks, and the run that takes hold of the folders.</summary>
    private async Task HoldAsync(Drive drive, params string[] folders)
    {
        _readsTime.Pass(FolderReads.AfterARead);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        _windows.Time.Pass(ShownFolders.OpenedAgain);

        // What the run itself did to a folder may have let go of it.
        _readsTime.Pass(FolderReads.AfterAChange);
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.All(folders, folder => Assert.True(_reads.IsHeld(folder), $"'{folder}' is not held."));
    }

    /// <summary>Each holds the first letter of its name.</summary>
    private void Put(params string[] files)
    {
        foreach (var file in files)
        {
            RcloneTestEnvironment.PutFile(_env!.WebDavUrl, file, System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(file)[..1]));
        }
    }

    private bool OnServer(string path) => RcloneTestEnvironment.RemoteFileExists(_env!.WebDavUrl, path);

    /// <summary>Another program: what this process does itself, the drive is not asked about.</summary>
    private static string Cmd(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /c \"{command}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text.TrimEnd('\r', '\n', ' ');
    }
}
