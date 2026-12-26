using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>
/// The folder and the name suggested for a new drive, from the remote chosen:
/// "photos:" is Photos' own name, and "nas:work/plans" that of its folder.
/// </summary>
internal static class DriveSuggestion
{
    /// <param name="drives">The drives there are: it is neither named like one of them nor in its folder.</param>
    /// <param name="below">The folder to put it in: the user's own.</param>
    /// <returns>A folder that is not there yet, and the name; null for a remote without a name.</returns>
    public static (string Folder, string Name)? For(string remote, IEnumerable<IDrive> drives, string below)
    {
        if (NameIn(remote) is not { Length: > 0 } name)
        {
            return null;
        }

        var taken = drives.SelectMany(drive => new[] { drive.Name, drive.Settings.SyncRoot.Value }).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        for (var number = 1; ; number++)
        {
            var numbered = number == 1 ? name : $"{name} {number}";
            var folder = Path.Combine(below, numbered);
            if (!taken.Contains(numbered) && !taken.Contains(folder) && !Path.Exists(folder))
            {
                return (folder, numbered);
            }
        }
    }

    /// <summary>The last folder of the path, else the remote's name without its options, as Windows and Explorer take it.</summary>
    private static string NameIn(string remote)
    {
        if (string.IsNullOrWhiteSpace(remote) || remote.TrimStart().StartsWith(':'))
        {
            return "";
        }

        var spec = SyncStatePaths.NormalizeRemote(remote);
        var colon = spec.IndexOf(':');
        var last = spec[(colon + 1)..].Split('/', '\\')[^1];
        var name = last.Length > 0 ? last : spec[..colon].Split(',')[0];
        return new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray()).TrimStart(' ', '@').TrimEnd(' ', '.');
    }
}
