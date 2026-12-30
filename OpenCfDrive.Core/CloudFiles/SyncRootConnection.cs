using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Implements Pillar 3: connect to the sync root, receive FETCH_DATA callbacks
/// and stream the requested byte range from rclone into the Windows filesystem
/// through CfExecute.
/// </summary>
public sealed class SyncRootConnection : IDisposable
{
    private const int StatusSuccess = 0;
    private const int StatusUnsuccessful = unchecked((int)0xC0000001);

    /// <summary>STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE: "The cloud operation was unsuccessful because network is unavailable".</summary>
    private const int StatusNetworkUnavailable = unchecked((int)0xC000CF11);

    /// <summary>
    /// STATUS_CLOUD_FILE_PROVIDER_NOT_RUNNING: Explorer says "The cloud file
    /// provider is not running". It shows no text of our own (CF_SYNC_STATUS).
    /// </summary>
    private const int StatusNotRunning = unchecked((int)0xC000CF01);

    /// <summary>
    /// Bytes per TRANSFER_DATA call, and the most a hydration holds in memory.
    /// A multiple of 4 KiB, which every chunk but the last of a range must be.
    /// </summary>
    private const int TransferChunkSize = 4 * 1024 * 1024;

    /// <summary>
    /// Restarts of one file's download in a row (<see cref="Restart"/>) before
    /// its request fails: a server that has another version each time.
    /// </summary>
    private const int MaxRestarts = 3;

    /// <summary>
    /// How often progress is reported while bytes arrive: every this many
    /// bytes, or every this long, whichever comes first. Each report resets
    /// the platform's 60 s callback timeout.
    /// </summary>
    private const long ProgressReportBytes = 256 * 1024;
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(250);

    private readonly SqliteMetadataStore _store;
    private readonly RcloneServeClient _serve;
    private readonly Action<string>? _log;

    /// <summary>A download or listing that failed, for the user (see CloudSyncEngine.ProblemReported).</summary>
    private readonly Action<string>? _problem;
    private readonly Action<string>? _givenUp;
    private readonly OpenProblems? _openProblems;
    private readonly LocalDelete? _localDelete;
    private readonly LocalRename? _localRename;
    private readonly ListDirectory? _listDirectory;
    private readonly PrepareDownload? _prepareDownload;
    private readonly ServerConnection? _server;
    private readonly TimeProvider _time;

    /// <summary>
    /// How long Windows' request for a folder waits for its listing. Windows
    /// gives up on the request after 60 s; what is listed by then still has
    /// time to be handed over. A listing still not done is not dropped: it
    /// goes on, up to <see cref="BackgroundListingLimit"/>, and fills the
    /// folder when it ends (a folder of 10,000 files can take a slow server
    /// longer than this, issue #33).
    /// </summary>
    public static readonly TimeSpan ListingLimit = TimeSpan.FromSeconds(50);

    /// <summary>
    /// How long the request waits first, while folders may not be listed yet
    /// at the start. That can take minutes on a big drive, and a window that
    /// waits 5 s counts as hung.
    /// </summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(4);

    /// <summary>
    /// How long a folder's listing may take in all, as any listing nobody
    /// waits on: Nextcloud's network timeout (5 min). A slow listing is not
    /// taken for a server that is gone: one with no answer after
    /// <see cref="ServerConnection.CheckAfter"/> has the server checked, and
    /// only no answer to that puts the drive offline (see
    /// <see cref="ServerConnection.RunAsync{T}"/>).
    /// </summary>
    public static readonly TimeSpan BackgroundListingLimit = TimeSpan.FromMinutes(5);

    /// <summary>A listing answered without the server this slowly is logged.</summary>
    private static readonly TimeSpan SlowAnswer = TimeSpan.FromSeconds(1);

    private readonly TimeSpan _listingReuseWindow;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastListed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _listedOk = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _listingGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Listings Windows stopped waiting for, which go on (see <see cref="ListingLimit"/>).</summary>
    private readonly ConcurrentDictionary<string, RunningListing> _stillListing = new(StringComparer.OrdinalIgnoreCase);

    private readonly Action<string> _folderChanged;
    private readonly CloudPlaceholderService _placeholders = new();
    private readonly List<CF_CALLBACK> _callbackRoots = [];
    // Full local path -> downloads of it under way; gone at none.
    private readonly ConcurrentDictionary<string, int> _hydratingPaths =
        new(StringComparer.OrdinalIgnoreCase);

    // The same for a folder: Windows' requests for its content.
    private readonly ConcurrentDictionary<string, int> _requestedFolders =
        new(StringComparer.OrdinalIgnoreCase);

    // Full local path -> its download's restarts in a row (Restart).
    private readonly ConcurrentDictionary<string, int> _restarts =
        new(StringComparer.OrdinalIgnoreCase);

    // Server path -> when a restarted download last recorded the server's
    // version of it (Restart; see VersionRecordedAt).
    private readonly ConcurrentDictionary<string, DateTimeOffset> _versionRecordedAt =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _restartGate = new();

    private CF_CONNECTION_KEY _connectionKey;
    private volatile bool _connected;
    private string _syncRootPath = string.Empty;

    /// <summary>Successful progress reports, for download contract tests.</summary>
    private long _progressReports;

    internal long ProgressReports => Interlocked.Read(ref _progressReports);

    /// <summary>A local delete or move out of the drive, reported on the callback thread.</summary>
    /// <param name="remotePath">The item's server path; folders end in '/'.</param>
    /// <param name="fileId">Its NTFS file id, to tell it from what may replace it.</param>
    public delegate void LocalDelete(string localPath, string remotePath, long fileId, bool isDirectory);

    /// <summary>A local rename or move within the drive, reported on the callback thread.</summary>
    public delegate void LocalRename(string oldLocalPath, string newLocalPath, string remotePath, RenameSource? source, long fileId);

    /// <summary>
    /// The answer to FETCH_PLACEHOLDERS: the entries to hand out. <c>null</c>
    /// is "declined": the folder is not listed now and is listed when it is
    /// next opened.
    /// </summary>
    public sealed record DirectoryListing(IReadOnlyList<PlaceholderEntry> Entries);

    /// <summary>
    /// Answers FETCH_PLACEHOLDERS: the server entries of one folder that have
    /// no placeholder yet, or null when it is not listed now (it is then
    /// listed when it is next opened).
    /// </summary>
    /// <param name="remoteDirectory">The server path its placeholder names ('/' separated, empty for the root).</param>
    /// <param name="localDirectory">
    /// Where it is on disk now: under another name than its server path while
    /// a rename made here has not reached the server.
    /// </param>
    public delegate Task<DirectoryListing?> ListDirectory(
        string remoteDirectory, string localDirectory, CancellationToken cancellationToken);

    /// <summary>
    /// Asked before a file is downloaded (FETCH_DATA): where the server has it
    /// now, or null when it cannot be read now (the download then fails, and
    /// opening the file again tries again).
    /// </summary>
    /// <param name="remotePath">The server path its placeholder names.</param>
    public delegate DownloadSource? PrepareDownload(string remotePath);

    /// <summary>
    /// Where a download reads from. <paramref name="Hold"/>, when set, keeps the
    /// file from being moved on the server until the read has begun, and is
    /// disposed then.
    /// </summary>
    public sealed record DownloadSource(string RemotePath, IDisposable? Hold);

    private readonly Func<string, string?>? _localCopyOf;
    private readonly Func<string, bool>? _askedForHere;
    private readonly Func<Task<bool>>? _mayList;
    private readonly Func<string, string?, bool, bool>? _mayMove;

    /// <param name="localDelete">Records a delete for the next sync run; called before it is let happen.</param>
    /// <param name="localRename">Records a rename for the next sync run; called before it is let happen.</param>
    /// <param name="listDirectory">Answers FETCH_PLACEHOLDERS (see <see cref="ListDirectory"/>).</param>
    /// <param name="prepareDownload">Asked before each download (see <see cref="PrepareDownload"/>); without it, the placeholder's path is read.</param>
    /// <param name="listingReuseWindow">
    /// How long one remote listing answers further FETCH_PLACEHOLDERS for the
    /// same directory (default 1 s): requests that were already waiting when
    /// it was answered get nothing new.
    /// </param>
    /// <param name="server">
    /// Whether the server answers. While it does not, listings show what is
    /// local and downloads fail at once instead of waiting on the network.
    /// </param>
    /// <param name="time">The clock listings are timed by; tests drive it by hand.</param>
    /// <param name="folderChanged">
    /// Tells Explorer a folder's contents changed, after placeholders are put
    /// there outside a request from Windows (default <see cref="ShellNotify.FolderChanged"/>).
    /// </param>
    /// <param name="localCopyOf">
    /// Asked before each download, by the server path: a file on this PC that
    /// holds the content already, or null to read it from the server.
    /// </param>
    /// <param name="askedForHere">
    /// Whether the client itself asked for this file's download, by its local
    /// path: then it tells of the failure (<see cref="DownloadFailed"/>), not
    /// <paramref name="problem"/>.
    /// </param>
    /// <param name="mayList">
    /// Asked before each listing: whether it may be made now. Until that is
    /// so, a folder shows what is local, as offline. Only one with nothing
    /// here waits for it, no longer than <see cref="StartLimit"/>, and fills
    /// in later. The wait is no answer the server owes.
    /// </param>
    /// <param name="mayMove">
    /// Asked before a rename, move or delete is let happen, with the item's
    /// path, its new one (null for a delete) and whether it is a folder. If it
    /// may not be, the first one waits for what <paramref name="mayList"/>
    /// waits for, no longer than <see cref="StartLimit"/>, and is refused then.
    /// </param>
    /// <param name="givenUp">Told instead of <paramref name="problem"/> of what nothing tries again.</param>
    /// <param name="openProblems">Keeps what is tried again until it is over.</param>
    public SyncRootConnection(
        SqliteMetadataStore store,
        RcloneServeClient serve,
        Action<string>? log = null,
        LocalDelete? localDelete = null,
        LocalRename? localRename = null,
        ListDirectory? listDirectory = null,
        TimeSpan? listingReuseWindow = null,
        ServerConnection? server = null,
        PrepareDownload? prepareDownload = null,
        Action<string>? problem = null,
        TimeProvider? time = null,
        Action<string>? folderChanged = null,
        Func<string, string?>? localCopyOf = null,
        Func<string, bool>? askedForHere = null,
        Func<Task<bool>>? mayList = null,
        Func<string, string?, bool, bool>? mayMove = null,
        Action<string>? givenUp = null,
        OpenProblems? openProblems = null)
    {
        _mayList = mayList;
        _mayMove = mayMove;
        _givenUp = givenUp ?? problem;
        _openProblems = openProblems;
        _localCopyOf = localCopyOf;
        _askedForHere = askedForHere;
        _time = time ?? TimeProvider.System;
        _folderChanged = folderChanged ?? ShellNotify.FolderChanged;
        _store = store;
        _serve = serve;
        _log = log;
        _problem = problem;
        _localDelete = localDelete;
        _localRename = localRename;
        _listDirectory = listDirectory;
        _prepareDownload = prepareDownload;
        _listingReuseWindow = listingReuseWindow ?? TimeSpan.FromSeconds(1);
        _server = server;
    }

    /// <summary>
    /// Raised with the file's full local path once a download of it has
    /// ended, sent or failed, and no longer counts in <see cref="IsHydrating"/>.
    /// What waited for it can go now.
    /// </summary>
    public event Action<string>? DownloadEnded;

    /// <summary>
    /// Raised with the full local path when a download of the file, or
    /// Windows' request for the folder's content, is about to end: it still
    /// counts in <see cref="IsBeingRead"/>.
    /// </summary>
    public event Action<string>? ReadEnding;

    /// <summary>Raised with the file's full local path when a download of it starts.</summary>
    public event Action<string>? DownloadStarted;

    /// <summary>How far into the file a download is, the file's size, and the bytes that came since the last time; it may come often.</summary>
    public event Action<string, long, long, long>? DownloadProgress;

    /// <summary>A download failed; <see cref="DownloadEnded"/> follows.</summary>
    public event Action<string, Exception>? DownloadFailed;

    /// <summary>
    /// A download failed because the server has another version of the file
    /// than its placeholder describes, and it could not be restarted as that
    /// version (<see cref="ServerFileChangedException"/>),
    /// with the server path it was read from. Raised on the callback thread
    /// once the request was answered: handlers must not block.
    /// </summary>
    public event Action<string>? ServerFileChanged;

    /// <summary>The files being downloaded now.</summary>
    public int ActiveDownloads => _hydratingPaths.Count;

    /// <summary>
    /// When a download restarted as the server's newer version last recorded
    /// that version for the file (<see cref="Restart"/>); null when none did.
    /// A listing asked for before then can have the version before, and must
    /// not take it for a server change.
    /// </summary>
    public DateTimeOffset? VersionRecordedAt(string remotePath) =>
        _versionRecordedAt.TryGetValue(remotePath, out var at) ? at : null;

    /// <summary>
    /// Raised on the callback thread after a directory was listed from the
    /// remote and the platform received its new entries. Handlers must not
    /// block: the shell is still waiting for the enumeration to finish.
    /// </summary>
    public event Action<string>? DirectoryListed;

    /// <summary>
    /// A placeholder's state just before a rename. The platform clears
    /// in-sync on every rename, so afterwards only this tells whether the
    /// item still had local changes to upload.
    /// </summary>
    public sealed record RenameSource(bool InSync, DateTime LastWriteUtc, long Length);

    public bool Connect(string syncRootPath)
    {
        // CF_CALLBACK delegates must outlive the native registration: the
        // function pointers handed to CfConnectSyncRoot stay valid only while
        // the managed delegate is rooted. Without this the GC can collect them
        // and callbacks stop being delivered (hydration then times out).
        if (_callbackRoots.Count == 0)
        {
            _callbackRoots.Add(OnFetchData);
            _callbackRoots.Add(OnNotifyDelete);
            _callbackRoots.Add(OnNotifyRename);
            _callbackRoots.Add(OnFetchPlaceholders);
        }

        _syncRootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRootPath));

        var table = new[]
        {
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA,
                Callback = Marshal.GetFunctionPointerForDelegate(_callbackRoots[0]),
            },
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE,
                Callback = Marshal.GetFunctionPointerForDelegate(_callbackRoots[1]),
            },
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME,
                Callback = Marshal.GetFunctionPointerForDelegate(_callbackRoots[2]),
            },
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS,
                Callback = Marshal.GetFunctionPointerForDelegate(_callbackRoots[3]),
            },
            new CF_CALLBACK_REGISTRATION
            {
                Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE,
                Callback = IntPtr.Zero,
            },
        };

        // Process info: the log says which program asked for a listing. The
        // full path: without it a download (FETCH_DATA) comes with none, and
        // could not be told by the file it is for (IsHydrating).
        var hr = CfApi.CfConnectSyncRoot(
            syncRootPath,
            table,
            IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            out _connectionKey);

        _connected = CfApi.Succeeded(hr);
        _log?.Invoke(_connected
            ? $"Connected sync root callbacks for '{syncRootPath}'."
            : $"CfConnectSyncRoot failed with {HResult.Describe(hr)}.");

        return _connected;
    }

    private void OnFetchData(IntPtr callbackInfoPtr, IntPtr callbackParametersPtr)
    {
        // Nothing may escape a native callback boundary.
        CF_CALLBACK_INFO info = default;
        CF_CALLBACK_FETCH_DATA_PARAMETERS fetch = default;
        var delivered = 0L;
        DownloadSource? download = null;
        var askedForHere = false;
        try
        {
            info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(callbackInfoPtr);
            fetch = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(callbackParametersPtr).FetchData;

            var remotePath = ResolveRemotePath(info);
            if (remotePath is null)
            {
                _log?.Invoke($"FETCH_DATA for unknown file id {info.FileId}; completing with failure.");
                CompleteWithFailure(info, fetch.RequiredFileOffset, fetch.RequiredLength);
                return;
            }

            // Its content is here already (a kept file's new version): no
            // download, for the server or for the user.
            if (_localCopyOf?.Invoke(remotePath) is { } localCopy)
            {
                askedForHere = true;
                FillFrom(localCopy, info, remotePath, fetch.RequiredFileOffset, fetch.RequiredLength, ref delivered);
                _store.MarkHydrated(remotePath);
                return;
            }

            // Offline, an online-only file cannot be opened, and fails at once
            // instead of waiting on the network (as in Nextcloud).
            if (_server is { IsOnline: false })
            {
                _log?.Invoke($"[{DateTimeOffset.Now:HH:mm:ss.fff}] Offline: '{remotePath}' is not on this PC and cannot be downloaded until the server answers.");
                _server.CheckNow();
                CompleteWithFailure(info, fetch.RequiredFileOffset, fetch.RequiredLength);
                return;
            }

            var normalizedPath = Marshal.PtrToStringUni(info.NormalizedPath) ?? string.Empty;

            // Renamed or moved here, or inside a folder that was: where the
            // server has it depends on whether that move has reached it.
            if (_prepareDownload is not null)
            {
                download = _prepareDownload(remotePath);
                if (download is null)
                {
                    CompleteWithFailure(info, fetch.RequiredFileOffset, fetch.RequiredLength);
                    return;
                }

                // Also the file's row: another path than the placeholder's
                // only once the move re-keyed the row there.
                remotePath = download.RemotePath;
            }

            _log?.Invoke(
                $"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_DATA '{remotePath}' for {RequesterOf(info)} offset={fetch.RequiredFileOffset} length={fetch.RequiredLength} " +
                $"optional={fetch.OptionalFileOffset}+{fetch.OptionalLength}");

            // Keyed by the full path, which is what IsHydrating is asked about
            // (NormalizedPath has no drive letter).
            var guardKey = string.IsNullOrEmpty(normalizedPath) ? remotePath : ToLocalPath(normalizedPath);
            askedForHere = _askedForHere?.Invoke(guardKey) == true;
            _hydratingPaths.AddOrUpdate(guardKey, 1, (_, active) => active + 1);
            DownloadStarted?.Invoke(guardKey);

            var restarted = false;
            try
            {
                // Only the required range is transferred; the platform issues
                // its own callback when it needs the optional bytes.
                if (fetch.OptionalLength > 0)
                {
                    _log?.Invoke($"  optional range {fetch.OptionalFileOffset}+{fetch.OptionalLength} deferred.");
                }

                TransferRange(info, remotePath, guardKey, fetch.RequiredFileOffset, fetch.RequiredLength, ref delivered, download?.Hold);
            }
            catch (ServerFileChangedException changed)
            {
                restarted = Restart(info, remotePath, guardKey, changed);
                if (!restarted)
                {
                    DownloadFailed?.Invoke(guardKey, changed);
                    throw;
                }
            }
            catch (Exception ex)
            {
                // rclone's file server says only that it failed, also when
                // the server is down.
                var why = _server?.WhyFailedAsync(ex).GetAwaiter().GetResult() ?? ex;
                DownloadFailed?.Invoke(guardKey, why);
                if (!ReferenceEquals(why, ex))
                {
                    throw why;
                }

                throw;
            }
            finally
            {
                if (!restarted)
                {
                    _restarts.TryRemove(guardKey, out _);
                }

                EndDownload(guardKey);
            }

            // Windows asks for the file again, as the version the server has.
            if (restarted)
            {
                return;
            }

            _server?.Succeeded();
            _store.MarkHydrated(remotePath);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_DATA failed ({DescribeFile(info)}): {ex}");
            if (ServerConnection.IsUnreachable(ex))
            {
                // Told once, as the drive going offline.
                _server?.Failed(ex.Message);
            }
            else if (!askedForHere)
            {
                _problem?.Invoke($"Download failed for {DescribeFile(info)}: {ex.Message}");
            }

            try
            {
                // Bytes already accepted stay; only the rest is failed.
                if (delivered < fetch.RequiredLength)
                {
                    CompleteWithFailure(
                        info,
                        fetch.RequiredFileOffset + delivered,
                        fetch.RequiredLength - delivered);
                }
            }
            catch
            {
                // ignored: never throw across the native boundary
            }

            // Once the request is answered, so what this sets off does not
            // meet the download still running.
            if (ex is ServerFileChangedException changed)
            {
                try
                {
                    ServerFileChanged?.Invoke(changed.RemotePath);
                }
                catch
                {
                    // ignored: never throw across the native boundary
                }
            }
        }
        finally
        {
            download?.Hold?.Dispose();
        }
    }

    /// <summary>
    /// Streams one required range into the platform a chunk at a time, so a
    /// hydration holds at most one chunk in memory whatever the file size.
    /// The framing is pinned by <c>CfExecuteContractTest</c> against the
    /// running OS:
    ///   * a range may arrive over several TRANSFER_DATA calls, each starting
    ///     on a 4 KiB boundary; only the call that ends the file may be
    ///     unaligned at its end;
    ///   * there is no completion call: a trailing zero-length TRANSFER_DATA
    ///     is rejected with ERROR_CLOUD_FILE_INVALID_REQUEST (0x8007017C).
    /// <paramref name="delivered"/> counts the bytes the platform accepted.
    /// <paramref name="hold"/> is let go once the server is sending.
    /// What the server has is checked before any byte is sent
    /// (<see cref="CheckVersion"/>): another version than the placeholder's
    /// fails with <see cref="ServerFileChangedException"/>, and the download
    /// is restarted as it (<see cref="Restart"/>).
    /// </summary>
    private void TransferRange(
        CF_CALLBACK_INFO info,
        string remotePath, string localPath,
        long offset,
        long length,
        ref long delivered,
        IDisposable? hold = null)
    {
        if (length <= 0)
        {
            return;
        }

        var placeholderSize = info.FileSize;
        using var source = _serve
            .OpenRangeAsync(
                remotePath,
                offset,
                length,
                check: served => CheckVersion(remotePath, placeholderSize, _store.GetByRemotePath(remotePath), served))
            .GetAwaiter()
            .GetResult();
        hold?.Dispose();
        TransferRange(info, source, remotePath, localPath, offset, length, ref delivered);
    }

    /// <summary>
    /// Refuses another version of the file than the one its placeholder
    /// describes, the one Windows, and any program that asked, were told
    /// about. Told by the rule the engine tells a server change by
    /// (<see cref="FileVersions.Differs"/>): the size the placeholder has,
    /// then the server's time recorded for it, to within a second (rclone
    /// gives it to the second; its answer carries no hash). A time not known
    /// on either side is not compared: the size alone tells.
    /// </summary>
    /// <param name="recorded">The file's row, null when the store has none (only the size is compared then).</param>
    /// <exception cref="ServerFileChangedException">The server has another version.</exception>
    internal static void CheckVersion(string remotePath, long placeholderSize, FileRecord? recorded, ServedVersion served)
    {
        var size = served.Size ?? placeholderSize;
        if (size == placeholderSize && !FileVersions.Differs(size, recorded?.ModifiedUtc, null, size, served.Modified, null))
        {
            return;
        }

        var recordedTime = DateTimeOffset.TryParse(
            recorded?.ModifiedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : (DateTimeOffset?)null;
        throw new ServerFileChangedException(remotePath, placeholderSize, recordedTime, served);
    }

    /// <summary>
    /// The server has another version of the file than its placeholder
    /// describes (<see cref="CheckVersion"/>), and none of its bytes were
    /// sent: the download is restarted as that version
    /// (CF_OPERATION_TYPE_RESTART_HYDRATION), which gives the placeholder its
    /// size and time, in sync. Windows then asks for the file again at that
    /// size, and the program that opened it gets all of the new version, with
    /// no error, also one that opened it to write (pinned by
    /// <c>DownloadContractTest</c>). So no file is ever left cut to an old
    /// size, or made of two versions, and no read or write fails for it. A
    /// program that took the size before it read can still read only that
    /// much, as of any file that changes between the two.
    /// That version is recorded as the server's, and as the file's own: the
    /// file is then in sync with the server, as after a listing that found
    /// the change. So an edit made after it is uploaded as an edit of the new
    /// version (no conflict copy), and the next listing finds nothing changed
    /// (no second download).
    /// A write that was on its way when the download started (the one that
    /// made Windows download the file) is taken as an edit of the new version
    /// too, though it was decided before that version was seen: the same as
    /// when a listing finds the change just before such a write.
    /// </summary>
    /// <returns>False when it could not be restarted (Windows refused, or the server had yet another version each time): the request then fails, and its folder is listed again.</returns>
    private bool Restart(CF_CALLBACK_INFO info, string remotePath, string localPath, ServerFileChangedException changed)
    {
        if (_restarts.AddOrUpdate(localPath, 1, (_, count) => count + 1) > MaxRestarts)
        {
            _log?.Invoke($"'{changed.RemotePath}' had another version on the server each time it was downloaded again; this request fails.");
            return false;
        }

        var size = changed.Served.Size ?? changed.ExpectedSize;
        var modified = changed.Served.Modified;

        // One at a time: a restart that fails puts back what it found, which
        // must not be from before another one's (requests for one file at once).
        lock (_restartGate)
        {
            return RestartInTurn(info, remotePath, localPath, changed, size, modified);
        }
    }

    private bool RestartInTurn(
        CF_CALLBACK_INFO info, string remotePath, string localPath, ServerFileChangedException changed, long size, DateTimeOffset? modified)
    {
        // Recorded first: Windows asks again as soon as the restart is made,
        // and that request is checked against it (CheckVersion). No hash:
        // rclone's answer has none; the next listing that has one sets it.
        // And when: a listing asked for before it has the version before
        // (VersionRecordedAt).
        var before = _store.GetByRemotePath(remotePath);
        var recordedBefore = _versionRecordedAt.TryGetValue(remotePath, out var earlier) ? earlier : (DateTimeOffset?)null;
        _versionRecordedAt[remotePath] = DateTimeOffset.UtcNow;
        _store.UpdateRemoteMetadata(remotePath, size, modified, dehydrated: false);

        var metadata = Marshal.AllocHGlobal(Marshal.SizeOf<CF_FS_METADATA>());
        try
        {
            // Zero times mean "unchanged" (FILE_BASIC_INFO semantics).
            var time = modified?.UtcDateTime.ToFileTimeUtc() ?? 0;
            Marshal.StructureToPtr(
                new CF_FS_METADATA
                {
                    BasicInfo = new CF_FILE_BASIC_INFO { LastWriteTime = time, ChangeTime = time },
                    FileSize = size,
                },
                metadata,
                fDeleteOld: false);
            var opInfo = new CF_OPERATION_INFO
            {
                StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_RESTART_HYDRATION,
                ConnectionKey = info.ConnectionKey,
                TransferKey = info.TransferKey,
                CorrelationVector = IntPtr.Zero,
            };
            var parameters = new CF_OPERATION_PARAMETERS_RESTART
            {
                ParamSize = 8 + 32,
                Flags = CF_OPERATION_RESTART_HYDRATION_FLAGS.CF_OPERATION_RESTART_HYDRATION_FLAG_MARK_IN_SYNC,
                FsMetadata = metadata,
            };
            var hr = CfApi.CfExecute(ref opInfo, ref parameters);
            if (!CfApi.Succeeded(hr))
            {
                _log?.Invoke($"Restarting the download of '{changed.RemotePath}' as the server's version failed with {HResult.Describe(hr)}.");
                if (before is not null)
                {
                    _store.RestoreVersions(before);
                }

                if (recordedBefore is { } then)
                {
                    _versionRecordedAt[remotePath] = then;
                }
                else
                {
                    _versionRecordedAt.TryRemove(remotePath, out _);
                }

                return false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(metadata);
        }

        _log?.Invoke(
            $"[{DateTimeOffset.Now:HH:mm:ss.fff}] '{changed.RemotePath}' changed on the server since its placeholder was made " +
            $"({changed.Difference()}): downloading it again as the server's version.");
        // No time given: the file keeps its own, with the new size; the
        // server's stays unknown.
        if (modified is null && Path.IsPathFullyQualified(localPath))
        {
            try
            {
                _store.RecordLocalVersion(remotePath, size, File.GetLastWriteTimeUtc(localPath));
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Could not record the new size of '{localPath}': {ex.Message}");
            }
        }

        return true;
    }

    /// <summary>One required range from a file on this PC, sent as a download's is.</summary>
    private void FillFrom(string localCopy, CF_CALLBACK_INFO info, string remotePath, long offset, long length, ref long delivered)
    {
        if (length <= 0)
        {
            return;
        }

        using var source = new FileStream(localCopy, FileMode.Open, FileAccess.Read, FileShare.Read);
        source.Position = offset;
        TransferRange(info, source, remotePath, localCopy, offset, length, ref delivered);
    }

    private void TransferRange(
        CF_CALLBACK_INFO info,
        Stream source,
        string remotePath, string localPath,
        long offset,
        long length,
        ref long delivered)
    {
        var clock = Stopwatch.StartNew();
        var executeMs = 0L;
        var chunks = 0;
        var end = offset + length;
        var chunk = new byte[(int)Math.Min(TransferChunkSize, length)];
        var pinned = GCHandle.Alloc(chunk, GCHandleType.Pinned);

        // Progress shown by Windows (on the item, in its copy dialog and in
        // the "Automatic file downloads" notification), and what keeps a long
        // download from hitting the platform's 60 s callback timeout. As
        // Nextcloud reports it (cfApiSendTransferInfo): of the whole file,
        // how far into it the download is, not of this one request, so a
        // program that reads a big file a piece at a time shows the file's
        // progress. It goes to the session that shows the notification: the
        // requesting program's, or ours when that is a service's (session 0,
        // as Windows Installer reads a package).
        var fileTotal = Math.Max(info.FileSize, end);
        var requestKey = RequestKeyOf(info);
        var session = SessionToShow(info);
        var progressReported = 0L;
        var lastReportMs = 0L;
        var progressFailureLogged = false;
        var reportV1 = false;
        void ReportProgress(long received)
        {
            var completed = offset + received;
            DownloadProgress?.Invoke(localPath, completed, fileTotal, received - progressReported);
            progressReported = received;
            var hr = reportV1
                ? CfApi.CfReportProviderProgress(info.ConnectionKey, info.TransferKey, fileTotal, completed)
                : CfApi.CfReportProviderProgress2(info.ConnectionKey, info.TransferKey, requestKey, fileTotal, completed, session);
            if (!CfApi.Succeeded(hr) && !reportV1)
            {
                // A platform without the session-aimed report.
                reportV1 = true;
                hr = CfApi.CfReportProviderProgress(info.ConnectionKey, info.TransferKey, fileTotal, completed);
            }

            if (CfApi.Succeeded(hr))
            {
                Interlocked.Increment(ref _progressReports);
                return;
            }

            // Logged once for this download and never fatal: some platforms
            // do not support it, and the bytes still arrive.
            if (!progressFailureLogged)
            {
                progressFailureLogged = true;
                _log?.Invoke($"  progress report for '{remotePath}' failed: {HResult.Describe(hr)}; the download continues.");
            }
        }

        try
        {
            ReportProgress(0);
            var position = offset;
            while (position < end)
            {
                // Chunks end on multiples of TransferChunkSize, so each one
                // after the first starts aligned whatever offset Windows asked for.
                var chunkEnd = Math.Min(end, (position / TransferChunkSize + 1) * TransferChunkSize);
                var size = (int)(chunkEnd - position);

                var filled = 0;
                while (filled < size)
                {
                    var read = source.Read(chunk, filled, size - filled);
                    if (read <= 0)
                    {
                        break;
                    }

                    filled += read;

                    // As bytes arrive, not only once a chunk is handed over:
                    // on a slow link one 4 MB chunk can take longer to arrive
                    // than the 60 s callback timeout, and Windows tracks the
                    // handed-over chunks itself.
                    var received = position - offset + filled;
                    if (received - progressReported >= ProgressReportBytes ||
                        clock.ElapsedMilliseconds - lastReportMs >= ProgressReportInterval.TotalMilliseconds)
                    {
                        ReportProgress(received);
                        lastReportMs = clock.ElapsedMilliseconds;
                    }
                }

                if (filled != size)
                {
                    throw new IOException(
                        $"Short read for '{remotePath}' range {offset}+{length}: " +
                        $"got {position - offset + filled} bytes.");
                }

                var executeStart = clock.ElapsedMilliseconds;
                ExecuteTransfer(info, pinned.AddrOfPinnedObject(), position, size, StatusSuccess);
                executeMs += clock.ElapsedMilliseconds - executeStart;
                delivered += size;
                chunks++;
                position = chunkEnd;
            }

            // No report after the loop: the last transfer completes the
            // request, and Windows refuses a report on a completed one
            // (0x8007018E). Bytes are reported as they arrive, before each
            // transfer, and Windows tracks the transfers itself.

            _log?.Invoke(
                $"  transferred {length} bytes at {offset} in {clock.ElapsedMilliseconds} ms " +
                $"({chunks} chunk(s), CfExecute {executeMs} ms).");
        }
        finally
        {
            pinned.Free();
        }
    }

    /// <summary>
    /// Fails the undelivered part of a required range. It must name those
    /// bytes: a zero-length failure is rejected (0x8007017C) and the reading
    /// program then waits for the platform timeout (pinned by
    /// <c>CfExecuteContractTest</c>).
    /// </summary>
    private static void CompleteWithFailure(CF_CALLBACK_INFO info, long offset, long length)
    {
        ExecuteTransfer(info, IntPtr.Zero, offset, length, StatusUnsuccessful);
    }

    private static void ExecuteTransfer(CF_CALLBACK_INFO info, IntPtr buffer, long offset, long length, int status)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            CorrelationVector = IntPtr.Zero,
        };

        var opParams = new CF_OPERATION_PARAMETERS
        {
            // Verified against the OS by CfExecuteContractTest: ParamSize is
            // offsetof(TransferData) + sizeof(TransferData) = 40, NOT
            // sizeof(CF_OPERATION_PARAMETERS) (48). Using 48 fails with
            // ERROR_CLOUD_FILE_INVALID_REQUEST, as does a 32-byte
            // CF_OPERATION_INFO.
            ParamSize = 8 + (uint)Marshal.SizeOf<CF_OPERATION_TRANSFER_DATA>(),
            TransferData = new CF_OPERATION_TRANSFER_DATA
            {
                Flags = CF_OPERATION_TRANSFER_DATA_FLAGS.CF_OPERATION_TRANSFER_DATA_FLAG_NONE,
                CompletionStatus = status,
                Buffer = buffer,
                Offset = offset,
                Length = length,
            },
        };

        var hr = CfApi.CfExecute(ref opInfo, ref opParams);
        if (!CfApi.Succeeded(hr))
        {
            throw new InvalidOperationException(
                $"CfExecute(TRANSFER_DATA) failed with {HResult.Describe(hr)} " +
                $"(structSize={opInfo.StructSize}, paramSize={opParams.ParamSize}, " +
                $"connectionKey=0x{opInfo.ConnectionKey.Internal:X}, transferKey=0x{opInfo.TransferKey:X}, " +
                $"offset={offset}, length={length}, buffer=0x{buffer.ToInt64():X}).");
        }
    }

    /// <summary>
    /// Answers the first enumeration of a directory (or a name lookup in it,
    /// such as creating a new file) with a live remote listing. The answer
    /// marks the directory fully populated, and it stays so, as Nextcloud's
    /// and OneDrive's folders do: Windows lists it from disk from then on and
    /// shows it as available rather than online-only, and the background sync
    /// (see <see cref="SyncScheduler"/>) keeps it up to date with the server.
    /// The platform also needs a populated directory before it lets a new
    /// name be created there: left "partially populated", it re-issues the
    /// create after every answer until it gives up with
    /// ERROR_CANT_RESOLVE_FILENAME.
    /// </summary>
    private void OnFetchPlaceholders(IntPtr callbackInfoPtr, IntPtr callbackParametersPtr)
    {
        // Nothing may escape a native callback boundary, and the callback must
        // always be completed: an unanswered request blocks the shell for the
        // 60 s cfapi timeout.
        CF_CALLBACK_INFO info = default;
        try
        {
            info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(callbackInfoPtr);
            var normalized = Marshal.PtrToStringUni(info.NormalizedPath) ?? string.Empty;
            var directory = ResolveDirectory(info);

            if (directory is null || _listDirectory is null)
            {
                _log?.Invoke($"FETCH_PLACEHOLDERS for unknown directory '{normalized}'; completing with failure.");
                TransferPlaceholders(info, [], StatusUnsuccessful, populated: false);
                return;
            }

            // Who asked, and for which names ("*" for a listing, a single name
            // for a lookup).
            var pattern = Marshal.PtrToStringUni(
                Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(callbackParametersPtr).FetchPlaceholdersPattern);
            var requester = $"{RequesterOf(info)}, pattern '{pattern}'";

            var clock = Stopwatch.StartNew();
            var localDirectory = normalized.Length == 0 ? _syncRootPath : ToLocalPath(normalized);
            using var request = new FolderRequest(this, localDirectory);
            var (entries, listed, notListed, fromDisk) = ListCoalesced(directory, localDirectory, requester);

            // Offline, or a listing that failed: a folder that was listed
            // before is marked populated again and shows what is already on
            // disk. What it keeps (downloaded files included) stays, and a new
            // file can still be made in it. One that has lost something since
            // shows what is local and stays unlisted, so opening it once the
            // server answers lists it. One with nothing here, never opened,
            // is an error, as on a network drive, whatever kept it from being
            // listed: shown empty, a program that moves it to another disk
            // makes an empty copy and deletes this one, and with it all that
            // is in it on the server.
            var populated = listed || fromDisk || IsListedRecently(directory);
            if (!populated && !HoldsAnything(localDirectory))
            {
                TransferPlaceholders(info, [], MayListNow ? StatusNetworkUnavailable : StatusNotRunning, populated: false);
                return;
            }

            TransferPlaceholders(info, entries, StatusSuccess, populated);
            // Only a slow one: Windows asks again at once for a folder left
            // unlisted, so quick ones come by the hundred.
            if (notListed is not null && clock.Elapsed >= SlowAnswer)
            {
                _log?.Invoke(
                    $"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_PLACEHOLDERS '{directory}' for {requester}: not listed ({notListed}), " +
                    $"answered in {clock.ElapsedMilliseconds} ms{(populated ? "" : ", still to be listed")}.");
            }

            if (listed)
            {
                _log?.Invoke(
                    $"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_PLACEHOLDERS '{directory}' for {requester} -> " +
                    $"{entries.Count} new in {clock.ElapsedMilliseconds} ms" +
                    (entries.Count > 0 ? $": {string.Join(", ", entries.Select(e => e.RelativeName))}" : "."));
                DirectoryListed?.Invoke(directory);
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"FETCH_PLACEHOLDERS failed: {ex.Message}");
            if (_connected) // else it only came too late
            {
                _problem?.Invoke($"Listing a folder for Windows failed: {ex.Message}");
            }

            try
            {
                TransferPlaceholders(info, [], StatusUnsuccessful, populated: false);
            }
            catch
            {
                // ignored: never throw across the native boundary
            }
        }
    }

    /// <summary>
    /// At most one remote listing per directory per reuse window. Callbacks
    /// inside the window return nothing new: whatever the last listing found
    /// was already transferred. A listing that fails also returns nothing, so
    /// the shell shows the local entries, or an error if there are none and
    /// the folder was never listed; if the server could not be reached, the
    /// drive goes offline, and until it answers again every listing shows what
    /// is local at once (see ServerConnection). One still not done after ListingLimit returns
    /// nothing too, and goes on: it fills the folder when it ends, and a
    /// request meanwhile waits for it instead of starting another.
    /// One the lister declines also returns nothing, and leaves the next
    /// request free to list. While no listing may be made yet, a folder with
    /// anything here is not kept waiting for that.
    /// </summary>
    /// <returns>
    /// Also why nothing was listed, when that was not a failure (failures are
    /// logged here), and whether the answer came from what is already on disk.
    /// </returns>
    private (IReadOnlyList<PlaceholderEntry> Entries, bool Listed, string? NotListed, bool FromDisk) ListCoalesced(
        string directory, string localDirectory, string requester)
    {
        if (_server is { IsOnline: false })
        {
            _server.CheckNow();
            return ([], false, "offline", IsWholeOnDisk(directory));
        }

        // Has something here, but was never listed, or not all of that is
        // here any more: opened while the drive starts, Explorer would hang.
        if (!MayListNow && HoldsAnything(localDirectory))
        {
            return ([], false, NotFoundYet, IsWholeOnDisk(directory));
        }

        var gate = _listingGates.GetOrAdd(directory, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            if (_lastListed.TryGetValue(directory, out var at) &&
                _time.GetUtcNow() - at < _listingReuseWindow)
            {
                return ([], false, $"tried {(_time.GetUtcNow() - at).TotalMilliseconds:0} ms ago", false);
            }

            // Gone offline while this one waited for the gate.
            if (_server is { IsOnline: false })
            {
                return ([], false, "offline", IsWholeOnDisk(directory));
            }

            var declined = false;
            try
            {
                var running = _stillListing.TryGetValue(directory, out var joined)
                    ? joined
                    : new RunningListing(StartListing(directory, localDirectory));
                running.Wait();
                var mayList = _mayList?.Invoke() ?? Task.CompletedTask;
                var waited = ListingLimit;
                if (directory.Length > 0) // an empty drive has nothing to look at: its start only waits for the server, as a listing does
                {
                    WaitWithin(mayList, StartLimit);
                    waited = mayList.IsCompleted ? ListingLimit : StartLimit;
                }

                if (waited == ListingLimit)
                {
                    WaitWithin(running.Task, ListingLimit);
                }

                switch (running.StopWaiting())
                {
                    case RunningListing.Outcome.StillGoing:
                        if (joined is null)
                        {
                            _stillListing[directory] = running;
                            _ = FillWhenListedAsync(directory, localDirectory, running);
                        }

                        _log?.Invoke(
                            $"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_PLACEHOLDERS '{directory}' for {requester}: still being listed after " +
                            $"{waited.TotalSeconds:0} s, so Windows gets what is on this PC, or an error if that is nothing; the folder fills in when the listing ends.");
                        return ([], false, null, IsWholeOnDisk(directory));
                    case RunningListing.Outcome.HandedOut:
                        return ([], false, "handed out as it ended", IsWholeOnDisk(directory));
                }

                _stillListing.TryRemove(new KeyValuePair<string, RunningListing>(directory, running));
                var listing = running.Task.GetAwaiter().GetResult();
                if (listing is null)
                {
                    declined = true;
                    return ([], false, "declined", false);
                }

                if (ReferenceEquals(listing, NotNow))
                {
                    return ([], false, NotFoundYet, IsWholeOnDisk(directory));
                }

                _server?.Succeeded();
                _listedOk[directory] = _time.GetUtcNow();
                return (listing.Entries, true, null, false);
            }
            catch (Exception ex)
            {
                var reason = ex.Message;
                _log?.Invoke($"[{DateTimeOffset.Now:HH:mm:ss.fff}] FETCH_PLACEHOLDERS '{directory}' for {requester}: remote listing failed, showing local entries: {reason}");
                ReportFailedListing(directory, ex);

                // Listed before: keep the folder populated with what is on
                // disk instead of letting Windows ask again in a loop.
                return ([], false, null, IsWholeOnDisk(directory));
            }
            finally
            {
                if (!declined)
                {
                    _lastListed[directory] = _time.GetUtcNow();
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A server that cannot be reached puts the drive offline; any other failure is a problem.</summary>
    private void ReportFailedListing(string directory, Exception ex)
    {
        if (ServerConnection.IsUnreachable(ex))
        {
            _server?.Failed(ex.Message);
        }
        else
        {
            // Listed before, it is looked at again by itself. One that was
            // not shows an error where it was opened.
            if (IsWholeOnDisk(directory))
            {
                _openProblems?.NotListed(directory, $"The folder could not be listed, so it shows only what is on this PC. {ProblemText.Reason(ex.Message)}");
            }

            _problem?.Invoke($"Listing '{directory}' from the server failed, so it shows only what is on this PC: {ex.Message}");
        }
    }

    /// <summary>In place of a listing that may not be made now.</summary>
    private static readonly DirectoryListing NotNow = new([]);

    private const string NotFoundYet = "the changes made while OpenCfDrive was not running are not found yet";

    /// <summary>Listings may be made.</summary>
    private bool MayListNow => _mayList is null || _mayList() is { IsCompletedSuccessfully: true, Result: true };

    private static bool HoldsAnything(string localDirectory) => Directory.EnumerateFileSystemEntries(localDirectory).Any();

    /// <summary>
    /// Starts the lister on a folder Windows asked for, once listings may be
    /// made. It may take up to <see cref="BackgroundListingLimit"/>; a slow
    /// one has the server checked (<see cref="ServerConnection.RunAsync{T}"/>).
    /// </summary>
    private async Task<DirectoryListing?> StartListing(string directory, string localDirectory)
    {
        if (_mayList?.Invoke() is { } mayList)
        {
            if (!mayList.IsCompleted)
            {
                _log?.Invoke($"[{DateTimeOffset.Now:HH:mm:ss.fff}] Listing '{directory}' waits until the changes made while OpenCfDrive was not running are found.");
            }

            if (!await mayList.ConfigureAwait(false))
            {
                return NotNow;
            }
        }

        Task<DirectoryListing?> List(CancellationToken cancellationToken) =>
            _listDirectory!(directory, localDirectory, cancellationToken);

        return await (_server is { } server
            ? server.RunAsync(List, BackgroundListingLimit, $"the listing of '{directory}'")
            : ListWithoutServerCheckAsync()).ConfigureAwait(false);

        async Task<DirectoryListing?> ListWithoutServerCheckAsync()
        {
            using var limit = new CancellationTokenSource(BackgroundListingLimit, _time);
            return await List(limit.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Waits up to <paramref name="wait"/> for <paramref name="task"/> to end, however it ends.</summary>
    private void WaitWithin(Task task, TimeSpan wait)
    {
        try
        {
            task.WaitAsync(wait, _time).GetAwaiter().GetResult();
        }
        catch
        {
            // Not ended in time, or how it ended: read by whoever hands it out.
        }
    }

    /// <summary>
    /// A listing Windows stopped waiting for: once it ends, what it found is
    /// handed out as placeholders, as the background sync hands out what the
    /// server adds, and the folder is marked fully populated, so it opens with
    /// them from disk. Unless a request from Windows waits for the same
    /// listing then: that request hands it out, as any listing.
    /// </summary>
    private async Task FillWhenListedAsync(string directory, string localDirectory, RunningListing running)
    {
        DirectoryListing? listing = null;
        Exception? failure = null;
        try
        {
            listing = await running.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        _stillListing.TryRemove(new KeyValuePair<string, RunningListing>(directory, running));
        if (!running.TakeIfNobodyWaits() || !_connected)
        {
            return;
        }

        try
        {
            if (failure is not null)
            {
                _log?.Invoke($"[{DateTimeOffset.Now:HH:mm:ss.fff}] Listing '{directory}' failed after Windows stopped waiting for it: {failure.Message}");
                ReportFailedListing(directory, failure);
                return;
            }

            if (listing is null || ReferenceEquals(listing, NotNow) || !Directory.Exists(localDirectory))
            {
                return;
            }

            _server?.Succeeded();
            _listedOk[directory] = _time.GetUtcNow();
            var created = _placeholders.CreatePlaceholders(
                localDirectory,
                listing.Entries
                    .Select(entry => new RcloneItemMetadata(entry.FileIdentity, entry.RelativeName, entry.Size, entry.ModifiedUtc, entry.IsDirectory))
                    .ToList());
            var populated = _placeholders.DisableOnDemandPopulation(localDirectory);

            // A window open on the folder still shows it empty: Explorer is
            // not told of placeholders made this way.
            if (created.Created > 0)
            {
                _folderChanged(localDirectory);
            }

            foreach (var (path, why) in created.NotCreated)
            {
                _openProblems?.NotTaken(path, $"It is on the server, but could not be shown here. {why}");
            }

            _log?.Invoke(
                $"[{DateTimeOffset.Now:HH:mm:ss.fff}] Listing '{directory}' ended after Windows stopped waiting for it -> " +
                $"{listing.Entries.Count} new, handed out as placeholders" +
                (created.Failed > 0 ? $" ({created.Failed} could not be: {string.Join("; ", created.Errors)})" : "") +
                (populated ? "." : "; the folder could not be marked fully populated."));
            DirectoryListed?.Invoke(directory);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Handing out the listing of '{directory}' failed: {ex.Message}");
            if (IsWholeOnDisk(directory)) // as in ReportFailedListing
            {
                _openProblems?.NotListed(directory, $"The folder could not be filled, so it shows only what is on this PC. {ProblemText.Reason(ex.Message)}");
            }

            _problem?.Invoke($"Handing out the listing of '{directory}' failed, so it shows only what is on this PC: {ex.Message}");
        }
    }

    /// <summary>
    /// A folder's listing under way, whose end is handed out once: by a
    /// request from Windows waiting for it, or, with none waiting, by
    /// <see cref="FillWhenListedAsync"/>.
    /// </summary>
    private sealed class RunningListing(Task<DirectoryListing?> task)
    {
        private readonly object _gate = new();
        private int _waiting;
        private bool _taken;

        public enum Outcome
        {
            /// <summary>Ended, and this request hands it out.</summary>
            Mine,

            /// <summary>Not ended yet.</summary>
            StillGoing,

            /// <summary>Ended, and handed out already.</summary>
            HandedOut,
        }

        public Task<DirectoryListing?> Task => task;

        /// <summary>A request from Windows starts waiting for it.</summary>
        public void Wait()
        {
            lock (_gate)
            {
                _waiting++;
            }
        }

        /// <summary>That request stops waiting.</summary>
        public Outcome StopWaiting()
        {
            lock (_gate)
            {
                _waiting--;
                if (!task.IsCompleted)
                {
                    return Outcome.StillGoing;
                }

                if (_taken)
                {
                    return Outcome.HandedOut;
                }

                _taken = true;
                return Outcome.Mine;
            }
        }

        /// <summary>Once it ended: true when no request waits for it, and none took it.</summary>
        public bool TakeIfNobodyWaits()
        {
            lock (_gate)
            {
                if (_taken || _waiting > 0)
                {
                    return false;
                }

                _taken = true;
                return true;
            }
        }
    }

    /// <summary>
    /// Whether this folder was listed from the server before, by this process
    /// or an earlier one: marked so in the store (empty folders included), or,
    /// for a store from before that mark, by the rows its listing wrote. Its
    /// files stay on disk and are what a failed listing answers with. Not where
    /// one of them is not there (registering the drive anew removes what is
    /// online-only): taken for listed, the folder would look empty to every
    /// program until the background sync's turn for it, and deleting it then
    /// would delete on the server what nobody saw.
    /// </summary>
    private bool IsWholeOnDisk(string directory)
    {
        var children = _store.GetChildren(directory);
        return (children.Count > 0 || _listedOk.ContainsKey(directory) || (directory.Length > 0 && _store.WasListed(directory))) &&
               children.All(row => CloudPlaceholderService.AttributesOf(row.LocalPath) is not null);
    }

    /// <summary>
    /// The folder is made now: what was listed under its name was another one,
    /// gone since. Taken for this one's listing, it would be shown empty.
    /// </summary>
    public void ForgetListing(string directory)
    {
        _lastListed.TryRemove(directory, out _);
        _listedOk.TryRemove(directory, out _);
    }

    /// <summary>
    /// Whether the directory's last listing succeeded within the reuse window:
    /// a request that waited for it is answered from it, so the directory
    /// stays marked fully populated.
    /// </summary>
    private bool IsListedRecently(string directory) =>
        _listedOk.TryGetValue(directory, out var at) && _time.GetUtcNow() - at < _listingReuseWindow;

    /// <summary>The program whose I/O raised a callback, as "name (pid)".</summary>
    /// <summary>The file a failed callback was for, as it is on disk now, read without opening it.</summary>
    private string DescribeFile(CF_CALLBACK_INFO info)
    {
        try
        {
            var normalized = Marshal.PtrToStringUni(info.NormalizedPath);
            if (string.IsNullOrEmpty(normalized))
            {
                return "no path";
            }

            var localPath = ToLocalPath(normalized);
            if (!File.Exists(localPath))
            {
                return $"'{localPath}' is not on disk";
            }

            var state = _placeholders.QueryState(localPath);
            return $"file id {info.FileId}, on disk id {state.FileId}, placeholder={state.IsPlaceholder}, " +
                   $"in sync={state.InSync}, partial={state.Partial}, attributes=0x{(int)File.GetAttributes(localPath):X}";
        }
        catch (Exception ex)
        {
            return $"state unknown: {ex.Message}";
        }
    }

    private static string RequesterOf(CF_CALLBACK_INFO info)
    {
        if (info.ProcessInfo == IntPtr.Zero)
        {
            return "an unknown program";
        }

        var process = Marshal.PtrToStructure<CF_PROCESS_INFO>(info.ProcessInfo);
        var image = process.ImagePath == IntPtr.Zero ? null : Marshal.PtrToStringUni(process.ImagePath);
        var session = SessionOf(process) is { } id ? $", session {id}" : "";
        return $"{(string.IsNullOrEmpty(image) ? "pid" : Path.GetFileName(image))} ({process.ProcessId}{session})";
    }

    private static readonly int RequestKeyEnd = (int)Marshal.OffsetOf<CF_CALLBACK_INFO>(nameof(CF_CALLBACK_INFO.RequestKey)) + sizeof(long);
    private static readonly int SessionIdEnd = (int)Marshal.OffsetOf<CF_PROCESS_INFO>(nameof(CF_PROCESS_INFO.SessionId)) + sizeof(uint);
    private static readonly uint OwnSession = (uint)Process.GetCurrentProcess().SessionId;

    /// <summary>The request a callback serves, where the platform's structure carries it (else the default, 0).</summary>
    private static long RequestKeyOf(CF_CALLBACK_INFO info) => info.StructSize >= RequestKeyEnd ? info.RequestKey : 0;

    private static uint? SessionOf(CF_PROCESS_INFO process) => process.StructSize >= SessionIdEnd ? process.SessionId : null;

    /// <summary>
    /// The session whose UI shows a download's progress: the requesting
    /// program's, or this process's (the user's) when the program runs in
    /// session 0, where services run and nothing is shown.
    /// </summary>
    private static uint SessionToShow(CF_CALLBACK_INFO info)
    {
        if (info.ProcessInfo != IntPtr.Zero &&
            SessionOf(Marshal.PtrToStructure<CF_PROCESS_INFO>(info.ProcessInfo)) is { } session and not 0)
        {
            return session;
        }

        return OwnSession;
    }

    /// <summary>Sync-root-relative directory ('/' separated, empty for the root).</summary>
    private static string? ResolveDirectory(CF_CALLBACK_INFO info)
    {
        if (info.FileId != 0 && info.FileId == info.SyncRootFileId)
        {
            return string.Empty;
        }

        // Directory placeholders carry their remote path with a trailing '/'.
        if (info.FileIdentity != IntPtr.Zero && info.FileIdentityLength > 0)
        {
            var identity = Marshal.PtrToStringUTF8(info.FileIdentity, (int)info.FileIdentityLength);
            if (!string.IsNullOrEmpty(identity) && identity.EndsWith('/'))
            {
                return identity.TrimEnd('/');
            }
        }

        return null;
    }

    /// <param name="populated">Marks the directory fully populated (see OnFetchPlaceholders).</param>
    private void TransferPlaceholders(CF_CALLBACK_INFO info, IReadOnlyList<PlaceholderEntry> entries, int status, bool populated)
    {
        const int HRESULT_ALREADY_EXISTS = unchecked((int)0x800700B7);

        var stride = Marshal.SizeOf<CF_PLACEHOLDER_CREATE_INFO>();
        var array = entries.Count == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(stride * entries.Count);
        var identities = new List<IntPtr>(entries.Count);
        var marshalled = 0;

        try
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var identity = CloudPlaceholderService.BuildFileIdentity(entries[i].FileIdentity);
                var identityPtr = Marshal.AllocHGlobal(identity.Length == 0 ? 1 : identity.Length);
                Marshal.Copy(identity, 0, identityPtr, identity.Length);
                identities.Add(identityPtr);

                var createInfo = CloudPlaceholderService.BuildCreateInfo(entries[i], identityPtr, (uint)identity.Length);
                Marshal.StructureToPtr(createInfo, array + (i * stride), fDeleteOld: false);
                marshalled++;
            }

            var opInfo = new CF_OPERATION_INFO
            {
                StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
                Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS,
                ConnectionKey = info.ConnectionKey,
                TransferKey = info.TransferKey,
                CorrelationVector = IntPtr.Zero,
            };

            // One entry per call, as CloudPlaceholderService.CreatePlaceholders
            // creates them: several in one call can leave some unreadable.
            // Every call gives the answer's total; the last one carries its
            // flags, and answers the program that asked. An answer with
            // nothing is one call with no entry.
            var calls = Math.Max(1, entries.Count);
            for (var call = 0; call < calls; call++)
            {
                var last = call == calls - 1;
                var opParams = new CF_OPERATION_PARAMETERS_PLACEHOLDERS
                {
                    // Same framing rule as TRANSFER_DATA: offsetof(member) + sizeof(member).
                    ParamSize = 8 + (uint)Marshal.SizeOf<CF_OPERATION_TRANSFER_PLACEHOLDERS>(),
                    TransferPlaceholders = new CF_OPERATION_TRANSFER_PLACEHOLDERS
                    {
                        // A listed directory is marked fully populated for good
                        // (see OnFetchPlaceholders).
                        Flags = last && populated && status == StatusSuccess
                            ? CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
                            : CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE,
                        CompletionStatus = status,
                        PlaceholderTotalCount = entries.Count,
                        PlaceholderArray = entries.Count == 0 ? IntPtr.Zero : array + (call * stride),
                        PlaceholderCount = entries.Count == 0 ? 0u : 1u,
                    },
                };

                var hr = CfApi.CfExecute(ref opInfo, ref opParams);

                // As with CfCreatePlaceholders, ERROR_ALREADY_EXISTS only
                // means the entry was already on disk.
                if (!CfApi.Succeeded(hr) && hr != HRESULT_ALREADY_EXISTS)
                {
                    throw new InvalidOperationException(
                        $"CfExecute(TRANSFER_PLACEHOLDERS) failed with {HResult.Describe(hr)} " +
                        $"(entry {call + 1} of {entries.Count}).");
                }

                if (entries.Count == 0)
                {
                    continue;
                }

                var result = Marshal.PtrToStructure<CF_PLACEHOLDER_CREATE_INFO>(array + (call * stride)).Result;
                if (!CfApi.Succeeded(result) && result != HRESULT_ALREADY_EXISTS)
                {
                    _log?.Invoke($"  placeholder error: {entries[call].RelativeName}: {HResult.Describe(result)}");
                    _openProblems?.NotTaken(entries[call].FileIdentity, $"It is on the server, but could not be shown here. {HResult.Describe(result)}.");
                    _problem?.Invoke($"'{entries[call].RelativeName}' on the server could not be shown in the drive: {HResult.Describe(result)}");
                }
            }
        }
        finally
        {
            for (var i = 0; i < marshalled; i++)
            {
                Marshal.DestroyStructure<CF_PLACEHOLDER_CREATE_INFO>(array + (i * stride));
            }

            if (array != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(array);
            }

            foreach (var ptr in identities)
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
    }

    /// <summary>
    /// True while a download of the file at this full local path is under
    /// way, however long it takes: a change to it waits until the download
    /// ends (<see cref="DownloadEnded"/>). What the download writes is no
    /// edit either way: it leaves the file in sync, which is what tells an
    /// edit.
    /// </summary>
    public bool IsHydrating(string localPath) =>
        _hydratingPaths.TryGetValue(localPath, out var active) && active > 0;

    /// <summary>One download of the file has ended, sent or failed.</summary>
    private void EndDownload(string guardKey)
    {
        ReadEnding?.Invoke(guardKey);
        CountDown(_hydratingPaths, guardKey);
        DownloadEnded?.Invoke(guardKey);
    }

    private static void CountDown(ConcurrentDictionary<string, int> counts, string path)
    {
        while (counts.TryGetValue(path, out var active))
        {
            var done = active <= 1
                ? counts.TryRemove(new KeyValuePair<string, int>(path, active))
                : counts.TryUpdate(path, active - 1, active);
            if (done)
            {
                break;
            }
        }
    }

    /// <summary>Windows' request for a folder's content, from here until it was answered.</summary>
    private sealed class FolderRequest : IDisposable
    {
        private readonly SyncRootConnection _connection;
        private readonly string _localDirectory;

        public FolderRequest(SyncRootConnection connection, string localDirectory)
        {
            (_connection, _localDirectory) = (connection, localDirectory);
            connection._requestedFolders.AddOrUpdate(localDirectory, 1, (_, active) => active + 1);
        }

        public void Dispose()
        {
            _connection.ReadEnding?.Invoke(_localDirectory);
            CountDown(_connection._requestedFolders, _localDirectory);
        }
    }

    /// <summary>A download is under way of the item or of anything below it, or Windows waits for the content of such a folder.</summary>
    public bool IsBeingRead(string localPath) =>
        _hydratingPaths.Keys.Concat(_requestedFolders.Keys).Any(path => LocalChanges.IsAtOrUnder(path, localPath));

    /// <summary>The item's server path, which is what its identity blob holds; null for an item without one.</summary>
    private static string? ResolveRemotePath(CF_CALLBACK_INFO info)
    {
        if (info.FileIdentity != IntPtr.Zero && info.FileIdentityLength > 0)
        {
            var identity = Marshal.PtrToStringUTF8(info.FileIdentity, (int)info.FileIdentityLength);
            if (!string.IsNullOrEmpty(identity))
            {
                return identity;
            }
        }

        return null;
    }

    /// <summary>
    /// NOTIFY_DELETE and NOTIFY_RENAME arrive *before* the operation, and the
    /// platform holds the delete/rename until the provider acknowledges it
    /// (ACK_DELETE / ACK_RENAME). Without the acknowledgement the user's
    /// delete or rename simply hangs. Both are allowed, but for a moment at
    /// the start (<see cref="MayMove"/>); the server is told by the next sync
    /// run.
    /// </summary>
    /// <returns>False when Windows had taken the request back (<see cref="RequestCanceled"/>).</returns>
    private static bool Acknowledge(CF_CALLBACK_INFO info, CF_OPERATION_TYPE type, int status)
    {
        var opInfo = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = type,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            CorrelationVector = IntPtr.Zero,
        };

        var opParams = new CF_OPERATION_PARAMETERS_ACK
        {
            // offsetof(member) + sizeof(member) = 8 + 8.
            ParamSize = 16,
            Flags = 0,
            CompletionStatus = status,
        };

        var hr = CfApi.CfExecute(ref opInfo, ref opParams);
        if (hr == RequestCanceled)
        {
            return false;
        }

        if (!CfApi.Succeeded(hr))
        {
            throw new InvalidOperationException($"CfExecute({type}) failed with {HResult.Describe(hr)}.");
        }

        return true;
    }

    /// <summary>
    /// ERROR_CLOUD_FILE_REQUEST_CANCELED: the request was over before its
    /// answer came, because the program that asked ended or no longer waits.
    /// Seen while Explorer deleted a folder of many files.
    /// </summary>
    private const int RequestCanceled = unchecked((int)0x8007018E);

    /// <summary>
    /// Whether an item may be renamed, moved or deleted, once that was waited
    /// for a moment. The program is told what it is told of a folder that
    /// cannot be opened yet. Waited for in vain, it is not waited for again:
    /// Windows asks four times to delete one file.
    /// </summary>
    private bool MayMove(string localPath, string? newLocalPath, bool isDirectory)
    {
        if (_mayMove is null || _mayMove(localPath, newLocalPath, isDirectory))
        {
            return true;
        }

        if (!_movesRefused)
        {
            _log?.Invoke($"A rename or delete waits: {NotFoundYet}.");
            WaitWithin(_mayList?.Invoke() ?? Task.CompletedTask, StartLimit);
        }

        var may = _mayMove(localPath, newLocalPath, isDirectory);
        _movesRefused = !may;
        return may;
    }

    private volatile bool _movesRefused;

    /// <summary>Full local path for a volume-relative path from a callback.</summary>
    private string ToLocalPath(string normalized)
    {
        if (normalized.Length == 0 || normalized.StartsWith(@"\\", StringComparison.Ordinal) || Path.IsPathFullyQualified(normalized))
        {
            return normalized;
        }

        var volume = Path.GetPathRoot(_syncRootPath)?.TrimEnd(Path.DirectorySeparatorChar) ?? string.Empty;
        return volume + normalized;
    }

    /// <summary>
    /// A delete, recorded for the next sync run before the acknowledgement
    /// lets it happen: from then until it reaches the server, listings leave
    /// the item alone. Whether it really went (a delete may be part of
    /// replacing the file, or fail) is the run's to read from the drive.
    /// </summary>
    private void OnNotifyDelete(IntPtr callbackInfoPtr, IntPtr callbackParametersPtr)
    {
        CF_CALLBACK_INFO info = default;
        var status = StatusSuccess;
        try
        {
            info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(callbackInfoPtr);
            var parameters = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(callbackParametersPtr);
            var normalized = Marshal.PtrToStringUni(info.NormalizedPath) ?? string.Empty;
            if ((parameters.DeleteFlags & CF_CALLBACK_DELETE_FLAGS.CF_CALLBACK_DELETE_FLAG_IS_UNDELETE) != 0)
            {
                _log?.Invoke($"NOTIFY_DELETE (undelete ignored) '{normalized}'");
                return;
            }

            var isDirectory = (parameters.DeleteFlags & CF_CALLBACK_DELETE_FLAGS.CF_CALLBACK_DELETE_FLAG_IS_DIRECTORY) != 0;
            var remotePath = ResolveRemotePath(info);
            if (remotePath is null)
            {
                _log?.Invoke($"NOTIFY_DELETE outside the sync root '{normalized}'; nothing to propagate.");
                return;
            }

            if (!MayMove(ToLocalPath(normalized), null, isDirectory))
            {
                _log?.Invoke($"NOTIFY_DELETE '{normalized}' refused: {NotFoundYet}.");
                status = StatusNotRunning;
                return;
            }

            _log?.Invoke($"NOTIFY_DELETE '{remotePath}' -> sent to the server with the next sync run.");
            _localDelete?.Invoke(ToLocalPath(normalized), remotePath, info.FileId, isDirectory);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"NOTIFY_DELETE handler failed: {ex.Message}");
            _givenUp?.Invoke($"A delete in the drive could not be handled: {ex.Message}");
        }
        finally
        {
            AcknowledgeAlways(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE, status);
        }
    }

    /// <summary>
    /// A rename or move, recorded for the next sync run before the
    /// acknowledgement lets it happen, with the item's state from before it.
    /// A move out of the drive (the Recycle Bin, another folder) is a delete
    /// for the server, not a move to some outside path; Windows downloads the
    /// item's data to take along first, which the run waits for. Into another
    /// drive, or another client's, is out of this one too, though Windows says
    /// "in scope" of any sync root.
    /// </summary>
    private void OnNotifyRename(IntPtr callbackInfoPtr, IntPtr callbackParametersPtr)
    {
        CF_CALLBACK_INFO info = default;
        var status = StatusSuccess;
        try
        {
            info = Marshal.PtrToStructure<CF_CALLBACK_INFO>(callbackInfoPtr);
            var parameters = Marshal.PtrToStructure<CF_CALLBACK_PARAMETERS>(callbackParametersPtr);
            var sourceLocal = Marshal.PtrToStringUni(info.NormalizedPath) ?? string.Empty;
            var sourceFull = ToLocalPath(sourceLocal);
            var targetLocal = parameters.RenameTargetPath == IntPtr.Zero
                ? string.Empty
                : ToLocalPath(Marshal.PtrToStringUni(parameters.RenameTargetPath) ?? string.Empty);

            var isDirectory = (parameters.RenameFlags & CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_IS_DIRECTORY) != 0;
            var remotePath = ResolveRemotePath(info);
            if (remotePath is null)
            {
                _log?.Invoke($"NOTIFY_RENAME from outside the sync root '{sourceLocal}'; nothing to propagate.");
                return;
            }

            var movedOut = (parameters.RenameFlags & CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_TARGET_IN_SCOPE) == 0 ||
                           !LocalChanges.IsUnder(targetLocal, _syncRootPath);
            if (!MayMove(sourceFull, movedOut ? null : targetLocal, isDirectory))
            {
                _log?.Invoke($"NOTIFY_RENAME '{sourceLocal}' -> '{targetLocal}' refused: {NotFoundYet}.");
                status = StatusNotRunning;
                return;
            }

            if (movedOut)
            {
                _log?.Invoke($"NOTIFY_RENAME '{remotePath}' moved out of the sync root -> deleted on the server with the next sync run.");
                _localDelete?.Invoke(sourceFull, remotePath, info.FileId, isDirectory);
                return;
            }

            _log?.Invoke($"NOTIFY_RENAME '{remotePath}' -> '{targetLocal}'.");
            _localRename?.Invoke(sourceFull, targetLocal, remotePath, SnapshotRenameSource(sourceFull), info.FileId);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"NOTIFY_RENAME handler failed: {ex.Message}");
            _givenUp?.Invoke($"A rename in the drive could not be handled: {ex.Message}");
        }
        finally
        {
            AcknowledgeAlways(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME, status);
        }
    }

    /// <summary>
    /// Unacknowledged, the user's delete or rename would hang. One that Windows
    /// took back waits for no answer: nothing failed, so it is only logged.
    /// </summary>
    private void AcknowledgeAlways(CF_CALLBACK_INFO info, CF_OPERATION_TYPE type, int status)
    {
        try
        {
            if (!Acknowledge(info, type, status))
            {
                _log?.Invoke(
                    $"{type} for '{Marshal.PtrToStringUni(info.NormalizedPath)}' not needed: " +
                    $"Windows had taken the request back ({HResult.Describe(RequestCanceled)}).");
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke($"{type} failed: {ex.Message}");
            _problem?.Invoke($"Windows could not be answered ({type}): {ex.Message}");
        }
    }

    /// <summary>Metadata only: reading it never downloads the item.</summary>
    private RenameSource? SnapshotRenameSource(string localPath)
    {
        try
        {
            var state = _placeholders.QueryState(localPath);
            if (!state.IsPlaceholder)
            {
                return null;
            }

            return new RenameSource(
                state.InSync,
                File.GetLastWriteTimeUtc(localPath),
                File.Exists(localPath) ? new FileInfo(localPath).Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Disconnect()
    {
        if (!_connected)
        {
            return;
        }

        _connected = false;
        CfApi.CfDisconnectSyncRoot(_connectionKey);
        _connectionKey = default;
    }

    public void Dispose() => Disconnect();
}
