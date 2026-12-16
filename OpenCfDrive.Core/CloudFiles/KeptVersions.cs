using System.Collections.Concurrent;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// The server's new versions of files set to "Always keep on this device",
/// downloaded before they take the old ones' place: such a file is on this PC
/// all the while, also if the connection is lost half way. Nextcloud does the
/// same for every downloaded file (propagatedownload.cpp: to a temporary file,
/// then in place of the old one).
/// One that could not be put in place yet (the file is open in a program)
/// stays for the next try, so it is not downloaded again.
/// </summary>
/// <param name="folder">
/// Where they are, outside the drive. Emptied at the start: what an earlier
/// run left there is of no use.
/// </param>
internal sealed class KeptVersions(string folder)
{
    /// <summary>The room on the disk a folder is on (<see cref="DiskSpace.Of"/>; tests give their own).</summary>
    public Func<string, DiskSpace.Room?> RoomOf { get; set; } = DiskSpace.Of;

    // What the downloads under way are still to write. Checked and taken
    // under the lock, so that two do not count on the same room.
    private readonly object _room = new();
    private long _coming;

    /// <summary>What tells one version of a file from another, as the server lists it.</summary>
    public sealed record Version(long Size, DateTimeOffset? ModifiedUtc, string? Hash)
    {
        /// <summary>As a listing is compared with what is known (<see cref="FileVersions.Differs"/>).</summary>
        public bool Differs(Version other) =>
            FileVersions.Differs(Size, ModifiedUtc?.ToString("O"), Hash, other.Size, other.ModifiedUtc, other.Hash);
    }

    private readonly ConcurrentDictionary<string, (Version Version, string Path)> _here = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _placing = new(StringComparer.Ordinal);

    /// <summary>Whether a path is one of these, should they be inside the drive after all.</summary>
    public bool Holds(string localPath) => LocalChanges.IsAtOrUnder(localPath, folder);

    /// <summary>This version of a file of the server, if it is here: its path.</summary>
    public string? Find(string remotePath, Version version) =>
        _here.TryGetValue(remotePath, out var found) && !found.Version.Differs(version) ? found.Path : null;

    /// <summary>
    /// Downloads a version. It counts as here only once all of it is, and
    /// <paramref name="check"/> has not thrown.
    /// </summary>
    /// <param name="localPath">The file it is for, which is <paramref name="replaces"/> bytes now: there has to be room there too.</param>
    /// <exception cref="NotEnoughSpaceException">It would fill a disk; nothing was downloaded.</exception>
    public async Task DownloadAsync(
        string remotePath,
        Version version,
        string localPath,
        long replaces,
        Func<CancellationToken, Task<Stream>> open,
        Action<long> received,
        Func<string, Task> check,
        CancellationToken cancellationToken)
    {
        // Not two versions of a large file at once.
        Drop(remotePath);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        var size = Math.Max(0, version.Size);
        var toCome = size;
        lock (_room)
        {
            CheckRoom((folder, size), (Path.GetDirectoryName(localPath)!, size - replaces));
            _coming += toCome;
        }

        try
        {
            await using (var source = await open(cancellationToken).ConfigureAwait(false))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    var arrived = Math.Min(read, toCome);
                    toCome -= arrived;
                    Interlocked.Add(ref _coming, -arrived);
                    received(read);
                }
            }

            // (A size below zero: the server has none to say, as for a Google document.)
            var sent = new FileInfo(path).Length;
            if (version.Size >= 0 && sent != version.Size)
            {
                throw new IOException($"The server sent {sent} bytes instead of {version.Size}.");
            }

            await check(path).ConfigureAwait(false);
            _here[remotePath] = (version, path);
        }
        catch
        {
            Delete(path);
            throw;
        }
        finally
        {
            Interlocked.Add(ref _coming, -toCome);
        }
    }

    /// <summary>
    /// Refuses what would leave less than <see cref="DiskSpace.Reserve"/> on a
    /// disk, counting what the downloads under way are still to write, as
    /// Nextcloud does before each download. What Windows can't tell the room
    /// of is let through.
    /// </summary>
    public void CheckRoom(params (string Folder, long Bytes)[] needs)
    {
        var disks = needs
            .Select(need => (Room: RoomOf(need.Folder), need.Bytes))
            .Where(need => need.Room is not null)
            .GroupBy(need => need.Room!.Volume, StringComparer.OrdinalIgnoreCase);
        foreach (var disk in disks)
        {
            var room = disk.First().Room!;
            var needed = disk.Sum(need => need.Bytes);
            if (needed > 0 && room.Free - Volatile.Read(ref _coming) - needed < DiskSpace.Reserve)
            {
                throw new NotEnoughSpaceException(room, needed);
            }
        }
    }

    /// <summary>
    /// While this is held, the file is filled from the version here, not from
    /// the server (<see cref="CopyToPlace"/>).
    /// </summary>
    public IDisposable Placing(string remotePath, string path)
    {
        _placing[remotePath] = path;
        return new Placed(() => _placing.TryRemove(remotePath, out _));
    }

    /// <summary>What a file is filled from now, if it is being put in place.</summary>
    public string? CopyToPlace(string remotePath) => _placing.GetValueOrDefault(remotePath);

    /// <summary>It is in place, or not wanted any more.</summary>
    public void Drop(string remotePath)
    {
        if (_here.TryRemove(remotePath, out var found))
        {
            Delete(found.Path);
        }
    }

    /// <summary>Drops those not wanted any more.</summary>
    public void DropUnless(Func<string, bool> wanted)
    {
        foreach (var remotePath in _here.Keys.Where(path => !wanted(path)))
        {
            Drop(remotePath);
        }
    }

    /// <summary>At the start and the end: nothing stays.</summary>
    public void Clear()
    {
        _here.Clear();
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
            // The usual case.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use: the next start clears it.
        }
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use: the next start clears it.
        }
    }

    private sealed class Placed(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}
