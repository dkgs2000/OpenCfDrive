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

    private string Make(string name)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, "x");
        return path;
    }
}
