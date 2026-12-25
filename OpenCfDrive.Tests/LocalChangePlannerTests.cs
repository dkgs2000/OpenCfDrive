using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// One plan per sync run, as Nextcloud's discovery makes: every item once,
/// read from the drive as it is now, whatever order the drive reported it in.
/// </summary>
public class LocalChangePlannerTests
{
    private static readonly string Root = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "drive");

    // Every change below is reported a second before the run plans it.
    private static readonly DateTimeOffset Now = new(2026, 11, 4, 2, 0, 0, TimeSpan.Zero);

    private sealed class Drive : ILocalSide
    {
        private readonly Dictionary<string, LocalItem> _items = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Hydrating { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> OwnWrites { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Drive File(string relative, long fileId = 0)
        {
            _items[Local(relative)] = new LocalItem(false, fileId);
            return this;
        }

        public Drive Folder(string relative, long fileId = 0)
        {
            _items[Local(relative)] = new LocalItem(true, fileId);
            return this;
        }

        public LocalItem? Find(string localPath) => _items.GetValueOrDefault(localPath);

        public string? NameOf(string localPath) =>
            Path.GetFileName(_items.Keys.FirstOrDefault(path => LocalChanges.Same(path, localPath)));

        public bool Has(long fileId) => _items.Values.Any(item => item.FileId == fileId);

        public bool IsBeingRead(string localPath) => Hydrating.Contains(localPath);

        public bool IsOwnWrite(string localPath) => OwnWrites.Contains(localPath);
    }

    private static string Local(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static LocalChange Changed(string relative) => new(0, LocalChangeKind.Changed, Local(relative));

    private static LocalChange Deleted(string remotePath, long fileId = 0) =>
        new(0, LocalChangeKind.Deleted, Local(remotePath.TrimEnd('/')), null, remotePath, fileId, remotePath.EndsWith('/'));

    private static LocalChange Renamed(string remotePath, string newRelative) =>
        new(0, LocalChangeKind.Renamed, Local(remotePath.TrimEnd('/')), Local(newRelative), remotePath, 0, remotePath.EndsWith('/'));

    /// <summary>The changes as reported, in this order.</summary>
    private static List<LocalChange> InOrder(params LocalChange[] changes) =>
        changes.Select((change, index) => change with
        {
            Seq = index + 1,
            RecordedAt = change.RecordedAt == default ? Now - TimeSpan.FromSeconds(1) : change.RecordedAt,
        }).ToList();

    private static IEnumerable<T[]> Orders<T>(T[] items) =>
        items.Length <= 1
            ? [items]
            : items.SelectMany((item, index) => Orders(items.Where((_, i) => i != index).ToArray()).Select(rest => rest.Prepend(item).ToArray()));

    /// <summary>
    /// Explorer deletes the files of a folder, then tries the folders, the
    /// outer one first: those that still had a folder in them stay, empty.
    /// </summary>
    [Fact]
    public void FoldersExplorerTriedBeforeTheFoldersInThem_AreLeftBehind_InnermostFirst()
    {
        var changes = InOrder(
            Deleted("repo/a.txt", 11), Deleted("repo/sub/deep/b.txt", 12),
            Deleted("repo/", 1), Deleted("repo/other/", 2), Deleted("repo/sub/", 3), Deleted("repo/sub/deep/", 4));
        Assert.Equal(["repo/sub/", "repo/"], LeftBehind(changes).Select(c => c.RemotePath));

        // Deleted from the inside out, as others do, none is.
        Assert.Empty(LeftBehind(InOrder(
            Deleted("repo/sub/b.txt", 12), Deleted("repo/sub/", 3), Deleted("repo/a.txt", 11), Deleted("repo/", 1))));
    }

    /// <summary>
    /// What was deleted in a folder may be sent before the folder is empty: it
    /// is known from then on. Until a file goes from it, which says it had some.
    /// </summary>
    [Fact]
    public void AFolderKnownToBeLeftBehind_StaysSo_UntilAFileGoesFromIt()
    {
        var folder = Deleted("docs/", 1);
        Assert.Empty(LeftBehind(InOrder(folder)));
        Assert.Single(LeftBehind(InOrder(folder), known: true));
        Assert.Empty(LeftBehind(InOrder(folder, Deleted("docs/a.txt", 11)), known: true));
        Assert.Empty(LeftBehind(InOrder(folder, Renamed("docs/a.txt", "a.txt")), known: true));
        Assert.Empty(LeftBehind(InOrder(folder, Renamed("docs/a.txt", "a.txt"), Deleted("docs/sub/", 2))));
    }

    /// <summary>
    /// <c>rd docs</c> is refused, <c>del docs\a.txt</c> is sent, and <c>rd docs\sub</c>
    /// comes after that: the folder had a file when it was tried, and stays.
    /// </summary>
    [Fact]
    public void AFolderThatHadAFileWhenItWasTried_IsNotLeftBehind_OnceThatIsSentEither()
    {
        var known = new Dictionary<long, bool>();
        var (folder, file, sub) = (Deleted("docs/", 1), Deleted("docs/a.txt", 11), Deleted("docs/sub/", 2));
        Assert.Empty(LocalChangePlanner.LeftBehind(InOrder(folder, file), known));
        Assert.Empty(LocalChangePlanner.LeftBehind(InOrder(folder), known));
        Assert.Empty(LocalChangePlanner.LeftBehind(InOrder(folder, sub), known));

        // Nothing is kept of a delete that is done with.
        LocalChangePlanner.LeftBehind([], known);
        Assert.Empty(known);
    }

    /// <param name="known">What an earlier run found out about the first of them.</param>
    private static IReadOnlyList<LocalChange> LeftBehind(List<LocalChange> changes, bool? known = null) =>
        LocalChangePlanner.LeftBehind(changes, known is { } was ? new Dictionary<long, bool> { [1] = was } : []);

    /// <summary>A program tried to remove a folder that still had files, and then deleted those: the folder itself was refused, and stays.</summary>
    [Fact]
    public void AFolderThatHadFilesWhenItWasTried_IsNotLeftBehind()
    {
        Assert.Empty(LeftBehind(InOrder(Deleted("docs/", 1), Deleted("docs/a.txt", 11))));
        Assert.Empty(LeftBehind(InOrder(Deleted("docs/", 1), Deleted("docs/sub/a.txt", 11), Deleted("docs/sub/", 2))));
        Assert.Empty(LeftBehind(InOrder(Deleted("docs/", 1), Deleted("docs/sub/", 2), Deleted("docs/a.txt", 11))));
    }

    /// <summary>A first delete of the folder was refused; then Explorer deletes it. It is the last try that counts.</summary>
    [Fact]
    public void AFolderTriedAgain_OnceItsFilesAreGone_IsLeftBehind()
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        var known = new Dictionary<long, bool>();
        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        Assert.Empty(LocalChangePlanner.LeftBehind(changes.Pending(), known));
        changes.Deleted(Local("docs/a.txt"), "docs/a.txt", 11, isDirectory: false);
        Assert.Empty(LocalChangePlanner.LeftBehind(changes.Pending(), known));

        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        changes.Deleted(Local("docs/sub"), "docs/sub/", 2, isDirectory: true);
        Assert.Equal("docs/", Assert.Single(LocalChangePlanner.LeftBehind(changes.Pending(), known)).RemotePath);
        Assert.Equal(["docs/a.txt", "docs/", "docs/sub/"], changes.Pending().Select(c => c.RemotePath));

        // Also after a restart, and nothing is left in the journal of the first try.
        var restarted = new LocalChanges(temp.Store);
        restarted.LoadJournal();
        Assert.Equal(["docs/a.txt", "docs/", "docs/sub/"], restarted.Pending().Select(c => c.RemotePath));
        Assert.Single(LocalChangePlanner.LeftBehind(restarted.Pending(), new Dictionary<long, bool>()));

        restarted.Complete(restarted.Pending());
        Assert.Empty(temp.Store.GetPendingChanges());
    }

    /// <summary>
    /// A folder is deleted, another one is renamed to its name and deleted too:
    /// each delete has its place, also after a restart.
    /// </summary>
    [Fact]
    public void TwoFoldersDeletedUnderOneName_AreBothKept()
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        changes.Renamed(Local("papers"), Local("docs"), "papers/", null, 2);
        changes.Deleted(Local("docs"), "docs/", 2, isDirectory: true);
        var restarted = new LocalChanges(temp.Store);
        restarted.LoadJournal();
        foreach (var pending in new[] { changes.Pending(), restarted.Pending() })
        {
            Assert.Equal([LocalChangeKind.Deleted, LocalChangeKind.Renamed, LocalChangeKind.Deleted], pending.Select(c => c.Kind));
            var plan = LocalChangePlanner.Plan(pending, new Drive(), DateTimeOffset.UtcNow);
            Assert.Equal([Local("docs"), Local("papers")], plan.Steps.Cast<PlannedDelete>().Select(d => d.LocalPath));
        }
    }

    /// <summary>
    /// A folder is refused, something is moved out of it, and it is deleted:
    /// on the server the move comes first too, or what was moved would go with
    /// the folder.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatWasMovedOutOfAFolder_BetweenTwoTriesToDeleteIt_IsMovedFirst(bool restarted)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        changes.Renamed(Local("docs/keep"), Local("keep"), "docs/keep/", null, 3);
        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        changes.Deleted(Local("docs/sub"), "docs/sub/", 2, isDirectory: true);
        if (restarted)
        {
            changes = new LocalChanges(temp.Store);
            changes.LoadJournal();
        }

        var plan = LocalChangePlanner.Plan(changes.Pending(), new Drive().Folder("keep", fileId: 3), DateTimeOffset.UtcNow);
        Assert.Equal(Local("docs/keep"), Assert.IsType<PlannedMove>(plan.Steps[0]).OldLocalPath);
        Assert.Equal(Local("docs"), Assert.IsType<PlannedDelete>(plan.Steps[1]).LocalPath);
        Assert.Equal(2, plan.Steps.Count);
    }

    /// <summary>
    /// A delete is refused (a folder that is not empty, a file that is read
    /// only), and the item is renamed after that: it is renamed on the server,
    /// not deleted there. Also where the service stops in between.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void WhatWasRenamed_AfterItsDeleteWasRefused_IsNotDeleted(bool folder, bool restarted)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        var slash = folder ? "/" : "";
        changes.Deleted(Local("docs"), "docs" + slash, 1, folder);
        changes.Renamed(Local("docs"), Local("papers"), "docs" + slash, null, 1);
        changes = restarted ? Restarted(temp) : changes;

        var drive = folder ? new Drive().Folder("papers", fileId: 1) : new Drive().File("papers", fileId: 1);
        var plan = LocalChangePlanner.Plan(changes.Pending(), drive, DateTimeOffset.UtcNow);
        var move = Assert.IsType<PlannedMove>(Assert.Single(plan.Steps));
        Assert.Equal((Local("docs"), Local("papers")), (move.OldLocalPath, move.NewLocalPath));
        Assert.Contains("never left the drive", Assert.Single(plan.Dropped).Reason);
    }

    /// <summary>
    /// A file was to replace another by a rename, which Windows refused (that
    /// one is open): both are as they were, and stay so on the server.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARenameOverAnotherFile_ThatWasRefused_ChangesNeither(bool restarted)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("b.txt"), "b.txt", 2, isDirectory: false);
        changes.Renamed(Local("a.txt"), Local("b.txt"), "a.txt", null, 1);
        changes = restarted ? Restarted(temp) : changes;

        var drive = new Drive().File("a.txt", fileId: 1).File("b.txt", fileId: 2);
        var plan = LocalChangePlanner.Plan(changes.Pending(), drive, DateTimeOffset.UtcNow + LocalChangePlanner.LeaveTimeout);
        Assert.Empty(plan.Steps);
        Assert.Empty(plan.Uploads);
        Assert.Equal(2, plan.Dropped.Count);
    }

    /// <summary>
    /// ...also where the first is at neither name after a restart, as it was
    /// renamed or deleted while the service was stopped, which nobody reports.
    /// The other one is still there: it was not replaced, here or on the server.
    /// </summary>
    [Theory]
    [InlineData("c.txt")]
    [InlineData(null)]
    public void ARenameOverAnotherFile_ThatWasRefused_IsNotSent_IfTheFileLeftWhileTheServiceWasStopped(string? renamedTo)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("b.txt"), "b.txt", 2, isDirectory: false);
        changes.Renamed(Local("a.txt"), Local("b.txt"), "a.txt", null, 1);

        var drive = new Drive().File("b.txt", fileId: 2);
        drive = renamedTo is null ? drive : drive.File(renamedTo, fileId: 1);
        var plan = LocalChangePlanner.Plan(Restarted(temp).Pending(), drive, DateTimeOffset.UtcNow + LocalChangePlanner.LeaveTimeout);
        Assert.Empty(plan.Steps);
        Assert.Equal(2, plan.Dropped.Count);
    }

    /// <summary>One that was made is sent, whatever became of the file since, under its new name.</summary>
    [Theory]
    [InlineData(1L)]
    [InlineData(9L)]
    [InlineData(null)]
    public void ARenameOverAnotherFile_BeforeTheServiceWasStopped_IsSent(long? thereNow)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("b.txt"), "b.txt", 2, isDirectory: false);
        changes.Renamed(Local("a.txt"), Local("b.txt"), "a.txt", null, 1);

        var drive = thereNow is { } id ? new Drive().File("b.txt", fileId: id) : new Drive();
        var plan = LocalChangePlanner.Plan(Restarted(temp).Pending(), drive, DateTimeOffset.UtcNow);
        var move = Assert.Single(plan.Steps.OfType<PlannedMove>());
        Assert.Equal((Local("a.txt"), Local("b.txt")), (move.OldLocalPath, move.NewLocalPath));
        Assert.DoesNotContain(plan.Dropped, dropped => dropped.Changes.Any(change => change.Kind == LocalChangeKind.Renamed));
    }

    /// <summary>
    /// A file has another's name for a while, whose delete had been refused, and
    /// goes on to a third: that one is back at its name, but was not in the way.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARenameToANameThatWasFreeForAWhile_IsSent(bool restarted)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("b.txt"), "b.txt", 2, isDirectory: false);
        changes.Renamed(Local("b.txt"), Local("aside.txt"), "b.txt", null, 2);
        changes.Renamed(Local("a.txt"), Local("b.txt"), "a.txt", null, 1);
        changes.Renamed(Local("b.txt"), Local("c.txt"), "a.txt", null, 1);
        changes.Renamed(Local("aside.txt"), Local("b.txt"), "b.txt", null, 2);
        changes = restarted ? Restarted(temp) : changes;

        var drive = new Drive().File("b.txt", fileId: 2).File("c.txt", fileId: 1);
        var plan = LocalChangePlanner.Plan(changes.Pending(), drive, DateTimeOffset.UtcNow + LocalChangePlanner.LeaveTimeout);
        Assert.Equal(
            [("b.txt", "aside.txt"), ("a.txt", "c.txt"), ("aside.txt", "b.txt")],
            plan.Steps.Cast<PlannedMove>().Select(move => (Path.GetFileName(move.OldLocalPath), Path.GetFileName(move.NewLocalPath))));
    }

    /// <summary>
    /// What is done to an item while the service is stopped, nobody reports: one
    /// that was renamed before that, and is replaced or gone now, was renamed
    /// all the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatWasRenamed_AndReplacedOrRemovedWhileTheServiceWasStopped_WasRenamed(bool replaced)
    {
        using var temp = new TempDatabase();
        new LocalChanges(temp.Store).Renamed(Local("a.txt"), Local("b.txt"), "a.txt", null, 1);
        var drive = replaced ? new Drive().File("b.txt", fileId: 9) : new Drive();
        var plan = LocalChangePlanner.Plan(Restarted(temp).Pending(), drive, DateTimeOffset.UtcNow);
        var move = Assert.IsType<PlannedMove>(Assert.Single(plan.Steps));
        Assert.Equal((Local("a.txt"), Local("b.txt")), (move.OldLocalPath, move.NewLocalPath));
    }

    /// <summary>
    /// A folder's delete was refused, and it was renamed while the service was
    /// stopped, which nobody reports: it is in the drive, so it is not deleted
    /// on the server. One that is not in the drive any more is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFolderDeletedBeforeTheServiceWasStopped_IsNotDeleted_IfItIsInTheDrive(bool renamed)
    {
        using var temp = new TempDatabase();
        new LocalChanges(temp.Store).Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        var drive = renamed ? new Drive().Folder("papers", fileId: 1) : new Drive().Folder("papers", fileId: 2);
        var plan = LocalChangePlanner.Plan(Restarted(temp).Pending(), drive, DateTimeOffset.UtcNow);
        Assert.Equal(renamed ? 0 : 1, plan.Deletes.Count());
        Assert.Equal(renamed ? 1 : 0, plan.Dropped.Count);
    }

    /// <summary>Renamed, renamed back, and renamed again: each has its place, also after a restart.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenamedBackAndForth_ItHasItsLastName(bool restarted)
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Renamed(Local("a"), Local("b"), "a/", null, 1);
        changes.Renamed(Local("b"), Local("a"), "a/", null, 1);
        changes.Renamed(Local("a"), Local("b"), "a/", null, 1);
        changes = restarted ? Restarted(temp) : changes;

        var plan = LocalChangePlanner.Plan(changes.Pending(), new Drive().Folder("b", fileId: 1), DateTimeOffset.UtcNow);
        var move = Assert.IsType<PlannedMove>(Assert.Single(plan.Steps));
        Assert.Equal((Local("a"), Local("b")), (move.OldLocalPath, move.NewLocalPath));
    }

    /// <summary>
    /// Renamed again while the service was stopped, which is found at the start
    /// from where the journal says the folder is: the server gets one rename,
    /// from the name it knows.
    /// </summary>
    [Fact]
    public void RenamedAgain_WhileTheServiceIsStopped_IsOneRename()
    {
        using var temp = new TempDatabase();
        new LocalChanges(temp.Store).Renamed(Local("docs"), Local("papers"), "docs/", null, 1);
        var changes = Restarted(temp);
        changes.Renamed(Local("papers"), Local("archive"), "docs/", null, 1, beforeStart: true);

        var plan = LocalChangePlanner.Plan(changes.Pending(), new Drive().Folder("archive", fileId: 1), DateTimeOffset.UtcNow);
        var move = Assert.IsType<PlannedMove>(Assert.Single(plan.Steps));
        Assert.Equal((Local("docs"), Local("archive")), (move.OldLocalPath, move.NewLocalPath));
    }

    /// <summary>
    /// What a look at the drive finds renamed goes after what the journal kept
    /// and is told apart from what is reported since the start: a rename that
    /// has to do with a name in that, or builds on one that does, is left out.
    /// </summary>
    [Fact]
    public void ARenameFoundAtTheStart_IsLeftOut_WhereANameWasUsedSince()
    {
        using var temp = new TempDatabase();
        new LocalChanges(temp.Store).Renamed(Local("journal"), Local("before"), "journal/", null, 1);
        var changes = Restarted(temp);
        changes.Renamed(Local("new"), Local("docs"), "new/", null, 2);
        changes.Changed(Local("a/written.txt"));

        UnreportedRenames.Rename Found(string from, string to) => new(Local(from), Local(to), new FileRecord { RemotePath = from + "/" });
        var leftOut = changes.RenamedUnreported(
            [Found("before", "journal2"), Found("docs", "docs-old"), Found("a", "b"), Found("docs-old/sub", "c"), Found("c/x", "y"), Found("b/x", "z")],
            path => 7);

        Assert.Equal(["docs-old", "c", "y"], leftOut.Select(r => Path.GetRelativePath(Root, r.To)));
        Assert.Equal(
            [("journal", "before", true), ("new", "docs", false), ("before", "journal2", true), ("a", "b", true), ("b/x", "z", true)],
            changes.Pending().Where(c => c.Kind == LocalChangeKind.Renamed)
                .Select(c => (Path.GetRelativePath(Root, c.LocalPath).Replace('\\', '/'), Path.GetRelativePath(Root, c.NewLocalPath!).Replace('\\', '/'), c.BeforeStart)));
        Assert.Equal(7, changes.Pending().Last(c => c.Kind == LocalChangeKind.Renamed).FileId);
        Assert.Equal([true, true, true, false, false], new[] { "new", "docs/sub", "", "b", "journal" }.Select(name => changes.WasReportedAt(Local(name).TrimEnd('\\'))));
    }

    /// <summary>
    /// An item renamed, another one renamed to its name, and then, while the
    /// service was stopped, that one renamed and the first one back: its first
    /// rename was made, or the other could not have had the name.
    /// </summary>
    [Fact]
    public void ARenameUndone_AfterAnotherTookTheName_WasMade()
    {
        var before = InOrder(Renamed("c", "b") with { FileId = 1, BeforeStart = true }, Renamed("a", "c") with { FileId = 2, BeforeStart = true });
        var atStart = LocalChangePlanner.Plan(before, new Drive().File("c", 1), Now + LocalChangePlanner.LeaveTimeout);
        Assert.Empty(atStart.Dropped);
        Assert.Empty(atStart.Later);
        Assert.Equal(["c -> b", "a -> c"], Steps(atStart));
    }

    /// <summary>
    /// Windows refused to replace a file, which is still in the drive: neither
    /// its delete nor the rename onto it was made, whatever either was renamed
    /// to since, and whatever took the name of the one that was to replace it.
    /// (x: 1, y: 2, z: 3; the drive as it is at the start.)
    /// </summary>
    [Theory]
    [InlineData("x=3 y=2", "z -> x", "z -> x")] // while stopped: move z over x
    [InlineData("x=2", "y -> x", "y -> x")] // while stopped: move y over x
    [InlineData("old=2", "y -> old", "y -> old")] // y renamed, then x deleted while stopped
    [InlineData("old=2 w=1", "y -> old, x -> w", "y -> old, x -> w")]
    [InlineData("old=2 y=1", "y -> old, x -> y", "y -> old, x -> y")]
    public void AReplacementWindowsRefused_IsNotMade_WhateverIsRenamedAfterIt(string drive, string renamed, string expected)
    {
        var ids = new Dictionary<string, long> { ["x"] = 1, ["y"] = 2, ["z"] = 3 };
        var side = new Drive();
        foreach (var item in drive.Split(' ').Select(item => item.Split('=')))
        {
            side.File(item[0], long.Parse(item[1]));
        }

        var changes = InOrder([
            Deleted("y") with { FileId = 2, BeforeStart = true }, Renamed("x", "y") with { FileId = 1, BeforeStart = true },
            .. renamed.Split(", ").Select(r => r.Split(" -> ")).Select(r => Renamed(r[0], r[1]) with { FileId = ids[r[0]], BeforeStart = true })]);
        Assert.Equal(expected.Split(", "), Steps(LocalChangePlanner.Plan(changes, side, Now + LocalChangePlanner.LeaveTimeout)));
    }

    /// <summary>
    /// That another folder has the name of one whose delete was reported says
    /// that it left the name, not that it was deleted: it is in the drive.
    /// </summary>
    [Fact]
    public void AFolderStillInTheDrive_WasNotDeleted_AlsoWhereAnotherHasItsName()
    {
        var changes = InOrder(
            Deleted("docs") with { FileId = 5, IsDirectory = true, BeforeStart = true },
            Renamed("new", "docs") with { FileId = 6, IsDirectory = true, BeforeStart = true });
        var plan = LocalChangePlanner.Plan(changes, new Drive().Folder("docs", 6).Folder("papers", 5), Now + LocalChangePlanner.LeaveTimeout);
        Assert.Equal(["new -> docs"], Steps(plan));
    }

    /// <summary>The service was stopped and started: only what the journal kept is known.</summary>
    private static LocalChanges Restarted(TempDatabase temp)
    {
        var changes = new LocalChanges(temp.Store);
        changes.LoadJournal();
        return changes;
    }

    /// <summary>A file replaced by a rename is reported by that and by its own delete: it counts where it was first.</summary>
    [Fact]
    public void AFileReportedTwice_CountsWhereItWasFirst()
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("a.txt"), "a.txt", 1, isDirectory: false);
        changes.Renamed(Local("new.tmp"), Local("a.txt"), "new.tmp", null, 2);
        changes.Deleted(Local("a.txt"), "a.txt", 1, isDirectory: false);
        Assert.Equal([LocalChangeKind.Deleted, LocalChangeKind.Renamed], changes.Pending().Select(c => c.Kind));
    }

    /// <summary>
    /// The service stops between Explorer's delete and the run that sends it.
    /// The folder left behind is still known for the one deleted; and where it
    /// cannot go, what was deleted in it does.
    /// </summary>
    [Fact]
    public void AfterARestart_AFolderLeftBehind_IsStillFound_AndTheDeletesInItAreSent()
    {
        using var temp = new TempDatabase();
        var changes = new LocalChanges(temp.Store);
        changes.Deleted(Local("docs/a.txt"), "docs/a.txt", 11, isDirectory: false);
        changes.Deleted(Local("docs"), "docs/", 1, isDirectory: true);
        changes.Deleted(Local("docs/sub"), "docs/sub/", 2, isDirectory: true);

        var restarted = new LocalChanges(temp.Store);
        restarted.LoadJournal();
        Assert.Equal("docs/", Assert.Single(LocalChangePlanner.LeftBehind(restarted.Pending(), new Dictionary<long, bool>())).RemotePath);

        var plan = LocalChangePlanner.Plan(restarted.Pending(), new Drive().Folder("docs", fileId: 1), DateTimeOffset.UtcNow);
        Assert.Equal([Local("docs/a.txt"), Local("docs/sub")], plan.Deletes.Select(d => d.LocalPath));
        Assert.Equal("docs/", Assert.Single(plan.Later).RemotePath);
    }

    private sealed class TempDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"opencfdrive-changes-{Guid.NewGuid():N}.db");

        public TempDatabase()
        {
            Store = new SqliteMetadataStore(_path);
            Store.Initialize();
        }

        public SqliteMetadataStore Store { get; }

        public void Dispose() => SqliteMetadataStore.Delete(_path);
    }

    [Fact]
    public void AFolderDeletedWithWhatIsInIt_IsOneDelete_InEveryOrderReported()
    {
        // C10: the drive reports the folder, its subfolder and each file.
        LocalChange[] reported =
        [
            Deleted("f/sub/y.txt", fileId: 4),
            Deleted("f/sub/", fileId: 3),
            Deleted("f/x.txt", fileId: 2),
            Deleted("f/", fileId: 1),
        ];

        foreach (var order in Orders(reported))
        {
            var plan = LocalChangePlanner.Plan(InOrder(order), new Drive(), Now);

            var delete = Assert.Single(plan.Deletes);
            Assert.Equal((Local("f"), true), (delete.LocalPath, delete.IsDirectory));
            Assert.Equal(4, delete.From.Count);
            Assert.Empty(plan.Moves);
            Assert.Empty(plan.Folders);
            Assert.Empty(plan.Uploads);
        }
    }

    [Fact]
    public void ADeletedFile_ThatIsBackAsAnotherFile_IsUploaded_NotDeleted()
    {
        // C13: a save that replaces the file.
        var plan = LocalChangePlanner.Plan(
            InOrder(Deleted("safe.txt", fileId: 10)),
            new Drive().File("safe.txt", fileId: 11), Now);

        Assert.Empty(plan.Deletes);
        Assert.Equal(Local("safe.txt"), Assert.Single(plan.Uploads).LocalPath);
        Assert.Contains("was replaced by a new item", Assert.Single(plan.Dropped).Reason);
    }

    [Fact]
    public void ADeletedFileStillThere_Waits_ThenIsKeptOnceTheDeleteHasFailed()
    {
        // C12: a move out of the drive downloads the file before it goes.
        var drive = new Drive().File("leaving.txt", fileId: 10);
        var plan = LocalChangePlanner.Plan(InOrder(Deleted("leaving.txt", fileId: 10)), drive, Now);
        Assert.Single(plan.Later);
        Assert.Empty(plan.Deletes);

        var failed = Deleted("leaving.txt", fileId: 10) with { RecordedAt = Now - LocalChangePlanner.LeaveTimeout };
        plan = LocalChangePlanner.Plan(InOrder(failed), drive, Now);
        Assert.Empty(plan.Later);
        Assert.Empty(plan.Deletes);
        Assert.Empty(plan.Uploads);
        Assert.Contains("never left the drive", Assert.Single(plan.Dropped).Reason);
    }

    /// <summary>
    /// A folder on its way out of the drive: Windows says so first, then lists
    /// its subfolders and downloads its files. However long that takes, the
    /// delete is kept until nothing was read in it for a while.
    /// </summary>
    [Fact]
    public void AFolderLeavingTheDrive_IsWaitedFor_AsLongAsItIsRead()
    {
        using var temp = new TempDatabase();
        var time = new ManualTime();
        var changes = new LocalChanges(temp.Store, time);
        changes.Deleted(Local("docs"), "docs/", 5, isDirectory: true);
        changes.Deleted(Local("other"), "other/", 6, isDirectory: true);
        var drive = new Drive().Folder("docs", fileId: 5).Folder("other", fileId: 6);
        IEnumerable<string> Waiting() => LocalChangePlanner.Plan(changes.Pending(), drive, time.GetUtcNow()).Later.Select(c => c.RemotePath!);

        for (var file = 0; file < 5; file++)
        {
            time.Pass(LocalChangePlanner.LeaveTimeout - TimeSpan.FromSeconds(1));
            changes.WasRead(Local($"docs/sub/{file}.txt"));
        }

        time.Pass(TimeSpan.FromSeconds(1));
        Assert.Equal(["docs/"], Waiting());
        Assert.Contains("'other/' never left the drive", Assert.Single(LocalChangePlanner.Plan(changes.Pending(), drive, time.GetUtcNow()).Dropped).Reason);

        time.Pass(LocalChangePlanner.LeaveTimeout);
        Assert.Empty(Waiting());
    }

    [Fact]
    public void ARenameOfARename_IsOneMove()
    {
        // The second rename is reported under the item's server path still.
        var plan = LocalChangePlanner.Plan(
            InOrder(Renamed("a.txt", "b.txt"), Renamed("a.txt", "c.txt") with { LocalPath = Local("b.txt") }),
            new Drive().File("c.txt"), Now);

        var move = Assert.Single(plan.Moves);
        Assert.Equal((Local("a.txt"), Local("c.txt")), (move.OldLocalPath, move.NewLocalPath));
        Assert.Equal(2, move.From.Count);
    }

    [Fact]
    public void RenamedBack_IsNothing()
    {
        var plan = LocalChangePlanner.Plan(
            InOrder(Renamed("a.txt", "b.txt"), Renamed("a.txt", "a.txt") with { LocalPath = Local("b.txt") }),
            new Drive().File("a.txt"), Now);

        Assert.Empty(plan.Moves);
        Assert.Equal(2, plan.Dropped.Sum(d => d.Changes.Count));
    }

    [Fact]
    public void RenamedThenEdited_IsMovedBeforeItIsUploaded()
    {
        // C19 and C24: the edit goes up under the new name, after the move.
        var plan = LocalChangePlanner.Plan(
            InOrder(Renamed("a.txt", "b.txt"), Changed("b.txt")),
            new Drive().File("b.txt"), Now);

        Assert.Equal(Local("b.txt"), Assert.Single(plan.Moves).NewLocalPath);
        Assert.Equal(Local("b.txt"), Assert.Single(plan.Uploads).LocalPath);
    }

    [Fact]
    public void RenamedThenDeleted_DeletesItUnderItsOldName()
    {
        var plan = LocalChangePlanner.Plan(
            InOrder(Renamed("a.txt", "b.txt"), Deleted("b.txt")),
            new Drive(), Now);

        Assert.Empty(plan.Moves);
        var delete = Assert.Single(plan.Deletes);
        Assert.Equal(Local("a.txt"), delete.LocalPath);
        Assert.Equal(2, delete.From.Count);
    }

    [Fact]
    public void ARenameThatDidNotHappen_IsDropped()
    {
        var plan = LocalChangePlanner.Plan(InOrder(Renamed("a.txt", "b.txt")), new Drive().File("a.txt"), Now);

        Assert.Empty(plan.Moves);
        Assert.Contains("was not renamed after all", Assert.Single(plan.Dropped).Reason);
    }

    /// <summary>
    /// A file is moved into a new folder, that folder goes elsewhere, and
    /// another file gets the name: the watcher tells of the folder a moment
    /// after it was done, and a run can look at the drive before that. It was
    /// taken for refused then, and the file stayed on the server where it was.
    /// </summary>
    [Fact]
    public void WhatWentOnFromItsNewName_WaitsUntilThatIsReported()
    {
        var into = Renamed("c/4.txt", "b/N/4.txt") with { FileId = 7 };
        var along = into with { LocalPath = Local("b/N/4.txt"), NewLocalPath = Local("a/N/4.txt") };
        var taken = Renamed("5.txt", "c/4.txt") with { FileId = 5 };
        var other = Renamed("6.txt", "d.txt") with { FileId = 6 };
        var drive = new Drive().File("a/N/4.txt", 7).File("b/N/4.txt", 9).File("c/4.txt", 5).File("d.txt", 6);

        // What was reported of its names after it waits too: the server still has the file there.
        var plan = LocalChangePlanner.Plan(InOrder(into, taken, other, Changed("b/N/4.txt")), drive, Now);
        Assert.Equal(["6.txt -> d.txt"], Steps(plan));
        Assert.Empty(plan.Uploads);
        Assert.Empty(plan.Dropped);
        Assert.Equal([1L, 2L, 4L], plan.Later.Select(c => c.Seq));

        plan = LocalChangePlanner.Plan(InOrder(into, along, taken, Changed("b/N/4.txt")), drive, Now);
        Assert.Equal(["c/4.txt -> a/N/4.txt", "5.txt -> c/4.txt"], Steps(plan));
        Assert.Single(plan.Uploads);
        Assert.Empty(plan.Later);

        // Gone from the drive: its delete is still to come.
        Assert.Single(LocalChangePlanner.Plan(InOrder(into), new Drive(), Now).Later);

        // Not for ever.
        plan = LocalChangePlanner.Plan(InOrder(into), drive, Now + LocalChangePlanner.LeaveTimeout);
        Assert.Empty(plan.Later);
        Assert.Contains("was not renamed after all", Assert.Single(plan.Dropped).Reason);
    }

    [Fact]
    public void AMoveReportedAsDeleteAndCreate_IsOneMove()
    {
        // Moved out of the drive and back in elsewhere: told by the file id.
        var plan = LocalChangePlanner.Plan(
            InOrder(Deleted("client/move-me.txt", 7), Changed("docs/moved.txt")),
            new Drive().File("docs/moved.txt", 7), Now);

        var move = Assert.Single(plan.Moves);
        Assert.Equal((Local("client/move-me.txt"), Local("docs/moved.txt")), (move.OldLocalPath, move.NewLocalPath));
        Assert.Empty(plan.Deletes);
    }

    [Theory]
    [InlineData(7L, 9L)]
    [InlineData(0L, 0L)] // neither id is known
    public void ADeleteAndAnUnrelatedNewFile_StayADeleteAndAnUpload(long deletedId, long newId)
    {
        var plan = LocalChangePlanner.Plan(
            InOrder(Deleted("old.txt", deletedId), Changed("new.txt")),
            new Drive().File("new.txt", newId), Now);

        Assert.Empty(plan.Moves);
        Assert.Equal(Local("old.txt"), Assert.Single(plan.Deletes).LocalPath);
        Assert.Equal(Local("new.txt"), Assert.Single(plan.Uploads).LocalPath);
    }

    private static string[] Steps(LocalChangePlan plan) => plan.Steps.Select(step => step switch
    {
        PlannedMove move => $"{Path.GetRelativePath(Root, move.OldLocalPath)} -> {Path.GetRelativePath(Root, move.NewLocalPath)}",
        PlannedDelete delete => $"delete {Path.GetRelativePath(Root, delete.LocalPath)}",
        _ => "?",
    }).Select(step => step.Replace('\\', '/')).ToArray();

    [Fact]
    public void AProgramSavingThroughATemporaryFile_DeletesNothing()
    {
        // Word: the old version is renamed away, the new one takes the name,
        // the old one is deleted. That delete, sent under the old name and
        // tried again after a failure, once deleted the new version.
        var plan = LocalChangePlanner.Plan(
            InOrder(Changed("new.tmp"), Renamed("doc.txt", "old.tmp"), Renamed("new.tmp", "doc.txt"), Deleted("old.tmp")),
            new Drive().File("doc.txt"), Now);

        Assert.Equal(["new.tmp -> doc.txt"], Steps(plan));
        Assert.Equal(Local("doc.txt"), Assert.Single(plan.Uploads).LocalPath);

        // Done with only once the new one is there: it can be deleted too
        // before that, and then the server's goes.
        Assert.Equal(3, Assert.Single(plan.Moves).From.Count);
        plan = LocalChangePlanner.Plan(
            InOrder(Changed("new.tmp"), Renamed("doc.txt", "old.tmp"), Renamed("new.tmp", "doc.txt"), Deleted("old.tmp"), Deleted("doc.txt")),
            new Drive(), Now);
        Assert.Equal(["delete doc.txt", "delete new.tmp"], Steps(plan));
    }

    [Fact]
    public void WhatTakesTheNameOfAnother_IsSentAfterThatOneLeftIt()
    {
        // Two files that swap names.
        Assert.Equal(
            ["a -> t", "b -> a", "t -> b"],
            Steps(LocalChangePlanner.Plan(InOrder(Renamed("a", "t"), Renamed("b", "a"), Renamed("t", "b")), new Drive().File("a").File("b"), Now)));

        // A folder deleted, and another renamed to its name.
        Assert.Equal(
            ["delete dist", "dist.new -> dist"],
            Steps(LocalChangePlanner.Plan(InOrder(Deleted("dist/x"), Deleted("dist/"), Renamed("dist.new/", "dist")), new Drive().Folder("dist"), Now)));

        // A delete in a folder that made room for another.
        Assert.Equal(
            ["now -> old", "next -> now", "delete old/x"],
            Steps(LocalChangePlanner.Plan(InOrder(Renamed("now/", "old"), Renamed("next/", "now"), Deleted("old/x")), new Drive().Folder("old").Folder("now").File("now/x"), Now)));

        // A file taken out of a folder that is then deleted.
        Assert.Equal(
            ["f/x -> x", "delete f"],
            Steps(LocalChangePlanner.Plan(InOrder(Renamed("f/x", "x"), Deleted("f/")), new Drive().File("x"), Now)));
    }

    [Fact]
    public void ARenameThatChangesOnlyTheCase_IsSent()
    {
        // Windows finds the file under both names, with the same id: its name
        // tells whether it was renamed (or was refused, or is not yet).
        var renamed = Renamed("readme.txt", "README.txt") with { FileId = 7 };
        Assert.Equal(["readme.txt -> README.txt"], Steps(LocalChangePlanner.Plan(InOrder(renamed), new Drive().File("README.txt", 7), Now)));

        var notYet = LocalChangePlanner.Plan(InOrder(renamed), new Drive().File("readme.txt", 7), Now);
        Assert.Empty(notYet.Steps);
        Assert.Single(notYet.Later);

        var refused = LocalChangePlanner.Plan(InOrder(renamed), new Drive().File("readme.txt", 7), Now + LocalChangePlanner.LeaveTimeout);
        Assert.Empty(refused.Steps);
        Assert.Contains("was not renamed after all", Assert.Single(refused.Dropped).Reason);
    }

    /// <summary>
    /// Whatever is done to a drive, in whatever order, with runs in between of
    /// which some steps fail: once every step gets through, the server has
    /// what the drive has, and no file that is still here was ever deleted
    /// there. The run is played as <c>SendLocalChangesAsync</c> does it: the
    /// steps in order, one that fails holding the later ones that have to do
    /// with the names it went through, then folders, then uploads.
    /// </summary>
    [Fact]
    public void WhateverIsDone_TheServerEndsAsTheDrive()
    {
        for (var seed = 0; seed < 3000; seed++)
        {
            new Model(seed).Play();
        }
    }

    /// <summary>
    /// A new folder that is moved on takes along what was moved into it, and
    /// what Windows refused (with a "!"), which is reported before, was not done.
    /// The watcher tells of a delete at once, or ("late") when all was done;
    /// a run can come before that ("early").
    /// </summary>
    [Theory]
    [InlineData("mv x/f N/f; mv N c/N")]
    [InlineData("mv x/f N/f; mv N c/N; mv c/N N")]
    [InlineData("mv x/f N/f; mv N c/N; rd x")]
    [InlineData("mv x/f N/f; mv N c/N; rd c/N/f")]
    [InlineData("mv x/f N/f; mv N c/N; mv c/N/f f; rd c/N")]
    [InlineData("mv x/f N/f; mv N c/N; restart; mv c/N b/N; rd c")]
    [InlineData("mv x N/x; mv N c/N; mv c/N/x/f b/f; rd c")]
    [InlineData("mv x/f N/f; sync; mv N c/N; mv c/N b/N; rd c")]
    [InlineData("mv x N/x; !rd N/x; mv N c/N")]
    [InlineData("mv x/f N/f; !rd N/f; mv N c/N")]
    [InlineData("mv x/f N/f; !mv N/f b/g; mv N c/N")]
    [InlineData("mv x/f N/f; !mv N/f b/z; mv N c/N")]
    [InlineData("mv x/f N/f; !mv N/f b/g; mv b/g b/h; mv N/f b/g")]
    [InlineData("mv x/f N/f; !mv N/f b/g; mv b/g b/h; rd N/f")]
    [InlineData("mv x/f b/N/f; !mv b b2; mv b/N/f c/f; rd b")]
    [InlineData("!mv b/k b/g; mv b b3; rd b3/k")]
    [InlineData("!mv b/k b/g; mv b b3; mv b3/k b3/h")]
    [InlineData("mv x/f b/f; !mv b b2; mv b b3; mv b3/f c/f; rd b3")]
    [InlineData("mv x/f b/f; !mv b b2; mv b b3; rd b3/f")]
    [InlineData("mv x/f b/f; !mv b b2; mv b b3; mv b3/f b3/h")]
    [InlineData("mv b/g N/f; !mv b N/b; mv N b/N/N")]
    [InlineData("!mv x/f N/k; mv x b/N/x; mv b/N x; mv b x/x/h")]
    [InlineData("!mv x/f b/k; mv x b/x; mv b/x N/b")]
    [InlineData("mv b b2; mv b2/k N/k; !mv N/k x/f; rd b2")]
    [InlineData("mv x/f k; mv b/g k; mv k g")]
    [InlineData("mv b/g N/f; mv x/f N/f; mv N c/N")]
    [InlineData("late; mv x/f N/f; mv N c/N; mv c/N N")]
    [InlineData("late; rd N; mv b/N N; mv b N/b")]
    [InlineData("late; mv x/f N/f; rd x; mv N M")]
    [InlineData("late; mv x/f N/f; rd x; mv N c/N")]
    [InlineData("late; mv x/f N/f; mv b/k N/k; rd x; rd b; mv N c/N")]
    [InlineData("late; mv b c/b; mv c/b/g N/g; rd c/b; mv N M")]
    [InlineData("late; mv x b/x; mv b/x/f N/f; rd b/x; mv N M")]
    [InlineData("late; mv b b2; mv b2/g N/g; rd b2; mv N c/N")]
    [InlineData("late; mv x/f N/f; mv N c/N; md N; mk N/f; early")]
    [InlineData("late; mv x/f N/f; mv N c/N; md N; mk N/f; mv b/g x/f; early")]
    [InlineData("late; mv x/f N/f; mv N c/N; md N; mv b/g N/f; early; rd x")]
    [InlineData("late; mv x/f N/f; mv N c/N; early; mk x/f; early")]
    [InlineData("mv b b2; md b; mv x/f b/f; mv b c/b")]
    [InlineData("rd b; md b; mv x/f b/f; mv b c/b")]
    public void WhatWentAlongWithANewFolder_IsMoved_AndWhatWindowsRefusedIsNot(string script)
    {
        for (var i = 0; i < 20; i++)
        {
            new Model(2 + 12 * i).Play("md x; mk x/f; md b; mk b/g; mk b/k; md c; sync; md N; md b/N; " + script);
        }
    }

    private sealed class Model(int seed) : ILocalSide
    {
        private sealed record Node(long Id, bool IsFolder, int Version);

        private static readonly string[] Names = ["a", "b", "c", "d", "A", "B"];

        private readonly Random _random = new(seed);

        // Cloud Files tells each item's file id, before the operation, which
        // Windows can still refuse; the watcher tells none, of what was done.
        private readonly bool _tellsIds = seed % 2 == 0;

        // Cloud Files tells only of what is synced; the rest is the watcher's,
        // which reports a move to another folder as a delete and a new item.
        private readonly bool _watched = seed % 4 == 2;
        private readonly HashSet<long> _synced = [];

        // The service is stopped and started now and then: only what the
        // journal kept is known then, and what the look at the drive finds.
        private readonly Random? _restarts = seed % 3 == 0 ? new Random(-seed - 1) : null;
        private readonly SortedDictionary<string, Node> _drive = new(StringComparer.OrdinalIgnoreCase);

        // Windows ignores case, and the server can or not.
        private readonly SortedDictionary<string, Node> _server = new(seed % 4 < 2 ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        private readonly List<LocalChange> _changes = [];
        private readonly List<string> _done = [];
        private Queue<Action>? _late;
        private long _ids;
        private long _seq;

        public LocalItem? Find(string localPath) =>
            _drive.TryGetValue(localPath, out var node) ? new LocalItem(node.IsFolder, node.Id) : null;

        public string? NameOf(string localPath) => Path.GetFileName(_drive.Keys.FirstOrDefault(path => LocalChanges.Same(path, localPath)));

        public bool Has(long fileId) => _drive.Values.Any(node => node.Id == fileId);

        public bool IsBeingRead(string localPath) => false;

        public bool IsOwnWrite(string localPath) => false;

        public void Play()
        {
            for (var i = 0; i < 12; i++)
            {
                Create();
            }

            Run(failures: 0);
            for (var round = 0; round < 3; round++)
            {
                for (var i = _random.Next(1, 7); i > 0; i--)
                {
                    Change();
                    if (_restarts?.Next(4) == 0)
                    {
                        Restart();
                    }
                }

                Run(failures: _random.Next(2) * 0.4);
            }

            End();
        }

        /// <summary>Plays what is written down, one command after the other.</summary>
        public void Play(string script)
        {
            foreach (var words in script.Split("; ").Select(command => command.Split(' ')))
            {
                var path = words.Length > 1 ? At(words[1]) : "";
                switch (words[0])
                {
                    case "md" or "mk":
                        _drive[path] = new Node(++_ids, words[0] == "md", 1);
                        Watch(() => Report(new LocalChange(0, LocalChangeKind.Changed, path)));
                        break;
                    case "mv":
                        Move(path, At(words[2]));
                        break;
                    case "!mv":
                        ReportMove(path, At(words[2]));
                        break;
                    case "rd":
                        Delete(path);
                        break;
                    case "!rd":
                        Report(new LocalChange(0, LocalChangeKind.Deleted, path, null, "refused", _drive[path].Id, _drive[path].IsFolder));
                        break;
                    case "sync":
                        Run(failures: 0);
                        break;
                    case "restart":
                        Restart();
                        break;
                    case "late":
                        _late = new Queue<Action>();
                        break;
                    case "early":
                        Run(failures: 0, isEarly: true);
                        break;
                    default:
                        throw new ArgumentException(words[0]);
                }
            }

            End();

            static string At(string path) => Path.Combine(Root, path.Replace('/', '\\'));
        }

        private void End()
        {
            for (var i = 0; i < 3; i++)
            {
                Run(failures: 0);
            }

            // A new file moved away and back, in another case, is only told as
            // written: the server keeps the case it has.
            (string, Node) Item(KeyValuePair<string, Node> e) => (_watched ? e.Key.ToUpperInvariant() : e.Key, e.Value);
            Assert.True(
                _drive.Select(Item).ToHashSet().SetEquals(_server.Select(Item)),
                $"Seed {seed}\n{string.Join('\n', _done)}\nhere:   {Text(_drive)}\nserver: {Text(_server)}");
        }

        private static string Text(SortedDictionary<string, Node> side) =>
            string.Join(", ", side.Select(e => $"{Path.GetRelativePath(Root, e.Key)}{(e.Value.IsFolder ? "/" : "")}={e.Value.Id}.{e.Value.Version}"));

        private string AnyPath()
        {
            var folders = _drive.Where(e => e.Value.IsFolder).Select(e => e.Key).Prepend(Root).ToArray();
            return Path.Combine(folders[_random.Next(folders.Length)], Names[_random.Next(Names.Length)]);
        }

        private static List<string> TreeOf(SortedDictionary<string, Node> side, string path) =>
            side.Keys.Where(k => side.Comparer.Compare(k, path) == 0 ||
                                 (LocalChanges.IsUnder(k, path) && side.Comparer.Compare(k[..path.Length], path) == 0)).ToList();

        private void Report(LocalChange change)
        {
            _changes.Add(change with { Seq = ++_seq, RecordedAt = Now - LocalChangePlanner.LeaveTimeout });
            _done.Add($"{change.Kind} {Path.GetRelativePath(Root, change.LocalPath)}{(change.NewLocalPath is { } to ? " -> " + Path.GetRelativePath(Root, to) : "")}");
        }

        private void Create()
        {
            var path = AnyPath();
            if (!_drive.ContainsKey(path))
            {
                _drive[path] = new Node(++_ids, _random.Next(3) == 0, 1);
                Report(new LocalChange(0, LocalChangeKind.Changed, path));
            }
        }

        private bool IsWatched(Node node) => _watched && !_synced.Contains(node.Id);

        private void Change()
        {
            if (_drive.Count == 0 || _random.Next(5) == 0)
            {
                Create();
                return;
            }

            var path = _drive.Keys.ElementAt(_random.Next(_drive.Count));
            var node = _drive[path];
            if (_watched && _random.Next(3) == 0 && AnyPath() is var made && !_drive.ContainsKey(made) && !LocalChanges.IsUnder(made, path))
            {
                // Tidied up: into a new folder, which then goes elsewhere, and what it was in goes.
                _drive[made] = new Node(++_ids, true, 1);
                Report(new LocalChange(0, LocalChangeKind.Changed, made));
                Move(path, Path.Combine(made, Path.GetFileName(path)));
                if (AnyPath() is var next && !_drive.ContainsKey(next) && !LocalChanges.IsAtOrUnder(next, made))
                {
                    Move(made, next);
                }

                if (_random.Next(3) == 0 && Path.GetDirectoryName(_random.Next(2) == 0 ? made : path)! is var above && _drive.ContainsKey(above))
                {
                    Delete(above);
                }

                return;
            }

            switch (_random.Next(4))
            {
                case 0 when !node.IsFolder:
                    _drive[path] = node with { Version = node.Version + 1 };
                    Report(new LocalChange(0, LocalChangeKind.Changed, path));
                    break;

                case 1:
                    Delete(path);
                    break;

                case 2 when !node.IsFolder: // saved through a temporary file
                    var (aside, saved) = (path + ".old", path + ".new");
                    if (!_drive.ContainsKey(aside) && !_drive.ContainsKey(saved))
                    {
                        _drive[saved] = new Node(++_ids, false, 1);
                        Report(new LocalChange(0, LocalChangeKind.Changed, saved));
                        Move(path, aside);
                        Move(saved, path);
                        Delete(aside);
                    }

                    break;

                default:
                    var to = AnyPath();
                    if (_random.Next(6) == 0)
                    {
                        to = Path.Combine(Path.GetDirectoryName(path)!, _random.Next(2) == 0 ? Path.GetFileName(path).ToUpperInvariant() : Path.GetFileName(path).ToLowerInvariant());
                    }

                    var onlyCase = LocalChanges.Same(to, path);
                    if (to == path || LocalChanges.IsUnder(to, path) || (!onlyCase && _drive.TryGetValue(to, out var there) && (there.IsFolder || node.IsFolder)))
                    {
                        break;
                    }

                    if (_tellsIds && _random.Next(8) == 0 && !IsWatched(node))
                    {
                        ReportMove(path, to); // Windows refused it then
                    }
                    else
                    {
                        Move(path, to);
                    }

                    break;
            }
        }

        /// <summary>As the engine records it (RecordNotifiedRename).</summary>
        private void ReportMove(string from, string to)
        {
            if (!LocalChanges.Same(from, to) && _drive.TryGetValue(to, out var replaced))
            {
                Report(new LocalChange(0, LocalChangeKind.Deleted, Path.Combine(Path.GetDirectoryName(to)!, NameOf(to)!), null, "replaced", _tellsIds && !IsWatched(replaced) ? replaced.Id : 0));
            }

            var node = _drive[from];
            if (IsWatched(node))
            {
                Watch(() => ReportRename(from, to, 0, isFolder: false));
                return;
            }

            ReportMoved(LocalChanges.MovedWithFolder(_changes, _tellsIds ? node.Id : 0, from, IsInNewFolder));
            ReportRename(from, to, _tellsIds ? node.Id : 0, node.IsFolder);
        }

        /// <summary>As LocalChanges.Renamed does.</summary>
        private void ReportRename(string from, string to, long fileId, bool isFolder)
        {
            Report(new LocalChange(0, LocalChangeKind.Renamed, from, to, "moved" + (isFolder ? "/" : ""), fileId, isFolder));
            foreach (var written in _changes.Where(c => c.Kind == LocalChangeKind.Changed && LocalChanges.IsAtOrUnder(c.LocalPath, from)).ToList())
            {
                Report(new LocalChange(0, LocalChangeKind.Changed, to + written.LocalPath[from.Length..]));
            }
        }

        private void Move(string from, string to)
        {
            if (IsWatched(_drive[from]) && !LocalChanges.Same(Path.GetDirectoryName(from)!, Path.GetDirectoryName(to)!) && !_drive.ContainsKey(to))
            {
                Take(_drive, to, Take(_drive, from));
                ReportWatcherDelete(from);
                Watch(() => Report(new LocalChange(0, LocalChangeKind.Changed, to)));
                return;
            }

            var isReplaced = !LocalChanges.Same(from, to) && _drive.ContainsKey(to);
            ReportMove(from, to);
            Take(_drive, to, Take(_drive, from));

            // The watcher tells too of what went from a name, also of what is synced.
            if (_watched && isReplaced)
            {
                ReportWatcherDelete(to);
            }

            if (_watched && !LocalChanges.Same(Path.GetDirectoryName(from)!, Path.GetDirectoryName(to)!))
            {
                ReportWatcherDelete(from);
            }
        }

        /// <summary>As the engine records it (RecordWatcherDelete).</summary>
        private void ReportWatcherDelete(string path) => Watch(() =>
        {
            ReportMovedWithFolders(path, isNameOfAnother: _changes.Any(c => c.FileId != 0 && LocalChanges.Same(c.LocalPath, path)));
            if (!_server.ContainsKey(path) && !_drive.ContainsKey(path))
            {
                Report(new LocalChange(0, LocalChangeKind.Deleted, path, null, "deleted"));
            }
        });

        /// <summary>The watcher tells after it was done, in order: at once, or late.</summary>
        private void Watch(Action report)
        {
            if (_late is null)
            {
                report();
            }
            else
            {
                _late.Enqueue(report);
            }
        }

        // As the engine does (RecordMoved, RecordMovedWithFolders).
        private void ReportMoved(MovedItem? item)
        {
            if (item is not null)
            {
                ReportRename(item.From, item.To, item.FileId, item.RemotePath.EndsWith('/'));
            }
        }

        private void ReportMovedWithFolders(string folder, bool isNameOfAnother = false) =>
            LocalChanges.MovedWithFolders(
                _changes,
                folder,
                isNameOfAnother ? null : at => _server.Where(e => LocalChanges.IsUnder(e.Key, at)).Select(e => new FileRecord { LocalPath = e.Key, RemotePath = "sent" + (e.Value.IsFolder ? "/" : ""), FileId = e.Value.Id }),
                id => _drive.FirstOrDefault(e => e.Value.Id == id).Key,
                IsInNewFolder).ForEach(ReportMoved);

        private bool IsInNewFolder(string path) => _drive.TryGetValue(Path.GetDirectoryName(path)!, out var folder) && IsWatched(folder);

        /// <summary>Takes a tree off a side; given one, puts that in its place, under names of its own.</summary>
        private static List<(string Below, Node Node)> Take(SortedDictionary<string, Node> side, string path, List<(string Below, Node Node)>? put = null)
        {
            var taken = TreeOf(side, path).Select(p => (p[path.Length..], side[p])).ToList();
            TreeOf(side, path).ForEach(p => side.Remove(p));
            put?.ForEach(item => side.Add(path + item.Below, item.Node));
            return taken;
        }

        private void Restart()
        {
            var written = _changes.Where(c => c.Kind == LocalChangeKind.Changed && _drive.ContainsKey(c.LocalPath)).ToList();
            var journal = _changes.Where(c => c.Kind != LocalChangeKind.Changed).Select(c => c with { BeforeStart = true }).ToList();
            _changes.Clear();
            _changes.AddRange(journal);
            _done.Add("restart");
            written.ForEach(Report);
        }

        private void Delete(string path)
        {
            // Windows refuses some: a folder that is not empty, a file that is read only.
            if (_tellsIds && _restarts?.Next(3) == 0 && !IsWatched(_drive[path]))
            {
                Report(new LocalChange(0, LocalChangeKind.Deleted, path, null, "refused", _drive[path].Id, _drive[path].IsFolder));
                return;
            }

            var synced = TreeOf(_drive, path).Where(p => !IsWatched(_drive[p])).ToList();
            var reports = TreeOf(_drive, path)
                .Select(p => IsWatched(_drive[p])
                    ? new LocalChange(0, LocalChangeKind.Deleted, p, null, "deleted")
                    : new LocalChange(0, LocalChangeKind.Deleted, p, null, "deleted", _tellsIds ? _drive[p].Id : 0, _drive[p].IsFolder))
                .OrderBy(_ => _random.Next())
                .ToList();
            foreach (var report in reports)
            {
                if (_tellsIds)
                {
                    ReportMoved(LocalChanges.MovedWithFolder(_changes, report.FileId, report.LocalPath, IsInNewFolder));
                    ReportMovedWithFolders(report.LocalPath);
                }

                Report(report);
            }

            TreeOf(_drive, path).ForEach(p => _drive.Remove(p));

            // Both of the drive's signals.
            if (_watched)
            {
                synced.ForEach(ReportWatcherDelete);
            }
            else if (_random.Next(8) == 0)
            {
                Report(reports[^1]);
            }
        }

        /// <param name="isEarly">The watcher has not told of everything yet, and what was told was told just now.</param>
        private void Run(double failures, bool isEarly = false)
        {
            if (!isEarly)
            {
                var late = _late;
                _late = null;
                late?.ToList().ForEach(report => report());
            }

            var plan = LocalChangePlanner.Plan(_changes.ToList(), this, isEarly ? Now - LocalChangePlanner.LeaveTimeout : Now);
            _done.Add($"run: {string.Join(", ", Steps(plan))}; uploads {string.Join(", ", plan.Uploads.Select(u => Path.GetRelativePath(Root, u.LocalPath)))}");
            plan.Dropped.ToList().ForEach(d => Complete(d.Changes));
            var held = new List<string>();
            bool Held(string path) => held.Any(h => LocalChanges.IsAtOrUnder(path, h) || LocalChanges.IsAtOrUnder(h, path));
            var folders = new Queue<string>(plan.Folders.Select(f => f.LocalPath));
            var uploads = plan.Uploads.Select(u => u.LocalPath).ToList();
            foreach (var step in plan.Steps)
            {
                string[] paths = step is PlannedMove m ? [m.OldLocalPath, m.NewLocalPath] : [((PlannedDelete)step).LocalPath];
                if (paths.Any(Held) || _random.NextDouble() < failures)
                {
                    _done.Add($"  failed or held: {string.Join(", ", paths.Select(p => Path.GetRelativePath(Root, p)))}");
                    held.AddRange(paths);
                    held.AddRange(step.From.SelectMany(c => new[] { c.LocalPath, c.NewLocalPath ?? c.LocalPath }));
                    continue;
                }

                if (step is not PlannedMove move)
                {
                    Remove(OnServer(paths[0]) ?? paths[0]);
                }
                else if (OnServer(move.OldLocalPath) is not { } from)
                {
                    if (_drive.TryGetValue(move.NewLocalPath, out var made))
                    {
                        if (made.IsFolder)
                        {
                            folders.Enqueue(move.NewLocalPath);
                        }
                        else
                        {
                            uploads.Add(move.NewLocalPath);
                        }
                    }
                }
                else
                {
                    var folder = Path.GetDirectoryName(move.NewLocalPath)!;
                    var to = Path.Combine(OnServer(folder) ?? folder, Path.GetFileName(move.NewLocalPath));
                    var moved = Take(_server, from);
                    if (_server.TryGetValue(to, out var there))
                    {
                        Assert.False(there.IsFolder || moved[0].Node.IsFolder, $"Seed {seed}: moved onto something else\n{string.Join('\n', _done)}");
                        Remove(to);
                    }

                    Take(_server, to, moved);
                }

                Complete(step.From);
            }

            while (folders.TryDequeue(out var folder))
            {
                if (held.Any(h => LocalChanges.IsAtOrUnder(folder, h)) || !_drive.TryGetValue(folder, out var node) || (OnServer(folder) is { } known && _server.GetValueOrDefault(known) == node && !IsWatched(node)))
                {
                    continue;
                }

                Assert.False(OnServer(folder) is { } other && _server.GetValueOrDefault(other) is { IsFolder: false }, $"Seed {seed}: a folder over a file\n{string.Join('\n', _done)}");
                Put(folder);
                _synced.Add(node.Id);
                foreach (var inside in _drive.Where(e => LocalChanges.Same(Path.GetDirectoryName(e.Key)!, folder)))
                {
                    if (inside.Value.IsFolder)
                    {
                        folders.Enqueue(inside.Key);
                    }
                    else
                    {
                        uploads.Add(inside.Key);
                    }
                }
            }

            foreach (var upload in uploads.Where(u => !held.Any(h => LocalChanges.IsAtOrUnder(u, h)) && _drive.ContainsKey(u)))
            {
                Put(upload);
                _synced.Add(_drive[upload].Id);
            }

            var sent = plan.Folders.Concat(plan.Uploads).Where(i => !held.Any(h => LocalChanges.IsAtOrUnder(i.LocalPath, h)));
            Complete(sent.SelectMany(i => i.From).ToList());
        }

        /// <summary>Where the server has it: what the store's rows tell the engine.</summary>
        private string? OnServer(string path) =>
            _server.Keys.FirstOrDefault(p => p == path) ??
            _server.Keys.FirstOrDefault(p => LocalChanges.Same(p, path)) ??
            _server.Keys.FirstOrDefault(p => LocalChanges.IsUnder(p, path))?[..path.Length]; // a folder known by what is in it

        /// <summary>Sends an item, which makes the folders above it: where the server has it, else as the drive names it.</summary>
        private string Put(string path)
        {
            if (LocalChanges.Same(path, Root))
            {
                return Root;
            }

            var folder = Put(Path.GetDirectoryName(path)!);
            var at = OnServer(path) ?? Path.Combine(folder, NameOf(path)!);
            _server[at] = _drive[path];
            return at;
        }

        private void Remove(string path)
        {
            foreach (var gone in TreeOf(_server, path))
            {
                Assert.False(
                    !_server[gone].IsFolder && _drive.Values.Any(n => n.Id == _server[gone].Id),
                    $"Seed {seed}: {Path.GetRelativePath(Root, gone)} is deleted, and is still here\n{string.Join('\n', _done)}\nhere:   {Text(_drive)}\nserver: {Text(_server)}");
                _server.Remove(gone);
            }
        }

        private void Complete(IReadOnlyList<LocalChange> done) => _changes.RemoveAll(c => done.Any(d => d.Seq == c.Seq));
    }

    [Fact]
    public void ANewFolderWithFiles_IsMadeParentsFirst_ThenItsFilesAreUploaded()
    {
        var plan = LocalChangePlanner.Plan(
            InOrder(Changed("n/sub/a.txt"), Changed("n/sub"), Changed("n")),
            new Drive().Folder("n").Folder("n/sub").File("n/sub/a.txt"), Now);

        Assert.Equal([Local("n"), Local("n/sub")], plan.Folders.Select(f => f.LocalPath));
        Assert.Equal(Local("n/sub/a.txt"), Assert.Single(plan.Uploads).LocalPath);
    }

    [Fact]
    public void AnEditInsideADeletedFolder_GoesWithIt()
    {
        var plan = LocalChangePlanner.Plan(InOrder(Changed("f/x.txt"), Deleted("f/")), new Drive(), Now);

        Assert.Equal(Local("f"), Assert.Single(plan.Deletes).LocalPath);
        Assert.Empty(plan.Uploads);
    }

    [Fact]
    public void AFileStillDownloading_WaitsForTheNextRun()
    {
        var drive = new Drive().File("big.bin");
        drive.Hydrating.Add(Local("big.bin"));

        var plan = LocalChangePlanner.Plan(InOrder(Changed("big.bin")), drive, Now);

        Assert.Empty(plan.Uploads);
        Assert.Single(plan.Later);
    }

    [Fact]
    public void TheProvidersOwnWrite_IsNotUploaded()
    {
        var drive = new Drive().File("listed.txt");
        drive.OwnWrites.Add(Local("listed.txt"));

        var plan = LocalChangePlanner.Plan(InOrder(Changed("listed.txt")), drive, Now);

        Assert.Empty(plan.Uploads);
    }

    [Fact]
    public void TheJournal_KeepsDeletesAndRenamesUntilTheyAreDone_AcrossARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "opencfdrive-changes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new SqliteMetadataStore(Path.Combine(dir, "state.db"));
        store.Initialize();

        var changes = new LocalChanges(store);
        var recorded = 0;
        changes.Recorded += () => recorded++;
        changes.Deleted(Local("gone.txt"), "gone.txt", 1, false);
        changes.Renamed(Local("old"), Local("new"), "old/", null);
        changes.Changed(Local("edited.txt"));
        var taken = changes.Pending();
        changes.Changed(Local("edited.txt"));
        Assert.Equal(4, recorded);
        Assert.Equal(3, changes.Pending().Count);

        // What a run's end asks before it clears a file's sync state: besides
        // the change it sent, does one still wait? The edit made meanwhile does;
        // a file with no other change does not.
        var sent = taken.Where(c => c.Kind == LocalChangeKind.Changed).ToList();
        Assert.True(changes.HasChangeFor(Local("edited.txt"), sent));
        Assert.False(changes.HasChangeFor(Local("gone.txt"), taken));
        Assert.True(changes.HasChangeFor(Local("gone.txt"), sent));

        // Edited again while a run sends it: that run's end leaves the new one.
        changes.Complete(taken.Where(c => c.Kind == LocalChangeKind.Changed));
        Assert.Contains(changes.Pending(), c => c.Kind == LocalChangeKind.Changed && LocalChanges.Same(c.LocalPath, Local("edited.txt")));
        Assert.Equal(3, changes.Pending().Count);

        // Listings leave a deleted or renamed item, and what is below it, alone.
        Assert.True(changes.IsPending(Local("gone.txt")));
        Assert.True(changes.IsPending(Local("new/inside.txt")));
        Assert.True(changes.IsPending(Local("old/inside.txt")));
        Assert.False(changes.IsPending(Local("edited.txt")));
        Assert.False(changes.IsPending(Local("newer")));

        // What the renamed folder is listed into counts only its own changes.
        Assert.True(changes.IsPendingAt(Local("old")));
        Assert.True(changes.IsPendingAt(Local("new")));
        Assert.True(changes.IsPendingAt(Local("GONE.txt")));
        Assert.False(changes.IsPendingAt(Local("old/inside.txt")));
        Assert.False(changes.IsPendingAt(Local("new/inside.txt")));
        Assert.False(changes.IsPendingAt(Local("edited.txt")));

        // A download asks by server path whether a rename above it waits.
        Assert.Equal(Local("new"), changes.PendingRenameOf("old/inside.txt")?.NewLocalPath);
        Assert.Equal(Local("new"), changes.PendingRenameOf("old/")?.NewLocalPath);
        Assert.Null(changes.PendingRenameOf("older/inside.txt"));
        Assert.Null(changes.PendingRenameOf("gone.txt"));

        // A restart: the delete and the rename are still there, the edit is
        // found again by the look at the drive.
        var restarted = new LocalChanges(store);
        restarted.LoadJournal();
        Assert.Equal([LocalChangeKind.Deleted, LocalChangeKind.Renamed], restarted.Pending().Select(c => c.Kind));

        restarted.Complete(restarted.Pending().Where(c => c.Kind == LocalChangeKind.Deleted));
        Assert.Equal("old/", Assert.Single(store.GetPendingChanges()).RemotePath);
    }
}
