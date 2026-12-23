using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>What a file or folder is marked as, in Explorer's menu or by <c>attrib</c>.</summary>
public enum PinMark
{
    None = 0,

    /// <summary>"Always keep on this device" (<c>attrib +P</c>).</summary>
    Keep = 1,

    /// <summary>"Free up space" (<c>attrib +U</c>).</summary>
    Free = 2,
}

/// <summary>
/// The mark each folder was last seen with. Windows reports any change in a
/// folder as a change of the folder, and does not say that its mark is what
/// changed: only another mark than the last one is a request to act on. Taken
/// for one each time, all below the folder is gone through at every file saved
/// in it, and a file opened in a folder that was once freed is freed again.
///
/// Kept with the folder's row, across restarts, so that the first change of a
/// folder after a start needs no guess. A mark set while the service was
/// stopped is not the one kept, and is acted on then ("Always keep" is by the
/// first full run, whatever is reported: it downloads each kept file that is
/// not here). One from before is, and is left alone. Were nothing kept, the
/// first change after each start would have to count either as a request, which
/// frees what was opened since, or as none, which loses the one made meanwhile.
/// It is kept only once it was acted on (<see cref="ActedOn"/>): where the
/// service stops before that, the rest is done at the first change after.
/// A folder no mark is known of, as all are after an update from a version that
/// kept none, counts as not marked: its mark is acted on once.
///
/// Windows gives a folder the mark of the one it is made in or moved to (a file
/// only "Always keep"). That is no request (<see cref="Came"/>).
/// </summary>
internal sealed class PinMarks
{
    private readonly SqliteMetadataStore _store;
    private readonly object _gate = new();

    /// <summary>What is known of folders, by local path; any other has no mark.</summary>
    private readonly Dictionary<string, Seen> _seen;

    public PinMarks(SqliteMetadataStore store)
    {
        _store = store;
        _seen = store.GetPinMarks().ToDictionary(
            row => row.Key, row => new Seen(row.Value) { ActedOn = true, Kept = true }, StringComparer.OrdinalIgnoreCase);
    }

    public static PinMark Of(FileAttributes attributes) =>
        ((attributes & CloudSyncEngine.PinnedAttribute) != 0, (attributes & CloudSyncEngine.UnpinnedAttribute) != 0) switch
        {
            (true, false) => PinMark.Keep,
            (false, true) => PinMark.Free,
            _ => PinMark.None,
        };

    /// <summary>
    /// The folder has this mark now. True where it had another when it was last
    /// seen: a request, until <see cref="ActedOn"/>.
    /// </summary>
    public bool Changed(string folder, PinMark mark)
    {
        lock (_gate)
        {
            if (LastSeen(folder) == mark)
            {
                return false;
            }

            if (mark == PinMark.None)
            {
                _seen.Remove(folder);
            }
            else
            {
                _seen[folder] = new Seen(mark);
            }

            Keep(folder, PinMark.None);
            return true;
        }
    }

    /// <summary>All that was in the folder when it got this mark was gone through.</summary>
    public void ActedOn(string folder, PinMark mark)
    {
        lock (_gate)
        {
            if (_seen.GetValueOrDefault(folder) is { } seen && seen.Mark == mark)
            {
                seen.ActedOn = true;
                seen.Kept = Keep(folder, mark);
            }
        }
    }

    /// <summary>
    /// A folder was made here, came from another folder, or has this name now.
    /// Where it has no mark, the one kept is of another that had the name
    /// before, and would keep the same mark from being a request once it is set
    /// on this one. Where it has one that is not known, and the folder it is in
    /// has the same, it has it from that: as if it was acted on, or what is
    /// opened in it would be freed at the next change in it.
    /// </summary>
    /// <param name="inFolder">It is new in the folder it is in; else it only has another name.</param>
    public void Came(string folder, bool inFolder)
    {
        if (CloudPlaceholderService.AttributesOf(folder) is not { } attributes || !attributes.HasFlag(FileAttributes.Directory))
        {
            return;
        }

        lock (_gate)
        {
            var mark = Of(attributes);
            if (mark == PinMark.None)
            {
                Changed(folder, PinMark.None);
            }
            else if (inFolder && !_seen.ContainsKey(folder) &&
                     CloudPlaceholderService.AttributesOf(Path.GetDirectoryName(folder)!) is { } above && Of(above) == mark)
            {
                _seen[folder] = new Seen(mark);
                ActedOn(folder, mark);
            }
        }
    }

    /// <summary>
    /// The folder is about to be renamed or moved, and what is in it with it:
    /// the marks are not new under the new names. Under both, as Windows may
    /// refuse it. (The rows follow once the server has the rename.) But one
    /// that was not acted on yet, or not all through, is still a request then:
    /// it goes on at the next change, as nothing is found under the old names.
    /// </summary>
    public void Renamed(string folder, string newFolder)
    {
        lock (_gate)
        {
            if (CloudPlaceholderService.AttributesOf(folder) is { } attributes && Of(attributes) != LastSeen(folder))
            {
                _seen[folder] = new Seen(PinMark.None);
            }

            foreach (var (marked, seen) in _seen.Where(known => LocalChanges.IsAtOrUnder(known.Key, folder)).ToList())
            {
                _seen[newFolder + marked[folder.Length..]] = seen.ActedOn ? new Seen(seen.Mark) { ActedOn = true } : new Seen(PinMark.None);
                if (!seen.ActedOn)
                {
                    _seen[marked] = new Seen(PinMark.None);
                }
            }
        }
    }

    /// <summary>Keeps what could not be kept before: a folder has no row until the server has it, and by its new name until it has the rename.</summary>
    public void KeepTheRest()
    {
        lock (_gate)
        {
            foreach (var (folder, seen) in _seen)
            {
                if (seen is { ActedOn: true, Kept: false })
                {
                    seen.Kept = Keep(folder, seen.Mark);
                }
            }
        }
    }

    private PinMark LastSeen(string folder) => _seen.GetValueOrDefault(folder)?.Mark ?? PinMark.None;

    private bool Keep(string folder, PinMark mark)
    {
        try
        {
            return _store.SetPinMark(folder, mark);
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    /// <summary>What a folder was seen with. Without a mark: a request it had is not over (<see cref="Renamed"/>).</summary>
    private sealed class Seen(PinMark mark)
    {
        public PinMark Mark => mark;

        public bool ActedOn { get; set; }

        /// <summary>The folder's row has it.</summary>
        public bool Kept { get; set; }
    }
}
