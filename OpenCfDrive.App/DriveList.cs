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
    private bool _saving;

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
    public void Read()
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
        var changed = false;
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
        }

        if (Problem is not null && before is null)
        {
            host.Warn(null, "OpenCfDrive: Settings problem", Problem);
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

    /// <summary>What saving the drive with these settings involves, or why it is refused.</summary>
    public static DriveChange Check(IDrive drive, IEnumerable<IDrive> drives, SavedDrive saved)
    {
        // The folder and remote of a drive are its own; for them, the other settings don't matter.
        var after = DriveSettingsFile.Resolve(new DriveSettings { Drives = [saved] });
        var others = drives.Where(other => other != drive).Select(other => other.Settings).ToList();

        // It is not in the way of a later one that shares its files: that one is, and is not run.
        var moves = drive.Settings is var before &&
                    (!SameFolder(before.SyncRoot.Value, after.SyncRoot.Value) || !before.HasRemote || before.Remote.Value != after.Remote.Value);
        var apartFrom = moves ? others : drives.TakeWhile(other => other != drive).Select(other => other.Settings);
        var refused =
            drive.Latest is null ? "OpenCfDrive is still looking at the drive. Try again in a moment."
            : DriveOverlap.Find(after, apartFrom) is { } overlap ? overlap
            : others.Exists(other => string.Equals(other.DisplayName, after.DisplayName, StringComparison.CurrentCultureIgnoreCase))
                ? $"There is a drive named '{after.DisplayName}' already. Choose another name."
            : null;
        return refused is null
            ? DriveChange.Check(
                drive.Latest!.DriveFolder,
                drive.Settings.HasRemote ? drive.Settings.Remote.Value : drive.Latest.Remote,
                after.SyncRoot.Value,
                after.Remote.Value)
            : new DriveChange(false, refused, after.SyncRoot.Value, after.Remote.Value, null, false);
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
            return Problem ?? "This drive is no longer in the settings.";
        }

        // One at a time: they are compared as they are now, not as they become.
        if (_saving)
        {
            return "Another drive is being saved; try again in a moment.";
        }

        var change = Check(drive, _drives, saved);
        if (!change.Allowed)
        {
            return change.Problem;
        }

        _saving = true;
        try
        {
            return await drive.RunAsync("Applying the settings", () => CarryOutAsync(drive, saved, change));
        }
        finally
        {
            _saving = false;
        }
    }

    private async Task<string?> CarryOutAsync(Drive drive, SavedDrive saved, DriveChange change)
    {
        var before = drive.Entry;
        var after = before with { Saved = saved, Settings = DriveSettingsFile.Resolve(Saved with { Drives = [saved] }), Overlap = null, FolderTaken = false };
        var restart = !SameFolder(before.Folder, after.Folder) ||
                      before.Settings.Remote.Value != after.Settings.Remote.Value ||
                      // The service gives the drive its name as it starts.
                      before.Settings.DisplayName != after.Settings.DisplayName;

        // The new folder's too: after the settings were lost, its drive may
        // still run. Not what runs in another drive's folder.
        foreach (var folder in restart ? new[] { before.FolderTaken ? null : before.Folder, after.Folder } : [])
        {
            if (folder is not null && await SyncService.StopAsync(folder) is { } notStopped)
            {
                return notStopped;
            }
        }

        // First, while nothing else has changed yet: the state of a folder
        // that held another remote's drive no longer applies. It starts
        // with a new one, as the service takes a missing one for lost.
        if (change.DiscardOldState)
        {
            var database = SyncStatePaths.DatabasePath(after.Folder);
            SqliteMetadataStore.Delete(database);
            new SqliteMetadataStore(database).Initialize();
        }

        // One on a disk that is not there stays a drive: the files in it
        // that are only online can't be removed now. A folder that was
        // deleted leaves nothing behind: made again, it would be this
        // drive still, and send the deletes from back then.
        var gone = change.OldSyncRootToUnregister is { } moved && DriveChange.IsDiskThere(moved) ? moved : null;
        if (gone is not null && SyncRootRegistrar.IsRegistered(gone))
        {
            var result = await Task.Run(() => new SyncRootRegistrar().Unregister(gone));
            if (!result.Success)
            {
                return $"The old drive folder could not be unregistered: {result.Message}";
            }
        }

        // As the file is now, and nothing else runs until it is written.
        Read();
        if (Problem is not null || !_drives.Contains(drive))
        {
            return Problem ?? "This drive is no longer in the settings.";
        }

        var drives = Saved.Drives.ToList();
        drives[_drives.IndexOf(drive)] = saved;
        DriveSettingsFile.Save(Saved with { Drives = drives });
        drive.Entry = after;
        Read();

        // Last, when nothing needs it any more. Left there it does no harm:
        // a folder that is no drive any more starts with a new one.
        string? leftOver = null;
        if (gone is not null)
        {
            try
            {
                SqliteMetadataStore.Delete(SyncStatePaths.DatabasePath(gone));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftOver = $"The drive moved, but the old folder's database could not be deleted; it is not used any more. {ex.Message}";
            }
        }

        return (restart && drive.Entry.MayRun ? await drive.StartServiceAsync() : null) ?? leftOver;
    }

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
        return Drive.RunAsync(drives, _rclone, what, async () =>
        {
            var ran = drives.Where(drive => drive.IsRunning).ToList();
            var problem = await TogetherAsync(ran, drive => drive.StopServiceAsync()) ?? Attempt();
            if (problem is not null)
            {
                return await StartTogetherAsync(ran) is { } notStarted ? $"{problem}\n{notStarted}" : problem;
            }

            return startAgain ? await StartTogetherAsync(_drives.Where(drive => drive.Entry.MayRun)) : null;
        });

        string? Attempt()
        {
            try
            {
                return then();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
                            (!drive.IsRunning || drive.Latest?.Status?.Rclone?.State is "NotFound" or "Failed"))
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
