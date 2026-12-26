using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// Files and folders moved from one real drive to another. Windows downloads
/// what is only online and leaves ordinary files in the second drive, which
/// sends them as new; the first deletes them on its own server, and has
/// nothing to do with them any more. The sync runs of the interval are off.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class MovedBetweenDrivesContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// In the first drive, a, a\sub and the root were opened (a\closed never
    /// was) and 1.txt and 5.txt downloaded. Each holds its own path.
    /// </summary>
    private static readonly string[] InFirst = ["4.txt", "5.txt", "a/1.txt", "a/closed/deep/3.txt", "a/sub/2.txt", "same.txt"];

    private readonly ITestOutputHelper _output;
    private readonly string? _interval = Environment.GetEnvironmentVariable(SyncScheduler.IntervalVariable);
    private readonly RcloneTestEnvironment? _env;

    public MovedBetweenDrivesContractTests(ITestOutputHelper output)
    {
        _output = output;
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, "86400");
        _env = Prerequisites.RcloneEnvironmentAvailable && Prerequisites.CloudFilesAvailable ? RcloneTestEnvironment.Start() : null;
    }

    public void Dispose()
    {
        _env?.Dispose();
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, _interval);
    }

    /// <summary>
    /// All of the first drive goes into the second, one file over another one
    /// of its name there. What arrived can then be freed up and opened again,
    /// from the second server.
    /// </summary>
    /// <param name="inExplorer">Moved by the shell; else by cmd's move.</param>
    /// <param name="secondStopped">The second drive's service runs again only after the move.</param>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WhatIsMovedToAnotherDrive_IsOnThatServer_AndNotOnThisOne(bool inExplorer, bool secondStopped)
    {
        await using var first = await StartAsync("first", InFirst);
        await using var second = await StartAsync("second", "here.txt", "same.txt");
        if (secondStopped)
        {
            await second.StopAsync();
        }

        Move(first, second, inExplorer, "a", "4.txt", "5.txt", "same.txt");
        if (secondStopped)
        {
            await second.StartAsync();
        }

        await SyncTwiceAsync(first);
        await SyncTwiceAsync(second);
        string[] expected = [.. InFirst.Select(file => $"{file}=first/{file}"), "here.txt=second/here.txt"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), OnServer("second"));
        Assert.Empty(OnServer("first"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(first.Root));

        // The second drive's files are none of the first one's business.
        Assert.DoesNotContain(first.Logged, m => m.Contains("../", StringComparison.Ordinal) || m.StartsWith("Uploaded", StringComparison.Ordinal));
        Assert.Empty(first.Problems);
        Assert.Empty(second.Problems);

        await second.RestAsync();
        foreach (var file in new[] { "4.txt", "a/closed/deep/3.txt" })
        {
            var path = second.PathOf(file.Replace('/', '\\'));
            var freed = second.Next($"Free up space: removed the local copy of '{file}'");
            Run($"/c attrib -p +u \"{path}\"");
            await freed.WaitAsync(Timeout);
            Assert.Equal((0, $"first/{file}"), RunAndRead($"/c type \"{path}\""));
        }
    }

    /// <summary>
    /// Nobody can download for a drive whose service is stopped: Windows moves
    /// only what is on this PC. As with any delete made then, the first drive
    /// has it again once it runs. Nothing is lost on either side.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsMoved_WhileTheFirstDriveIsStopped_StaysOnItsServer(bool inExplorer)
    {
        await using var first = await StartAsync("first", InFirst);
        await using var second = await StartAsync("second", "here.txt", "same.txt");
        await first.StopAsync();

        Move(first, second, inExplorer, "a", "4.txt", "5.txt", "same.txt");
        await first.StartAsync();
        await SyncTwiceAsync(first);
        await SyncTwiceAsync(second);

        Assert.Equal(InFirst.Select(file => $"{file}=first/{file}"), OnServer("first"));
        Assert.Equal(["5.txt=first/5.txt", "here.txt=second/here.txt", "same.txt=second/same.txt"], OnServer("second"));
        Assert.Equal((0, "first/a/1.txt"), RunAndRead($"/c type \"{first.PathOf(@"a\1.txt")}\""));
        Assert.Equal((0, "first/5.txt"), RunAndRead($"/c type \"{first.PathOf("5.txt")}\""));
        Assert.Empty(first.Problems);
        Assert.Empty(second.Problems);
    }

    private void Move(Drive from, Drive to, bool inExplorer, params string[] names)
    {
        if (inExplorer)
        {
            _output.WriteLine($"The shell said {string.Join(", ", ShellDelete.Move(names.Select(from.PathOf).ToList(), to.Root))}.");
            return;
        }

        foreach (var name in names)
        {
            _output.WriteLine($"move {name}: {RunAndRead($"/c move /y \"{from.PathOf(name)}\" \"{to.Root}\"")}");
        }
    }

    /// <summary>What one run finds, the next applies.</summary>
    private static async Task SyncTwiceAsync(Drive drive)
    {
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
    }

    /// <summary>Each file one of the two has on the server, and what is in it.</summary>
    private IEnumerable<string> OnServer(string remote)
    {
        var folder = Path.Combine(_env!.TempRoot, "server-data", remote);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => $"{Path.GetRelativePath(folder, path).Replace('\\', '/')}={File.ReadAllText(path)}")
            .Order(StringComparer.Ordinal);
    }

    /// <summary>A drive on a folder of the server, where each file holds the path it has there.</summary>
    private async Task<Drive> StartAsync(string remote, params string[] files)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        foreach (var file in files)
        {
            RcloneTestEnvironment.PutFile(_env.WebDavUrl, $"{remote}/{file}", Encoding.UTF8.GetBytes($"{remote}/{file}"));
        }

        await AddRemoteAsync(_env.RcUrl, remote, $"{_env.WebDavUrl}{remote}/");
        var drive = new Drive(_output, new RcloneEndpoint(_env.RcUrl), remote + ":");
        await drive.StartAsync();
        TryRun($"/c cd /d \"{drive.Root}\" & dir a & dir a\\sub & type a\\1.txt & type 5.txt");
        await SyncTwiceAsync(drive);
        await drive.RestAsync();
        return drive;
    }
}
