using System.IO.Enumeration;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Deletes here what is gone from the server. Windows refuses to delete what is
/// marked read-only, as git marks all it stores: the mark is cleared first, and
/// put back where the delete fails all the same (the file is open in a program).
/// What must stay, such as a file with changes that were not sent, is the
/// caller's to know.
/// </summary>
internal static class LocalDelete
{
    /// <summary>A file; one that is gone already is no error.</summary>
    public static void File(string path) => Delete(path, [path], System.IO.File.Delete);

    /// <summary>A folder with nothing in it. Fails where there is something.</summary>
    public static void EmptyFolder(string path) => Delete(path, [path], Directory.Delete);

    /// <summary>A folder with all that is in it. Where something cannot be deleted, the rest is, and it fails.</summary>
    public static void Folder(string path) =>
        Delete(path, ReadOnlyIn(path).Prepend(path), folder => Directory.Delete(folder, recursive: true));

    private static void Delete(string path, IEnumerable<string> marked, Action<string> delete)
    {
        var cleared = new List<(string Path, FileAttributes Attributes)>();
        try
        {
            foreach (var item in marked)
            {
                if (CloudPlaceholderService.AttributesOf(item) is { } attributes && attributes.HasFlag(FileAttributes.ReadOnly) && path.Length == 0)
                {
                    System.IO.File.SetAttributes(item, attributes & ~FileAttributes.ReadOnly);
                    cleared.Add((item, attributes));
                }
            }

            delete(path);
        }
        catch
        {
            foreach (var (item, attributes) in cleared)
            {
                try
                {
                    System.IO.File.SetAttributes(item, attributes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Deleted, as most of a folder is where one file in it is in use.
                }
            }

            throw;
        }
    }

    /// <summary>
    /// What is read-only in a folder, at any depth. Not beyond a link, which
    /// <see cref="Directory.Delete(string, bool)"/> does not go through either:
    /// what it leads to is not in the folder.
    /// </summary>
    private static IEnumerable<string> ReadOnlyIn(string folder) =>
        new FileSystemEnumerable<string>(
            folder,
            (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.Attributes.HasFlag(FileAttributes.ReadOnly),
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                !entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || !CloudPlaceholderService.IsLink(entry.ToFullPath()),
        };
}
