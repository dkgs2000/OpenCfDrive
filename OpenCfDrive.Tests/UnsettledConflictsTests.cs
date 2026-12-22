using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// The conflicts the app shows as problems: every conflict copy found on the
/// drive, by its name, until it is renamed or deleted.
/// </summary>
public sealed class UnsettledConflictsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("opencfdrive-conflicts").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void AConflictCopy_Counts_UntilItIsRenamedOrDeleted()
    {
        var plain = Make("a.txt");
        var a = Make("a (conflicted copy 2026-12-22 101500).txt");
        var b = Make("b (conflicted copy 2026-12-22 101500) (2).txt");
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "docs (conflicted copy 2026-12-22 101500)")).FullName;
        var conflicts = new UnsettledConflicts();
        foreach (var path in new[] { plain, b, a, folder, a.ToUpperInvariant().Replace("CONFLICTED COPY", "conflicted copy") })
        {
            conflicts.Found(path); // the same one again, and one that is none, change nothing
        }

        Assert.Equal(3, conflicts.Count);
        Assert.Equal([a, b, folder], conflicts.List(10));
        Assert.Equal([a, b], conflicts.List(2));

        File.Move(a, Path.Combine(_folder, "mine.txt"));
        Assert.Equal([b, folder], conflicts.List(10));
        File.Delete(b);
        Directory.Delete(folder);
        Assert.Equal(0, conflicts.Count);

        // One that is there no more when it is found is settled already.
        conflicts.Found(b);
        Assert.Empty(conflicts.List(10));
    }

    /// <summary>
    /// Moved, or in a folder that is renamed, a copy is still one to settle:
    /// at every moment, though Windows tells of a rename before it is made.
    /// </summary>
    [Fact]
    public void AConflictCopy_IsFollowed_WhereItOrItsFolderGoes()
    {
        const string name = "a (conflicted copy 2026-12-22 101500).txt";
        string At(params string[] parts) => Path.Combine([_folder, .. parts]);
        Directory.CreateDirectory(At("docs", "work"));
        Directory.CreateDirectory(At("docs2"));
        Make(Path.Combine("docs", "work", name));
        var other = Make(Path.Combine("docs2", name)); // "docs" is only the start of its folder's name
        var conflicts = new UnsettledConflicts();
        conflicts.Found(At("docs", "work", name));
        conflicts.Found(other);

        // A folder above it is renamed, twice, without a look in between.
        conflicts.Renamed(At("docs"), At("papers"));
        Assert.Equal([other, At("docs", "work", name)], conflicts.List(10));
        Directory.Move(At("docs"), At("papers"));
        conflicts.Renamed(At("papers", "work"), At("papers", "old"));
        Directory.Move(At("papers", "work"), At("papers", "old"));
        Assert.Equal([other, At("papers", "old", name)], conflicts.List(10));

        // It is moved to another folder.
        conflicts.Renamed(At("papers", "old", name), At(name));
        File.Move(At("papers", "old", name), At(name));
        Assert.Equal([At(name), other], conflicts.List(10));

        // A rename that is told and not made, then one that is.
        conflicts.Renamed(At(name), At("docs2", "b " + name));
        Assert.Equal([At(name), other], conflicts.List(10));
        conflicts.Renamed(At(name), At("papers", name));
        File.Move(At(name), At("papers", name));
        Assert.Equal([other, At("papers", name)], conflicts.List(10));

        // Renamed to a name of its own, it is settled; so is one deleted after a rename.
        conflicts.Renamed(At("papers", name), At("papers", "mine.txt"));
        File.Move(At("papers", name), At("papers", "mine.txt"));
        Assert.Equal([other], conflicts.List(10));
        conflicts.Renamed(At("docs2"), At("docs3"));
        Directory.Move(At("docs2"), At("docs3"));
        File.Delete(At("docs3", name));
        Assert.Equal(0, conflicts.Count);
    }

    /// <summary>After a start, a copy is where the renames not sent yet put it, not where it was last known.</summary>
    [Fact]
    public void AConflictCopy_IsFound_WhereTheRenamesNotSentPutIt()
    {
        const string name = "a (conflicted copy 2026-12-22 101500).txt";
        string At(params string[] parts) => Path.Combine([_folder, .. parts]);
        Directory.CreateDirectory(At("papers", "old"));
        Make(Path.Combine("papers", "old", name));
        var conflicts = new UnsettledConflicts();
        (string, string)[] renames = [(At("docs"), At("papers")), (At("papers", "work"), At("papers", "old"))];
        for (var look = 0; look < 2; look++) // looked for again at every run
        {
            conflicts.Found([At("docs", "work", name), At("docs", "gone " + name)], renames);
            Assert.Equal([At("papers", "old", name)], conflicts.List(10));
        }
    }

    private string Make(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "x");
        return path;
    }
}
