using System.Collections.Concurrent;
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
/// A folder no mark is known of, as all are after an update from a version that
/// kept none, counts as not marked: its mark is acted on once.
/// </summary>
internal sealed class PinMarks
{
    private readonly SqliteMetadataStore _store;

    /// <summary>The marked folders by local path; any other has no mark.</summary>
    private readonly ConcurrentDictionary<string, PinMark> _seen;

    public PinMarks(SqliteMetadataStore store)
    {
        _store = store;
        _seen = new(store.GetPinMarks(), StringComparer.OrdinalIgnoreCase);
    }

    public static PinMark Of(FileAttributes attributes) =>
        ((attributes & CloudSyncEngine.PinnedAttribute) != 0, (attributes & CloudSyncEngine.UnpinnedAttribute) != 0) switch
        {
            (true, false) => PinMark.Keep,
            (false, true) => PinMark.Free,
            _ => PinMark.None,
        };

    /// <summary>The folder has this mark now. True where it had another when it was last seen.</summary>
    public bool Changed(string folder, PinMark mark)
    {
        if (_seen.GetValueOrDefault(folder) == mark)
        {
            return false;
        }

        if (mark == PinMark.None)
        {
            _seen.TryRemove(folder, out _);
        }
        else
        {
            _seen[folder] = mark;
        }

        try
        {
            _store.SetPinMark(folder, mark);
        }
        catch (SqliteException)
        {
            // Known until the service stops, and acted on once more after that.
        }

        return true;
    }

    /// <summary>
    /// A folder was made here, or has this name now. Where it has no mark, the
    /// one kept is of another that had the name before, and would keep the same
    /// mark from being a request once it is set on this one.
    /// </summary>
    public void Came(string folder)
    {
        if (_seen.ContainsKey(folder) && CloudPlaceholderService.AttributesOf(folder) is { } attributes && Of(attributes) == PinMark.None)
        {
            Changed(folder, PinMark.None);
        }
    }

    /// <summary>
    /// The folder is renamed, or about to be, and what is in it with it: the
    /// marks are not new under the new names. Under both, as Windows may refuse
    /// it. (The rows follow once the server has the rename.)
    /// </summary>
    public void Renamed(string folder, string newFolder)
    {
        foreach (var (marked, mark) in _seen)
        {
            if (LocalChanges.IsAtOrUnder(marked, folder))
            {
                _seen[newFolder + marked[folder.Length..]] = mark;
            }
        }
    }
}
