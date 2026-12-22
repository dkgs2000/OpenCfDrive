using System.Security.Cryptography;
using System.Text;
using OpenCfDrive.Core.Models;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>There is no copy to be had of a file yet; told like a file another program holds.</summary>
internal sealed class NotSettledException : IOException
{
    public NotSettledException(string message)
        : base(message, unchecked((int)0x80070020)) // ERROR_SHARING_VIOLATION
    {
    }
}

/// <summary>A copy of a file held open, deleted when disposed.</summary>
/// <param name="Path">The copy, under the file's own name and with its write time.</param>
/// <param name="Version">The version of the file that was copied.</param>
/// <param name="Sha256">Of what the copy holds.</param>
internal sealed record OpenFileCopy(string Path, LocalFileVersion Version, string Sha256) : IDisposable
{
    public void Dispose() => OpenFileCopies.Remove(System.IO.Path.GetDirectoryName(Path)!);
}

/// <summary>
/// Copies of files that another program holds open for writing (but lets
/// others read), so that one consistent version can be sent. A file is copied
/// only once it has not changed for <see cref="SettleTime"/>, and the copy is
/// kept only if the file still is what was copied: same file, size and write
/// time, and the same bytes read a second time (the write time of an open
/// file can lag behind its content).
/// </summary>
internal sealed class OpenFileCopies(string folder, TimeProvider time, Func<string, long>? freeSpace = null)
{
    /// <summary>How long a file's size and write time must stay as they are before it is copied.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    /// <summary>Left free on the volume beside the copy.</summary>
    private const long SpareSpace = 256L * 1024 * 1024;

    private const int BufferSize = 1024 * 1024;

    private readonly Func<string, long> _freeSpace =
        freeSpace ?? (path => new DriveInfo(System.IO.Path.GetPathRoot(path)!).AvailableFreeSpace);

    private readonly object _gate = new();
    private readonly Dictionary<string, (LocalFileVersion Version, DateTimeOffset Since)> _seen = new(StringComparer.OrdinalIgnoreCase);

    public string Folder { get; } = folder;

    /// <summary>Tests: runs between the copy and the second read of the original.</summary>
    public Action? AfterCopy { get; set; }

    /// <summary>
    /// Where a drive's copies go: beside its state database, which is never
    /// synced, when that is on the drive folder's volume; else beside the
    /// drive folder. Never inside it.
    /// </summary>
    public static string FolderFor(string syncRoot, string databasePath)
    {
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(syncRoot));
        var database = System.IO.Path.GetFullPath(databasePath);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToLowerInvariant())))[..16].ToLowerInvariant();
        var beside = System.IO.Path.GetDirectoryName(database)!;
        var sameVolume = string.Equals(System.IO.Path.GetPathRoot(root), System.IO.Path.GetPathRoot(database), StringComparison.OrdinalIgnoreCase);
        var parent = System.IO.Path.GetDirectoryName(root);
        return (sameVolume && !LocalChanges.IsAtOrUnder(beside, root)) || parent is null
            ? System.IO.Path.Combine(beside, $"open-copies-{key}")
            : System.IO.Path.Combine(parent, $".opencfdrive-open-copies-{key}");
    }

    /// <summary>Removes what an earlier run that was ended left behind.</summary>
    public void RemoveLeftovers()
    {
        try
        {
            if (!Directory.Exists(Folder))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(Folder))
            {
                if (Guid.TryParseExact(System.IO.Path.GetFileName(directory), "N", out _))
                {
                    Remove(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void Remove(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held by a scanner: removed when the service next starts.
        }
    }

    /// <summary>
    /// How long until the file has been as it is for <see cref="SettleTime"/>:
    /// zero once it has. Asks the file system only; nothing is read. A change
    /// since it was last asked starts the time again.
    /// </summary>
    public TimeSpan SettlesIn(string path)
    {
        var now = time.GetUtcNow();
        if (LocalFileVersion.At(path) is not { } version)
        {
            return SettleTime;
        }

        lock (_gate)
        {
            if (!_seen.TryGetValue(path, out var seen) || seen.Version != version)
            {
                _seen[path] = seen = (version, now);
            }

            var left = seen.Since + SettleTime - now;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>The time starts again: what was tried did not work out.</summary>
    private void StartAgain(string path)
    {
        lock (_gate)
        {
            _seen.Remove(path);
        }

        SettlesIn(path);
    }

    /// <summary>
    /// A copy of the file, which other programs may hold open for writing.
    /// Throws <see cref="NotSettledException"/> (or the sharing violation
    /// itself) while there is none to be had.
    /// </summary>
    public async Task<OpenFileCopy> TakeAsync(string path, CancellationToken cancellationToken)
    {
        if (SettlesIn(path) > TimeSpan.Zero)
        {
            throw new NotSettledException("It is still being written.");
        }

        var directory = System.IO.Path.Combine(Folder, Guid.NewGuid().ToString("N"));
        var copy = System.IO.Path.Combine(directory, System.IO.Path.GetFileName(path));
        try
        {
            await using var source = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var before = LocalFileVersion.Of(source.SafeFileHandle) ?? throw new NotSettledException("The file cannot be asked about.");
            Directory.CreateDirectory(directory);
            if (_freeSpace(directory) < before.Length + SpareSpace)
            {
                throw new NotSettledException("There is not enough free space for a copy of it.");
            }

            var buffer = new byte[BufferSize];
            long copied = 0;
            string first;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    copied += read;
                }

                first = Convert.ToHexString(hash.GetHashAndReset());
            }

            AfterCopy?.Invoke();
            source.Position = 0;
            var second = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            if (first != second || copied != before.Length ||
                LocalFileVersion.Of(source.SafeFileHandle) != before || LocalFileVersion.At(path) != before)
            {
                throw new NotSettledException("It changed while it was copied.");
            }

            File.SetLastWriteTimeUtc(copy, before.WriteUtc);
            return new OpenFileCopy(copy, before, first);
        }
        catch (Exception ex)
        {
            Remove(directory);
            if (ex is not OperationCanceledException)
            {
                StartAgain(path);
            }

            // A full volume while copying is no reason to give the file up.
            if (ex is IOException io && (io.HResult & 0xFFFF) is 39 or 112)
            {
                throw new NotSettledException("There is not enough free space for a copy of it.");
            }

            throw;
        }
    }

    /// <summary>The SHA-256 of a file, read while others may have it open.</summary>
    public static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
    }
}
