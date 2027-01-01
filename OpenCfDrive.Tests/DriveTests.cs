using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using OpenCfDrive.App;
using OpenCfDrive.Core.CloudFiles;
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
            // The app starts it again right after it logs that. All is well
            // again, so the user gets no notification.
            var crashed = drive.Latest!.Status!.ProcessId;
            Crash(crashed);
            await host.UntilAsync(() => !drive.Busy && drive.Latest?.Status is { } status && status.ProcessId != crashed);
            Assert.Equal(crash, host.Logged.Count(line => line.EndsWith("Starting it again.", StringComparison.Ordinal)));
            Assert.DoesNotContain(host.Warnings, title => title.Contains("crash", StringComparison.Ordinal) || title.Contains("again", StringComparison.Ordinal));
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
        Assert.Contains("busy", await drives.WithAllStoppedAsync("Updating", () => throw new UnreachableException()));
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
    /// One that is taken out of the file by hand is stopped: the app shows it
    /// no more, so nobody could, and its remote may get another drive.
    /// </summary>
    [Fact]
    public void ADriveTakenOutOfTheFile_IsStopped() => OneThread.Run(async () =>
    {
        Save(Photos, Work);
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        await drives.StartAllAsync();
        await host.UntilAsync(Answers([.. drives.All]));
        using var service = Process.GetProcessById(drives.All[0].Latest!.Status!.ProcessId);
        var other = drives.All[1].Latest!.Status!.ProcessId;

        Save(Work);
        drives.Read();
        await service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(["Work"], drives.All.Select(drive => drive.Name));
        Assert.Equal(other, await ServiceOfAsync(Work));
        Assert.DoesNotContain(host.Warnings, title => title.Contains("still runs", StringComparison.Ordinal));
        Assert.Empty(host.Problems);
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
        Assert.Contains("busy", await drives.SaveDriveAsync(drives.All[2], new SavedDrive(Path.Combine(_folder, "new"), "New", null)));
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
        var told = host.Changes;
        Save(Photos, plain, Work with { DriveName = "Office" });
        DriveSettingsFile.Save(DriveSettingsFile.Load() with { Theme = AppTheme.Dark });
        var moved = new SavedDrive(Path.Combine(_folder, "elsewhere"), "Moved", null);
        Assert.Null(await drives.SaveDriveAsync(drive, moved));
        Assert.Equal([Photos, moved, Work with { DriveName = "Office" }], DriveSettingsFile.Load().Drives);
        Assert.Equal(AppTheme.Dark, DriveSettingsFile.Load().Theme);
        Assert.Equal(told + 2, host.Changes); // of the save too: with the first remote, "Add a drive" comes
        Assert.Same(drive, drives.All[1]);
        Assert.Equal(["Photos", "Moved", "Office"], drives.All.Select(d => d.Name));
        Assert.All(drives.All, d => Assert.False(d.IsRunning));
        Assert.Equal([drive, drive], host.Doing.Select(d => d.Drive));

        // Gone from the file: there is nothing to save it over.
        Save(Photos, Work);
        Assert.Contains("no longer", await drives.SaveDriveAsync(drive, moved with { DriveName = "Again" }));
        Assert.Equal([Photos, Work], DriveSettingsFile.Load().Drives);
    });

    /// <summary>
    /// An added drive goes to the end of the settings, whatever else is in
    /// them, and starts, while the others go on. What can't be a drive of its
    /// own is refused, and changes nothing.
    /// </summary>
    [Fact]
    public void AnAddedDrive_Starts_AndTheOthersGoOn() => OneThread.Run(async () =>
    {
        Save(Photos);
        DriveSettingsFile.Save(DriveSettingsFile.Load() with { Theme = AppTheme.Dark });
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var photos = drives.All[0];
        await photos.StartAsync();
        await host.UntilAsync(Answers(photos));
        var before = photos.Latest!.Status!.ProcessId;

        var full = Directory.CreateDirectory(Path.Combine(_folder, "full")).FullName;
        File.WriteAllText(Path.Combine(full, "mine.txt"), "mine");
        async Task RefusedAsync(SavedDrive drive, string why)
        {
            var (none, problem) = await drives.AddDriveAsync(drive);
            Assert.Null(none);
            Assert.Contains(why, problem);
        }

        await RefusedAsync(Work with { DriveName = "photos" }, "a drive named 'photos' already");
        await RefusedAsync(Work with { SyncRoot = Path.Combine(Photos.SyncRoot!, "inside") }, "Photos");
        await RefusedAsync(Work with { Remote = "nas:" }, "Photos");
        await RefusedAsync(Work with { SyncRoot = full }, "empty");
        Assert.Equal([Photos], DriveSettingsFile.Load().Drives);
        Assert.Single(drives.All);

        // One at a time; the second is there by then, so it is refused all the same.
        // What was known of the folder, as another remote's drive, is forgotten:
        // its service comes as far as missing rclone.
        var music = new SavedDrive(Path.Combine(_folder, "new"), "Music", "nas:music");
        SqliteMetadataStore.Open(SyncStatePaths.DatabasePath(music.SyncRoot!), isDrive: false, "box:");
        var adding = drives.AddDriveAsync(music);
        var (again, busy) = await drives.AddDriveAsync(music);
        var (added, none) = await adding;
        Assert.Null(none);
        Assert.Null(again);
        Assert.NotNull(busy);
        Assert.NotNull(added?.Latest);
        Assert.Same(drives.All[1], added);
        Assert.Equal([Photos, music], DriveSettingsFile.Load().Drives);
        Assert.Equal(AppTheme.Dark, DriveSettingsFile.Load().Theme);
        await host.UntilAsync(() => Answers(photos, added)() && added.Latest!.Status!.Rclone?.State == "NotFound");
        Assert.Equal(before, photos.Latest!.Status!.ProcessId);
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// A removed drive is stopped and out of the settings, with what was
    /// known of its files; those stay, and so does every other drive. The
    /// next one takes the first one's place. If it can't be removed, it goes on.
    /// </summary>
    [Fact]
    public void ARemovedDrive_LeavesItsFolder_AndTheOthersGoOn() => OneThread.Run(async () =>
    {
        var inner = new SavedDrive(Path.Combine(Photos.SyncRoot!, "inner"), "Inner", "nas:inner");
        Save(Photos, Work, inner, new SavedDrive(Photos.SyncRoot, "Twin", "nas:twin"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Photos.SyncRoot!).FullName, "mine.txt"), "mine");
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var (photos, work, twin) = (drives.All[0], drives.All[1], drives.All[3]);
        await drives.StartAllAsync();
        await host.UntilAsync(Answers(photos, work));
        var (before, still) = (photos.Latest!.Status!.ProcessId, work.Latest!.Status!.ProcessId);

        // Others are in its folder, and would run there next, on what is left in it.
        var elsewhere = Photos with { SyncRoot = Path.Combine(_folder, "new") };
        Assert.Contains("the drive 'Inner' shares this one's folder", await drives.RemoveDriveAsync(photos));
        Assert.Contains("the drive 'Inner' shares this one's folder", await drives.SaveDriveAsync(photos, elsewhere));
        Assert.Null(await drives.RemoveDriveAsync(drives.All[2])); // it keeps no other from running
        Assert.Contains("the drive 'Twin' shares this one's folder", await drives.RemoveDriveAsync(photos));
        Assert.Equal(before, await ServiceOfAsync(Photos));

        // That one can be removed: what is there is not its own.
        Assert.Null(await drives.RemoveDriveAsync(twin));
        Assert.Equal([Photos, Work], DriveSettingsFile.Load().Drives);
        Assert.Equal(before, await ServiceOfAsync(Photos));
        Assert.True(File.Exists(SyncStatePaths.DatabasePath(Photos.SyncRoot!)));

        // The settings can't be written: it goes on.
        using (File.Open(DriveSettingsFile.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Contains("could not be saved", await drives.RemoveDriveAsync(photos));
            await host.UntilAsync(Answers(photos));
            Assert.NotNull(await drives.SaveDriveAsync(photos, elsewhere));
        }

        await host.UntilAsync(Answers(photos));
        Assert.Equal([photos, work], drives.All);
        Assert.NotNull(await ServiceOfAsync(Photos));

        Assert.Null(await drives.RemoveDriveAsync(photos));
        Assert.Equal([Work], DriveSettingsFile.Load().Drives);
        Assert.Same(work, Assert.Single(drives.All));
        Assert.False(ServiceControl.IsRunning(Photos.SyncRoot!));
        Assert.False(File.Exists(SyncStatePaths.DatabasePath(Photos.SyncRoot!)));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(Photos.SyncRoot!, "mine.txt")));
        Assert.Equal(still, await ServiceOfAsync(Work));

        // The last one too: then there is one to set up.
        Assert.Contains("no longer", await drives.RemoveDriveAsync(photos));
        Assert.Null(await drives.RemoveDriveAsync(work));
        Assert.False(Assert.Single(drives.All).Settings.HasRemote);
        Assert.False(ServiceControl.IsRunning(Work.SyncRoot!));
        Assert.Empty(host.Problems);
    });

    /// <summary>
    /// The folder of a removed drive is an ordinary one: what was only online
    /// is gone from it, as nothing could open or delete it any more, and what
    /// was downloaded stays.
    /// </summary>
    [SkippableFact]
    public void ARemovedDrivesFolder_IsAnOrdinaryOne()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
        OneThread.Run(RemoveARegisteredDriveAsync);
    }

    private async Task RemoveARegisteredDriveAsync()
    {
        var folder = Photos.SyncRoot!;
        try
        {
            // First: in a drive that was never listed, Windows makes no file while no service is connected (0x801F0005).
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "mine.txt"), "mine");
            var registered = new SyncRootRegistrar().Register(folder, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(registered.Success, registered.Message);
            Placeholders.Create(folder, new RcloneItemMetadata("online.txt", "online.txt", 5, DateTimeOffset.UtcNow, IsDirectory: false));
            Save(Photos, Work);
            var host = new DriveHost();
            using var drives = await DrivesAsync(host);

            Assert.Null(await drives.RemoveDriveAsync(drives.All[0]));
            Assert.Equal([Work], DriveSettingsFile.Load().Drives);
            Assert.False(SyncRootRegistrar.IsRegistered(folder));
            Assert.Equal(["mine.txt"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "mine.txt")));
        }
        finally
        {
            new SyncRootRegistrar().Unregister(folder);
        }
    }

    /// <summary>
    /// One on a disk that is not there can be removed: the disk may never come
    /// back. If it does, its folder is this drive's still, so what is known of
    /// it is kept.
    /// </summary>
    [Fact]
    public void ADriveOnADiskThatIsNotThere_CanBeRemoved() => OneThread.Run(async () =>
    {
        var away = new SavedDrive(Path.Combine(Disks.Missing, Guid.NewGuid().ToString("N")), "Away", "nas:away");
        var database = SyncStatePaths.DatabasePath(away.SyncRoot!);
        try
        {
            SqliteMetadataStore.Open(database, isDrive: false, away.Remote!);
            Save(away, Work);
            var host = new DriveHost();
            using var drives = await DrivesAsync(host);

            Assert.Null(await drives.RemoveDriveAsync(drives.All[0]));
            Assert.Equal([Work], DriveSettingsFile.Load().Drives);
            Assert.Equal(["Work"], drives.All.Select(drive => drive.Name));
            Assert.True(File.Exists(database));
        }
        finally
        {
            DriveTraces.Delete(away.SyncRoot!);
        }
    });

    /// <summary>The process that syncs the folder now, or null.</summary>
    /// <summary>
    /// "Sync now" can be cancelled, which ends it in the service and is no
    /// problem to tell. One that fails is told. Of an offline drive it first
    /// has the server tried again, and then the folders looked at.
    /// </summary>
    [Fact]
    public void ASyncNow_CanBeCancelled_AndGoesOnOnceTheServerIsBack() => OneThread.Run(async () =>
    {
        Save(Photos);
        await using var service = new StandInService(Photos.SyncRoot!);
        var host = new DriveHost();
        using var drives = await DrivesAsync(host);
        var drive = drives.All[0];
        await host.UntilAsync(() => drive.Latest is { CanSyncNow: true });

        var sync = drive.SyncNowAsync();
        Assert.True(drive.Checking);
        var asked = await service.Checks.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        await drive.SyncNowAsync(); // one at a time: the second does nothing
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var told = asked.Left.Register(cancelled.SetResult);
        drive.CancelSyncNow();
        await sync.WaitAsync(TimeSpan.FromSeconds(60));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(drive.Checking);
        Assert.Empty(host.Problems);
        drive.CancelSyncNow(); // none is under way

        sync = drive.SyncNowAsync();
        asked = await service.Checks.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        asked.Done.SetException(new IOException("No such folder."));
        await sync.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("Photos: OpenCfDrive could not finish checking the server. The log may say why.", Assert.Single(host.Problems));

        service.Now(ServiceState.Offline);
        await host.UntilAsync(() => drive.Latest?.Status?.State == ServiceState.Offline);
        sync = drive.SyncNowAsync();
        asked = await service.Checks.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        asked.Done.SetResult();
        service.Now(ServiceState.Syncing);
        asked = await service.Checks.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(drive.Checking);
        asked.Done.SetResult();
        await sync.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(drive.Checking);
        Assert.Single(host.Problems);
    });

    /// <summary>What the app sees of a drive's service, with a "sync now" that a test answers.</summary>
    private sealed class StandInService : IAsyncDisposable
    {
        private readonly ServiceControlServer _server;
        private readonly ManualResetEventSlim _over = new();
        private readonly Thread _owner;
        private ServiceState _state = ServiceState.Syncing;
        private long _revision = 1;

        public StandInService(string root)
        {
            // It runs for as long as a thread of its own has the mutex.
            var runs = new ManualResetEventSlim();
            _owner = new Thread(() =>
            {
                using var mutex = new Mutex(initiallyOwned: true, ServiceControl.InstanceMutexName(root));
                runs.Set();
                _over.Wait();
                mutex.ReleaseMutex();
            });
            _owner.Start();
            runs.Wait();
            _server = new ServiceControlServer(
                ServiceControl.PipeName(root),
                () => new ServiceStatus(
                    Environment.ProcessId, DateTimeOffset.UtcNow, "1.0.0", root, "nas:photos", "", _state, "", Registered: true, Connected: true,
                    ItemsTracked: 0, BytesDownloaded: 0, LogPath: "", RecentActivity: [], Activity: SyncActivity.None, Revision: Interlocked.Read(ref _revision)),
                () => { },
                checkNow: left =>
                {
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Checks.Writer.TryWrite((left, done));
                    return done.Task;
                },
                pulse: () => new ServicePulse(Environment.ProcessId, Interlocked.Read(ref _revision), _state, "", SyncActivity.None, 0));
            _server.Start();
        }

        /// <summary>Those asked for: cancelled when the app leaves, over when the test says so.</summary>
        public System.Threading.Channels.Channel<(CancellationToken Left, TaskCompletionSource Done)> Checks { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<(CancellationToken, TaskCompletionSource)>();

        public void Now(ServiceState state)
        {
            _state = state;
            Interlocked.Increment(ref _revision);
            _server.NotifyChanged();
        }

        public async ValueTask DisposeAsync()
        {
            await _server.DisposeAsync();
            _over.Set();
            _owner.Join();
        }
    }

    private static async Task<int?> ServiceOfAsync(SavedDrive drive) => (await ServiceControl.GetStatusAsync(drive.SyncRoot!, TimeSpan.FromSeconds(10)))?.ProcessId;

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
