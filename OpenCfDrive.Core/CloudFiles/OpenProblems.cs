using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// What failed and is tried again by itself, where no file here can be marked
/// for it, as one that could not be sent is (<see cref="ItemStates"/>): a
/// folder that could not be listed, something on the server that could not be
/// put in place here, a sync run that failed as a whole. No notification says
/// so: the icon and the app's list show each until it is over, which is once
/// its folder was looked at again without it. In memory only: the first look
/// after a start finds again what still fails.
/// </summary>
/// <param name="localPathOf">Where a path in the drive is on this PC.</param>
public sealed class OpenProblems(Func<string, string> localPathOf, TimeProvider? time = null)
{
    private enum Of
    {
        Folder,
        Item,
        Drive,
    }

    private sealed record Problem(NotSyncedItem Item, DateTimeOffset LastSeen);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<(Of, string), Problem> _open = new(new KeyComparer());

    /// <summary>Raised when there is one more, or one less. Handlers must not block.</summary>
    public event Action? Changed;

    /// <summary>A folder's listing failed: what is shown in it may be old.</summary>
    public void NotListed(string directory, string problem) => Add(Of.Folder, directory.Trim('/'), directory.Trim('/'), problem);

    /// <summary>A file or folder is on the server, or was changed or deleted there, and that could not be brought here.</summary>
    public void NotTaken(string path, string problem) => Add(Of.Item, path.Trim('/'), path.Trim('/'), problem);

    /// <summary>It is here after all.</summary>
    public void Taken(string path) => Remove(key => key.Kind == Of.Item && Same(key.Path, path.Trim('/')));

    /// <summary>Something that is about the whole drive failed, or, with null, went well again.</summary>
    public void OfDrive(string what, string? problem)
    {
        if (problem is null)
        {
            Remove(key => key == (Of.Drive, what));
        }
        else
        {
            Add(Of.Drive, what, "", problem);
        }
    }

    /// <summary>
    /// The folder was listed, and what that found was applied: what failed in
    /// it before <paramref name="since"/>, when that began, is over. A folder
    /// in it that could not be listed is not: only its own listing tells.
    /// </summary>
    public void Looked(string directory, DateTimeOffset since)
    {
        directory = directory.Trim('/');
        Remove(key => key.Kind switch
        {
            Of.Folder => Same(key.Path, directory),
            Of.Item => Same(FolderPollSchedule.ParentOf(key.Path), directory),
            _ => false,
        }, since);
    }

    /// <summary>
    /// Those that are not over, newest first. Read with every status, which the
    /// app does not wait long for: there can be thousands, so nothing is asked
    /// of the disk here.
    /// </summary>
    public IReadOnlyList<NotSyncedItem> Items()
    {
        lock (_gate)
        {
            return _open.Values.Select(problem => problem.Item).OrderByDescending(item => item.Time).ToList();
        }
    }

    /// <summary>What was in a folder that is gone here is over: nothing looks at that folder again. For each full run.</summary>
    public void ForgetGone()
    {
        var since = _time.GetUtcNow();
        List<string> folders;
        lock (_gate)
        {
            folders = _open.Keys.Select(FolderOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var gone = folders.Where(folder => !Directory.Exists(localPathOf(folder))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (gone.Count > 0)
        {
            Remove(key => FolderOf(key) is { } folder && gone.Contains(folder), since);
        }
    }

    private static string? FolderOf((Of Kind, string Path) key) => key.Kind switch
    {
        Of.Folder => key.Path,
        Of.Item => FolderPollSchedule.ParentOf(key.Path),
        _ => null,
    };

    private void Add(Of kind, string key, string path, string problem)
    {
        var now = _time.GetUtcNow();
        bool isNew;
        lock (_gate)
        {
            // One that goes on failing the same way keeps its time, and so its place in the list.
            var before = _open.GetValueOrDefault((kind, key));
            isNew = before is null;
            _open[(kind, key)] = new Problem(before?.Item.Problem == problem ? before.Item : new NotSyncedItem(path, problem, now), now);
        }

        if (isNew)
        {
            Changed?.Invoke();
        }
    }

    private void Remove(Func<(Of Kind, string Path), bool> which, DateTimeOffset? before = null)
    {
        var removed = false;
        lock (_gate)
        {
            foreach (var key in _open.Where(p => (before is null || p.Value.LastSeen < before) && which(p.Key)).Select(p => p.Key).ToList())
            {
                removed |= _open.Remove(key);
            }
        }

        if (removed)
        {
            Changed?.Invoke();
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class KeyComparer : IEqualityComparer<(Of Kind, string Path)>
    {
        public bool Equals((Of Kind, string Path) a, (Of Kind, string Path) b) => a.Kind == b.Kind && Same(a.Path, b.Path);

        public int GetHashCode((Of Kind, string Path) key) => HashCode.Combine(key.Kind, StringComparer.OrdinalIgnoreCase.GetHashCode(key.Path));
    }
}
