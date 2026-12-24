using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public sealed class UnreportedRenamesTests
{
    private const string Root = @"C:\Drive";

    /// <summary>
    /// Whatever is moved, made and deleted in a drive while nobody is told,
    /// also after changes that were told and not sent yet: the renames found
    /// can be made on the server one after the other, each of something that
    /// is there, to a name that is free. Then each item is there where it is
    /// here, and no file that is still here is gone there.
    /// </summary>
    [Fact]
    public void WhateverIsMoved_TheRenamesFound_BringItThereOnTheServer()
    {
        for (var seed = 0; seed < 6000; seed++)
        {
            new Model(seed).Play();
        }
    }

    private sealed class Model(int seed)
    {
        private sealed record Node(int Id, bool IsFolder);

        private static readonly string[] Names = ["a", "b", "c", "d"];

        private readonly Random _random = new(seed);
        private readonly List<string> _done = [];
        private readonly List<LocalChange> _told = [];
        private readonly HashSet<int> _moved = []; // a file that was not is in sync, and not looked at
        private SortedDictionary<string, Node> _drive = new(StringComparer.OrdinalIgnoreCase);
        private int _ids;

        public void Play()
        {
            for (var i = 0; i < 14; i++)
            {
                Make();
            }

            var store = Copy(_drive);
            var server = Copy(_drive);
            for (var i = _random.Next(3); i > 0; i--)
            {
                Change(told: true);
            }

            foreach (var change in _told)
            {
                Step(server, change.LocalPath, change.NewLocalPath);
            }

            _done.Add("stopped");
            for (var i = _random.Next(1, 8); i > 0; i--)
            {
                Change(told: false);
            }

            SortedDictionary<string, Node> after;
            for (var round = 0; ; round++)
            {
                Check(round < 20, "no end");
                var (renames, taken) = UnreportedRenames.Find(Found(store), _told, path => RowAt(store, path), (path, row) => _drive.GetValueOrDefault(path)?.Id == row.Id);
                after = Copy(server);
                foreach (var (from, to, row) in renames)
                {
                    _done.Add($"  {from} -> {to}");
                    Check(after.GetValueOrDefault(from)?.Id == row.Id, "another one is there");
                    Check(!LocalChanges.IsAtOrUnder(to, from), "into itself");
                    Check(Path.GetDirectoryName(to) is var folder && (folder == Root || (_drive[folder!].IsFolder && after.GetValueOrDefault(folder!) is null or { IsFolder: true })), "no folder for it");
                    if (after.TryGetValue(to, out var there))
                    {
                        Check(!there.IsFolder && !row.IsDirectory && _drive.Values.All(node => node.Id != there.Id), "over another one");
                        after.Remove(to);
                    }

                    Step(after, from, to);
                }

                Check(renames.DistinctBy(r => r.Row.Id).Count() == renames.Count, "renamed twice");
                if (taken is null)
                {
                    break;
                }

                Check(_drive.ContainsKey(taken), $"nothing is at {taken}");
                _done.Add($"aside {taken}");
                Step(_drive, taken, $"{taken} ({round})");
            }

            foreach (var (path, node) in _drive.Where(e => store.Values.Contains(e.Value)))
            {
                Check(after.GetValueOrDefault(path) == node, $"not there: {path}");
            }
        }

        private void Check(bool holds, string what) =>
            Assert.True(holds, $"Seed {seed}: {what}\n{string.Join('\n', _done)}\nhere: {string.Join(", ", _drive.Select(e => $"{e.Key}={e.Value.Id}"))}".Replace(Root + @"\", ""));

        /// <summary>As the engine lists the drive: the folders, level by level, then the files that are not in sync.</summary>
        private IEnumerable<UnreportedRenames.Item> Found(SortedDictionary<string, Node> store) =>
            from entry in _drive
            where entry.Value.IsFolder || _moved.Contains(entry.Value.Id)
            orderby entry.Value.IsFolder descending, entry.Key.Count(c => c == '\\')
            let known = store.FirstOrDefault(e => e.Value == entry.Value).Key
            where known is not null
            select new UnreportedRenames.Item(entry.Key, RowAt(store, known)!);

        private static FileRecord? RowAt(SortedDictionary<string, Node> store, string path) =>
            store.TryGetValue(path, out var node) ? new FileRecord { Id = node.Id, RemotePath = path, LocalPath = path, IsDirectory = node.IsFolder } : null;

        private static SortedDictionary<string, Node> Copy(SortedDictionary<string, Node> side) => new(side, StringComparer.OrdinalIgnoreCase);

        private string AnyPath()
        {
            var folders = _drive.Where(e => e.Value.IsFolder).Select(e => e.Key).Prepend(Root).ToArray();
            return Path.Combine(folders[_random.Next(folders.Length)], Names[_random.Next(Names.Length)]);
        }

        private void Make()
        {
            var path = AnyPath();
            if (_drive.TryAdd(path, new Node(_ids + 1, _random.Next(5) > 1)))
            {
                _done.Add($"make {path}={++_ids}");
            }
        }

        private void Change(bool told)
        {
            if (_drive.Count == 0 || (!told && _random.Next(4) == 0))
            {
                Make();
                return;
            }

            var from = _drive.Keys.ElementAt(_random.Next(_drive.Count));
            var to = _random.Next(5) == 0 ? null : AnyPath();
            if (to is not null && (LocalChanges.IsAtOrUnder(to, from) || (_drive.TryGetValue(to, out var there) && (there.IsFolder || _drive[from].IsFolder))))
            {
                return;
            }

            _done.Add(to is null ? $"delete {from}" : $"move {from} -> {to}");
            if (to is not null && _drive.ContainsKey(to))
            {
                Tell(to, null);
                Step(_drive, to, null);
            }

            Tell(from, to);
            _moved.Add(_drive[from].Id);
            Step(_drive, from, to);

            void Tell(string path, string? newPath)
            {
                if (told)
                {
                    _told.Add(new LocalChange(_told.Count + 1, newPath is null ? LocalChangeKind.Deleted : LocalChangeKind.Renamed, path, newPath, BeforeStart: true));
                }
            }
        }

        private static void Step(SortedDictionary<string, Node> side, string from, string? to)
        {
            foreach (var (path, node) in side.Where(e => LocalChanges.IsAtOrUnder(e.Key, from)).ToList())
            {
                side.Remove(path);
                if (to is not null)
                {
                    side.Add(to + path[from.Length..], node);
                }
            }
        }
    }

    /// <summary>
    /// A folder renamed while nobody was told, and then another one, which was
    /// told, to its old name: the others are found as well.
    /// </summary>
    [Fact]
    public void ANameThatAnotherOneGotSince_KeepsNothingElseFromBeingFound()
    {
        FileRecord Row(string path) => new() { RemotePath = path, LocalPath = $@"{Root}\{path}", IsDirectory = true };
        var (docs, made, pics) = (Row("docs"), Row("new"), Row("pics"));
        var (renames, taken) = UnreportedRenames.Find(
            [new($@"{Root}\archive", docs), new($@"{Root}\docs", made), new($@"{Root}\photos", pics)],
            [new LocalChange(1, LocalChangeKind.Renamed, made.LocalPath, docs.LocalPath)],
            path => new[] { docs, made, pics }.FirstOrDefault(row => row.LocalPath == path),
            (_, _) => false);

        Assert.Null(taken);
        Assert.Equal([new(docs.LocalPath, $@"{Root}\archive", docs), new(pics.LocalPath, $@"{Root}\photos", pics)], renames);
    }

    /// <summary>
    /// A file that got the name of a folder renamed before: what is in the
    /// folder is not taken for something in the file's place, which would
    /// give the folder one conflict name after another.
    /// </summary>
    [Fact]
    public void AFileThatGotAFoldersNameSince_TakesNothingInTheFolder()
    {
        FileRecord Row(string path, bool isDirectory) => new() { RemotePath = path, LocalPath = $@"{Root}\{path}", IsDirectory = isDirectory };
        var (docs, sub, list) = (Row("docs", true), Row(@"docs\x", true), Row("list", false));
        var (renames, taken) = UnreportedRenames.Find(
            [new($@"{Root}\archive", docs), new($@"{Root}\archive\y", sub), new($@"{Root}\docs", list)],
            [new LocalChange(1, LocalChangeKind.Renamed, list.LocalPath, docs.LocalPath)],
            path => new[] { docs, sub, list }.FirstOrDefault(row => row.LocalPath == path),
            (_, _) => false);

        Assert.Null(taken);
        Assert.Equal([new(docs.LocalPath, $@"{Root}\archive", docs), new($@"{Root}\archive\x", $@"{Root}\archive\y", sub)], renames);
    }

    /// <summary>
    /// An item at two places, one of them the one the server has it at: it was
    /// not moved, and nothing in the other one was. At two others, one counts.
    /// </summary>
    [Fact]
    public void ACopy_AndWhatIsInIt_WasNotMoved()
    {
        FileRecord Row(string path) => new() { RemotePath = path, LocalPath = $@"{Root}\{path}", IsDirectory = true };
        var (docs, sub, old, made) = (Row("docs"), Row(@"docs\sub"), Row("old"), Row("made"));
        UnreportedRenames.Item At(string path, FileRecord row) => new($@"{Root}\{path}", row);

        // "docs" came back from the server beside the renamed one, and was not opened yet: nothing in it is there.
        var (renames, taken) = UnreportedRenames.Find(
            [At("copy", docs), At("docs", docs), At("papers", docs), At("y", old), At("z", old), At(@"copy\sub", sub), At(@"docs\new", made), At(@"papers\sub", sub)], [],
            path => new[] { docs, sub, old, made }.FirstOrDefault(row => row.LocalPath == path),
            (path, row) => path == docs.LocalPath && row == docs);

        Assert.Null(taken);
        Assert.Equal([new($@"{Root}\old", $@"{Root}\y", old), new($@"{Root}\made", $@"{Root}\docs\new", made)], renames);
    }
}
