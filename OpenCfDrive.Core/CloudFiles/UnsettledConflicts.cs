namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The conflicts the user has not settled yet, for the app: the conflict
/// copies on this PC, which are told by their name
/// (<see cref="ConflictCopies"/>), whichever PC made them. One counts until
/// it is renamed or deleted, as Nextcloud's client counts them
/// (SyncEngine::conflictRecordMaintenance) and as Explorer marks them
/// (<see cref="ItemStates"/>).
/// </summary>
internal sealed class UnsettledConflicts
{
    private readonly object _gate = new();
    private readonly HashSet<string> _copies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A file or folder on the drive: kept in mind if it is a conflict copy, else ignored.</summary>
    public void Found(string localPath)
    {
        if (ConflictCopies.IsConflictCopy(Path.GetFileName(localPath)))
        {
            lock (_gate)
            {
                _copies.Add(localPath);
            }
        }
    }

    /// <summary>How many there are; one renamed or deleted since is not counted.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                ForgetSettled();
                return _copies.Count;
            }
        }
    }

    /// <summary>Their local paths, in order: at most <paramref name="most"/>.</summary>
    public IReadOnlyList<string> List(int most)
    {
        lock (_gate)
        {
            ForgetSettled();
            return _copies.Order(StringComparer.OrdinalIgnoreCase).Take(most).ToList();
        }
    }

    /// <summary>Must be called under <see cref="_gate"/>.</summary>
    private void ForgetSettled() => _copies.RemoveWhere(path => !File.Exists(path) && !Directory.Exists(path));
}
