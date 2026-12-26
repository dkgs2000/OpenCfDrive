using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>What a service leaves of a drive in the user's app data, which a test has to remove itself.</summary>
internal static class DriveTraces
{
    /// <summary>Removes the drive's database and log, if it has any: a service that did not start may have made neither, nor their folder.</summary>
    public static void Delete(string folder)
    {
        SqliteMetadataStore.Delete(SyncStatePaths.DatabasePath(folder));
        if (File.Exists(SyncStatePaths.LogPath(folder)))
        {
            File.Delete(SyncStatePaths.LogPath(folder));
        }
    }
}
