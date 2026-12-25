using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.Configuration;

/// <summary>
/// Two drives never share a folder or a remote, nor is one inside the other:
/// what is moved from one to the other would be deleted by the first where the
/// second has just put it. Remotes are compared by their names in rclone's
/// config, ignoring case; two names for one place are not noticed.
/// </summary>
public static class DriveOverlap
{
    private enum Place
    {
        Apart,
        Same,
        Inside,
        Around,
    }

    /// <summary>Why the drive can't be one beside the others, for the user; null when it can.</summary>
    public static string? Find(EffectiveSettings drive, IEnumerable<EffectiveSettings> others)
    {
        foreach (var other in others)
        {
            var (folder, its) = (drive.SyncRoot.Value, other.SyncRoot.Value);
            if (Compare(FolderKey(folder), FolderKey(its)) is var folders and not Place.Apart)
            {
                return Say($"'{folder}'", folders, $"'{its}'", "folder", other);
            }

            // Without a remote chosen, it is none yet.
            if (drive.HasRemote && other.HasRemote &&
                Compare(RemoteKey(drive.Remote.Value), RemoteKey(other.Remote.Value)) is var remotes and not Place.Apart)
            {
                return Say(drive.Remote.Value, remotes, other.Remote.Value, "remote", other);
            }
        }

        return null;
    }

    /// <summary>The two have the same folder, or one's is inside the other's.</summary>
    public static bool InFolders(EffectiveSettings one, EffectiveSettings other) =>
        Compare(FolderKey(one.SyncRoot.Value), FolderKey(other.SyncRoot.Value)) != Place.Apart;

    private static string Say(string mine, Place place, string its, string what, EffectiveSettings other) =>
        (place switch
        {
            Place.Same => $"{mine} is the {what} of the drive '{other.DisplayName}' already.",
            Place.Inside => $"{mine} is inside {its}, the {what} of the drive '{other.DisplayName}'.",
            _ => $"{its}, the {what} of the drive '{other.DisplayName}', is inside {mine}.",
        }) + $" Two drives can't share files: what you move from one to the other could be deleted. Choose another {what}.";

    /// <param name="mine">Its parts, joined by '/'.</param>
    /// <param name="its">The other's.</param>
    private static Place Compare(string mine, string its) =>
        string.Equals(mine, its, StringComparison.OrdinalIgnoreCase) ? Place.Same
        : mine.StartsWith(its + "/", StringComparison.OrdinalIgnoreCase) ? Place.Inside
        : its.StartsWith(mine + "/", StringComparison.OrdinalIgnoreCase) ? Place.Around
        : Place.Apart;

    private static string FolderKey(string folder) => Parts(Path.GetFullPath(folder));

    /// <summary>"nas:a/b" is nas/a/b. What a connection string adds to the name (nas,opt=1:) does not make it another remote.</summary>
    private static string RemoteKey(string remote)
    {
        var spec = SyncStatePaths.NormalizeRemote(remote);
        var colon = spec.IndexOf(':');
        var name = spec[..colon];
        return Parts((name.IndexOf(',') is var comma and > 0 ? name[..comma] : name) + "/" + spec[(colon + 1)..]);
    }

    private static string Parts(string path) =>
        string.Join('/', path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
}
