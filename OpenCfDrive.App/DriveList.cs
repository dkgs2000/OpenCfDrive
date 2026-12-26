using System.Net.Http;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>One drive as the settings have it.</summary>
/// <param name="SettingsProblem">Why the settings file can't be read now; the rest is what it said before.</param>
/// <param name="Overlap">Why it is not run: it shares files with a drive before it (see <see cref="DriveOverlap"/>).</param>
/// <param name="FolderTaken">Its folder is that of a drive before it: the service that runs there is that drive's.</param>
internal sealed record DriveEntry(
    SavedDrive Saved, EffectiveSettings Settings, string? SettingsProblem = null, string? Overlap = null, bool FolderTaken = false)
{
    public string Folder => Settings.SyncRoot.Value;

    public bool MayRun => SettingsProblem is null && Overlap is null && Settings.HasRemote;
}

/// <summary>
/// The drives in the settings file, each run on its own (<see cref="Drive"/>),
/// and the settings they share. The file is read again before each change, and
/// only what was changed is written: it may have been edited by hand.
/// All of it on the UI thread.
/// </summary>
internal sealed class DriveList(IDriveHost host, SynchronizationContext ui) : IDisposable
{
    private readonly RcloneChecks _rclone = new();
    private List<Drive> _drives = [];
    private bool _changing;

    private const string NoLongerThere = "This drive is no longer in the settings.";

    /// <summary>In the order of the file. Never empty once read: without settings, one that is not set up.</summary>
    public IReadOnlyList<Drive> All => _drives;

    /// <summary>What the file said when it could last be read.</summary>
    public DriveSettings Saved { get; private set; } = new();

    /// <summary>Why the settings file can't be read, for the user; null when it can.</summary>
    public string? Problem { get; private set; }

    /// <summary>What a notification calls the drive: with only one, that is the app.</summary>
    public string Called(Drive drive) => _drives.Count > 1 ? drive.Name : SyncRootRegistrar.ProviderName;

    public void Dispose()
    {
        foreach (var drive in _drives)
        {
            drive.Dispose();
        }
    }

    // --- what is known of them ---------------------------------------------------

    /// <summary>
    /// Reads the settings. A drive is its folder: one whose folder is still
    /// there goes on as it is. While the file can't be read, the drives known
    /// stay, and nothing is started or saved.
    /// </summary>
    /// <param name="isSaved">A drive was given the settings just saved, so its entry does not tell that they changed.</param>
    public void Read(bool isSaved = false)
    {
        var before = Problem;
        List<DriveEntry> entries;
        try
        {
            Saved = DriveSettingsFile.Load();
            Problem = null;
            entries = EntriesOf(Saved);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Problem = ex.Message;
            entries = (_drives.Count > 0 ? _drives.Select(drive => drive.Entry) : EntriesOf(new DriveSettings()))
                .Select(entry => entry with { SettingsProblem = Problem })
                .ToList();
        }

        var known = _drives.ToList();
        var changed = isSaved;
        var drives = new List<Drive>();
        foreach (var entry in entries)
        {
            var drive = known.Find(d => SameFolder(d.Entry.Folder, entry.Folder));
            changed |= drive is null || drive.Entry != entry;
            if (drive is null)
            {
                drive = new Drive(host, ui, entry, _rclone);
            }
            else
            {
                known.Remove(drive);
                drive.Entry = entry;
            }

            drives.Add(drive);
        }

        changed |= !drives.SequenceEqual(_drives);
        _drives = drives;
        foreach (var gone in known)
        {
            gone.Dispose();
        }

        if (changed)
        {
            host.DrivesChanged();

            // Edited by hand: one that shares files with another now must not go on beside it.
            foreach (var drive in _drives.Where(drive => drive is { Busy: false, IsRunning: true, Entry.Overlap: not null }))
            {
                _ = drive.StopAsync();
            }

            // Nor one that is not in it any more: nobody would see it, or that its remote has a drive.
            foreach (var gone in known)
            {
                _ = StopGoneAsync(gone);
            }
        }

        if (Problem is not null && before is null)
        {
            host.Warn(null, "OpenCfDrive: Settings problem", Problem);
        }
    }

    private async Task StopGoneAsync(Drive gone)
    {
        if (await gone.StopServiceAsync() is { } problem)
        {
            host.Warn(null, $"{gone.Name} is not in the settings, but still runs", problem);
        }
    }

    private static List<DriveEntry> EntriesOf(DriveSettings saved)
    {
        var settings = DriveSettingsFile.ResolveDrives(saved);
        return settings
            .Select((drive, i) => new DriveEntry(
                saved.Drives[i],
                drive,
                Overlap: DriveOverlap.Find(drive, settings.Take(i)),
                FolderTaken: settings.Take(i).Any(other => SameFolder(other.SyncRoot.Value, drive.SyncRoot.Value))))
            .ToList();
    }

    private static bool SameFolder(string one, string other) => SyncStatePaths.NameOf(one) == SyncStatePaths.NameOf(other);

    /// <summary>Reads the settings and looks at every drive, side by side: one whose service is slow to answer keeps no other waiting.</summary>
    /// <param name="anew">Asks rclone too, however lately it answered.</param>
    public Task RefreshAsync(bool anew = false)
    {
        Read();
        if (anew)
        {
            _rclone.Forget();
        }

        return Task.WhenAll(_drives.Select(drive => drive.RefreshAsync(anew)));
    }

    /// <summary>Starts each drive that can run and does not, side by side; the user is told of one that does not start.</summary>
    public Task StartAllAsync() =>
        Task.WhenAll(_drives.Where(drive => drive.Entry.MayRun && !drive.IsRunning).Select(drive => drive.StartAsync()));

    // --- changing the settings -----------------------------------------------------

    /// <summary>What adding a drive with these settings involves, or why it is refused.</summary>
    public static DriveChange Check(IEnumerable<IDrive> drives, SavedDrive added)
    {
        var after = DriveSettingsFile.Resolve(new DriveSettings { Drives = [added] });
        var others = Taken(drives);
        var refused = after.FromEnvironment.Count > 0
            ? FixedByEnvironment(after)
            : DriveOverlap.Find(after, others) ?? NameTaken(after, others);
        return refused is null
            ? DriveChange.Check(null, "", after.SyncRoot.Value, after.Remote.Value)
            : Refused(after, refused);
    }

    /// <summary>
    /// What the drives have. One whose remote was changed by hand in the file
    /// still syncs with the one before, until it is restarted: it has both.
    /// </summary>
    private static List<EffectiveSettings> Taken(IEnumerable<IDrive> drives) =>
        drives.SelectMany(drive =>
            drive.Latest?.Status is { State: not (ServiceState.Failed or ServiceState.Unavailable), Remote: { Length: > 0 } remote } && remote != drive.Settings.Remote.Value
                ? new[] { drive.Settings, drive.Settings with { Remote = new EffectiveSetting(remote, SettingSource.SettingsFile, "") } }
                : [drive.Settings]).ToList();

    private static DriveChange Refused(EffectiveSettings after, string why) => new(false, why, after.SyncRoot.Value, after.Remote.Value, null, false);

    private static string? NameTaken(EffectiveSettings drive, List<EffectiveSettings> others) =>
        others.Exists(other => string.Equals(other.DisplayName, drive.DisplayName, StringComparison.CurrentCultureIgnoreCase))
            ? $"There is a drive named '{drive.DisplayName}' already. Choose another name."
            : null;

    /// <summary>
    /// Why a drive can't leave its folder: a later one, edited by hand, has it
    /// too, or one inside or around it, and is not run because of this one. It
    /// would run there then, and upload the files left to its own remote.
    /// </summary>
    private static string? NextInItsFolder(IDrive drive, IEnumerable<IDrive> drives) =>
        drive.Latest?.DriveFolder is not null &&
        drives.SkipWhile(d => d != drive).Skip(1).FirstOrDefault(d =>
            DriveOverlap.InFolders(d.Settings, drive.Settings) &&
            DriveOverlap.Find(d.Settings, drives.TakeWhile(o => o != d).Where(o => o != drive).Select(o => o.Settings)) is null) is { } next
            ? $"In the settings, the drive '{next.Name}' shares this one's folder: it has '{next.Settings.SyncRoot.Value}'. " +
              "Remove that drive first, or give it another folder."
            : null;

    private static string FixedByEnvironment(EffectiveSettings drive) =>
        $"{string.Join(", ", drive.FromEnvironment)} in your environment sets the only drive there is.";

    /// <summary>What saving the drive with these settings involves, or why it is refused.</summary>
    public static DriveChange Check(IDrive drive, IEnumerable<IDrive> drives, SavedDrive saved)
    {
        // The folder and remote of a drive are its own; for them, the other settings don't matter.
        var after = DriveSettingsFile.Resolve(new DriveSettings { Drives = [saved] });
        var others = Taken(drives.Where(other => other != drive));

        // It is not in the way of a later one that shares its files: that one is, and is not run.
        var moves = drive.Settings is var before &&
                    (!SameFolder(before.SyncRoot.Value, after.SyncRoot.Value) || !before.HasRemote || before.Remote.Value != after.Remote.Value);
        var apartFrom = moves ? others : drives.TakeWhile(other => other != drive).Select(other => other.Settings);
        var refused =
            drive.Latest is null
                ? "OpenCfDrive is still looking at the drive. Try again in a moment."
                : DriveOverlap.Find(after, apartFrom) ?? NameTaken(after, others) ??
                  (SameFolder(before.SyncRoot.Value, after.SyncRoot.Value) ? null : NextInItsFolder(drive, drives));
        return refused is null
            ? DriveChange.Check(
                drive.Latest!.DriveFolder,
                drive.Settings.HasRemote ? drive.Settings.Remote.Value : drive.Latest.Remote,
                after.SyncRoot.Value,
                after.Remote.Value)
            : Refused(after, refused);
    }

    /// <summary>
    /// Saves one drive's settings and carries them out: a moved drive is
    /// unregistered from its old folder (left as an ordinary folder, and what
    /// was known about its files is deleted), and its service starts with
    /// them. No other drive is touched. Returns why it could not, or null.
    /// </summary>
    public async Task<string?> SaveDriveAsync(Drive drive, SavedDrive saved)
    {
        Read();
        if (Problem is not null || !_drives.Contains(drive))
        {
            return Problem ?? NoLongerThere;
        }

        return await AloneAsync(async () =>
        {
            var change = Check(drive, _drives, saved);
            return change.Allowed
                ? await drive.RunAsync("Applying the settings", () => CarryOutAsync(drive, saved, change))
                : change.Problem;
        });
    }

    /// <summary>
    /// One change of the drives at a time: each is checked against the others
    /// as they are now, not as another change leaves them, and none starts
    /// while all are stopped for something. Returns why it could not, or null.
    /// </summary>
    private async Task<string?> AloneAsync(Func<Task<string?>> change)
    {
        if (_changing)
        {
            return Drive.BusyWithSomethingElse;
        }

        _changing = true;
        try
        {
            return await change();
        }
        catch (Exception ex) when (Drive.IsForTheUser(ex))
        {
            return ex.Message;
        }
        finally
        {
            _changing = false;
        }
    }

    private async Task<string?> CarryOutAsync(Drive drive, SavedDrive saved, DriveChange change)
    {
        var (before, ran) = (drive.Entry, drive.IsRunning);
        var after = before with { Saved = saved, Settings = DriveSettingsFile.Resolve(Saved with { Drives = [saved] }), Overlap = null, FolderTaken = false };
        var restart = !SameFolder(before.Folder, after.Folder) ||
                      before.Settings.Remote.Value != after.Settings.Remote.Value ||
                      // The service gives the drive its name as it starts.
                      before.Settings.DisplayName != after.Settings.DisplayName;

        // The new folder's too: after the settings were lost, its drive may
        // still run. Not what runs in another drive's folder.
        string?[] stop = restart ? [before.FolderTaken ? null : before.Folder, after.Folder] : [];
        var gone = change.OldSyncRootToUnregister;
        string? problem = null, left = null;
        try
        {
            foreach (var folder in stop)
            {
                problem ??= folder is null ? null : await SyncService.StopAsync(folder);
            }

            if (problem is null)
            {
                // First, while nothing else has changed yet.
                StartAnew(change);
                (problem, left) = await UnregisterAsync(gone, Moved);
            }

            if (problem is null)
            {
                // As the file is now, and nothing else runs until it is written.
                Read();
                problem = Problem ?? (_drives.Contains(drive) ? null : NoLongerThere);
            }

            if (problem is null)
            {
                var drives = Saved.Drives.ToList();
                drives[_drives.IndexOf(drive)] = saved;
                DriveSettingsFile.Save(Saved with { Drives = drives });
            }
        }
        catch (Exception ex) when (Drive.IsForTheUser(ex))
        {
            problem = ex.Message;
        }

        if (problem is not null)
        {
            // It goes on as it was.
            return Both(problem, ran && _drives.Contains(drive) ? await drive.StartServiceAsync() : null);
        }

        drive.Entry = after;
        Read(isSaved: true);
        left ??= DeleteState(gone, Moved);
        return (restart && drive.Entry.MayRun ? await drive.StartServiceAsync() : null) ?? left;
    }

    private const string Moved = "The drive moved";
    private const string Removed = "The drive was removed";

    /// <summary>
    /// The state of a folder that held another remote's drive no longer
    /// applies. It starts with a new one, as the service takes a missing one
    /// for lost.
    /// </summary>
    private static void StartAnew(DriveChange change)
    {
        if (change.DiscardOldState)
        {
            var database = SyncStatePaths.DatabasePath(change.NewSyncRoot);
            SqliteMetadataStore.Delete(database);
            new SqliteMetadataStore(database).Initialize();
        }
    }

    /// <summary>
    /// The folder, if there is one, stops being a drive; the files already
    /// downloaded stay in it. Of one on a disk that is not there, only the
    /// entry in Explorer goes: Windows keeps the rest on that disk. Returns
    /// why it still is one, or, as a disk that never comes back must not keep
    /// the drive, only what is left of it.
    /// </summary>
    private static async Task<(string? Problem, string? Left)> UnregisterAsync(string? folder, string done)
    {
        if (folder is null || !SyncRootRegistrar.IsRegistered(folder))
        {
            return (null, null);
        }

        string why;
        try
        {
            var result = await Task.Run(() => new SyncRootRegistrar().Unregister(folder));
            if (result.Success)
            {
                return (null, null);
            }

            why = result.Message;
        }
        catch (Exception ex) when (Drive.IsForTheUser(ex))
        {
            why = ex.Message;
        }

        return DriveChange.IsDiskThere(folder)
            ? ($"'{folder}' could not be unregistered: {why}", null)
            : (null, $"{done}, but '{folder}' could not be unregistered: {why}");
    }

    /// <summary>
    /// Deletes what was known of a folder, if there is one, that is no drive
    /// any more (see <see cref="UnregisterAsync"/>): made again, it would be
    /// this drive still, and send the deletes from back then. Last, when
    /// nothing needs it. Left there it does no harm: a new drive in the folder
    /// starts with a new one. On a disk that is not there the folder is this
    /// drive still, to go on with. Returns why it is left, or null.
    /// </summary>
    private static string? DeleteState(string? folder, string done)
    {
        try
        {
            if (folder is not null && DriveChange.IsDiskThere(folder))
            {
                SqliteMetadataStore.Delete(SyncStatePaths.DatabasePath(folder));
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{done}, but the old folder's database could not be deleted; it is not used any more. {ex.Message}";
        }
    }

    /// <summary>
    /// Adds a drive to the settings and starts it. The others go on as they
    /// are. Returns it once it is in the settings, or why it could not be
    /// added; the user is told if it does not start then.
    /// </summary>
    public async Task<(Drive? Added, string? Problem)> AddDriveAsync(SavedDrive saved)
    {
        Read();
        Drive? added = null;
        var problem = Problem ?? await AloneAsync(async () =>
        {
            var change = Check(_drives, saved);
            if (!change.Allowed)
            {
                return change.Problem;
            }

            // After the settings were lost, its drive may still run.
            if (await SyncService.StopAsync(change.NewSyncRoot) is { } notStopped)
            {
                return notStopped;
            }

            StartAnew(change);
            if (Save(settings => settings with { Drives = [.. settings.Drives, saved] }) is { } notSaved)
            {
                return notSaved;
            }

            added = _drives.Find(drive => SameFolder(drive.Entry.Folder, change.NewSyncRoot));
            return added is null ? NoLongerThere : null;
        });
        if (added is not null)
        {
            // Looked at once, there is something to show of it while it starts.
            await added.RefreshAsync();
            _ = added.StartAsync();
        }

        return (added, problem);
    }

    /// <summary>
    /// Stops a drive and takes it out of the settings; the next one is the
    /// first, if it was. Its folder stays, as an ordinary one with the files
    /// already downloaded, and what was known about them is deleted. If it
    /// could not be, it goes on. Returns what went wrong, or null.
    /// </summary>
    public async Task<string?> RemoveDriveAsync(Drive drive)
    {
        Read();
        if (Problem is not null || !_drives.Contains(drive))
        {
            return Problem ?? NoLongerThere;
        }

        if (drive.Settings.FromEnvironment.Count > 0)
        {
            return FixedByEnvironment(drive.Settings);
        }

        if (NextInItsFolder(drive, _drives) is { } shared)
        {
            return shared;
        }

        return await AloneAsync(() => drive.RunAsync("Removing", async () =>
        {
            // Null when the folder is none of its own: no remote was ever
            // chosen, or it is another drive's.
            var (folder, ran) = (drive.Latest?.DriveFolder, drive.IsRunning);
            var problem = await drive.StopServiceAsync();
            string? left = null;
            if (problem is null)
            {
                (problem, left) = await UnregisterAsync(folder, Removed);
            }

            problem ??= Save(settings => settings with { Drives = [.. settings.Drives.Where((_, i) => i != _drives.IndexOf(drive))] });
            return problem is null
                ? left ?? DeleteState(folder, Removed)
                : Both(problem, ran ? await drive.StartServiceAsync() : null);
        }));
    }

    /// <summary>Why something failed, and why what was stopped for it did not start again; once, if that is the same (settings that can't be read).</summary>
    private static string Both(string problem, string? notStarted) =>
        notStarted is null || notStarted == problem ? problem : $"{problem}\n{notStarted}";

    /// <summary>Saves settings that no running service uses. Returns why it could not, or null.</summary>
    public string? Save(Func<DriveSettings, DriveSettings> change)
    {
        Read();
        if (Problem is not null)
        {
            return Problem;
        }

        try
        {
            DriveSettingsFile.Save(change(Saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The settings could not be saved: {ex.Message}";
        }

        Read();
        return null;
    }

    /// <summary>
    /// Saves how rclone runs. That is the same for every drive, so all are
    /// stopped first and started with it. If one does not stop, nothing is
    /// changed and the others go on. Returns why it could not, or null.
    /// </summary>
    public async Task<string?> SaveRcloneAsync(Func<DriveSettings, DriveSettings> change)
    {
        Read();
        if (Problem is not null)
        {
            return Problem; // before anything stops for it
        }

        if (KeyOf(change(Saved)) == KeyOf(Saved))
        {
            return Save(change);
        }

        return await WithAllStoppedAsync("Applying the settings", () => Save(change), startAgain: true);

        static string KeyOf(DriveSettings settings) => RcloneAccess.From(DriveSettingsFile.Resolve(settings)).Key;
    }

    /// <summary>
    /// Stops every drive, then does <paramref name="then"/>, which says why it
    /// could not. When that or a stop fails, those that ran are started again.
    /// </summary>
    /// <param name="startAgain">Every drive that can run is started afterwards too.</param>
    public Task<string?> WithAllStoppedAsync(string what, Func<string?> then, bool startAgain = false)
    {
        var drives = All;
        return AloneAsync(() => Drive.RunAsync(drives, _rclone, what, async () =>
        {
            var ran = drives.Where(drive => drive.IsRunning).ToList();
            var problem = await TogetherAsync(ran, drive => drive.StopServiceAsync()) ?? Attempt();
            if (problem is not null)
            {
                return Both(problem, await StartTogetherAsync(ran));
            }

            return startAgain ? await StartTogetherAsync(_drives.Where(drive => drive.Entry.MayRun)) : null;
        }));

        string? Attempt()
        {
            try
            {
                return then();
            }
            catch (Exception ex) when (Drive.IsForTheUser(ex))
            {
                return ex.Message;
            }
        }
    }

    /// <summary>
    /// Downloads rclone from rclone.org into OpenCfDrive's own folder (it is
    /// used when none was chosen and none is on PATH), then starts the drives
    /// that were missing it. Returns why it failed, or null.
    /// </summary>
    public async Task<string?> DownloadRcloneAsync(IProgress<string> progress)
    {
        // Every drive can be used meanwhile, and one be set up.
        try
        {
            await RcloneDownloader.DownloadAsync(RcloneLocator.DownloadFolder, progress);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return $"rclone could not be downloaded: {ex.Message}";
        }

        return await StartWithoutRcloneAsync();
    }

    /// <summary>Starts the drives that have no rclone yet, now that there is one. The others go on. Returns why one did not start, or null.</summary>
    internal async Task<string?> StartWithoutRcloneAsync()
    {
        await CheckRcloneAsync();
        var waiting = _drives
            .Where(drive => drive is { Busy: false, Entry.MayRun: true, Settings.ManageRclone: true } &&
                            (!drive.IsRunning || drive.Latest is { LacksRclone: true } or { Status.Rclone.State: "Failed" }))
            .ToList();
        return await Drive.RunAsync(waiting, _rclone, "Starting", async () =>
            await TogetherAsync(waiting, drive => drive.StopServiceAsync()) ?? await StartTogetherAsync(waiting));
    }

    /// <summary>Asks rclone again, however lately it answered: what remotes it has, or why it can't be used.</summary>
    public Task CheckRcloneAsync()
    {
        _rclone.Forget();
        return RefreshAsync();
    }

    /// <summary>Starts them side by side. Each can be used again once its own start is over.</summary>
    private Task<string?> StartTogetherAsync(IEnumerable<Drive> drives) => TogetherAsync(drives, async drive =>
    {
        var problem = await drive.StartServiceAsync();
        drive.Done();
        return problem;
    });

    /// <summary>Does the same with several drives, side by side; what went wrong with which, or null.</summary>
    private async Task<string?> TogetherAsync(IEnumerable<Drive> drives, Func<Drive, Task<string?>> action)
    {
        var problems = await Task.WhenAll(drives.Select(async drive =>
            await action(drive) is { } problem ? _drives.Count > 1 ? $"{drive.Name}: {problem}" : problem : null));
        return problems.OfType<string>().ToList() is { Count: > 0 } some ? string.Join("\n", some) : null;
    }
}
