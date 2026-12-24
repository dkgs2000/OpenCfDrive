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
/// Drives as the app runs them, with the built service. Their folders are
/// another remote's, so a service runs and says so, but makes no drive of it.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class DriveTests : IDisposable
{
    private const uint HeapCorruption = 0xC0000374;

    private readonly string? _settings = Environment.GetEnvironmentVariable(DriveSettingsFile.PathVariable);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-app-drive", Guid.NewGuid().ToString("N"));

    private SavedDrive Photos => new(Path.Combine(_folder, "photos"), "Photos", "nas:photos");

    private SavedDrive Work => new(Path.Combine(_folder, "work"), "Work", "nas:work");

    public DriveTests()
    {
        Directory.CreateDirectory(_folder);
        foreach (var drive in new[] { Photos, Work })
        {
            SqliteMetadataStore.Open(SyncStatePaths.DatabasePath(drive.SyncRoot!), isDrive: false, "box:");
        }

        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, Path.Combine(_folder, "settings.json"));
    }

    private void Save(params SavedDrive[] drives) =>
        DriveSettingsFile.Save(new DriveSettings { Drives = drives, RclonePath = Path.Combine(_folder, "no-rclone.exe") });

    /// <summary>The drives in the settings, looked at once.</summary>
    private static async Task<DriveList> DrivesAsync(DriveHost host)
    {
        var drives = new DriveList(host, SynchronizationContext.Current!);
        await drives.RefreshAsync();
        return drives;
    }

    private static Func<bool> Answers(params Drive[] drives) =>
        () => drives.All(drive => drive is { Busy: false, Latest: { Running: true, Status: not null } });

    /// <summary>
    /// A service that crashes is started again, also one that ran before the
    /// app did, and the user is told. One that keeps crashing is left stopped.
    /// Whatever another drive is at meanwhile.
    /// </summary>
    [Fact]
    public void ACrashedService_IsStartedAgain_ThreeTimesAnHour() => OneThread.Run(async () =>
    {
        Save(Photos, Work);
        Assert.Null(await SyncService.StartAsync(Photos.SyncRoot!));
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var (drive, other) = (drives.All[0], drives.All[1]);
        await host.UntilAsync(Answers(drive));
        var otherIsDone = new TaskCompletionSource<string?>();
        var otherDoes = other.RunAsync("Saving", () => otherIsDone.Task);

        for (var crash = 1; crash <= ServiceRestarts.MaxRestarts; crash++)
        {
            // The app starts it again right after it says so.
            var crashed = drive.Latest!.Status!.ProcessId;
            Crash(crashed);
            await host.UntilAsync(() => !drive.Busy && drive.Latest?.Status is { } status && status.ProcessId != crashed);
            Assert.Equal(crash, host.Warnings.Count(w => w == "Photos: syncing started again"));
        }

        Crash(drive.Latest!.Status!.ProcessId);
        await host.UntilAsync(() => host.Warnings.Contains("Photos: the sync service keeps crashing") && drive.Latest is { Running: false });
        Assert.False(drive.IsRunning);
        Assert.Equal(ServiceRestarts.MaxRestarts + 1, host.Logged.Count(line => line.Contains("heap corruption")));
        Assert.Empty(host.Problems);
        Assert.True(other.Busy);
        otherIsDone.SetResult(null);
        Assert.Null(await otherDoes);
        Assert.False(other.IsRunning);
    });

    /// <summary>
    /// One start, stop or save of a drive at a time: another one meanwhile is
    /// refused, but not another drive's. The user is told why one failed,
    /// unless who asked for it does that.
    /// </summary>
    [Fact]
    public void OneThingAtATime_AndAFailureIsTold() => OneThread.Run(async () =>
    {
        Save(Photos, new SavedDrive(Path.Combine(_folder, "new"), "New", null));
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var (drive, other) = (drives.All[0], drives.All[1]);

        var saved = new TaskCompletionSource<string?>();
        var saving = drive.RunAsync("Saving", () => saved.Task);
        Assert.True(drive.Busy);
        Assert.False(((IDrive)drive).Idle);
        Assert.True(((IDrive)other).Idle);
        Assert.Contains("busy", await drive.RunAsync("Starting", () => Task.FromResult<string?>(null)));
        Assert.Contains("busy", await drives.WithAllStoppedAsync("Updating", () => throw new InvalidOperationException("Not while one is busy.")));
        Assert.Null(await other.RunAsync("Stopping", () => Task.FromResult<string?>(null)));

        saved.SetResult("It can't be saved.");
        Assert.Equal("It can't be saved.", await saving);
        Assert.True(((IDrive)drive).Idle);
        Assert.Empty(host.Problems);
        Assert.Equal("No such disk.", await drive.RunAsync("Starting", () => throw new IOException("No such disk.")));
        Assert.Equal(["Saving", null, "Starting", null], host.Doing.Where(d => d.Drive == drive).Select(d => d.What));
        Assert.Equal(["Stopping", null], host.Doing.Where(d => d.Drive == other).Select(d => d.What));

        // It has no remote, so it can't start: the user asked for that, and is told.
        await other.StartAsync();
        Assert.Equal(["New: Choose a remote for it first."], host.Problems);
    });

    /// <summary>
    /// What needs every drive stopped (an update, new rclone settings) stops
    /// them, and if it fails, those that ran run again, and no others. New
    /// rclone settings start every drive with them.
    /// </summary>
    [Fact]
    public void WhatNeedsEveryDriveStopped_LeavesThemAsTheyWere_WhenItFails() => OneThread.Run(async () =>
    {
        Save(Photos, Work);
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var (photos, work) = (drives.All[0], drives.All[1]);
        await photos.StartAsync();
        await host.UntilAsync(Answers(photos));
        var before = photos.Latest!.Status!.ProcessId;

        Assert.Equal("No installer.", await drives.WithAllStoppedAsync("Updating", () =>
        {
            Assert.False(photos.IsRunning);
            Assert.True(photos.Busy && work.Busy);
            return "No installer.";
        }));
        await host.UntilAsync(Answers(photos));
        Assert.NotEqual(before, photos.Latest!.Status!.ProcessId);
        Assert.False(work.IsRunning);
        Assert.Equal("The disk is full.", await drives.WithAllStoppedAsync("Updating", () => throw new IOException("The disk is full.")));
        await host.UntilAsync(Answers(photos));

        // Nothing stops for settings that can't be read, and so not be saved.
        var (readable, still) = (File.ReadAllText(DriveSettingsFile.Path), photos.Latest!.Status!.ProcessId);
        File.WriteAllText(DriveSettingsFile.Path, "{ not settings");
        Assert.NotNull(await drives.SaveRcloneAsync(saved => saved with { RclonePath = "another" }));
        Assert.True(photos.IsRunning);
        File.WriteAllText(DriveSettingsFile.Path, readable);
        await drives.RefreshAsync();
        Assert.Equal(still, photos.Latest!.Status!.ProcessId);

        var other = Path.Combine(_folder, "another-rclone.exe");
        Assert.Null(await drives.SaveRcloneAsync(saved => saved with { RclonePath = other }));
        await host.UntilAsync(Answers(photos, work));
        Assert.Equal((other, 2), (DriveSettingsFile.Load().RclonePath, drives.All.Count));

        // The same settings again: nothing stops for them.
        var running = photos.Latest!.Status!.ProcessId;
        Assert.Null(await drives.SaveRcloneAsync(saved => saved with { RclonePath = other }));
        Assert.Equal(running, photos.Latest!.Status!.ProcessId);
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// One that is done before the others, in what is done with several, can
    /// be used at once; what it is at by the time they are done is its own.
    /// </summary>
    [Fact]
    public void ADriveThatIsDoneFirst_IsFree() => OneThread.Run(async () =>
    {
        Save(Photos, Work);
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var (first, second) = (drives.All[0], drives.All[1]);
        var (secondIsDone, stopped) = (new TaskCompletionSource<string?>(), new TaskCompletionSource<string?>());
        var starting = Drive.RunAsync([first, second], new RcloneChecks(), "Starting", () => secondIsDone.Task);
        first.Done();
        await host.UntilAsync(() => ((IDrive)first).Idle);
        Assert.True(second.Busy);

        var stopping = first.RunAsync("Stopping", () => stopped.Task);
        secondIsDone.SetResult(null);
        Assert.Null(await starting);
        Assert.Equal((true, "Stopping", false, null), (first.Busy, first.Doing, second.Busy, second.Doing));
        stopped.SetResult(null);
        Assert.Null(await stopping);
        Assert.True(((IDrive)first).Idle);
    });

    /// <summary>
    /// The app starts what does not run, though none was looked at yet; and
    /// once there is an rclone, the drives that were without one.
    /// </summary>
    [Fact]
    public void EveryDriveThatCanRun_IsStarted() => OneThread.Run(async () =>
    {
        // Its state is its remote's, so what its service misses is rclone.
        var music = new SavedDrive(Path.Combine(_folder, "elsewhere"), "Music", "nas:music");
        SqliteMetadataStore.Open(SyncStatePaths.DatabasePath(music.SyncRoot!), isDrive: false, music.Remote!);
        Save(music, new SavedDrive(Path.Combine(_folder, "new"), "New", null));
        var host = new DriveHost();
        using var drives = new DriveList(host, SynchronizationContext.Current!);
        drives.Read();
        var first = drives.All[0];
        Assert.Null(first.Latest);
        await drives.StartAllAsync();
        Assert.Equal([true, false], drives.All.Select(drive => drive.IsRunning));

        // The settings name an rclone that is not there. Another drive is set up meanwhile.
        await host.UntilAsync(() => first is { Busy: false, Latest.Status.Rclone.State: "NotFound" });
        var before = first.Latest!.Status!.ProcessId;
        Save(music, Work);
        Assert.Null(await drives.StartWithoutRcloneAsync());
        await host.UntilAsync(Answers([.. drives.All]));
        Assert.NotEqual(before, first.Latest!.Status!.ProcessId);
        Assert.Equal(["Music", "Work"], drives.All.Select(drive => drive.Name));
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// The drives follow the settings file: one whose folder is still in it
    /// goes on as it is, whatever else changed or moved around it.
    /// </summary>
    [Fact]
    public void TheDrives_FollowTheSettings() => OneThread.Run(() =>
    {
        Save(Photos);
        var host = new DriveHost();
        using var drives = new DriveList(host, SynchronizationContext.Current!);
        drives.Read();
        var photos = Assert.Single(drives.All);
        Assert.Equal(("OpenCfDrive", 1), (drives.Called(photos), host.Changes));
        drives.Read();
        Assert.Equal(1, host.Changes); // nothing did

        Save(Work, Photos with { DriveName = "Pictures" });
        drives.Read();
        Assert.Equal(["Work", "Pictures"], drives.All.Select(drive => drive.Name));
        Assert.Same(photos, drives.All[1]);
        Assert.Equal(("Pictures", 2), (drives.Called(photos), host.Changes));

        // Not readable: they stay, but none is started, and it is told once.
        File.WriteAllText(DriveSettingsFile.Path, "{ not settings");
        drives.Read();
        drives.Read();
        Assert.Same(photos, drives.All[1]);
        Assert.NotNull(drives.Problem);
        Assert.All(drives.All, drive => Assert.False(drive.Entry.MayRun));
        Assert.Equal(["OpenCfDrive: Settings problem"], host.Warnings);
        Assert.Equal(drives.Problem, drives.Save(saved => saved with { CheckForUpdates = false }));
        Assert.Equal("{ not settings", File.ReadAllText(DriveSettingsFile.Path));

        Save(Work);
        drives.Read();
        Assert.Equal(["Work"], drives.All.Select(drive => drive.Name));
        Assert.True(drives.All[0].Entry.MayRun);
        Assert.Null(drives.Problem);
        File.Delete(DriveSettingsFile.Path);
        drives.Read();
        Assert.False(Assert.Single(drives.All).Settings.HasRemote);
        return Task.CompletedTask;
    });

    /// <summary>
    /// A drive that shares files with one before it is not run, and says why;
    /// in the same folder, what runs there is the other drive's, not its own.
    /// </summary>
    [Fact]
    public void ADriveThatOverlapsAnother_IsNotRun() => OneThread.Run(async () =>
    {
        Save(Photos, Work with { SyncRoot = Photos.SyncRoot }, Work with { Remote = "nas:photos/2026" });
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        Assert.Equal([true, false, false], drives.All.Select(drive => drive.Entry.MayRun));
        Assert.Equal([false, true, false], drives.All.Select(drive => drive.Entry.FolderTaken));
        await drives.StartAllAsync();
        await host.UntilAsync(Answers(drives.All[0]));
        Assert.Equal([true, false, false], drives.All.Select(drive => drive.IsRunning));
        Assert.Equal((Health.Problem, "Settings problem"), (drives.All[1].Latest!.Summary.Health, drives.All[1].Latest!.Summary.Headline));

        // Stopping it leaves the other one's service alone.
        await drives.All[1].StopAsync();
        Assert.True(drives.All[0].IsRunning);

        // The one before it is in order, and can be renamed; the other has to
        // be moved first. Not at the same time: two at once could take the same.
        var renaming = drives.SaveDriveAsync(drives.All[0], Photos with { DriveName = "Pictures" });
        Assert.Contains("being saved", await drives.SaveDriveAsync(drives.All[2], new SavedDrive(Path.Combine(_folder, "new"), "New", null)));
        Assert.Null(await renaming);
        Assert.NotNull(await drives.SaveDriveAsync(drives.All[2], Work with { DriveName = "Office", Remote = "nas:photos/2026" }));
        Assert.Equal(["Pictures", "Work", "Work"], drives.All.Select(drive => drive.Name));
        Assert.Empty(host.Problems);

        // One that runs is stopped once the file has it share another's files.
        Save(Work);
        drives.Read();
        await drives.StartAllAsync();
        var work = drives.All[0];
        Assert.True(work.IsRunning);
        Save(Photos with { Remote = "nas:" }, Work);
        drives.Read();
        await host.UntilAsync(() => work is { Busy: false, IsRunning: false });
        Assert.NotNull(work.Entry.Overlap);
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// Saving one drive writes what the file has of the others as it is there
    /// now, starts none of them, and refuses what would share files, or a
    /// name, with one of them. A moved drive is the same one still.
    /// </summary>
    [Fact]
    public void SavingOneDrive_LeavesTheOthersAlone() => OneThread.Run(async () =>
    {
        var plain = new SavedDrive(Path.Combine(_folder, "plain"), "Plain", null);
        Save(Photos, plain, Work);
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var drive = drives.All[1];

        Assert.Contains("a drive named 'photos' already", await drives.SaveDriveAsync(drive, plain with { DriveName = "photos" }));
        Assert.NotNull(await drives.SaveDriveAsync(drive, plain with { SyncRoot = Path.Combine(Work.SyncRoot!, "inside") }));
        Assert.NotNull(await drives.SaveDriveAsync(drive, plain with { Remote = "nas:" }));
        Assert.Equal([Photos, plain, Work], DriveSettingsFile.Load().Drives);
        Assert.Empty(host.Doing);

        // Edited by hand meanwhile, in the shared settings and in another drive.
        Save(Photos, plain, Work with { DriveName = "Office" });
        DriveSettingsFile.Save(DriveSettingsFile.Load() with { Theme = AppTheme.Dark });
        var moved = new SavedDrive(Path.Combine(_folder, "elsewhere"), "Moved", null);
        Assert.Null(await drives.SaveDriveAsync(drive, moved));
        Assert.Equal([Photos, moved, Work with { DriveName = "Office" }], DriveSettingsFile.Load().Drives);
        Assert.Equal(AppTheme.Dark, DriveSettingsFile.Load().Theme);
        Assert.Same(drive, drives.All[1]);
        Assert.Equal(["Photos", "Moved", "Office"], drives.All.Select(d => d.Name));
        Assert.All(drives.All, d => Assert.False(d.IsRunning));
        Assert.Equal([drive, drive], host.Doing.Select(d => d.Drive));

        // Gone from the file: there is nothing to save it over.
        Save(Photos, Work);
        Assert.Contains("no longer", await drives.SaveDriveAsync(drive, moved with { DriveName = "Again" }));
        Assert.Equal([Photos, Work], DriveSettingsFile.Load().Drives);
    });

    /// <summary>Ends the process as a crash does, with an exception code.</summary>
    private static void Crash(int processId)
    {
        using var process = Process.GetProcessById(processId);
        Assert.True(TerminateProcess(process.SafeHandle, HeapCorruption), $"TerminateProcess failed: {Marshal.GetLastWin32Error()}");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, _settings);
        foreach (var name in new[] { "photos", "work", "new", "plain", "elsewhere" })
        {
            var folder = Path.Combine(_folder, name);
            SyncService.StopAsync(folder).GetAwaiter().GetResult();
            DriveTraces.Delete(folder);
        }

        Directory.Delete(_folder, recursive: true);
    }
}
