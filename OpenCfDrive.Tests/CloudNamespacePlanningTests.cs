using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>
/// Pins how a listing becomes cfapi placeholder batches. These are
/// the invariants that keep the sync root fully populated without ever relying
/// on on-demand directory population (which nothing handles and which used to
/// stall Explorer for the 60 s cfapi timeout).
/// </summary>
public class CloudNamespacePlanningTests
{
    private static RcloneItemMetadata File(string path) => new(path, path, 7, DateTimeOffset.UnixEpoch, IsDirectory: false);

    private static RcloneItemMetadata Directory(string path) => new(path + "/", path, 0, DateTimeOffset.UnixEpoch, IsDirectory: true);

    [Fact]
    public void PlanBatches_GroupsByParent_WithSingleNameEntries_DirectoriesFirst()
    {
        var batches = CloudPlaceholderService.PlanBatches(
        [
            File("alpha.txt"),
            Directory("folder"),
            File("folder/nested.txt"),
        ]);

        Assert.Equal(3, batches.Count);

        // Directory batches always come first, so a file is never created in a
        // plain directory that cfapi does not know about.
        Assert.Equal(string.Empty, batches[0].ParentRelativePath);
        var folderEntry = Assert.Single(batches[0].Entries);
        Assert.True(folderEntry.IsDirectory);
        Assert.Equal("folder", folderEntry.RelativeName);

        Assert.Equal(string.Empty, batches[1].ParentRelativePath);
        Assert.Equal(new[] { "alpha.txt" }, batches[1].Entries.Select(e => e.RelativeName));

        Assert.Equal("folder", batches[2].ParentRelativePath);
        var nestedEntry = Assert.Single(batches[2].Entries);
        Assert.False(nestedEntry.IsDirectory);
        Assert.Equal("nested.txt", nestedEntry.RelativeName);

        // CfCreatePlaceholders rejects names that contain separators.
        Assert.All(
            batches.SelectMany(b => b.Entries),
            e => Assert.DoesNotContain('\\', e.RelativeName) );
        Assert.All(
            batches.SelectMany(b => b.Entries),
            e => Assert.DoesNotContain('/', e.RelativeName) );
    }

    [Fact]
    public void PlanBatches_DirectoriesAreDepthOrdered_SoParentsExistFirst()
    {
        var batches = CloudPlaceholderService.PlanBatches(
        [
            File("a/b/deep.txt"),
            Directory("a/b"),
            Directory("a"),
        ]);

        var directoryParents = batches
            .Where(b => b.Entries.Any(e => e.IsDirectory))
            .Select(b => b.ParentRelativePath)
            .ToList();

        Assert.Equal(new[] { string.Empty, "a" }, directoryParents);
    }
}
