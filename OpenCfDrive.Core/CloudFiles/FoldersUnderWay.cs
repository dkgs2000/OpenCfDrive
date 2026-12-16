namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The folders one run sends something from, each with its items not done yet.
/// Explorer shows a folder as syncing while an item directly in it is not in
/// sync, and looks at it again only when told: marking the last item in sync
/// raises no change of the folder, so its arrows stayed until a refresh (seen
/// on Windows 11, with uploads that took a few seconds). It is told once per
/// folder, when the last of its items is done, not once per item: until then
/// the folder really is syncing, and a folder of thousands of files would
/// have Explorer look at it thousands of times.
/// </summary>
/// <param name="tell">Told the folder's path, outside the lock.</param>
internal sealed class FoldersUnderWay(Action<string> tell)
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
    /// The step is done, the item sent or failed. One that was not added (it
    /// had nothing to send) says nothing about its folder.
    /// </summary>
    public void Done(string localPath)
    {
        if (Path.GetDirectoryName(localPath) is not { } folder)
        {
            return;
        }

        lock (_gate)
        {
            if (!_left.TryGetValue(folder, out var items) || !items.TryGetValue(localPath, out var steps))
            {
                return;
            }

            if (steps > 1)
            {
                items[localPath] = steps - 1;
                return;
            }

            items.Remove(localPath);
            if (items.Count > 0)
            {
                return;
            }

            _left.Remove(folder);
        }

        tell(folder);
    }
}
