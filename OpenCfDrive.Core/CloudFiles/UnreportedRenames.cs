using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// What was renamed or moved in the drive while the service was stopped, with
/// nobody there for Windows to tell: worked out from where each item is and
/// where the server has it. The renames come in an order that can be made on
/// the server: each to a name that is free there by then, in a folder that is
/// in its place.
/// </summary>
public static class UnreportedRenames
{
    /// <param name="Path">Where the item is.</param>
    /// <param name="Row">What the store has of it.</param>
    public sealed record Item(string Path, FileRecord Row);

    public sealed record Rename(string From, string To, FileRecord Row);

    /// <param name="found">The folders, each before what is in it, then the files.</param>
    /// <param name="waiting">The deletes and renames the server is yet to be told of, in their order.</param>
    /// <param name="rowAt">What the store has at a local path.</param>
    /// <param name="isThere">Whether the item is (also) at this path.</param>
    /// <returns>
    /// The renames; and, where not all can be made in any order, the name that
    /// has to become free here first, as the server keeps something else there:
    /// one of two items that took each other's names, or what was deleted while
    /// the service was stopped, which is not deleted on the server.
    /// </returns>
    public static (IReadOnlyList<Rename> Renames, string? Taken) Find(
        IEnumerable<Item> found, IReadOnlyList<LocalChange> waiting, Func<string, FileRecord?> rowAt, Func<string, FileRecord, bool> isThere)
    {
        var steps = waiting.Select(c => (From: c.LocalPath, To: c.NewLocalPath)).ToList();
        var items = new List<Item>();
        var places = new List<string>(); // where the server has each once the steps are made
        var (rows, copies) = (new HashSet<string>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var item in found)
        {
            // The same item at two places: one is a copy, or its old name came
            // back from the server. That one, and what is in it, moved nowhere.
            var place = steps.Aggregate(item.Row.LocalPath, After);
            if (AtAndAbove(item.Path).Any(copies.Contains) ||
                (!LocalChanges.Same(place, item.Path) && isThere(place, item.Row)) || !rows.Add(item.Row.RemotePath))
            {
                copies.Add(item.Path);
                continue;
            }

            items.Add(item);
            places.Add(LocalChanges.Same(place, item.Path) ? item.Path : place);
        }

        var renames = new List<Rename>();
        while (true)
        {
            var moved = Enumerable.Range(0, items.Count).Where(i => !LocalChanges.Same(places[i], items[i].Path)).ToList();
            if (moved.Count == 0)
            {
                return (renames, null);
            }

            var toMove = moved.Select(i => items[i].Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var toLeave = moved.Select(i => places[i]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? TakenFor(Item item) =>
                AtAndAbove(item.Path).LastOrDefault(toLeave.Contains) ??
                AtAndAbove(item.Path).LastOrDefault(at => Before(steps, at) is { } known && rowAt(known) is { } row &&
                    (at == item.Path ? row.IsDirectory || item.Row.IsDirectory : !row.IsDirectory)); // a file goes over a file, and a folder is any folder's

            var next = moved.FindIndex(i => !AtAndAbove(items[i].Path).Skip(1).Any(toMove.Contains) && TakenFor(items[i]) is null);
            if (next < 0)
            {
                return (renames, TakenFor(items[moved[0]]));
            }

            var ((path, row), from) = (items[moved[next]], places[moved[next]]);
            if (renames.Count == items.Count)
            {
                throw new InvalidOperationException($"No order was found for what was renamed, at '{path}'."); // each is renamed once
            }

            renames.Add(new Rename(from, path, row));
            places[moved[next]] = path;
            if (!places.Any(place => LocalChanges.Same(place, from))) // else another item got the name since: this came first
            {
                steps.Add((from, path));
            }

            for (var i = 0; row.IsDirectory && i < places.Count; i++)
            {
                if (!LocalChanges.Same(places[i], from)) // but for that one
                {
                    places[i] = After(places[i], (from, path));
                }
            }
        }
    }

    internal static IEnumerable<string> AtAndAbove(string path)
    {
        for (var at = path; at is not null; at = Path.GetDirectoryName(at))
        {
            yield return at;
        }
    }

    /// <summary>Where what is at this path is after the step.</summary>
    private static string After(string path, (string From, string? To) step) =>
        step.To is { } to && LocalChanges.IsAtOrUnder(path, step.From) ? to + path[step.From.Length..] : path;

    /// <summary>Where what is at this path after the steps was before them; null where they left nothing.</summary>
    internal static string? Before(IEnumerable<(string From, string? To)> steps, string path)
    {
        foreach (var (from, to) in steps.Reverse())
        {
            if (to is not null && LocalChanges.IsAtOrUnder(path, to))
            {
                path = from + path[to.Length..];
            }
            else if (LocalChanges.IsAtOrUnder(path, from))
            {
                return null;
            }
        }

        return path;
    }
}
