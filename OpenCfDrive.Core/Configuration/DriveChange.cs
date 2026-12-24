using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.Configuration;

/// <summary>What a folder's state database says: the remote it belongs to and how many items it tracks.</summary>
public sealed record DriveState(string? Remote, int Items);

/// <summary>
/// What saving a new drive folder or remote involves, or why it is refused.
/// A drive folder belongs to one remote: its placeholders and state describe
/// that remote's files. Pointing it at another remote would make those look
/// deleted on the server (and remove them locally), and make the downloaded
/// ones look like new local files (and upload them). So a new folder or a new
/// remote needs a folder that is empty, and starts with a new state: an old
/// one would delete the files that stayed there and are no longer on the
/// server, and send deletes from back then. Only a folder that is this remote's
/// drive now goes on with its state: the settings named another remote for it,
/// or were lost.
/// </summary>
public sealed record DriveChange(
    bool Allowed,
    string? Problem,
    string NewSyncRoot,
    string NewRemote,
    string? OldSyncRootToUnregister,
    bool DiscardOldState)
{
    public bool ChangesDrive => OldSyncRootToUnregister is not null || DiscardOldState;

    /// <param name="currentSyncRoot">The drive folder now, or null while no remote is chosen: there is no drive then to move.</param>
    /// <param name="isSyncRoot">Whether a folder is a registered drive (see SyncRootRegistrar.IsSyncRoot).</param>
    /// <param name="stateOf">A folder's state database, or null if it has none.</param>
    public static DriveChange Check(
        string? currentSyncRoot,
        string currentRemote,
        string newSyncRoot,
        string newRemote,
        Func<string, bool> isSyncRoot,
        Func<string, DriveState?> stateOf)
    {
        var oldRoot = currentSyncRoot is null ? null : Normalize(currentSyncRoot);
        var root = Normalize(newSyncRoot);
        var remote = SyncStatePaths.NormalizeRemote(newRemote);
        var sameRoot = string.Equals(oldRoot, root, StringComparison.OrdinalIgnoreCase);
        var sameRemote = string.Equals(SyncStatePaths.NormalizeRemote(currentRemote), remote, StringComparison.Ordinal);

        if (sameRoot && sameRemote)
        {
            return new DriveChange(true, null, root, remote, null, false);
        }

        DriveChange Refused(string problem) => new(false, problem, root, remote, null, false);

        // A folder on a disk that is not there would count as new, though it
        // may be full: another remote's drive on a disk that was unplugged.
        if (!IsDiskThere(root))
        {
            return Refused($"The disk of '{root}' is not there. Plug it in first, or choose another folder.");
        }

        // Windows allows no drive inside another one, be it ours or another
        // client's, also where the folder was a drive of its own once and still
        // has its state. A registered folder without a state is a drive whose
        // state was lost: what is in it can't be told.
        var state = stateOf(root);
        var above = Path.GetDirectoryName(root);
        while (above is not null && !Directory.Exists(above))
        {
            above = Path.GetDirectoryName(above);
        }

        if ((above is not null && isSyncRoot(above)) || (isSyncRoot(root) && state is null))
        {
            return Refused($"'{root}' is part of a folder that is synced already: a drive, OneDrive or another client's. Choose a new or empty folder outside it.");
        }

        var thisRemotesDrive = state is not null && string.Equals(state.Remote, remote, StringComparison.Ordinal) &&
                               (sameRoot || isSyncRoot(root));

        // A registered drive is not listed (that would ask its provider to fill
        // it): it is empty when its state tracks nothing, so it holds no
        // placeholders either.
        var empty = !Directory.Exists(root) ||
                    (isSyncRoot(root)
                        ? state!.Items == 0
                        : !Directory.EnumerateFileSystemEntries(root).Any());

        if (!empty && !thisRemotesDrive)
        {
            var problem = sameRoot
                ? $"To use another remote, choose a new, empty drive folder. '{root}' is already the drive " +
                  $"for {state?.Remote ?? SyncStatePaths.NormalizeRemote(currentRemote)}."
                : $"'{root}' is not empty. Choose a new or empty folder for the drive.";
            return Refused(problem);
        }

        return new DriveChange(
            true,
            null,
            root,
            remote,
            sameRoot ? null : oldRoot,
            DiscardOldState: state is not null && !thisRemotesDrive);
    }

    /// <summary>Whether the folder's disk is there; the folder itself may not be.</summary>
    public static bool IsDiskThere(string folder) => Path.GetPathRoot(folder) is not { } disk || Directory.Exists(disk);

    /// <summary>
    /// A folder's state database, or null if it has none. One that cannot be
    /// read is no remote's, and the drive counts as holding something.
    /// </summary>
    public static DriveState? StateOf(string syncRoot) => StateIn(SyncStatePaths.DatabasePath(syncRoot));

    internal static DriveState? StateIn(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var store = new SqliteMetadataStore(path);
            return new DriveState(store.Remote, store.Count());
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return new DriveState(null, Items: 1);
        }
    }

    /// <summary>For the app: the real checks against this machine.</summary>
    public static DriveChange Check(string? currentSyncRoot, string currentRemote, string newSyncRoot, string newRemote) =>
        Check(currentSyncRoot, currentRemote, newSyncRoot, newRemote, SyncRootRegistrar.IsSyncRoot, StateOf);

    private static string Normalize(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
}
