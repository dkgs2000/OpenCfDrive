using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

public enum LocalChangeKind
{
    /// <summary>A file written or created, or a folder created.</summary>
    Changed,
    Deleted,
    Renamed,
}

/// <summary>
/// A local change reported and not sent yet. <paramref name="RemotePath"/> is
/// the item's server path when it was reported (folders end in '/'); null for
/// <see cref="LocalChangeKind.Changed"/>. <paramref name="FileId"/> is the deleted or
/// renamed item's NTFS file id, 0 when unknown (the watcher reports none).
/// <paramref name="JournalId"/> is its row in the store's journal (deletes and
/// renames), 0 when it has none. <paramref name="BeforeStart"/>: it was
/// reported before the service was last started, or found then (see
/// <see cref="LocalChanges.RenamedUnreported"/>); what was deleted while it was
/// stopped was not.
/// </summary>
public sealed record LocalChange(
    long Seq,
    LocalChangeKind Kind,
    string LocalPath,
    string? NewLocalPath = null,
    string? RemotePath = null,
    long FileId = 0,
    bool IsDirectory = false,
    SyncRootConnection.RenameSource? Source = null,
    long JournalId = 0,
    DateTimeOffset RecordedAt = default,
    bool BeforeStart = false);

/// <summary>An item that was moved with the folder it is in (see <see cref="LocalChanges.MovedWithFolders"/>).</summary>
public sealed record MovedItem(string From, string To, string RemotePath, long FileId);

/// <summary>
/// The local changes waiting for the next sync run, in the order they were
/// reported, as Nextcloud's folder watcher marks paths for its next run.
/// Deletes and renames are written to the store's journal when they are
/// reported and leave it once they reached the server, so one made just
/// before the service stops still reaches the server when it starts again.
/// Uploads and new folders need no journal: the look at the drive at start
/// finds them again.
/// </summary>
public sealed class LocalChanges(SqliteMetadataStore store, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<LocalChange> _changes = [];
    private long _seq;

    /// <summary>After every change recorded: the cue for a local run.</summary>
    public event Action? Recorded;

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _changes.Count == 0;
            }
        }
    }

    /// <summary>A delete or rename waits: unlike a change of a file, nothing here tells of it but this.</summary>
    public bool HasMoveOrDelete
    {
        get
        {
            lock (_gate)
            {
                return _changes.Exists(c => c.Kind != LocalChangeKind.Changed);
            }
        }
    }

    /// <summary>
    /// A file written or created, or a folder created. Reported again, it
    /// keeps its place but is numbered anew: a run already sending it must
    /// not finish this one too (an edit saved while the file was uploaded).
    /// </summary>
    public void Changed(string localPath)
    {
        lock (_gate)
        {
            var index = _changes.FindIndex(c => c.Kind == LocalChangeKind.Changed && Same(c.LocalPath, localPath));
            if (index < 0)
            {
                _changes.Add(new LocalChange(++_seq, LocalChangeKind.Changed, localPath, RecordedAt: _time.GetUtcNow()));
            }
            else
            {
                _changes[index] = _changes[index] with { Seq = ++_seq };
            }
        }

        Recorded?.Invoke();
    }

    /// <summary>
    /// A file or folder deleted, or about to be. A file reported twice (one
    /// replaced by a rename is, by the rename and by its own delete) counts
    /// once, where it was first: later, the name is another item's. A folder
    /// counts where it was last: it is still there, so it was refused before,
    /// and what was moved out of it meanwhile has to be moved on the server
    /// before the folder is deleted there with what is in it.
    /// </summary>
    public void Deleted(string localPath, string remotePath, long fileId, bool isDirectory)
    {
        LocalChange? before;
        lock (_gate)
        {
            var index = fileId == 0 ? -1 : _changes.FindLastIndex(c => c.FileId == fileId);
            before = index >= 0 && _changes[index] is { Kind: LocalChangeKind.Deleted } last && Same(last.LocalPath, localPath) ? last : null;
            if (before is not null && !isDirectory)
            {
                _changes[index] = before with { RecordedAt = _time.GetUtcNow() };
            }
        }

        if (before is not null && !isDirectory)
        {
            Recorded?.Invoke();
            return;
        }

        // With its id, as a rename: Windows may have refused either, or left a
        // deleted folder behind (see LocalChangePlanner), and only the id tells
        // that what is there is still that item once the service was restarted.
        var journal = store.AddPendingChange(PendingChangeKind.Delete, remotePath, localPath, fileId: fileId);
        Add(new LocalChange(0, LocalChangeKind.Deleted, localPath, null, remotePath, fileId, isDirectory, null, journal));
        if (before is not null)
        {
            Complete([before]);
        }
    }

    /// <summary>
    /// Something at or below the path was read just now. Windows announces a
    /// move out of the drive before it reads what is only online, which takes
    /// as long as it takes: whether such a move was refused is told from the
    /// last thing read, not from when it was announced.
    /// </summary>
    public void WasRead(string localPath)
    {
        lock (_gate)
        {
            for (var i = 0; i < _changes.Count; i++)
            {
                if (_changes[i] is { Kind: not LocalChangeKind.Changed } change && IsAtOrUnder(localPath, change.LocalPath))
                {
                    _changes[i] = change with { RecordedAt = _time.GetUtcNow() };
                }
            }
        }
    }

    public void Renamed(string oldLocalPath, string newLocalPath, string remotePath, SyncRootConnection.RenameSource? source, long fileId = 0, bool beforeStart = false)
    {
        var journal = store.AddPendingChange(PendingChangeKind.Rename, remotePath, oldLocalPath, newLocalPath, fileId);
        Add(new LocalChange(0, LocalChangeKind.Renamed, oldLocalPath, newLocalPath, remotePath, fileId, remotePath.EndsWith('/'), source, journal, BeforeStart: beforeStart));

        AlsoWrittenAt(oldLocalPath, newLocalPath);
    }

    /// <summary>
    /// Records what was renamed while the service was stopped, found by a look
    /// at the drive. Left out is what has to do with a name something was
    /// deleted or renamed at since the start, and what builds on that: nobody
    /// can tell which of the two came first.
    /// </summary>
    /// <returns>What was left out.</returns>
    public IReadOnlyList<UnreportedRenames.Rename> RenamedUnreported(IEnumerable<UnreportedRenames.Rename> renames, Func<string, long> fileIdOf)
    {
        var leftOut = new List<UnreportedRenames.Rename>();
        foreach (var rename in renames)
        {
            var (from, to, row) = rename;
            if (new[] { from, to }.Any(name => WasReportedAt(name) || leftOut.Any(other => Touch(name, other.From) || Touch(name, other.To))))
            {
                leftOut.Add(rename);
                continue;
            }

            Renamed(from, to, row.RemotePath, null, fileIdOf(to), beforeStart: true);
        }

        return leftOut;
    }

    /// <summary>A delete or rename reported since the start has to do with this name, or with what is above or below it.</summary>
    public bool WasReportedAt(string localPath) => HasMoveOrDeleteAt(localPath, beforeStart: false);

    /// <summary>The same of one that waits since before the start.</summary>
    public bool WaitsSinceBeforeStartAt(string localPath) => HasMoveOrDeleteAt(localPath, beforeStart: true);

    private bool HasMoveOrDeleteAt(string localPath, bool beforeStart)
    {
        lock (_gate)
        {
            return _changes.Any(c => c.Kind != LocalChangeKind.Changed && c.BeforeStart == beforeStart &&
                                     (Touch(c.LocalPath, localPath) || (c.NewLocalPath is { } to && Touch(to, localPath))));
        }
    }

    /// <summary>
    /// The item is at another place now, and with it what was written there
    /// and not sent yet. Under both names: the rename may still fail, and one
    /// that is not there needs nothing.
    /// </summary>
    public void AlsoWrittenAt(string oldLocalPath, string newLocalPath)
    {
        List<string> written;
        lock (_gate)
        {
            written = _changes
                .Where(c => c.Kind == LocalChangeKind.Changed && IsAtOrUnder(c.LocalPath, oldLocalPath))
                .Select(c => newLocalPath + c.LocalPath[oldLocalPath.Length..])
                .ToList();
        }

        written.ForEach(Changed);
    }

    /// <summary>The deletes and renames the journal kept from before the service started; asked for once, before any new one is recorded.</summary>
    public void LoadJournal()
    {
        foreach (var row in store.GetPendingChanges())
        {
            lock (_gate)
            {
                var (kind, newLocalPath) = row.Kind == PendingChangeKind.Delete ? (LocalChangeKind.Deleted, null) : (LocalChangeKind.Renamed, row.NewLocalPath);
                _changes.Add(new LocalChange(
                    ++_seq, kind, row.LocalPath, newLocalPath, row.RemotePath, row.FileId, row.RemotePath.EndsWith('/'),
                    JournalId: row.Id, RecordedAt: _time.GetUtcNow(), BeforeStart: true));
            }
        }
    }

    /// <summary>What is waiting, oldest first.</summary>
    public IReadOnlyList<LocalChange> Pending()
    {
        lock (_gate)
        {
            return _changes.ToList();
        }
    }

    /// <summary>Done with: sent, or found to need nothing. Their journal rows go with them.</summary>
    public void Complete(IEnumerable<LocalChange> done)
    {
        var journal = new List<long>();
        lock (_gate)
        {
            var seqs = done.Select(c => c.Seq).ToHashSet();
            var finished = _changes.Where(c => seqs.Contains(c.Seq)).ToList();
            _changes.RemoveAll(c => seqs.Contains(c.Seq));
            journal.AddRange(finished
                .Where(c => c.JournalId != 0 && !_changes.Any(other => other.JournalId == c.JournalId))
                .Select(c => c.JournalId)
                .Distinct());
        }

        foreach (var id in journal)
        {
            store.RemovePendingChange(id);
        }
    }

    /// <summary>
    /// What was moved with a new folder. Of a new folder that is moved to
    /// another one Windows says that it was deleted and made, and of the synced
    /// items that were moved into it before it says nothing: they are not where
    /// the last report of them says, and their file ids tell where they are.
    /// To be recorded before the delete of a folder they were in, with which
    /// the server would delete them, and before what is reported of them next.
    /// </summary>
    /// <param name="folder">The folder deleted: what was in it by the reports is looked for.</param>
    /// <param name="sentIn">
    /// What the server has in a folder already, with file ids, by the path it
    /// has here. Null when that is another folder's, which had the name before:
    /// what left that one is reported, so only what was reported last in the
    /// folder is looked for.
    /// </param>
    /// <param name="find">Where the item with an id is now.</param>
    /// <param name="isInNewFolder">Whether the folder a path is in is not synced yet.</param>
    public static List<MovedItem> MovedWithFolders(
        IReadOnlyList<LocalChange> changes, string folder, Func<string, IEnumerable<FileRecord>>? sentIn, Func<long, string?> find, Func<string, bool> isInNewFolder)
    {
        var steps = changes.Where(c => c.Kind != LocalChangeKind.Changed).ToList();
        var sent = sentIn is not null && UnreportedRenames.Before(steps.Select(c => (c.LocalPath, c.NewLocalPath)), folder) is { } before ? sentIn(before).ToList() : [];

        // Nothing was moved into it or out of it: so for nearly all that is deleted, and thousands of changes can be waiting.
        bool Concerns(LocalChange step, string path) => IsUnder(path, folder) || (IsFolder(step) && IsAtOrUnder(folder, path));
        if (sent.Count == 0 && !steps.Any(c => c.NewLocalPath is { } to && (Concerns(c, c.LocalPath) || Concerns(c, to))))
        {
            return [];
        }

        int In(List<string> places)
        {
            var at = places.FindLastIndex(place => IsUnder(place, folder));
            return sentIn is null && at < places.Count - 1 ? -1 : at;
        }

        // Folders before what is in them, which goes with them.
        var moved = new List<MovedItem>();
        foreach (var (fileId, (remotePath, places)) in Follow(steps, sent)
                     .Where(i => In(i.Value.Places) >= 0).OrderBy(i => i.Value.Places[In(i.Value.Places)], StringComparer.OrdinalIgnoreCase))
        {
            var last = In(places);
            var from = moved.Aggregate(places[last], (path, other) => IsUnder(path, other.From) ? other.To + path[other.From.Length..] : path);

            // Not if it was reported there since: what was reported after that, Windows refused.
            if (find(fileId) is { } now && !places.Skip(last + 1).Any(place => Same(place, now)) && !Same(from, now) && isInNewFolder(now))
            {
                moved.Add(new MovedItem(from, now, remotePath, fileId));
            }
        }

        return moved;
    }

    /// <summary>
    /// The same for everything that waits, whatever is reported of a folder:
    /// the watcher tells of one after it was moved, and a run that looks at
    /// the drive before that finds nothing at an item's last place, or
    /// something else. Not if the item was at this place before: Windows
    /// refused what was reported of it since then, or its report is to come.
    /// </summary>
    public static List<MovedItem> MovedWithFolders(IReadOnlyList<LocalChange> changes, Func<long, string?> find, Func<string, bool> isInNewFolder)
    {
        var moved = new List<MovedItem>();
        foreach (var (fileId, (remotePath, places)) in Follow(changes, []).OrderBy(i => i.Value.Places[^1], StringComparer.OrdinalIgnoreCase))
        {
            var from = moved.Aggregate(places[^1], (path, other) => IsUnder(path, other.From) ? other.To + path[other.From.Length..] : path);
            if (find(fileId) is { } now && !Same(from, now) && !places.Any(place => Same(place, now)) && isInNewFolder(now))
            {
                moved.Add(new MovedItem(from, now, remotePath, fileId));
            }
        }

        return moved;
    }

    /// <summary>
    /// The same for one item, which is reported at this place now. Not if it
    /// was there before: Windows refused what was reported of it since then.
    /// </summary>
    public static MovedItem? MovedWithFolder(IReadOnlyList<LocalChange> changes, long fileId, string now, Func<string, bool> isInNewFolder) =>
        fileId != 0 && Follow(changes, [], fileId).TryGetValue(fileId, out var item) && !item.Places.Any(place => Same(place, now)) && isInNewFolder(now)
            ? new MovedItem(item.Places[^1], now, item.RemotePath, fileId)
            : null;

    /// <summary>
    /// Each place the synced items may be at by the reports, the last reported
    /// one last. The ones before it too: Windows may have refused any of it,
    /// also a delete.
    /// </summary>
    /// <param name="only">Of this item; 0 for all.</param>
    private static Dictionary<long, (string RemotePath, List<string> Places)> Follow(IReadOnlyList<LocalChange> steps, IEnumerable<FileRecord> sent, long only = 0)
    {
        var items = new Dictionary<long, (string RemotePath, List<string> Places)>();
        foreach (var row in sent)
        {
            items[row.FileId] = (row.RemotePath, [row.LocalPath]);
        }

        foreach (var step in steps)
        {
            if (step.NewLocalPath is not { } to)
            {
                continue;
            }

            // What is in a folder goes with it.
            if (IsFolder(step))
            {
                foreach (var (_, places) in items.Values)
                {
                    foreach (var place in places.Where(p => IsUnder(p, step.LocalPath)).ToList())
                    {
                        AddPlace(places, to + place[step.LocalPath.Length..], isLast: Same(place, places[^1]));
                    }
                }
            }

            if (step.FileId != 0 && (only == 0 || only == step.FileId))
            {
                var places = items.GetValueOrDefault(step.FileId).Places ?? [];
                AddPlace(places, step.LocalPath, isLast: true);
                AddPlace(places, to, isLast: true);
                items[step.FileId] = (step.RemotePath!, places);
            }
        }

        return items;

        // Each once: a folder can be renamed back and forth many times.
        static void AddPlace(List<string> places, string place, bool isLast)
        {
            if (isLast)
            {
                places.RemoveAll(p => Same(p, place));
                places.Add(place);
            }
            else if (!places.Any(p => Same(p, place)))
            {
                places.Insert(0, place);
            }
        }
    }

    /// <summary>It is of a folder, or may be: one without an id can be of a new one.</summary>
    private static bool IsFolder(LocalChange change) => change.IsDirectory || change.FileId == 0;

    /// <summary>
    /// A delete or rename of the item, or of a folder above it, is waiting for
    /// the server: listings leave both its names alone meanwhile.
    /// </summary>
    public bool IsPending(string localPath)
    {
        lock (_gate)
        {
            return _changes.Any(c => c.Kind != LocalChangeKind.Changed &&
                                     (IsAtOrUnder(localPath, c.LocalPath) ||
                                      (c.NewLocalPath is not null && IsAtOrUnder(localPath, c.NewLocalPath))));
        }
    }

    /// <summary>
    /// Another change waiting for the server is in the way of undoing a move:
    /// the place it goes back to, or a folder above that, was deleted, moved or
    /// taken since, the item was deleted or something else moved over it, or
    /// something was renamed in the moved folder, or moved into it. A delete
    /// without a file id is no such one: the watcher saw a file go that the
    /// server never had, which the item itself was moved over.
    /// </summary>
    /// <param name="move">The changes that are the move.</param>
    /// <param name="here">Where the item is now.</param>
    /// <param name="back">Where it was.</param>
    public bool AreInTheWayOfUndoing(IEnumerable<LocalChange> move, string here, string back)
    {
        var these = move.Select(c => c.Seq).ToHashSet();
        lock (_gate)
        {
            return _changes.Any(c => c.Kind != LocalChangeKind.Changed && !these.Contains(c.Seq) &&
                                     (IsAtOrUnder(back, c.LocalPath) || (c.FileId != 0 && Same(c.LocalPath, here)) ||
                                      (c.NewLocalPath is { } to && (IsAtOrUnder(back, to) || IsAtOrUnder(to, here) || IsUnder(c.LocalPath, here)))));
        }
    }

    /// <summary>A delete or rename of something in the folder, at any depth, is waiting for the server.</summary>
    public bool IsPendingIn(string localDirectory)
    {
        var folder = Path.TrimEndingDirectorySeparator(localDirectory);
        lock (_gate)
        {
            return _changes.Any(c => c.Kind != LocalChangeKind.Changed &&
                                     (IsUnder(c.LocalPath, folder) ||
                                      (c.NewLocalPath is not null && IsUnder(c.NewLocalPath, folder))));
        }
    }

    /// <summary>
    /// The latest rename waiting for the server of the item at this server
    /// path, or of a folder above it (by the server paths they were reported
    /// with): null when there is none.
    /// </summary>
    public LocalChange? PendingRenameOf(string remotePath)
    {
        var path = remotePath.TrimEnd('/');
        lock (_gate)
        {
            return _changes.LastOrDefault(c =>
                c.Kind == LocalChangeKind.Renamed &&
                c.RemotePath is { } renamed &&
                (string.Equals(renamed.TrimEnd('/'), path, StringComparison.Ordinal) ||
                 path.StartsWith(renamed.TrimEnd('/') + "/", StringComparison.Ordinal)));
        }
    }

    /// <summary>
    /// A delete or rename of this item itself is waiting for the server (a
    /// folder above it does not count): what a folder renamed here is
    /// listed into leaves alone.
    /// </summary>
    public bool IsPendingAt(string localPath)
    {
        lock (_gate)
        {
            return _changes.Any(c => c.Kind != LocalChangeKind.Changed &&
                                     (Same(c.LocalPath, localPath) ||
                                      (c.NewLocalPath is not null && Same(c.NewLocalPath, localPath))));
        }
    }

    /// <summary>Any change of this item is waiting.</summary>
    public bool HasChangeFor(string localPath) => HasChangeFor(localPath, []);

    /// <summary>
    /// A change of this item is waiting besides <paramref name="except"/>, the
    /// ones a run is carrying out. A change reported again meanwhile counts:
    /// it is numbered anew (see <see cref="Changed"/>).
    /// </summary>
    public bool HasChangeFor(string localPath, IReadOnlyCollection<LocalChange> except)
    {
        var excluded = except.Select(c => c.Seq).ToHashSet();
        lock (_gate)
        {
            return _changes.Any(c =>
                !excluded.Contains(c.Seq) &&
                (Same(c.LocalPath, localPath) || (c.NewLocalPath is not null && Same(c.NewLocalPath, localPath))));
        }
    }

    private void Add(LocalChange change)
    {
        lock (_gate)
        {
            _changes.Add(change with { Seq = ++_seq, RecordedAt = _time.GetUtcNow() });
        }

        Recorded?.Invoke();
    }

    internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Touch(string a, string b) => IsAtOrUnder(a, b) || IsAtOrUnder(b, a);

    internal static bool IsAtOrUnder(string path, string root) =>
        Same(path, root) || IsUnder(path, root);

    internal static bool IsUnder(string path, string root) =>
        path.Length > root.Length + 1 &&
        path[root.Length] == Path.DirectorySeparatorChar &&
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the planner needs to know about the drive as it is now.</summary>
public interface ILocalSide
{
    /// <summary>The item at the path, or null when there is none.</summary>
    LocalItem? Find(string localPath);

    /// <summary>
    /// The item's name with the upper and lower case the drive has it in,
    /// which <see cref="Find"/> ignores as Windows does; null when there is none.
    /// </summary>
    string? NameOf(string localPath);

    /// <summary>Whether the item with this file id is anywhere in the drive.</summary>
    bool Has(long fileId);

    /// <summary>A download, or a listing Windows asked for, is on its way at or below the path.</summary>
    bool IsBeingRead(string localPath);

    /// <summary>The file was last written by the provider and not edited since.</summary>
    bool IsOwnWrite(string localPath);
}

/// <param name="FileId">The NTFS file id, 0 when unknown.</param>
public sealed record LocalItem(bool IsDirectory, long FileId);

/// <summary>
/// One move or delete to make on the server. Its local paths are the ones the
/// item had when it was moved or deleted: with every step before it made, the
/// server has the item at that path too.
/// </summary>
public abstract record PlannedStep(IReadOnlyList<LocalChange> From);

public sealed record PlannedMove(string OldLocalPath, string NewLocalPath, bool IsDirectory, SyncRootConnection.RenameSource? Source, IReadOnlyList<LocalChange> From) : PlannedStep(From);

public sealed record PlannedDelete(string LocalPath, bool IsDirectory, IReadOnlyList<LocalChange> From) : PlannedStep(From);

public sealed record PlannedItem(string LocalPath, IReadOnlyList<LocalChange> From);

/// <summary>Changes that need nothing sent; <paramref name="Reason"/> is logged when there is one.</summary>
public sealed record DroppedChange(IReadOnlyList<LocalChange> Changes, string? Reason);

/// <summary>
/// One run's plan, carried out in this order: the moves and deletes in the
/// order they were made, new folders (parents first), uploads.
/// </summary>
public sealed record LocalChangePlan(
    IReadOnlyList<PlannedStep> Steps,
    IReadOnlyList<PlannedItem> Folders,
    IReadOnlyList<PlannedItem> Uploads,
    IReadOnlyList<LocalChange> Later,
    IReadOnlyList<DroppedChange> Dropped)
{
    public IEnumerable<PlannedMove> Moves => Steps.OfType<PlannedMove>();

    public IEnumerable<PlannedDelete> Deletes => Steps.OfType<PlannedDelete>();
}

/// <summary>
/// Turns the changes reported since the last run into one plan. Moves and
/// deletes are made again on the server in the order they were made here, so
/// each path means on the server what it meant here at that moment: no name is
/// taken before it is free there, and nothing is deleted or moved in the place
/// of what had the name before. What needs fewer requests is only done where
/// nothing in between has to do with the names:
/// <list type="bullet">
/// <item>A rename of a rename is one rename.</item>
/// <item>What was renamed and then deleted is deleted where the server has it.</item>
/// <item>A folder deleted is one delete, whatever was reported inside it and
/// in whichever order.</item>
/// <item>A file deleted where another one is now is not deleted: that one is
/// sent, or moved, over it.</item>
/// </list>
/// Whether an item is there still is read from the drive as it is now, as a
/// Nextcloud sync run's discovery does, so nothing waits for an item to go.
/// </summary>
public static class LocalChangePlanner
{
    /// <summary>
    /// How long an item reported as deleted, renamed or moved out may stay in
    /// place before that counts as refused and the server copy is kept. A move out of the
    /// drive downloads the item first, which can take a while.
    /// </summary>
    public static readonly TimeSpan LeaveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A move, or a delete (no new path).</summary>
    private sealed class Step(string path, string? newPath, bool isDirectory, LocalChange first)
    {
        public string Path { get; set; } = path;
        public string? NewPath { get; set; } = newPath;
        public bool IsDirectory { get; set; } = isDirectory;

        /// <summary>When the item left <see cref="Path"/>.</summary>
        public long Seq { get; set; } = first.Seq;

        /// <summary>Where a deleted item was when it was deleted: it may have been moved from <see cref="Path"/> first.</summary>
        public string DeletedAt { get; } = path;

        public SyncRootConnection.RenameSource? Source { get; } = first.Source;
        public List<LocalChange> From { get; } = [first];

        /// <summary>Every name its changes had to do with, also those they only went through.</summary>
        public IEnumerable<string> Names => From.SelectMany(NamesOf);

        /// <summary>
        /// It has to do with one of these names, or with what is above or below
        /// it. What was reported of a name after such a step cannot be sent
        /// before it, nor the other way round.
        /// </summary>
        public bool Touches(params IEnumerable<string> names) =>
            Names.Any(own => names.Any(name => LocalChanges.IsAtOrUnder(own, name) || LocalChanges.IsAtOrUnder(name, own)));

        private static string[] NamesOf(LocalChange change) =>
            change.NewLocalPath is { } newPath ? [change.LocalPath, newPath] : [change.LocalPath];
    }

    private sealed class Item(string localPath)
    {
        public string LocalPath { get; } = localPath;
        public List<LocalChange> From { get; } = [];
    }

    /// <summary>
    /// The folders Explorer may have left behind, empty, when it was told to
    /// delete them, innermost first. It deletes the files in a folder, at any
    /// depth, then tries each folder once, the outer one first: that one still
    /// has its subfolders then, stays, and is not tried again, and the user is
    /// told that all went well. (Only in a cloud drive; seen on Windows 11
    /// build 26300, with <c>SHFileOperation</c> and <c>IFileOperation</c>.)
    /// So: a folder reported as deleted, and of what is in it, only folders
    /// after that. A file deleted or moved away after it says that the folder
    /// still had some when it was tried, as when a program tries <c>rd</c> on
    /// it: that is not the user deleting the folder with what is in it, and it
    /// stays, unless it is tried again later.
    /// </summary>
    /// <param name="known">
    /// What was found out about the folders so far, by their <see cref="LocalChange.Seq"/>:
    /// whether each is left behind. Brought up to date. What tells may be sent
    /// by the next run, and is not among the changes any more then.
    /// </param>
    public static IReadOnlyList<LocalChange> LeftBehind(IReadOnlyList<LocalChange> changes, IDictionary<long, bool> known)
    {
        // What was deleted later in each folder: only folders (true), or files too.
        var later = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var left = new List<LocalChange>();
        foreach (var gone in known.Keys.Except(changes.Select(c => c.Seq)).ToList())
        {
            known.Remove(gone);
        }

        foreach (var change in changes.Where(c => c.Kind != LocalChangeKind.Changed).OrderByDescending(c => c.Seq))
        {
            if (change is { Kind: LocalChangeKind.Deleted, IsDirectory: true, FileId: not 0 })
            {
                if (later.TryGetValue(change.LocalPath, out var onlyFolders))
                {
                    known[change.Seq] = onlyFolders && (!known.TryGetValue(change.Seq, out var before) || before);
                }

                if (known.TryGetValue(change.Seq, out var isLeft) && isLeft)
                {
                    left.Add(change);
                }
            }

            for (var folder = Path.GetDirectoryName(change.LocalPath); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                later[folder] = change is { Kind: LocalChangeKind.Deleted, IsDirectory: true } && later.GetValueOrDefault(folder, true);
            }
        }

        return left.OrderByDescending(c => c.LocalPath.Length).ToList();
    }

    public static LocalChangePlan Plan(IReadOnlyList<LocalChange> changes, ILocalSide side, DateTimeOffset now)
    {
        var steps = new List<Step>();
        var changed = new List<Item>();
        var dropped = new List<DroppedChange>();
        var later = new List<LocalChange>();
        var inOrder = changes.OrderBy(c => c.Seq).ToList();

        Item ChangedAt(string localPath)
        {
            var item = changed.FirstOrDefault(i => LocalChanges.Same(i.LocalPath, localPath));
            if (item is null)
            {
                item = new Item(localPath);
                changed.Add(item);
            }

            return item;
        }

        // Windows reports a rename or delete before it makes it, and may
        // refuse it then (the file it would replace is open). The item tells,
        // by its file id: it was refused if the item stayed where it was,
        // which something reported of it later says, or the drive now (it may
        // then only not be done yet: null; a move out of the drive first lists
        // and downloads what is only online). Or if a renamed one never was at
        // its new name: something else is there, or nothing is and the item is
        // nowhere in the drive, and nothing reported took it from there; but one from
        // before the service was started may have left it since, unreported.
        // (What was renamed meanwhile is found by the look at the start, unless
        // that failed.) For the same reason a folder deleted before that was
        // not, if it is anywhere in the drive (of a file, that is found to be a
        // move), and an item was not renamed before that if the file it was to
        // replace, reported as deleted there, is, and nothing says that the
        // item ever was at that name. A rename that changes only the case
        // leaves it at both, as Windows has it: there the name itself tells.
        var left = inOrder.Where(c => c.Kind != LocalChangeKind.Changed).ToList();
        var happened = new Dictionary<long, bool?>();
        bool? Happened(int index)
        {
            var change = left[index];
            if (change.FileId == 0)
            {
                return true;
            }

            if (change is { BeforeStart: true, NewLocalPath: { } taken } && side.Find(taken)?.FileId != change.FileId &&
                left.Take(index).LastOrDefault(c => c.FileId != change.FileId && LocalChanges.Same(c.LocalPath, taken)) is { Kind: LocalChangeKind.Deleted, FileId: not 0 } replaced &&
                side.Has(replaced.FileId) &&
                !left.Skip(index + 1).Any(c => c.FileId == change.FileId && LocalChanges.Same(c.LocalPath, taken)))
            {
                return false;
            }

            var stayed = change.LocalPath; // where it is then, whatever its folder is called since
            var onlyCase = change.NewLocalPath is { } cased && LocalChanges.Same(cased, change.LocalPath);
            for (var i = index + 1; i < left.Count; i++)
            {
                var next = left[i];
                if (next.FileId == change.FileId && LocalChanges.Same(next.LocalPath, stayed) && (!onlyCase || next.LocalPath == stayed))
                {
                    return false;
                }

                if (next.NewLocalPath is { } to && happened[next.Seq] == true)
                {
                    if (LocalChanges.IsUnder(stayed, next.LocalPath))
                    {
                        stayed = to + stayed[next.LocalPath.Length..];
                    }
                    else if (LocalChanges.IsUnder(stayed, to) || (LocalChanges.Same(stayed, to) && (change.NewLocalPath is not null || next.FileId == change.FileId)))
                    {
                        return true; // it was brought back since; or, renamed, had left its name to another one
                    }
                }
            }

            if (side.Find(stayed)?.FileId == change.FileId && (!onlyCase || side.NameOf(stayed) == Path.GetFileName(stayed)))
            {
                return stayed == change.LocalPath && (side.IsBeingRead(stayed) || now - change.RecordedAt < LeaveTimeout) ? null : false;
            }

            if (change is { BeforeStart: true, Kind: LocalChangeKind.Deleted, IsDirectory: true } && side.Has(change.FileId))
            {
                return false;
            }

            // With nothing at the new name, and the item still in the drive: it moved on since, which is reported later.
            return change.NewLocalPath is not { } arrived || change.BeforeStart ||
                   (side.Find(arrived) is { } there ? there.FileId == 0 || there.FileId == change.FileId : side.Has(change.FileId)) ||
                   left.Skip(index + 1).Any(c => happened[c.Seq] == true && LocalChanges.IsAtOrUnder(arrived, c.LocalPath));
        }

        // The last one first: what happened after a change tells of it.
        for (var i = left.Count - 1; i >= 0; i--)
        {
            happened[left[i].Seq] = Happened(i);
        }

        foreach (var change in inOrder)
        {
            if (happened.GetValueOrDefault(change.Seq, true) is not true and var refused)
            {
                if (refused is null)
                {
                    later.Add(change);
                }
                else
                {
                    dropped.Add(new DroppedChange([change], change.Kind == LocalChangeKind.Deleted
                        ? $"'{change.RemotePath}' never left the drive; the server copy is kept."
                        : $"'{change.RemotePath}' was not renamed after all; the server copy keeps its name."));
                }

                continue;
            }

            switch (change.Kind)
            {
                case LocalChangeKind.Renamed:
                    if (AddRename(steps, change) is { } renamedBack)
                    {
                        dropped.Add(new DroppedChange(renamedBack, null));
                    }

                    break;

                case LocalChangeKind.Deleted:
                    AddDelete(steps, change, isGone: side.Find(change.LocalPath) is null);
                    break;

                default:
                    ChangedAt(change.LocalPath).From.Add(change);
                    break;
            }
        }

        // A move reported as a delete and a new file (moved out of the drive
        // and back in elsewhere): the same file id, preferring the same name.
        foreach (var step in steps.Where(s => s is { NewPath: null, IsDirectory: false }).ToList())
        {
            var fileId = step.From.Max(c => c.FileId);
            if (fileId == 0 || side.Find(step.DeletedAt) is not null)
            {
                continue;
            }

            var target = changed
                .Where(i => !LocalChanges.Same(i.LocalPath, step.DeletedAt))
                .Select(i => (Item: i, Found: side.Find(i.LocalPath)))
                .Where(x => x.Found is { IsDirectory: false } found && found.FileId == fileId)
                .OrderByDescending(x => string.Equals(Path.GetFileName(x.Item.LocalPath), Path.GetFileName(step.DeletedAt), StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Item)
                .FirstOrDefault();

            // Where a later step has to do with that name, it was not free
            // yet: the file is deleted, and sent there.
            if (target is not null && !LocalChanges.IsUnder(target.LocalPath, step.Path) && !steps.Skip(steps.IndexOf(step) + 1).Any(s => s.Touches(target.LocalPath)))
            {
                step.NewPath = target.LocalPath;
            }
        }

        foreach (var step in steps.ToList())
        {
            if (step.NewPath is not null)
            {
                if (side.Find(step.NewPath) is null && side.Find(step.Path) is not null &&
                    !steps.Any(s => s != step && s.Touches(step.Path, step.NewPath)))
                {
                    steps.Remove(step);
                    dropped.Add(new DroppedChange(step.From, $"'{step.From[0].RemotePath}' was not renamed after all; the server copy keeps its name."));
                }

                continue;
            }

            // Where it was, under the names the folders above it have now.
            var after = steps.Skip(steps.IndexOf(step) + 1);
            var place = after
                .Where(s => s.NewPath is not null)
                .Aggregate(step.Path, (path, move) => LocalChanges.IsUnder(path, move.Path) ? move.NewPath + path[move.Path.Length..] : path);
            if (side.Find(place) is not { } there)
            {
                continue;
            }

            // Something else is there now, and is what the server gets. A file
            // goes over the file, by its upload or by the move that put it
            // there: the delete is done with once that is. Not one whose name
            // has another case: a server can have both.
            var next = after.FirstOrDefault(s => s.Touches(step.Names));
            var item = ChangedAt(place);
            var name = Path.GetFileName(step.Path);
            if (!step.IsDirectory && !there.IsDirectory &&
                (next is null ? side.NameOf(place) == name : next is { IsDirectory: false, NewPath: { } to } && LocalChanges.Same(to, step.Path) && Path.GetFileName(to) == name))
            {
                steps.Remove(step);
                (next?.From ?? item.From).AddRange(step.From);
                if (step.From[0].FileId != 0 && there.FileId != 0)
                {
                    dropped.Add(new DroppedChange([], $"'{step.From[0].RemotePath}' was replaced by a new item; its upload updates the server copy."));
                }
            }

            // Else the old one goes first, if this one surely came after it (a
            // delete can be reported twice, the second time once the new
            // folder is sent).
            else if (next is null && !changed.Any(i => (LocalChanges.Same(i.LocalPath, step.Path) || i == item) && i.From.Any(c => c.Seq > step.Seq)))
            {
                steps.Remove(step);
                dropped.Add(new DroppedChange(step.From, null));
            }
        }

        var folders = new List<Item>();
        var uploads = new List<Item>();
        foreach (var item in changed)
        {
            var found = side.Find(item.LocalPath);
            if (found is null)
            {
                dropped.Add(new DroppedChange(item.From, null)); // gone again
            }
            else if (found.IsDirectory)
            {
                folders.Add(item);
            }
            else if (side.IsBeingRead(item.LocalPath))
            {
                later.AddRange(item.From);
            }
            else if (side.IsOwnWrite(item.LocalPath))
            {
                dropped.Add(new DroppedChange(item.From, null));
            }
            else
            {
                uploads.Add(item);
            }
        }

        return new LocalChangePlan(
            steps.Select(s => s.NewPath is null
                ? (PlannedStep)new PlannedDelete(s.Path, s.IsDirectory, s.From)
                : new PlannedMove(s.Path, s.NewPath, s.IsDirectory, s.Source, s.From)).ToList(),
            folders
                .OrderBy(f => f.LocalPath.Count(c => c == Path.DirectorySeparatorChar))
                .Select(f => new PlannedItem(f.LocalPath, f.From))
                .ToList(),
            uploads.Select(u => new PlannedItem(u.LocalPath, u.From)).ToList(),
            later,
            dropped.Where(d => d.Changes.Count > 0 || d.Reason is not null).ToList());
    }

    /// <summary>Adds a rename. Returns the changes that come to nothing with it: the item is back under its name.</summary>
    private static List<LocalChange>? AddRename(List<Step> steps, LocalChange change)
    {
        var (path, newPath) = (change.LocalPath, change.NewLocalPath!);
        if (steps.FindLastIndex(s => s.Path == path && s.NewPath == newPath) is >= 0 and var repeated && NothingSince(steps, repeated, path, newPath))
        {
            steps[repeated].From.Add(change); // both of the drive's signals reported it
            return null;
        }

        // Not into another item that has its first name by now.
        if (WhatPutIt(steps, path, steps.Count) is >= 0 and var before && NothingSince(steps, before, path, newPath) &&
            !LocalChanges.IsUnder(newPath, steps[before].Path) && !LocalChanges.IsUnder(steps[before].Path, newPath))
        {
            var step = steps[before];
            step.NewPath = newPath;
            step.From.Add(change);
            if (step.Path != newPath)
            {
                return null;
            }

            steps.RemoveAt(before);
            return step.From;
        }

        steps.Add(new Step(path, newPath, change.IsDirectory, change));
        return null;
    }

    /// <param name="isGone">
    /// Nothing is there now. Otherwise the delete may be of what a rename to
    /// that name replaced, not of what it put there.
    /// </param>
    private static void AddDelete(List<Step> steps, LocalChange change, bool isGone)
    {
        var path = change.LocalPath;
        var known = steps.FindLastIndex(s => s.NewPath is null && LocalChanges.IsAtOrUnder(path, s.Path));
        if (known >= 0 && NothingSince(steps, known, path))
        {
            // Reported twice, or inside a folder that is deleted.
            steps[known].From.Add(change);
            steps[known].IsDirectory |= change.IsDirectory || LocalChanges.IsUnder(path, steps[known].Path);
            return;
        }

        var delete = new Step(path, null, change.IsDirectory, change);

        // What was deleted inside it goes with it, but for what the server
        // still has elsewhere. The last one first: what stays is what the
        // ones before it are held against.
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var inside = steps[i];
            if (inside.NewPath is null && LocalChanges.IsUnder(inside.DeletedAt, path) && LocalChanges.IsUnder(inside.Path, path) &&
                NothingSince(steps, i, inside.Names))
            {
                steps.RemoveAt(i);
                delete.From.AddRange(inside.From);
                delete.IsDirectory = true;
            }
        }

        // Moved there first: the server still has it where it was, unless
        // something was moved into it or out of it meanwhile.
        var index = steps.Count;
        while (isGone && WhatPutIt(steps, delete.Path, index) is >= 0 and var before)
        {
            var move = steps[before];
            if (steps.Skip(before + 1).Take(index - before - 1).Any(s => s.Touches(delete.Names)))
            {
                break;
            }

            steps.RemoveAt(before);
            index = before;
            delete.Path = move.Path;
            delete.Seq = move.Seq;
            delete.IsDirectory |= move.IsDirectory;
            delete.From.AddRange(move.From);
        }

        steps.Insert(index, delete);
    }

    /// <summary>The move that put there what is at the path before a step, or -1: it was there, or was made there.</summary>
    private static int WhatPutIt(List<Step> steps, string path, int before)
    {
        for (var i = before - 1; i >= 0; i--)
        {
            if (steps[i].NewPath is { } newPath && LocalChanges.Same(newPath, path))
            {
                return i;
            }

            if (LocalChanges.IsAtOrUnder(path, steps[i].Path) || (steps[i].NewPath is { } above && LocalChanges.IsUnder(path, above)))
            {
                return -1;
            }
        }

        return -1;
    }

    private static bool NothingSince(List<Step> steps, int index, params IEnumerable<string> names) =>
        !steps.Skip(index + 1).Any(s => s.Touches(names));
}
