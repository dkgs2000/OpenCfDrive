using System.Collections.Concurrent;
using System.Globalization;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Files sent while another program holds them open for writing, from a copy
/// (see <see cref="OpenFileCopies"/>). Only those with a configured
/// extension, none by default.
/// </summary>
public sealed partial class CloudSyncEngine
{
    private readonly HashSet<string> _sendWhileOpen;
    private readonly OpenFileCopies _openCopies;
    private readonly TimeProvider _fileTime;

    /// <summary>
    /// The versions sent from a copy of files not marked in sync yet: a
    /// program that holds a file can change it without that showing in its
    /// size or write time. Such a version is not sent again, and its content
    /// is compared once the program closes the file. In memory only: after a
    /// restart the file is sent again.
    /// </summary>
    private readonly ConcurrentDictionary<string, (LocalFileVersion Version, string Sha256)> _sentOpen =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _wakeGate = new();
    private ITimer? _wake;

    private bool SendsWhileOpen(string localPath) => !IsSimulated && _sendWhileOpen.Contains(Path.GetExtension(localPath));

    /// <summary>A local run once a file has had time to settle.</summary>
    private void WakeWhenSettled(string localPath)
    {
        var left = _openCopies.SettlesIn(localPath);
        lock (_wakeGate)
        {
            _wake ??= _fileTime.CreateTimer(_ => _scheduler?.RequestLocalRun(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _wake.Change(left > TimeSpan.Zero ? left : OpenFileCopies.SettleTime, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Whether a file another program's hold kept from being sent can be tried
    /// now: once it opens; one that is sent while open, once it has stopped
    /// changing. Asks the disk alone.
    /// </summary>
    private bool CanBeSentNow(string localPath)
    {
        if (!IsOpenElsewhere(localPath))
        {
            return true;
        }

        if (!SendsWhileOpen(localPath))
        {
            return false;
        }

        if (_openCopies.SettlesIn(localPath) > TimeSpan.Zero)
        {
            WakeWhenSettled(localPath);
            return false;
        }

        return true;
    }

    /// <summary>Files sent while open that changed, or that their program closed, are looked at again.</summary>
    private void QueueSentOpen()
    {
        foreach (var (localPath, sent) in _sentOpen)
        {
            if (_retries.Has(localPath) || _changes.HasChangeFor(localPath))
            {
                continue; // looked at anyway
            }

            if (!File.Exists(localPath))
            {
                _sentOpen.TryRemove(localPath, out _);
            }
            else if (LocalFileVersion.At(localPath) != sent.Version || !IsOpenElsewhere(localPath))
            {
                _changes.Changed(localPath);
            }
        }
    }

    /// <summary>The version sent is still the file's, and the program that held it still does.</summary>
    private bool IsSentAndStillOpen(string localPath) =>
        _sentOpen.TryGetValue(localPath, out var sent) && LocalFileVersion.At(localPath) == sent.Version && IsOpenElsewhere(localPath);

    /// <summary>
    /// True when the server has the file already, sent from a copy: nothing is
    /// sent. Once its program has closed it, and it still holds what was sent,
    /// it is marked in sync.
    /// </summary>
    private async Task<bool> WasSentWhileOpenAsync(string localPath, string relative, bool wasPlaceholder, CancellationToken cancellationToken)
    {
        if (!_sentOpen.TryGetValue(localPath, out var sent))
        {
            return false;
        }

        var held = IsOpenElsewhere(localPath);
        if (held && LocalFileVersion.At(localPath) == sent.Version)
        {
            return true;
        }

        // Forgotten whatever comes of this: what is left in _sentOpen is
        // queued again by every run.
        _sentOpen.TryRemove(localPath, out _);
        if (held)
        {
            return false; // saved again
        }

        // Held as an upload holds it, so that nothing writes into it meanwhile.
        using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, RcloneRcClient.UploadSharing);
        if (LocalFileVersion.Of(file.SafeFileHandle) != sent.Version ||
            await OpenFileCopies.HashAsync(localPath, cancellationToken).ConfigureAwait(false) != sent.Sha256 ||
            _store.GetByRemotePath(relative) is not { } row)
        {
            return false;
        }

        _store.UpsertFile(
            remotePath: relative,
            localPath: localPath,
            fileIdentity: relative,
            fileId: sent.Version.FileId,
            isPlaceholder: true,
            isDirectory: false,
            size: row.Size,
            modifiedUtc: ModifiedOf(row),
            inSync: true,
            localSize: sent.Version.Length,
            localWriteUtc: sent.Version.WriteUtc,
            hash: row.Hash);
        MarkSent(localPath, relative, wasPlaceholder, sent.Version);
        return true;
    }

    /// <summary>
    /// A file with a new one made under its name since it was renamed: the
    /// server is asked to copy it to the new name, not to move it, so that the
    /// old name is not missing there until the new file is sent. The old name's
    /// row then says what the server has there, and names no state of the new
    /// file here, so that the new file goes over that version only.
    /// </summary>
    private bool KeepsOldName(string oldRelative, string newRelative, string oldLocalPath, string newLocalPath, FileRecord? record, bool isDirectory) =>
        !isDirectory &&
        record is not null &&
        SendsWhileOpen(oldLocalPath) &&
        _capabilities.CanCopy &&
        !IsCaseOnly(oldRelative, newRelative) &&
        !string.Equals(oldLocalPath, newLocalPath, StringComparison.OrdinalIgnoreCase) &&
        File.Exists(oldLocalPath) &&
        !_placeholders.QueryState(oldLocalPath).IsPlaceholder;

    /// <summary>After the server has copied a file renamed here: a row for each of the two names.</summary>
    private async Task RecordCopyAsync(string oldRelative, string newRelative, string oldLocalPath, FileRecord record)
    {
        // The server may stamp its copy with a time of its own, which the next
        // listing would take for a change: what it says is recorded, if it is
        // the same content.
        var (_, copy) = await GetServerMetadataAsync(newRelative, _stopping.Token).ConfigureAwait(false);
        if (copy is not null && copy.Size == record.Size && FileVersions.SameHash(record.Hash, copy.Hash) != false &&
            _store.GetByRemotePath(newRelative) is { } moved)
        {
            _store.UpsertFile(
                remotePath: newRelative,
                localPath: moved.LocalPath,
                fileIdentity: newRelative,
                fileId: moved.FileId,
                isPlaceholder: moved.IsPlaceholder,
                isDirectory: false,
                size: copy.Size,
                modifiedUtc: copy.ModifiedTime,
                inSync: moved.InSync,
                localSize: moved.SyncedLocalState?.Size ?? copy.Size,
                localWriteUtc: moved.SyncedLocalState?.WriteUtc ?? DateTime.UnixEpoch,
                hash: copy.Hash);
        }

        _store.UpsertFile(
            remotePath: oldRelative,
            localPath: oldLocalPath,
            fileIdentity: oldRelative,
            fileId: LocalFileVersion.At(oldLocalPath)?.FileId ?? 0,
            isPlaceholder: false,
            isDirectory: false,
            size: record.Size,
            modifiedUtc: ModifiedOf(record),
            inSync: false,
            localSize: NoVersion,
            localWriteUtc: DateTime.UnixEpoch,
            hash: record.Hash);
        _localChangeAt[oldRelative] = DateTimeOffset.UtcNow;
    }

    private static DateTimeOffset? ModifiedOf(FileRecord row) =>
        DateTimeOffset.TryParse(row.ModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
}
