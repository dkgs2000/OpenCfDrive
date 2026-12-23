using System.Globalization;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// File times on a remote whose folders are listed without them
/// (<see cref="RemoteCapabilities.ListsWithoutTimes"/>, S3): there each
/// file's time costs a request of its own, and its hash tells what changed.
/// Only a time a change is told by is asked for. Anything else shows the time
/// it was listed at, the best that can be shown without asking, which is
/// never taken for the server's time.
/// </summary>
internal static class ListingTimes
{
    /// <summary>
    /// Whether the server's time of a listed item has to be asked for: that
    /// of a file without a hash, whose time is what tells a change, and that
    /// of a file here whose hash changed, which takes the server's new time.
    /// A folder has no content to tell, a new file is told by its hash, and one
    /// whose name Windows can't use is left out.
    /// </summary>
    /// <param name="known">The item's row, when this client has one.</param>
    /// <param name="present">Whether that item is on disk here (one that is not is handed out again).</param>
    public static bool Needed(CloudItem item, FileRecord? known, bool present) =>
        !item.IsDirectory &&
        ServerNames.AreUsable(item.RelativePath) &&
        (item.Hash is null ||
         (known is not null && present && FileVersions.SameHash(known.Hash, item.Hash) != true));

    /// <summary>
    /// The time a placeholder handed out for a listed item shows, and what
    /// the store records with it. Listed with its time, that time. Listed
    /// without, the server's time this client recorded for the same version,
    /// else the listing's: recorded as the placeholder's own time (an edit
    /// here changes it, so the edit is still told), with no server time.
    /// </summary>
    /// <returns>
    /// The time shown; the server's time, null when unknown; and, for a
    /// file shown with the listing's time, that time as its local write time.
    /// </returns>
    public static (DateTimeOffset Shown, DateTimeOffset? Server, DateTime? LocalWriteUtc) ForPlaceholder(
        CloudItem item,
        FileRecord? known,
        DateTimeOffset listedAt)
    {
        if (item.ModifiedTime is { } listed)
        {
            return (listed, listed, null);
        }

        if (known is { IsDirectory: false } && !item.IsDirectory && known.Size == item.Size &&
            FileVersions.SameHash(known.Hash, item.Hash) == true &&
            DateTimeOffset.TryParse(known.ModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var recorded))
        {
            return (recorded, recorded, null);
        }

        return (listedAt, null, item.IsDirectory ? null : listedAt.UtcDateTime);
    }
}
