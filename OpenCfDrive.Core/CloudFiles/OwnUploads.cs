using System.Text;
using System.Text.RegularExpressions;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The uploads this client has under way, to tell rclone's temporary files of
/// them in a listing. rclone can send a file under a name of its own,
/// <c>name.xxxxxxxx.partial</c> in the same folder, and rename it at the end.
/// The client asks it not to (<c>Inplace</c>), but not every way of sending
/// heeds that: WebDAV in chunks by range requests does not. Such a file is no
/// one's: it is gone as soon as the upload is. Only one of an upload of this
/// client is told; any other is a file like the rest, also one that was left
/// behind.
/// </summary>
internal sealed partial class OwnUploads(TimeProvider? time = null)
{
    /// <summary>How long an upload that ended is remembered: no listing is older.</summary>
    internal static readonly TimeSpan Kept = SyncRootConnection.BackgroundListingLimit + TimeSpan.FromMinutes(1);

    /// <summary>rclone shortens a longer name (in bytes), so that with the added end it is no longer than it was.</summary>
    private const int LongestWholeName = 100;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();

    // By server path; more than one only if one is sent again as the last ends.
    private readonly List<Upload> _uploads = [];

    [GeneratedRegex(@"^(?<name>.+)\.[0-9a-z]{8}\.partial$", RegexOptions.Singleline)]
    private static partial Regex TemporaryName();

    /// <summary>An upload to this server path, until the result is disposed.</summary>
    public IDisposable Begin(string remotePath)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            _uploads.RemoveAll(u => u.EndedAt is { } ended && now - ended > Kept);
            var upload = new Upload(this, remotePath);
            _uploads.Add(upload);
            return upload;
        }
    }

    /// <summary>
    /// Whether this file, in a listing asked for at <paramref name="listedAt"/>,
    /// is the temporary file of an upload that was under way then or since.
    /// </summary>
    public bool IsTemporaryFile(string remotePath, DateTimeOffset listedAt)
    {
        var match = TemporaryName().Match(remotePath);
        if (!match.Success)
        {
            return false;
        }

        var target = match.Groups["name"].Value;
        lock (_gate)
        {
            return _uploads.Any(u =>
                (u.EndedAt is null || u.EndedAt >= listedAt) &&
                (u.RemotePath == target || IsShortened(u.RemotePath, target)));
        }
    }

    private static bool IsShortened(string remotePath, string target) =>
        remotePath.StartsWith(target, StringComparison.Ordinal) &&
        FolderPollSchedule.ParentOf(remotePath) == FolderPollSchedule.ParentOf(target) &&
        Encoding.UTF8.GetByteCount(remotePath[(remotePath.LastIndexOf('/') + 1)..]) > LongestWholeName;

    private sealed class Upload(OwnUploads owner, string remotePath) : IDisposable
    {
        public string RemotePath { get; } = remotePath;

        public DateTimeOffset? EndedAt { get; private set; }

        public void Dispose()
        {
            lock (owner._gate)
            {
                EndedAt ??= owner._time.GetUtcNow();
            }
        }
    }
}
