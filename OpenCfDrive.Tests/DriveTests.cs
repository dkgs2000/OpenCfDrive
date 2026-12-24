using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.App;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// A drive as the app runs it, with the built service. Its folder is another
/// remote's, so the service runs and says so, but makes no drive of it.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class DriveTests : IDisposable
{
    private const uint HeapCorruption = 0xC0000374;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string? _settings = Environment.GetEnvironmentVariable(DriveSettingsFile.PathVariable);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-app-drive", Guid.NewGuid().ToString("N"));

    private string Folder => Path.Combine(_folder, "drive");

    public DriveTests()
    {
        Directory.CreateDirectory(_folder);
        SqliteMetadataStore.Open(SyncStatePaths.DatabasePath(Folder), isDrive: false, "box:");
        var settings = Path.Combine(_folder, "settings.json");
        DriveSettingsFile.Save(
            new DriveSettings { SyncRoot = Folder, Remote = "nas:", RclonePath = Path.Combine(_folder, "no-rclone.exe") },
            settings);
        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, settings);
    }

    /// <summary>
    /// A service that crashes is started again, also one that ran before the
    /// app did, and the user is told. One that keeps crashing is left stopped.
    /// </summary>
    [Fact]
    public void ACrashedService_IsStartedAgain_ThreeTimesAnHour() => OneThread.Run(async () =>
    {
        Assert.Null(await SyncService.StartAsync(Folder));
        var host = new Host();
        using var drive = new Drive(host, SynchronizationContext.Current!);
        await drive.RefreshAsync();

        for (var crash = 1; crash <= ServiceRestarts.MaxRestarts; crash++)
        {
            var crashed = await ServiceOfAsync(drive);
            Crash(crashed);
            await host.UntilAsync(() => host.Warnings.Count(w => w == "OpenCfDrive: syncing started again") == crash && !drive.Busy);
            Assert.NotEqual(crashed, await ServiceOfAsync(drive));
        }

        Crash(await ServiceOfAsync(drive));
        await host.UntilAsync(() => host.Warnings.Contains("OpenCfDrive: the sync service keeps crashing") && drive.Latest is { Running: false });
        Assert.False(ServiceControl.IsRunning(Folder));
        Assert.Equal(ServiceRestarts.MaxRestarts + 1, host.Logged.Count(line => line.Contains("heap corruption")));
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// One start, stop or save at a time: another one meanwhile is refused.
    /// The user is told why one failed, unless who asked for it does that.
    /// </summary>
    [Fact]
    public void OneThingAtATime_AndAFailureIsTold() => OneThread.Run(async () =>
    {
        var host = new Host();
        using var drive = new Drive(host, SynchronizationContext.Current!);

        var saved = new TaskCompletionSource<string?>();
        var saving = drive.RunAsync("Saving", () => saved.Task, report: false);
        Assert.True(drive.Busy);
        Assert.Contains("busy", await drive.RunAsync("Starting", () => Task.FromResult<string?>(null)));

        saved.SetResult("It can't be saved.");
        Assert.Equal("It can't be saved.", await saving);
        Assert.False(drive.Busy);
        Assert.Empty(host.Problems);

        Assert.Equal("No such disk.", await drive.RunAsync("Starting", () => throw new IOException("No such disk.")));
        Assert.Equal(["No such disk."], host.Problems);
        Assert.Equal(["Saving", null, "Starting", null], host.Busy);
    });

    /// <summary>The process of the drive's service, once it answers.</summary>
    private static async Task<int> ServiceOfAsync(Drive drive)
    {
        for (var asked = Stopwatch.StartNew(); asked.Elapsed < Patience; await drive.RefreshAsync())
        {
            if (drive.Latest?.Status is { } status && ServiceControl.IsRunning(status.SyncRoot))
            {
                return status.ProcessId;
            }
        }

        throw new TimeoutException("The service does not answer.");
    }

    /// <summary>Ends the process as a crash does, with an exception code.</summary>
    private static void Crash(int processId)
    {
        using var process = Process.GetProcessById(processId);
        Assert.True(TerminateProcess(process.SafeHandle, HeapCorruption), $"TerminateProcess failed: {Marshal.GetLastWin32Error()}");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    /// <summary>The app, as far as a drive needs it: keeps what it is told.</summary>
    private sealed class Host : IDriveHost
    {
        private readonly List<(Func<bool> Is, TaskCompletionSource Done)> _waiting = [];

        public List<string> Warnings { get; } = [];

        public List<string> Problems { get; } = [];

        public List<string> Logged { get; } = [];

        public List<string?> Busy { get; } = [];

        public bool WindowOpen => false;

        public void DriveChanged(Drive drive, bool pulse) => Look();

        public void DriveBusy(Drive drive, string? what) => Look(Busy, what);

        public void Warn(Drive drive, string title, string text) => Look(Warnings, title);

        public void ShowProblem(string problem) => Look(Problems, problem);

        public void Log(string message) => Look(Logged, message);

        public void Open(string target)
        {
        }

        /// <summary>Once what the drive tells makes it so.</summary>
        public Task UntilAsync(Func<bool> condition)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((condition, done));
            Look();
            return done.Task.WaitAsync(Patience);
        }

        private void Look<T>(List<T> list, T item)
        {
            list.Add(item);
            Look();
        }

        private void Look()
        {
            foreach (var (_, done) in _waiting.Where(w => w.Is()))
            {
                done.TrySetResult();
            }
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, _settings);
        SyncService.StopAsync(Folder).GetAwaiter().GetResult();
        DriveTraces.Delete(Folder);
        Directory.Delete(_folder, recursive: true);
    }
}
