namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The files and folders one run sends, and when Explorer is told to look at
/// them again (seen on Windows 11):
/// - Each item, once it is done. In a window opened from the drive's entry in
///   the navigation pane, a file kept its arrows after its upload until a
///   refresh: there, marking it in sync changes nothing Explorer sees. (A
///   window opened by the folder's path does see it.)
/// - The folder it is in, once the last of its items is done. Explorer shows a
///   folder as syncing while an item directly in it is not in sync, and
///   marking that item raises no change of the folder. Once per folder, not
///   per item: until then it really is syncing, and a folder of thousands of
///   files would be looked at thousands of times.
/// </summary>
/// <param name="tell">Told the item's or the folder's path, outside the lock.</param>
internal sealed class ItemsUnderWay(Action<string> tell)
{
    private readonly object _gate = new();

    // By folder, then by item: in how many of the run's steps it still is. A
    // file renamed and then uploaded is in two, and is done after the second.
    private readonly Dictionary<string, Dictionary<string, int>> _left = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A step of the run sends this file or folder.</summary>
    public void Add(string localPath)
    {
        if (Path.GetDirectoryName(localPath) is not { } folder)
        {
            return;
        }

        lock (_gate)
        {
            if (!_left.TryGetValue(folder, out var items))
            {
                _left[folder] = items = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }

            items[localPath] = items.GetValueOrDefault(localPath) + 1;
        }
    }

    /// <summary>
    /// The step is done, the item sent or failed. Nothing is told of one that
    /// was not added: it had nothing to send. True for the last item of its
    /// folder.
    /// </summary>
    public bool Done(string localPath)
    {
        if (Path.GetDirectoryName(localPath) is not { } folder)
        {
            return false;
        }

        bool last;
        lock (_gate)
        {
            if (!_left.TryGetValue(folder, out var items) || !items.TryGetValue(localPath, out var steps))
            {
                return false;
            }

            if (steps > 1)
            {
                items[localPath] = steps - 1;
                return false;
            }

            items.Remove(localPath);
            last = items.Count == 0;
            if (last)
            {
                _left.Remove(folder);
            }
        }

        tell(localPath);
        if (last)
        {
            tell(folder);
        }

        return last;
    }
}
