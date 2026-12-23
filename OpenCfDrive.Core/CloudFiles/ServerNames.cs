namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Which names on the server Windows can use. Servers on other systems allow
/// more: a "?" or ":", or a dot or blank at the end, which Windows drops.
/// </summary>
public static class ServerNames
{
    // Stands for any folder on any drive: Windows gives the same answer for
    // every drive letter. No folder can be called "|", so nothing on a disk has
    // a say in it.
    private const string AnyFolder = @"C:\|\";

    private static readonly char[] Refused = Path.GetInvalidFileNameChars();

    /// <summary>
    /// Whether Windows takes the name as it is: at most 255 characters, and
    /// none it refuses or drops. Windows is asked; no list of names is kept.
    /// </summary>
    public static bool IsUsable(string name) =>
        name.Length is > 0 and <= 255 && name.IndexOfAny(Refused) < 0 && Path.GetFullPath(AnyFolder + name) == AnyFolder + name;

    /// <summary>The same for every name in a path ('/' separated, folders may end in '/').</summary>
    public static bool AreUsable(string path) => path.TrimEnd('/').Split('/').All(IsUsable);
}
