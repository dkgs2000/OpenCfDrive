using System.Collections.Concurrent;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Interop;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

public sealed record SyncRootStatus(
    bool CloudFilesSupported,
    string CapabilityReason,
    bool Registered,
    bool Connected);

/// <summary>
/// End-to-end orchestrator: registers the sync root, connects cfapi callbacks,
/// populates placeholders from rclone and uploads local edits back.
/// When the Cloud Files API is unavailable nothing is synced.
/// </summary>
public sealed class CloudSyncEngine : IAsyncDisposable, ILocalSide
{
    private readonly string _syncRootPath;
    private readonly string? _driveName;
    private readonly string _remote;
    private readonly RcloneEndpoint _rclone;
    private readonly SqliteMetadataStore _store;
    private readonly Action<string>? _log;

    private readonly SyncRootRegistrar _registrar = new();
    private readonly CloudPlaceholderService _placeholders = new();
    private readonly ItemStates _itemStates;
    private readonly UnsettledConflicts _conflicts = new();
    private readonly Action<string> _folderChanged;
    private readonly Action<string> _itemChanged;

    private RcloneRcClient? _rc;
    private RcloneServeClient? _serve;
    private SyncRootConnection? _connection;
    private FileSystemWatcher? _watcher;

    private readonly Guid _syncRootId = new("6f2a1f1e-6a4b-4f5b-9c2a-0d5d5c1b9e10");
    private static readonly Guid ProviderId = new("d022a580-8ff9-4d6f-9d87-2c0951d08246");

    private readonly HashSet<string> _stateFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When each folder the background sync keeps current is next listed: one
    /// whose listing keeps coming back the same is asked less and less often
    /// (see <see cref="FolderPollSchedule"/>).
    /// </summary>
    private readonly FolderPollSchedule _pollSchedule =
        new(SyncScheduler.ConfiguredInterval(), FolderPollSchedule.ConfiguredMaxInterval());

    /// <summary>
    /// How many folders that hold nothing local a run lists at most: there can
    /// be thousands, and one is listed at a time.
    /// </summary>
    internal const int OnlineOnlyPerRun = 10;

    /// <summary>
    /// How long a run goes on with them once another run waits: what is changed
    /// here is sent by that one only.
    /// </summary>
    private static readonly TimeSpan ListedWhileARunWaits = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The folders the last full run kept current, those that hold something
    /// local and those that hold nothing, for <see cref="FoldersKeptCurrent"/>.
    /// </summary>
    private volatile Tuple<IReadOnlyList<string>, IReadOnlyList<string>> _keptCurrent = new([], []);

    /// <summary>Held by the "sync now" that looks at the folders. Another waits, and then looks at all of them again.</summary>
    private readonly SemaphoreSlim _syncNowGate = new(1, 1);

    /// <summary>How far that one is, in percent of the folders; -1 when there is none.</summary>
    private int _checkedPercent = -1;

    /// <summary>The items left out for their name that were logged (see <see cref="LeaveOutUnusable"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _leftOut = new(StringComparer.Ordinal);

    /// <summary>
    /// Folders whose last listing the server answered with "not found". The
    /// first time is expected (deleted or renamed there) and only logged: the
    /// folder above is listed and removes it. A second time in a row means
    /// the folder above still lists it, which is reported as a problem.
    /// </summary>
    private readonly HashSet<string> _notFound = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Local paths the provider itself just wrote: placeholders handed out by
    /// FETCH_PLACEHOLDERS and placeholders updated for a server-side change.
    /// Those writes raise watcher events that are not user edits, so they
    /// must not be queued for upload.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _providerWrites =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ProviderWriteGuard = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Remote paths (files) and directory prefixes (ending in '/') that were
    /// deleted on the server and are now being deleted locally. The local
    /// delete raises NOTIFY_DELETE and watcher events; they must not be
    /// propagated back as remote deletes.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _serverDeletes =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan ServerDeleteGuard = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The local changes reported since the last sync run, sent by the next
    /// one as one plan (see <see cref="SendLocalChangesAsync"/>).
    /// </summary>
    private readonly LocalChanges _changes;

    /// <summary>Held while what was moved with a new folder is looked for and recorded (see <see cref="RecordMoved"/>), with the delete or rename after it: so it is recorded once, and right before.</summary>
    private readonly object _reporting = new();

    /// <summary>Changes already logged as kept while offline, by sequence number.</summary>
    private readonly HashSet<long> _reportedOffline = [];

    /// <summary>Uploads one run sends at a time.</summary>
    private const int ParallelUploads = 3;

    /// <summary>
    /// When a local change (upload, rename) last reached the server, by remote
    /// path. A listing that started before that moment can predate the change,
    /// so it must not be used to delete or overwrite that file.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _localChangeAt =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long what this PC sent may be missing from the listings of its
    /// folder: not every server lists a file from the moment it has it.
    /// </summary>
    private static readonly TimeSpan ListingsLag = TimeSpan.FromSeconds(30);

    /// <summary>Whether the server answers; see <see cref="ServerConnection"/>.</summary>
    private ServerConnection? _server;

    /// <summary>The sync runs; see <see cref="SyncScheduler"/>.</summary>
    private SyncScheduler? _scheduler;

    /// <summary>
    /// False for remotes that have folders only as parts of file names (S3
    /// and other bucket stores): an empty folder made here cannot be on the
    /// server, so its absence there does not mean it was deleted.
    /// </summary>
    internal bool RemoteKeepsEmptyFolders { get; set; } = true;

    /// <summary>What the remote keeps: its hashes and how exact its times are.</summary>
    private RemoteCapabilities _capabilities = RemoteCapabilities.Unknown;

    /// <summary>The store's note of the hash type its hashes are of.</summary>
    private const string HashTypeKey = "HashType";

    /// <summary>Listings and lookups return the remote's hash, when it keeps one.</summary>
    private ListingOptions Listing(bool withTimes = true) => new(_capabilities.HashType, withTimes);

    /// <summary>False while the server cannot be reached; folders then show what is on this PC.</summary>
    public bool IsOnline => _server?.IsOnline ?? true;

    /// <summary>Why the server cannot be reached, while offline.</summary>
    public string? OfflineReason => _server?.OfflineReason;

    /// <summary>
    /// The versions whose upload ended while they were renamed here, by file
    /// id: what the server got under the old name. Once the rename reaches
    /// the server, such a file is in sync under its new name if it is still
    /// that version (<see cref="UpdateRenamedPlaceholder"/>). In memory only:
    /// after a restart, the rename is told from the journal, and the file by
    /// its size and time.
    /// </summary>
    private readonly ConcurrentDictionary<long, LocalFileVersion> _sentWhileRenamed = new();

    /// <summary>
    /// The versions whose upload failed, or was lost, by server path: the
    /// server may have one all the same, or a part of it, and could not be
    /// looked at then (the network was gone). The next try knows it by this.
    /// In memory only.
    /// </summary>
    private readonly ConcurrentDictionary<string, LocalFileVersion> _inDoubt = new(StringComparer.Ordinal);

    /// <summary>Server-side changes found by a listing, applied after the shell got its reply.</summary>
    private readonly ConcurrentDictionary<string, DirectoryDiff> _pendingDiffs =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _applyGate = new(1, 1);

    /// <summary>
    /// Looks at the folders Explorer shows (see <see cref="ShownFolders"/>);
    /// null when the engine was given no windows to look at.
    /// </summary>
    private readonly ShownFolders? _shown;

    /// <summary>Tells <see cref="_shown"/> of the folders programs read; null when the engine was given none.</summary>
    private readonly FolderReads? _reads;

    /// <summary>
    /// Held by each background listing until what it found is applied, and by
    /// a sync run while it sends renames, deletes and new folders: a listing
    /// from before one of those, applied after it, would bring back what it
    /// took away. A look at a folder a window shows, or for a "sync now", comes between two steps of
    /// a run, and beside its uploads, which can take hours: what is being sent
    /// is left alone (<see cref="IsOwnChangeInFlight"/>).
    /// </summary>
    private readonly SemaphoreSlim _listingGate = new(1, 1);

    /// <summary>
    /// The files a run is sending or is about to (local paths). Not every one
    /// has a change of its own in <see cref="_changes"/>: the files of a folder
    /// moved in do not, nor one renamed before it was sent. A look at a folder
    /// comes beside the uploads, and leaves these alone.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _beingSent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether Explorer left behind each folder it was told to delete, as far as is known (see <see cref="FinishFolderDeletes"/>).</summary>
    private readonly Dictionary<long, bool> _leftBehind = [];

    /// <summary>
    /// Held by a move on the server of something renamed here, and by a first
    /// listing (<see cref="ListFolderForWindowsAsync"/>) or a download
    /// (<see cref="PrepareDownload"/>) of what that move is about: neither
    /// sees the other half done.
    /// </summary>
    private readonly SemaphoreSlim _moveGate = new(1, 1);

    /// <summary>
    /// How long such a listing waits for a move under way, within the
    /// listing's own limit (<see cref="SyncRootConnection.ListingLimit"/>).
    /// </summary>
    private static readonly TimeSpan FolderMoveWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long such a download waits, well within the 60 s Windows gives a
    /// download before it fails the read.
    /// </summary>
    private static readonly TimeSpan DownloadMoveWait = TimeSpan.FromSeconds(30);

    private sealed record ChangedFile(FileRecord Record, long Size, DateTimeOffset? ModifiedUtc, string? Hash);

    private sealed record DirectoryDiff(
        DateTimeOffset ListedAt,
        IReadOnlyList<FileRecord> Deleted,
        IReadOnlyList<ChangedFile> Changed);

    /// <param name="folderChanged">
    /// Tells Explorer a folder's contents changed, after placeholders are put
    /// there outside a request from Windows (default <see cref="ShellNotify.FolderChanged"/>).
    /// </param>
    /// <param name="driveName">The drive's name in Explorer, or null for the default.</param>
    /// <param name="itemChanged">
    /// Tells Explorer to look at the sync state of a file or folder again, once
    /// it is sent, or what was in it is (default <see cref="ShellNotify.ItemChanged"/>).
    /// </param>
    /// <param name="windows">
    /// The windows whose folders are looked at on the server while they show
    /// them (the service gives <see cref="ExplorerWindows"/>); null for none.
    /// Disposed with the engine.
    /// </param>
    /// <param name="windowsTime">The clock those looks go by (tests).</param>
    /// <param name="reads">
    /// Tells when a program reads a folder, which is then looked at as well;
    /// null for not. Only with <paramref name="windows"/>. Disposed with the engine.
    /// </param>
    public CloudSyncEngine(
        string syncRootPath,
        string remote,
        RcloneEndpoint rclone,
        string dbPath,
        Action<string>? log = null,
        Action<string>? folderChanged = null,
        string? driveName = null,
        Action<string>? itemChanged = null,
        IFolderWindows? windows = null,
        TimeProvider? windowsTime = null,
        FolderReads? reads = null)
    {
        _shown = windows is null
            ? null
            : new ShownFolders(windows, ShownDirectoryOf, LookAtShownAsync, SyncScheduler.ConfiguredInterval(), log, windowsTime);
        if (_shown is not null && reads is not null)
        {
            _reads = reads;
            _reads.Read += _shown.Read;
        }

        _folderChanged = folderChanged ?? ShellNotify.FolderChanged;
        _itemChanged = itemChanged ?? ShellNotify.ItemChanged;
        _driveName = driveName;
        _syncRootPath = syncRootPath;
        _remote = remote;
        _rclone = rclone;
        _store = new SqliteMetadataStore(dbPath);
        _log = log;
        _keptVersions = new KeptVersions(SqliteMetadataStore.DownloadsFolder(dbPath));
        _changes = new LocalChanges(_store);
        _changes.Recorded += () =>
        {
            LookForUnsent();
            _scheduler?.RequestLocalRun();
        };
        _itemStates = new ItemStates(log, listing: folder => _reads?.LetGoOf(folder));
        _itemStates.FailingChanged += OnActivityChanged;
        _openProblems = new OpenProblems(LocalPathOf);
        _openProblems.Changed += OnActivityChanged;

        // The metadata DB and its SQLite side files are engine state, never
        // user data. If they live inside the sync root they must not be
        // uploaded, deleted or renamed through watcher events.
        foreach (var path in new[] { dbPath, dbPath + "-journal", dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                _stateFiles.Add(Path.GetFullPath(path));
            }
            catch (ArgumentException)
            {
                // Ignore unparsable paths; they cannot be watcher events either.
            }
        }
    }

    /// <summary>
    /// A sync step that failed for a file or folder (an upload, rename,
    /// delete, download, a listing, a server change that could not be put in
    /// place), as one line, for the log. Without a handler it goes there like
    /// any other line. What is tried again shows in <see cref="Activity"/> and
    /// <see cref="NotSynced"/> until it is over.
    /// </summary>
    public event Action<string>? ProblemReported;

    /// <summary>
    /// One of those problems (<see cref="ProblemReported"/> has told it) that
    /// nothing here gets over by itself: a rename or delete the server
    /// refused, or an upload it won't take. Only these are worth a
    /// notification.
    /// </summary>
    public event Action<string>? GivenUp;

    /// <summary>
    /// Raised, on any thread, when <see cref="Activity"/> or
    /// <see cref="IsOnline"/> may have changed. Handlers must not block.
    /// </summary>
    public event Action? ActivityChanged;

    /// <summary>What the drive is doing now: what it sends, downloads, keeps offline, what failed, and the conflicts.</summary>
    public SyncActivity Activity => new(
        Sending: Math.Max(0, Volatile.Read(ref _sending)),
        Downloading: (_connection?.ActiveDownloads ?? 0) + Math.Max(0, Volatile.Read(ref _newVersionsComing)),
        Waiting: Volatile.Read(ref _waiting),
        Failing: _itemStates.Failing,
        NotReceived: KeptNotReceived().Count() + OpenProblemsElsewhere().Count(),
        Conflicts: _conflicts.Count,
        HeldOpen: _retries.HeldOpen,
        Looking: !_changesCounted,
        Looked: _changesCounted ? 0 : Volatile.Read(ref _lookedPercent),
        Unsent: _changes.HasMoveOrDelete,
        Checked: Volatile.Read(ref _checkedPercent) is >= 0 and var percent ? percent : null);

    // Whether that was so when it was last told.
    private int _unsent;

    // The steps of the run's plan not yet done, and the changes the last
    // plan kept while offline.
    private int _sending;
    private int _waiting;

    // What is sent and downloaded, file by file, and the downloads' lines by
    // their local path.
    private TransferLog _transfers = new();
    private readonly ConcurrentDictionary<string, long> _downloads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The files on their way and lately sent or downloaded. How far uploads
    /// are is asked of rclone here, so only while someone looks.
    /// </summary>
    public async Task<TransferList> GetTransfersAsync(CancellationToken cancellationToken = default)
    {
        var now = _transfers.Now();
        if (_rc is not { } rc || now.Active.All(t => t.Kind != TransferKind.Upload))
        {
            return now;
        }

        try
        {
            var progress = await rc.GetUploadProgressAsync(cancellationToken).ConfigureAwait(false);
            foreach (var transfer in now.Active)
            {
                if (progress.TryGetValue(UploadGroup(transfer.Id), out var sent))
                {
                    _transfers.Progress(transfer.Id, Math.Min(sent.Bytes, transfer.Size), sent.Speed);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or ObjectDisposedException or OperationCanceledException)
        {
            // rclone is restarting, or the service stops: as it was.
        }

        return _transfers.Now();
    }

    // What failed to be sent, and when it is tried again.
    private readonly UploadRetries _retries = new();

    /// <summary>
    /// Renames and deletes that failed, each waiting for its next try by
    /// itself: an upload of the same path that failed before does not hold
    /// up its delete.
    /// </summary>
    private readonly UploadRetries _stepRetries = new();

    /// <summary>
    /// The files and folders that could not be synced (those
    /// <see cref="Activity"/> counts as failing), newest first, at most
    /// <paramref name="most"/>: what went wrong, and when one is sent again.
    /// </summary>
    public IReadOnlyList<NotSyncedItem> NotSynced(int most = NotSyncedItem.Most) =>
        _itemStates.NotSynced(most)
            .Select(item => new NotSyncedItem(RelativeOf(item.LocalPath), item.Problem, item.Time, _retries.NextTry(item.LocalPath) ?? _stepRetries.NextTry(item.LocalPath)))
            .Concat(KeptNotReceived()
                .OrderByDescending(kept => kept.Value.Time)
                .Take(most)
                .Select(kept => new NotSyncedItem(
                    RelativeOf(kept.Key), $"Always kept on this device, but could not be downloaded. {kept.Value.Reason}", kept.Value.Time, _keptRetries.NextTry(kept.Key))))
            .Concat(OpenProblemsElsewhere())
            .OrderByDescending(item => item.Time)
            .Take(most)
            .ToList();

    /// <summary>What failed without a file here that is marked for it (see <see cref="OpenProblems"/>).</summary>
    private readonly OpenProblems _openProblems;

    // The problems of the whole drive, and how those with the server's changes begin.
    private const string SyncRun = "run";
    private const string LookForChanges = "look";
    private const string NotRemoved = "Deleted on the server, but could not be removed here. ";
    private const string NotUpdated = "Changed on the server, but could not be updated here. ";

    /// <summary>How long the start waits for what the remote can do, from a server that answers.</summary>
    private static readonly TimeSpan CapabilitiesLimit = TimeSpan.FromMinutes(1);

    /// <summary>Kept files that could not be downloaded, but for those with an edit that waits for it: they are marked, and counted as failing.</summary>
    private IEnumerable<KeyValuePair<string, KeptFailure>> KeptNotReceived() =>
        _keptFailures.Where(kept => !_itemStates.IsFailing(kept.Key));

    /// <summary>The open problems of files that are not counted already.</summary>
    private IEnumerable<NotSyncedItem> OpenProblemsElsewhere() =>
        _openProblems.Items().Where(item =>
            item.Path.Length == 0 || (LocalPathOf(item.Path) is var local && !_itemStates.IsFailing(local) && !_keptFailures.ContainsKey(local)));

    /// <summary>
    /// The conflict copies neither renamed nor deleted yet (those
    /// <see cref="Activity"/> counts), at most <paramref name="most"/>.
    /// </summary>
    public IReadOnlyList<ConflictItem> Conflicts(int most = ConflictItem.Most) =>
        _conflicts.List(most).Select(localPath => new ConflictItem(RelativeOf(localPath))).ToList();

    /// <summary>A conflict was found, and this PC's version kept as <paramref name="copy"/>: the app lists it until it is settled.</summary>
    private void ReportConflict(string copy, string message)
    {
        _conflicts.Found(copy);
        ReportProblem(ProblemText.Conflict + message);
        OnActivityChanged();
    }

    /// <summary>
    /// The conflict copies among what is tracked: those from before a
    /// restart, and those another PC made, which came with a listing. The
    /// store has them where the server does: one renamed here since, or in a
    /// folder that was, is where the renames not sent yet put it. Those are
    /// read first: one sent meanwhile has the store right by then.
    /// </summary>
    private void LookForConflicts()
    {
        var renames = _store.GetPendingChanges()
            .Where(change => change is { Kind: PendingChangeKind.Rename, NewLocalPath: not null })
            .Select(change => (change.LocalPath, change.NewLocalPath!))
            .ToList();
        _conflicts.Found(_store.GetConflictCopies(), renames);

        var count = _conflicts.Count;
        if (Interlocked.Exchange(ref _conflictsSeen, count) != count)
        {
            OnActivityChanged();
        }
    }

    // How many there were when they were last looked for.
    private int _conflictsSeen;

    /// <summary>
    /// What failed before and is due goes with this run as any other change,
    /// so what the server has meanwhile is looked at first. One that another
    /// program holds open only once it opens: that asks the disk alone.
    /// </summary>
    private void QueueRetries()
    {
        if (_server is { IsOnline: false })
        {
            return;
        }

        foreach (var retry in _retries.Due())
        {
            if (!File.Exists(retry.LocalPath) && !Directory.Exists(retry.LocalPath))
            {
                // Renamed or deleted: the step that sends that knows what to do.
                if (!_changes.IsPendingAt(retry.LocalPath))
                {
                    _retries.Forget(retry.LocalPath);
                    _transfers.NoMoreTries(RelativeOf(retry.LocalPath));
                }
            }
            else if (!_changes.HasChangeFor(retry.LocalPath) && (!retry.InUse || !IsOpenElsewhere(retry.LocalPath)))
            {
                _changes.Changed(retry.LocalPath);
            }
        }
    }

    /// <summary>
    /// A file or folder is gone from here for good: what of it was not sent is
    /// not to be sent any more.
    /// </summary>
    private void ForgetNotSent(string localPath)
    {
        _retries.ForgetUnder(localPath);
        _stepRetries.ForgetUnder(localPath);
        _transfers.RemoveNotSent(path => LocalChanges.IsAtOrUnder(LocalPathOf(path), localPath));
    }

    /// <summary>A program holds the file so that it cannot be sent (as <see cref="RcloneRcClient.UploadFileAsync"/> opens it).</summary>
    private static bool IsOpenElsewhere(string localPath)
    {
        try
        {
            using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, RcloneRcClient.UploadSharing);
            return false;
        }
        catch (IOException ex)
        {
            return IsInUse(ex);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsInUse(Exception ex)
    {
        const int SharingViolation = 32;
        const int LockViolation = 33;
        return ex is IOException && (ex.HResult & 0xFFFF) is SharingViolation or LockViolation;
    }

    /// <summary>What rclone names an upload in its progress. Drives can share an rclone that the user runs.</summary>
    private string UploadGroup(long transfer) => $"{SyncStatePaths.NameOf(_syncRootPath)}/{transfer}";

    private void KeepTransfer(Transfer ended)
    {
        try
        {
            _store.AddTransfer(ended, TransferLog.Capacity);
        }
        catch (Exception ex)
        {
            // Shown until the service stops, only not kept. Whatever it was:
            // a file that arrived must not count as failed for its line here.
            _log?.Invoke($"Could not keep '{ended.Path}' in the list of recent files: {ex.Message}");
        }
    }

    private void RemoveTransfer(Transfer gone)
    {
        try
        {
            _store.RemoveTransfer(gone);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Could not take '{gone.Path}' out of the list of recent files: {ex.Message}");
        }
    }

    /// <summary>A download that did not arrive: failed, or (offline, or stopped) still to come, which is no line.</summary>
    private void EndDownload(long transfer, Exception ex)
    {
        if (ex is OperationCanceledException || (_server is not null && ServerConnection.IsUnreachable(ex)))
        {
            _transfers.Drop(transfer);
        }
        else
        {
            _transfers.Failed(transfer, ProblemText.Reason(ex.Message));
        }
    }

    private static long SizeOf(string localPath)
    {
        try
        {
            return new FileInfo(localPath) is { Exists: true } file ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void OnActivityChanged() => ActivityChanged?.Invoke();

    private void SetSending(int steps)
    {
        if (Interlocked.Exchange(ref _sending, steps) != steps)
        {
            OnActivityChanged();
        }
    }

    private void AddSending(int steps)
    {
        Interlocked.Add(ref _sending, steps);
        OnActivityChanged();
    }

    /// <summary>Tells when the first delete or rename waits, and when the last one is over: thousands can be made at once.</summary>
    private void LookForUnsent()
    {
        var unsent = _changes.HasMoveOrDelete ? 1 : 0;
        if (Interlocked.Exchange(ref _unsent, unsent) != unsent)
        {
            OnActivityChanged();
        }
    }

    private void SetWaiting(int changes)
    {
        if (Interlocked.Exchange(ref _waiting, changes) != changes)
        {
            OnActivityChanged();
        }
    }

    private void ReportProblem(string message)
    {
        if (ProblemReported is { } report)
        {
            report(message);
        }
        else
        {
            _log?.Invoke(message);
        }
    }

    /// <summary>A problem that nothing tries again by itself: the user is notified.</summary>
    private void ReportGivenUp(string message)
    {
        ReportProblem(message);
        GivenUp?.Invoke(message);
    }

    private bool IsStateFile(string localPath)
    {
        try
        {
            var path = Path.GetFullPath(localPath);
            return _stateFiles.Contains(path) || _keptVersions.Holds(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Exposed so hosts/tests can observe cfapi callback activity.</summary>
    public SyncRootConnection? Connection => _connection;

    /// <summary>Payload bytes pulled from the remote so far (hydration telemetry).</summary>
    public long BytesFetched => _serve?.BytesFetched ?? 0;

    public async Task<SyncRootStatus> InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_syncRootPath);
        _store.Initialize();
        _changes.LoadJournal(); // before anything new is reported, which comes after it
        _transfers = new TransferLog(_store.GetTransfers(), KeepTransfer, removed: RemoveTransfer);
        _keptVersions.Clear();

        var support = CloudFilesCapability.Current;

        var registered = false;
        var connected = false;

        if (support.IsSupported)
        {
            // Read before that: registering loses it.
            var topWasListed = CloudPlaceholderService.IsListedDrive(_syncRootPath);
            var registration = _registrar.Register(_syncRootPath, _syncRootId, ProviderId, _driveName);
            registered = registration.Success;
            _log?.Invoke(registration.Message);
            if (registered)
            {
                if (topWasListed && !registration.Retried)
                {
                    TakeTopFolderFromDisk();
                }

                _rc = new RcloneRcClient(_rclone);
                _serve = new RcloneServeClient(_rclone, _remote);

                // Checked with a request for one name in the drive's top
                // folder: never a listing, which can take long for a big
                // folder however well the server answers.
                var rc = _rc;
                _server = new ServerConnection(
                    cancellationToken => rc.CheckServerAsync(_remote, cancellationToken),
                    ServerConnection.CheckTimeout,
                    _log);
                // Back online, a full run (Nextcloud runs a sync then too):
                // everything kept for the server goes first.
                _server.Changed += online =>
                {
                    OnActivityChanged();
                    if (online)
                    {
                        // What changed on the server meanwhile is not known:
                        // every folder kept current is looked at once.
                        _pollSchedule.MakeAllDue();
                        _ = _scheduler?.SyncNowAsync();
                    }
                };
                _scheduler = new SyncScheduler(
                    async (full, token) =>
                    {
                        await RunAsync(full, token).ConfigureAwait(false);
                        if (full)
                        {
                            _openProblems.OfDrive(SyncRun, null);
                        }
                    },
                    SyncScheduler.ConfiguredInterval(),
                    failed: ex =>
                    {
                        _openProblems.OfDrive(SyncRun, $"A sync run failed. {ProblemText.Reason(ex.Message)}");
                        ReportProblem($"A sync run failed: {ex.Message}");
                    });

                _connection = new SyncRootConnection(
                    _store,
                    _serve,
                    _log,
                    localDelete: RecordNotifiedDelete,
                    localRename: RecordNotifiedRename,
                    listDirectory: ListFolderForWindowsAsync,
                    server: _server,
                    prepareDownload: PrepareDownload,
                    problem: ReportProblem,
                    givenUp: ReportGivenUp,
                    openProblems: _openProblems,
                    folderChanged: _folderChanged,
                    localCopyOf: _keptVersions.CopyToPlace,
                    askedForHere: _keptHydrations.ContainsKey,
                    mayList: MayListAsync,
                    mayMove: MayMove);

                // What a listing found changed on the server is applied by
                // the next run, after its local changes.
                _connection.DirectoryListed += _ => _scheduler.RequestLocalRun();
                _connection.ReadEnding += _changes.WasRead;
                _connection.DownloadStarted += path =>
                {
                    _downloads[path] = _transfers.Begin(TransferKind.Download, RelativeOf(path), SizeOf(path));
                    OnActivityChanged();
                    TouchFolderOf(path);
                };
                _connection.DownloadProgress += (path, completed, total, received) =>
                {
                    if (_downloads.TryGetValue(path, out var transfer))
                    {
                        _transfers.Progress(transfer, completed, size: total, received: received);
                    }
                };
                _connection.DownloadFailed += (path, ex) =>
                {
                    // A kept file's failure is told by who asked for it here.
                    if (!_keptHydrations.TryUpdate(path, ex, null) && !_keptHydrations.ContainsKey(path) &&
                        ex is not OperationCanceledException && !ServerConnection.IsUnreachable(ex))
                    {
                        _openProblems.NotTaken(RelativeOf(path), $"Download failed. {ProblemText.Reason(ex.Message)}");
                    }

                    if (_downloads.TryRemove(path, out var transfer))
                    {
                        EndDownload(transfer, ex);
                    }
                };
                _connection.ServerFileChanged += LookAgainAtFolderOf;

                // A change that waited for a download can go now, whether it
                // was sent or failed.
                _connection.DownloadEnded += path =>
                {
                    if (_connection?.IsHydrating(path) != true && _downloads.TryRemove(path, out var transfer))
                    {
                        _transfers.Done(transfer);
                        _openProblems.Taken(RelativeOf(path));
                    }

                    OnActivityChanged();
                    if (!_changes.IsEmpty)
                    {
                        _scheduler.RequestLocalRun();
                    }
                };
                connected = _connection.Connect(_syncRootPath);

                // Temporary: see UnreadableItemsCleanup. Before the watcher
                // starts, which would take its removals for deletes made here.
                if (connected)
                {
                    UnreadableItemsCleanup.Run(_store.GetAll().Select(row => row.LocalPath), _log, ReportGivenUp);
                }
            }
            else
            {
                // The folder is no drive: nothing in it is watched, sent or
                // changed. Refusing may have taken what is online-only off it.
                throw new InvalidOperationException(
                    $"{registration.Message} Nothing is synced. Restart the drive, or Windows, to try again. " +
                    "Until then files that were only online may be missing here; they are safe on the server.");
            }
        }
        else
        {
            // Without Cloud Files there are no placeholders, and showing the
            // remote would mean downloading all of it into a plain folder.
            // That is never done: nothing is synced.
            _log?.Invoke($"Cloud Files is not available: {support.Reason} Nothing is synced.");
            return new SyncRootStatus(false, support.Reason, false, false);
        }

        // The drive is never crawled and nothing is listed up front: Windows
        // asks for a folder's contents the first time it is opened
        // (FETCH_PLACEHOLDERS), and that request lists the one folder. From
        // then on the folder is fully populated and the background sync keeps
        // it current (see SyncRemoteAsync). A folder that cannot be listed
        // shows what is already local, which is nothing if it was never opened.
        TakeListedFoldersFromDisk();
        _log?.Invoke($"{ListedDirectories().Count()} folder(s) listed on this PC; the background sync keeps them current.");

        if (_rc is not null)
        {
            await AskWhatTheRemoteCanDoAsync(cancellationToken).ConfigureAwait(false);
        }

        LookForConflicts();
        return new SyncRootStatus(
            support.IsSupported,
            support.Reason,
            registered,
            connected);
    }

    /// <summary>
    /// Asks rclone what the remote can do, for which some remotes connect. A
    /// server that does not answer takes the drive offline, and the start goes
    /// on: then the first full run that finds it online asks again.
    /// </summary>
    private async Task AskWhatTheRemoteCanDoAsync(CancellationToken cancellationToken)
    {
        try
        {
            _capabilities = await _server!.RunAsync(
                token => _rc!.GetCapabilitiesAsync(_remote, token),
                CapabilitiesLimit,
                "the question what the remote can do",
                cancellationToken).ConfigureAwait(false);
            RemoteKeepsEmptyFolders = _capabilities.CanHaveEmptyDirectories;
            if (!RemoteKeepsEmptyFolders)
            {
                _log?.Invoke($"'{_remote}' keeps no empty folders (folders are parts of file names there): an empty folder made here stays only here until a file is put in it.");
            }

            _log?.Invoke(_capabilities.Describe(_remote));

            if (!await _rc!.SeesLocalFilesAsync(cancellationToken).ConfigureAwait(false))
            {
                _log?.Invoke("rclone does not read this PC's files (it runs elsewhere): uploads are sent through it.");
            }

            // Another kind of hash than last time (the remote was set up
            // again): the ones kept say nothing about the new kind.
            var hashType = _capabilities.HashType ?? string.Empty;
            if (!string.Equals(_store.GetConfig(HashTypeKey), hashType, StringComparison.Ordinal))
            {
                _store.ClearHashes();
                _store.SetConfig(HashTypeKey, hashType);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException
                                       or ServerUnreachableException or TooSlowException)
        {
            // Until it is known: folders are kept and no hashes, as on most remotes.
        }
    }

    /// <summary>
    /// Registering, which every start does, has Windows ask for the top folder
    /// as if it was never opened. Explorer opens it as soon as the drive is
    /// back, before it may be listed (<see cref="LookAtStart"/>), and told so,
    /// Windows asks on and can keep Explorer waiting past the look. So what
    /// is here is shown, as in any folder that was opened; the runs list the
    /// top folder first. Only where it was listed before the start: where the
    /// drive was unregistered meanwhile (a refused try to register does that
    /// too), what was online-only is gone from here, and a new file saved
    /// under such a name would replace the server's. Windows lets nothing new
    /// be made in a folder that is still to be listed.
    /// </summary>
    private void TakeTopFolderFromDisk()
    {
        if (!_placeholders.DisableOnDemandPopulation(_syncRootPath))
        {
            _log?.Invoke("The top folder could not be marked as listed: it is listed when it is opened.");
        }
    }

    /// <summary>
    /// Versions up to 0.7.4 gave a folder that held nothing local on-demand
    /// population again, to have it listed when it was next opened. Explorer
    /// cannot delete such a folder (see <see cref="SyncRemoteAsync"/>), so one
    /// that has on disk everything it was listed with is taken from disk again.
    /// One that has not (registering the drive anew removes what is
    /// online-only) is still listed when it is opened: taken from disk, what
    /// is missing would look deleted here.
    /// </summary>
    private void TakeListedFoldersFromDisk()
    {
        var rows = _store.GetAll();
        var marked = rows
            .Where(row => row.IsDirectory && _placeholders.QueryState(row.LocalPath) is { IsPlaceholder: true, Partial: true })
            .Select(row => row.RemotePath.TrimEnd('/'))
            .Where(_store.WasListed)
            .ToHashSet(StringComparer.Ordinal);
        if (marked.Count == 0)
        {
            return;
        }

        marked.ExceptWith(rows
            .Where(row => marked.Contains(FolderPollSchedule.ParentOf(row.RemotePath)) && CloudPlaceholderService.AttributesOf(row.LocalPath) is null)
            .Select(row => FolderPollSchedule.ParentOf(row.RemotePath))
            .ToList());
        var taken = marked.Count(directory => _placeholders.DisableOnDemandPopulation(LocalPathOf(directory)));
        _log?.Invoke($"{taken} folder(s) listed before were to be listed again when opened; the background sync keeps them current instead.");
    }

    /// <summary>
    /// FETCH_PLACEHOLDERS: a folder opened for the first time, listed where
    /// its placeholder says it is on the server. A folder renamed or moved
    /// here (or one inside such a folder) whose move has not reached the
    /// server yet still has its contents under the old path there, and its
    /// placeholder still names that path: they are listed from there into
    /// the folder under its new name, and the move re-keys them with the
    /// rest. Such a listing and the move never overlap: a move under way is
    /// waited for, and then the folder is listed where it went. Answered
    /// with nothing, it would be marked fully populated and stay empty.
    /// </summary>
    private async Task<SyncRootConnection.DirectoryListing?> ListFolderForWindowsAsync(
        string remoteDirectory,
        string localDirectory,
        CancellationToken cancellationToken)
    {
        if (!IsLocalChangePending(localDirectory))
        {
            var entries = await ListNewRemoteEntriesAsync(remoteDirectory, cancellationToken).ConfigureAwait(false);
            return new SyncRootConnection.DirectoryListing(entries);
        }

        if (!await _moveGate.WaitAsync(FolderMoveWait, cancellationToken).ConfigureAwait(false))
        {
            _log?.Invoke($"'{RelativeOf(localDirectory)}' is being moved on the server; it is listed when it is next opened.");
            return null;
        }

        try
        {
            // Moved while this waited: its row says where it is now.
            var current = _store.GetByLocalPath(localDirectory) is { IsDirectory: true } row
                ? row.RemotePath.TrimEnd('/')
                : remoteDirectory;
            var entries = await ListNewRemoteEntriesAsync(current, cancellationToken, landingDirectory: localDirectory).ConfigureAwait(false);
            return new SyncRootConnection.DirectoryListing(entries);
        }
        finally
        {
            _moveGate.Release();
        }
    }

    /// <summary>
    /// FETCH_DATA: a file renamed or moved here, or inside a folder that was,
    /// whose move has not reached the server yet is read from the path its
    /// placeholder names, which the server still has; the move waits until
    /// the read has begun. A read waits for a move under way, then reads from
    /// where the move put the file: its row is gone from the old path once the
    /// move re-keyed it. The move updates the placeholders only after it lets
    /// reads go, because marking a file in sync waits for its download
    /// (RenamedFolderContractTest).
    /// </summary>
    private SyncRootConnection.DownloadSource? PrepareDownload(string remotePath)
    {
        if (_changes.PendingRenameOf(remotePath) is not { NewLocalPath: { } newLocalPath } rename)
        {
            return new SyncRootConnection.DownloadSource(remotePath, null);
        }

        if (!_moveGate.Wait(DownloadMoveWait))
        {
            _log?.Invoke($"'{remotePath}' is being moved on the server; it opens once that is done.");
            return null;
        }

        var current = remotePath;
        if (_store.GetByRemotePath(remotePath) is null)
        {
            var oldPrefix = rename.RemotePath!.TrimEnd('/');
            current = RelativeOf(newLocalPath) + remotePath[oldPrefix.Length..];
        }

        return new SyncRootConnection.DownloadSource(current, new GateHold(_moveGate));
    }

    /// <summary>Lets go of a gate once, however often it is disposed.</summary>
    private sealed class GateHold(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// FETCH_PLACEHOLDERS source: lists one remote directory live and returns
    /// the entries that have no placeholder yet. Their rows are written before
    /// returning, because the platform can issue FETCH_DATA as soon as the
    /// placeholders exist.
    ///
    /// The remote is the source of truth: a known item whose placeholder is
    /// gone (the folder was unregistered and registered again, or handing it
    /// out failed) is handed out again. The one exception is an item the user
    /// deleted, moved or renamed whose change has not reached the server yet:
    /// the server still lists it only because it has not been told.
    ///
    /// The same listing also reveals files changed or deleted on the server.
    /// The reply to the platform can only add entries, so those are recorded
    /// here and applied by <see cref="ApplyServerChangesAsync"/> once the
    /// shell has its reply (see <see cref="SyncRootConnection.DirectoryListed"/>).
    /// </summary>
    /// <param name="landingDirectory">
    /// Set for a folder renamed here whose move has not reached the server:
    /// where its entries land on disk. Their rows keep the server's paths
    /// until the move re-keys them.
    /// </param>
    /// <param name="counts">False for a "sync now", which leaves the folder's turns as they are (<see cref="CheckNowAsync"/>).</param>
    internal async Task<IReadOnlyList<PlaceholderEntry>> ListNewRemoteEntriesAsync(
        string relativeDirectory,
        CancellationToken cancellationToken,
        string? landingDirectory = null,
        bool counts = true)
    {
        var listedAt = DateTimeOffset.UtcNow;
        var known = _store.GetChildren(relativeDirectory)
            .ToDictionary(r => r.RemotePath, StringComparer.Ordinal);

        // On a remote where each file's time costs a request of its own (S3),
        // and the hash tells what changed, a folder is listed without times,
        // the first time too: a big folder opens as fast as its listing.
        // Only a time a change is told by is asked for (see ListingTimes).
        var withoutTimes = _capabilities.ListsWithoutTimes;
        var items = await Rc.ListDirectoryAsync(_remote, relativeDirectory, Listing(withTimes: !withoutTimes), cancellationToken).ConfigureAwait(false);
        var fingerprint = FolderPollSchedule.Fingerprint(items, withTimes: !_capabilities.ListsWithoutTimes);
        if (withoutTimes)
        {
            items = await WithTimesWhereNeededAsync(items, known, cancellationToken).ConfigureAwait(false);
        }

        items = LeaveOutUnusable(items);
        var listedPaths = new HashSet<string>(StringComparer.Ordinal);
        var changed = new List<ChangedFile>();

        var entries = new List<PlaceholderEntry>();
        // The new items' rows, written together once all are known.
        var rows = new List<FileRow>();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            var relative = item.RelativePath.Replace('\\', '/').Trim('/');
            if (relative.Length == 0)
            {
                continue;
            }

            // Identity convention: directories end in '/'.
            var remotePath = item.IsDirectory ? relative + "/" : relative;
            listedPaths.Add(remotePath);

            var localPath = Path.Combine(_syncRootPath, relative.Replace('/', Path.DirectorySeparatorChar));

            // Listed into a renamed folder, its contents are what is given
            // out: only an item's own delete or rename leaves it alone.
            if (landingDirectory is null ? IsLocalChangePending(localPath) : _changes.IsPendingAt(localPath))
            {
                continue;
            }

            // A server folder that is on disk as a plain folder (unregistering
            // leaves them so) would never be asked for its contents. Made a
            // placeholder again, it is listed when it is opened. One made or
            // moved here and not sent yet is left to the run: it makes the
            // folder a placeholder, and sends what is in it.
            if (item.IsDirectory && Directory.Exists(localPath) && !_placeholders.QueryState(localPath).IsPlaceholder)
            {
                if (_changes.HasChangeFor(localPath) || _retries.Has(localPath))
                {
                    continue;
                }

                var converted = _placeholders.ConvertToPlaceholder(
                    localPath,
                    CloudPlaceholderService.BuildFileIdentity(remotePath),
                    markInSync: true,
                    enableOnDemandPopulation: true);
                _log?.Invoke(converted
                    ? $"'{remotePath}' was a plain folder; now a placeholder, listed when opened."
                    : $"'{remotePath}' is a plain folder and could not be made a placeholder.");
                _store.UpsertFile(
                    remotePath,
                    localPath,
                    fileIdentity: remotePath,
                    fileId: 0,
                    isPlaceholder: converted,
                    isDirectory: true,
                    size: 0,
                    modifiedUtc: item.ModifiedTime,
                    inSync: converted);
                continue;
            }

            var isKnown = known.TryGetValue(remotePath, out var record) || (record = _store.GetByRemotePath(remotePath)) is not null;

            // A file made or edited here and not uploaded yet, where the server
            // got one of its own: never taken for the server's. Its upload
            // finds the server's and keeps both.
            var onDisk = !isKnown && !item.IsDirectory && File.Exists(localPath);
            if (onDisk && _placeholders.QueryState(localPath) is not { IsPlaceholder: true, InSync: true })
            {
                // One being sent, or waiting for its next try, is not asked
                // for again: the server may have it from that upload itself.
                if (!_changes.HasChangeFor(localPath) && !_beingSent.ContainsKey(localPath) && !_retries.Has(localPath))
                {
                    _changes.Changed(localPath);
                    _itemStates.WaitingToUpload(localPath);
                }

                continue;
            }

            // Here under another name, by a rename that is still to be finished
            // on the server.
            if (isKnown && !LocalChanges.Same(record!.LocalPath, localPath) && _changes.IsPendingAt(record.LocalPath))
            {
                continue;
            }

            if (isKnown)
            {
                var present = item.IsDirectory ? Directory.Exists(localPath) : File.Exists(localPath);
                if (present)
                {
                    if (!item.IsDirectory && !record!.IsDirectory)
                    {
                        if (DiffersFromServer(record, item))
                        {
                            changed.Add(new ChangedFile(record, item.Size, item.ModifiedTime, item.Hash));
                        }
                        else if (record.Hash is null && item.Hash is not null)
                        {
                            // Known from before hashes were kept: from now on the hash tells.
                            _store.SetHash(record.RemotePath, item.Hash);
                        }
                    }

                    continue;
                }

                // Known, but its placeholder is gone: handed out again below.
            }

            var size = item.IsDirectory ? 0 : item.Size;
            var time = ListingTimes.ForPlaceholder(item, record, listedAt);
            if (onDisk)
            {
                // A placeholder already there (its row was lost) is not made
                // again and keeps its own time: the listing's is not its.
                time = time with { LocalWriteUtc = null };
            }

            rows.Add(new FileRow(
                remotePath,
                localPath,
                FileIdentity: remotePath,
                FileId: 0,
                IsPlaceholder: true,
                IsDirectory: item.IsDirectory,
                Size: size,
                ModifiedUtc: time.Server,
                InSync: true,
                LocalSize: time.LocalWriteUtc is null ? null : size,
                LocalWriteUtc: time.LocalWriteUtc,
                Hash: item.IsDirectory ? null : item.Hash));

            if (item.IsDirectory)
            {
                _connection?.ForgetListing(relative);
                if (isKnown)
                {
                    _store.MarkNotListed(relative);
                }
            }

            _providerWrites[landingDirectory is null ? localPath : Path.Combine(landingDirectory, Path.GetFileName(relative))] = now;
            entries.Add(new PlaceholderEntry(
                RelativeName: Path.GetFileName(relative),
                IsDirectory: item.IsDirectory,
                Size: size,
                ModifiedUtc: time.Shown,
                FileIdentity: remotePath));
        }

        // In one transaction: a commit per row made a folder of 10,000 files
        // take 32 s to open, and Windows waits only 60 s for the answer.
        _store.UpsertFiles(rows);

        var deleted = known.Values.Where(r => !listedPaths.Contains(r.RemotePath)).ToList();
        if (deleted.Count > 0 || changed.Count > 0)
        {
            _pendingDiffs[relativeDirectory] = new DirectoryDiff(listedAt, deleted, changed);
        }
        else
        {
            _openProblems.Looked(relativeDirectory, listedAt);
        }

        // The background sync asks again after one interval while there is
        // something to apply: what cannot be applied now (the file is open, or
        // the client's own change is still on its way) is left to the next
        // listing. With nothing to apply and the same listing as before, it
        // asks less and less often. An item that could not be shown here does
        // not count: each listing hands it out again, so it is tried again at
        // every one, less and less often too, and one that never can be shown
        // does not keep its folder asked about at every run.
        var toApply = changed.Count > 0 || deleted.Any(r => !IsEmptyFolderTheServerCannotKeep(r));
        if (counts)
        {
            _pollSchedule.Listed(relativeDirectory, fingerprint, changed: toApply);
        }
        else if (toApply)
        {
            // Its next turn is the next try, and may be half an hour off.
            _pollSchedule.Touch(relativeDirectory);
        }

        _shown?.Listed(relativeDirectory, DateTimeOffset.UtcNow - listedAt);

        // Also kept in the store, which an empty folder has no other row in:
        // one listed before is answered from disk when it cannot be listed.
        if (relativeDirectory.Length > 0)
        {
            _store.MarkListed(relativeDirectory);
        }

        return entries;
    }

    /// <summary>
    /// Items whose name Windows can't use are left out, and stay on the server
    /// as they are. Each is logged once while the service runs, and listed as
    /// not synced for as long as the server has it.
    /// </summary>
    private List<CloudItem> LeaveOutUnusable(IReadOnlyList<CloudItem> items)
    {
        var usable = items.ToLookup(item => ServerNames.AreUsable(item.RelativePath));
        foreach (var item in usable[false])
        {
            _openProblems.NotTaken(item.RelativePath, "Windows can't use its name, so it is not shown here. It stays on the server.");
            if (_leftOut.TryAdd(item.RelativePath, 0))
            {
                ReportProblem($"Windows can't use the name of '{item.RelativePath}', so it is not shown here. It stays on the server.");
            }
        }

        return usable[true].ToList();
    }

    /// <summary>
    /// A listing without times still needs the time of a file without a hash,
    /// whose time is what tells a change, and of a file whose hash changed
    /// (see <see cref="ListingTimes.Needed"/>). A new file needs none: its
    /// placeholder shows the listing's time. They are looked up one by one.
    /// </summary>
    private async Task<IReadOnlyList<CloudItem>> WithTimesWhereNeededAsync(
        IReadOnlyList<CloudItem> items,
        IReadOnlyDictionary<string, FileRecord> known,
        CancellationToken cancellationToken)
    {
        bool NeedsTime(CloudItem item)
        {
            if (item.IsDirectory)
            {
                return false;
            }

            var relative = item.RelativePath.Replace('\\', '/').Trim('/');
            var record = known.GetValueOrDefault(relative);
            return ListingTimes.Needed(item, record, present: record is not null && File.Exists(LocalPathOf(relative)));
        }

        var needed = items.Where(NeedsTime).ToList();
        if (needed.Count == 0)
        {
            return items;
        }

        var looked = new Dictionary<string, CloudItem>(StringComparer.Ordinal);
        foreach (var item in needed)
        {
            if (await Rc.StatAsync(_remote, item.RelativePath, Listing(), cancellationToken).ConfigureAwait(false) is { } found)
            {
                looked[item.Path] = found;
            }
        }

        return items.Select(item => looked.GetValueOrDefault(item.Path, item)).ToList();
    }

    /// <summary>
    /// Starts what runs beside the drive once it is connected and watched, as
    /// Nextcloud does on start: the deletes and renames the journal kept, and
    /// what changed here while the service was not running, go with the first
    /// run, which looks at the drive first (<see cref="LookAtStart"/>); then a
    /// full run every interval.
    /// </summary>
    public void StartBackgroundSync()
    {
        if (_scheduler is null)
        {
            return;
        }

        _started = true;
        _scheduler.Start();
    }

    /// <summary>
    /// Finds what was changed here while the service was not running, before
    /// anything else is done with the drive. Until that is found nothing is
    /// sent, and no folder is listed for Windows either: either would bring
    /// back under its old name what was renamed, or give that name to what is
    /// there now, and the rename could no longer be told from a copy. So while
    /// a program holds what is to get a conflict name, nothing is synced, and
    /// every full run looks again; the user is told at the second. Any other
    /// failure would only come back: the user is told, and the drive syncs
    /// without it.
    /// </summary>
    /// <returns>Whether that is over.</returns>
    private bool LookAtStart()
    {
        _renamedAtStart.Clear();
        try
        {
            DiscoverLocalChanges(atStart: true);
            _openProblems.OfDrive(LookForChanges, null);
        }
        catch (CannotBeMovedAsideException ex)
        {
            // Most programs are done with it by the next look. Else the drive
            // waits for the user, who is told once.
            _openProblems.OfDrive(LookForChanges, ex.Message);
            Volatile.Write(ref _lookedPercent, 0);
            if (++_looksInVain == 2)
            {
                ReportGivenUp(ex.Message);
            }
            else
            {
                ReportProblem(ex.Message);
            }

            _waitNoLonger.TrySetResult();
            return false;
        }
        catch (Exception ex)
        {
            _openProblems.OfDrive(LookForChanges, $"Looking for changes made while OpenCfDrive was not running failed. {ProblemText.Reason(ex.Message)}");
            ReportGivenUp($"Looking for changes made while OpenCfDrive was not running failed, and what was renamed or moved meanwhile was not renamed on the server: {ex.Message}");
        }

        _lookedAtStart.TrySetResult();

        // Explorer may hang, and holds up no sync.
        if (_shown is { } shown)
        {
            _ = Task.Run(shown.Find);
        }

        return true;
    }

    /// <summary>
    /// The start failed, maybe once the drive was connected: a program that
    /// opens a folder is not kept waiting for a look that will not come.
    /// </summary>
    public void StartFailed() => _waitNoLonger.TrySetResult();

    /// <summary>
    /// Whether a folder may be listed for Windows: once <see cref="LookAtStart"/>
    /// is over. Only the first look is waited for: a program can keep a file
    /// open for long.
    /// </summary>
    private async Task<bool> MayListAsync()
    {
        await Task.WhenAny(_lookedAtStart.Task, _waitNoLonger.Task).ConfigureAwait(false);
        return _lookedAtStart.Task.IsCompleted;
    }

    /// <summary>
    /// Whether a synced item may be renamed, moved or deleted. Until
    /// <see cref="LookAtStart"/> is over, that is only a file at its place, to
    /// a name nothing else had, as programs do that to save one
    /// (<see cref="IsWhereKnown"/>). A folder may hold something that was moved
    /// there while the service was stopped, or have lost it. Told of a change
    /// before it knows of the earlier one, the server would do it to another
    /// item, and what is only there could be lost. (Windows does not ask for
    /// what the server never had: see <see cref="_newFoldersAtStart"/>.)
    /// </summary>
    private bool MayMove(string localPath, string? newLocalPath, bool isDirectory) =>
        _lookedAtStart.Task.IsCompleted ||
        (!isDirectory && IsWhereKnown(localPath) && (newLocalPath is null || IsWhereKnown(newLocalPath)));

    /// <summary>
    /// Whether what is at this path, a file or nothing, is what the store has
    /// there, in folders that are where the store has them. A new folder is
    /// not: it can be renamed without Windows asking, and takes along what is
    /// in it. Nor is a name that something waiting since before the start has
    /// to do with: more may have been done there since.
    /// </summary>
    private bool IsWhereKnown(string localPath)
    {
        if (_changes.WaitsSinceBeforeStartAt(localPath))
        {
            return false;
        }

        for (var folder = Path.GetDirectoryName(localPath)!; LocalChanges.IsUnder(folder, _syncRootPath); folder = Path.GetDirectoryName(folder)!)
        {
            if (_placeholders.ServerPathOf(folder) is not { } known || known != _store.GetByLocalPath(folder)?.RemotePath)
            {
                return false;
            }
        }

        // With what was reported since the start, or without: Windows reports
        // a file that is replaced twice, and may not do what it reported.
        var here = _placeholders.ServerPathOf(localPath);
        var steps = _changes.Pending().Where(c => c.Kind != LocalChangeKind.Changed).Select(c => (c.LocalPath, c.NewLocalPath));
        return here == _store.GetByLocalPath(localPath)?.RemotePath ||
               here == (UnreportedRenames.Before(steps, localPath) is { } before ? _store.GetByLocalPath(before)?.RemotePath : null);
    }

    /// <summary>
    /// "Sync now", as the app asks for it: a run sends the local changes, and
    /// beside it every folder opened here is looked at on the server, once. That
    /// is a task of its own: what is changed here meanwhile is sent without
    /// waiting for it, and it leaves alone when each folder has its turn
    /// (<see cref="FolderPollSchedule"/>). It was every folder's turn once, and
    /// the more often it was asked for, the longer the quiet ones waited.
    ///
    /// Completes once all were looked at, or the server could not be reached.
    /// What is sent can take hours longer. The result completes once that is
    /// over too, and the folders that had to wait for it were looked at: one
    /// renamed or deleted here is not known to the server by its name before.
    /// </summary>
    /// <param name="cancellationToken">Ends the looking, after the folder it is at; what is sent goes on.</param>
    public async Task<Task> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        _retries.MakeAllDue();
        _stepRetries.MakeAllDue();
        _keptRetries.MakeAllDue();
        if (_scheduler is not { } scheduler)
        {
            return Task.CompletedTask;
        }

        var sending = scheduler.SyncNowAsync();
        var looked = new HashSet<string>(StringComparer.Ordinal);
        using (await HoldAsync(_syncNowGate, cancellationToken).ConfigureAwait(false))
        {
            ShowChecked(0);
            try
            {
                // The look at the start comes first, and the run does it. Where
                // it could not (it says why), nothing is looked at yet.
                if (!_lookedAtStart.Task.IsCompleted)
                {
                    await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                if (!_lookedAtStart.Task.IsCompleted || await LookAtOpenedAsync(looked, ShowChecked, cancellationToken).ConfigureAwait(false))
                {
                    return sending;
                }
            }
            finally
            {
                ShowChecked(null);
            }
        }

        return LookAtTheRestAsync();

        async Task LookAtTheRestAsync()
        {
            await sending.ConfigureAwait(false);
            await LookAtOpenedAsync(looked, progress: null, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The same, until what was changed here is sent too: for scripts and tests.</summary>
    public async Task SyncNowAsync(CancellationToken cancellationToken = default) =>
        await (await CheckNowAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>
    /// Looks at each opened folder that is not in <paramref name="looked"/>,
    /// parents first, one at a time and in between what the runs do. False when
    /// some have to wait until a run has sent what was renamed or deleted here.
    /// Offline it ends: once the server is back, every folder has its turn.
    /// </summary>
    /// <param name="cancellationToken">
    /// Asked before each folder. One begun is finished: what its listing found
    /// is in the store before it is on disk.
    /// </param>
    private async Task<bool> LookAtOpenedAsync(HashSet<string> looked, Action<int?>? progress, CancellationToken cancellationToken)
    {
        var folders = ListedDirectories().Where(directory => !looked.Contains(directory)).ToList();
        var all = true;
        for (var i = 0; i < folders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await LookAtNowAsync(folders[i], leaveToWindows: true, _stopping.Token, counts: false).ConfigureAwait(false))
            {
                looked.Add(folders[i]);
            }
            else if (_server is { IsOnline: true })
            {
                all = false;
            }
            else
            {
                return true;
            }

            progress?.Invoke((int)((i + 1) * 100L / folders.Count));
        }

        return all;
    }

    private void ShowChecked(int? percent)
    {
        if (Interlocked.Exchange(ref _checkedPercent, percent ?? -1) != (percent ?? -1))
        {
            OnActivityChanged();
        }
    }

    /// <summary>
    /// A sync run as the interval starts one, now: the local changes, then a
    /// look at the folders that are due. Completes once that run has finished.
    /// </summary>
    public Task ScheduledSyncAsync() => _scheduler?.SyncNowAsync() ?? Task.CompletedTask;

    /// <summary>Until Explorer shows every sync state set so far, which opens the files one by one; for tests.</summary>
    internal Task WhenItemStatesShownAsync(TimeSpan timeout) => _itemStates.WhenIdleAsync(timeout);

    /// <summary>When each folder has its turn (tests).</summary>
    internal FolderPollSchedule PollSchedule => _pollSchedule;

    /// <summary>What Explorer shows for each file (tests).</summary>
    internal ItemStates ItemStates => _itemStates;

    /// <summary>How many folders the background sync keeps current (as of its last run).</summary>
    public int FoldersKeptCurrent => _keptCurrent.Item1.Count + _keptCurrent.Item2.Count;

    /// <summary>How many of those it lists within <paramref name="within"/> from now.</summary>
    public int FoldersDueWithin(TimeSpan within)
    {
        var (local, onlineOnly) = _keptCurrent;
        var runs = (int)Math.Min(1000, Math.Ceiling(within / _pollSchedule.Interval));
        return _pollSchedule.CountDueWithin(local, within) +
               Math.Min(_pollSchedule.CountDueWithin(onlineOnly, within), runs * OnlineOnlyPerRun);
    }

    /// <summary>
    /// The folders that hold what was changed or downloaded here are in use:
    /// the background sync looks at them every interval again.
    /// </summary>
    private void TouchFolderOf(string localPath)
    {
        var relative = Path.IsPathRooted(localPath) ? RelativeOf(localPath) : localPath.Replace('\\', '/');
        if (IsOutside(relative))
        {
            return;
        }

        // The item itself in case it is a folder, and the folder it is in.
        _pollSchedule.Touch(relative.Trim('/'));
        _pollSchedule.Touch(FolderPollSchedule.ParentOf(relative));
    }

    /// <summary>
    /// One sync run, as Nextcloud's: the local changes since the last run go
    /// to the server as one plan, then what listings found changed on the
    /// server is applied. A full run then looks at every listed folder too.
    /// One run at a time, so none of this runs beside another part of it; a
    /// look at a folder a window shows, or for a "sync now", comes in between
    /// (see <see cref="_listingGate"/>).
    /// </summary>
    private async Task RunAsync(bool full, CancellationToken cancellationToken)
    {
        // Not before the drive is watched: what is changed between the look
        // and the watch would be missed. The start asks for a full run.
        if (!_lookedAtStart.Task.IsCompleted && !(_started && full && LookAtStart()))
        {
            return;
        }

        if (full && ReferenceEquals(_capabilities, RemoteCapabilities.Unknown) && _server is { IsOnline: true })
        {
            await AskWhatTheRemoteCanDoAsync(cancellationToken).ConfigureAwait(false);
        }

        LookAtWholeDriveIfDue(full);

        QueueRetries();
        await SendLocalChangesAsync(cancellationToken).ConfigureAwait(false);
        if (_server is not { IsOnline: false })
        {
            _shown?.RunDone(); // offline, the folders wait on
        }

        foreach (var directory in _pendingDiffs.Keys.ToList())
        {
            using (await HoldAsync(_listingGate, cancellationToken).ConfigureAwait(false))
            {
                await ApplyServerChangesAsync(directory).ConfigureAwait(false);
            }
        }

        if (full)
        {
            await SyncRemoteAsync(cancellationToken).ConfigureAwait(false);
            _openProblems.ForgetGone();
        }

        LookForConflicts();
    }

    /// <summary>
    /// Sends the local changes reported since the last run as one plan (see
    /// <see cref="LocalChangePlanner"/>): moves and deletes in the order they
    /// were made (a folder's delete as one), new folders (parents first), then
    /// uploads, a few at a time. Offline nothing is sent and everything waits;
    /// a server that stops answering midway stops the run, and what is left
    /// waits for the next one. A delete that fails otherwise is over; another
    /// step is tried again later, each time after a longer wait
    /// (<see cref="UploadRetries"/>). A move keeps its changes meanwhile (the
    /// journal keeps them across a restart), and what is at or under its names
    /// waits with it: sent before it, an upload there would go to the old place.
    /// </summary>
    private async Task SendLocalChangesAsync(CancellationToken cancellationToken)
    {
        if (_changes.IsEmpty)
        {
            SetWaiting(0);
            ChangesCounted();
            return;
        }

        RecordMovedWithFolders();
        var pending = _changes.Pending();
        FinishFolderDeletes(pending);
        var plan = LocalChangePlanner.Plan(pending, this, DateTimeOffset.UtcNow);
        foreach (var dropped in plan.Dropped)
        {
            if (dropped.Reason is not null)
            {
                _log?.Invoke(dropped.Reason);
            }

            // Nothing to send (the client's own write, gone again, or with its
            // folder): no state stays on the file for it.
            ClearStates(dropped.Changes);
            _changes.Complete(dropped.Changes);
        }

        LookForUnsent();

        // Where something was really changed here (not the client's own
        // writes, which the plan dropped), the folder is in use. Asked of the
        // disk once per file: the same uploads are marked as waiting below.
        var changedUploads = plan.Uploads.Where(u => HasUnsyncedLocalChanges(u.LocalPath)).ToList();
        foreach (var path in plan.Steps.SelectMany(PathsOf)
                     .Concat(plan.Folders.Select(f => f.LocalPath))
                     .Concat(changedUploads.Select(u => u.LocalPath)))
        {
            TouchFolderOf(path);
        }

        if (_server is { IsOnline: false })
        {
            ReportKeptOffline(plan);
            ChangesCounted();
            _server.CheckNow();
            return;
        }

        SetWaiting(0);

        // Explorer shows an item, and the folder it is in, as syncing until it
        // is told that they are done.
        var underWay = new ItemsUnderWay(_itemChanged);

        // "Waiting to upload" is shown where the plan has something to send,
        // not for every file event: most of those are the client's own writes,
        // which the plan drops.
        foreach (var move in plan.Moves)
        {
            _itemStates.WaitingToUpload(move.NewLocalPath);
            underWay.Add(move.NewLocalPath);
        }

        // A folder made here is no placeholder until the server has it.
        foreach (var folder in plan.Folders.Where(f => Directory.Exists(f.LocalPath) && !_placeholders.QueryState(f.LocalPath).IsPlaceholder))
        {
            _itemStates.WaitingToUpload(folder.LocalPath);
            underWay.Add(folder.LocalPath);
        }

        foreach (var upload in changedUploads)
        {
            _itemStates.WaitingToUpload(upload.LocalPath);
            underWay.Add(upload.LocalPath);
        }

        // The folders something was sent to. Once the last upload to one is
        // over, a window that shows it has the whole folder looked at: only
        // the file itself was looked up (see UploadAsync), and what else the
        // server had there meanwhile, rclone's temporary file of it too, may
        // be gone. In no other folder would anyone see that.
        var sentTo = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        void UploadOver(string localPath)
        {
            if (underWay.Done(localPath) && Path.GetDirectoryName(localPath) is { } folder && sentTo.ContainsKey(folder))
            {
                _shown?.UploadsOver(folder);
            }
        }

        // New items found on the way (a folder moved in, or renamed before the
        // server had it) join the plan's later steps.
        var folders = new Queue<PlannedItem>(plan.Folders);
        var uploads = new List<PlannedItem>(plan.Uploads);
        void Follow(string localPath)
        {
            if (Directory.Exists(localPath))
            {
                folders.Enqueue(new PlannedItem(localPath, []));
                underWay.Add(localPath);
                AddSending(1);
            }
            else if (File.Exists(localPath) && !uploads.Any(u => LocalChanges.Same(u.LocalPath, localPath)))
            {
                uploads.Add(new PlannedItem(localPath, []));
                underWay.Add(localPath);
                AddSending(1);
            }
        }

        var held = new List<string>();
        bool IsHeld(params string[] paths) => paths.Any(path => held.Any(h => LocalChanges.IsAtOrUnder(path, h)));
        bool HoldsHeld(params string[] paths) => paths.Any(path => held.Any(h => LocalChanges.IsAtOrUnder(h, path)));
        bool WaitsItsTurn(string path) => _stepRetries.NextTry(path) is { } at && at > DateTimeOffset.UtcNow;

        var steps = plan.Steps.Count + plan.Folders.Count + plan.Uploads.Count;
        if (steps > 0)
        {
            _log?.Invoke(
                $"Local changes: {plan.Moves.Count()} move(s), {plan.Deletes.Count()} delete(s), " +
                $"{plan.Folders.Count} new folder(s), {plan.Uploads.Count} upload(s).");
        }

        SetSending(steps);
        ChangesCounted();
        IDisposable? noListing = null;
        try
        {
            if (plan.Steps.Count + plan.Folders.Count > 0)
            {
                if (_listingGate.CurrentCount == 0)
                {
                    _log?.Invoke("A folder is being listed: renames, deletes and new folders are sent once it is listed.");
                }

                noListing = await HoldAsync(_listingGate, cancellationToken).ConfigureAwait(false);
            }

            // In the order they were made here: each finds the server as this
            // PC was at that moment. One that waits (or fails) holds its
            // names, and those its changes went through, and with them every
            // later step that has to do with them: the next plan starts from
            // the same changes.
            foreach (var step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var paths = PathsOf(step);
                if (IsHeld(paths) || HoldsHeld(paths) || WaitsItsTurn(paths[^1]))
                {
                    held.AddRange(paths.Concat(ChangedPaths(step.From)));
                    AddSending(-1);
                }
                else if (!await (step is PlannedMove move ? MoveStepAsync(move, Follow) : DeleteStepAsync((PlannedDelete)step)).ConfigureAwait(false))
                {
                    held.AddRange(paths.Concat(ChangedPaths(step.From)));
                }

                underWay.Done(paths[^1]);
            }

            while (folders.TryDequeue(out var folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsHeld(folder.LocalPath))
                {
                    AddSending(-1);
                    underWay.Done(folder.LocalPath);
                    continue;
                }

                await StepAsync(folder.From, $"Upload failed for folder '{RelativeOf(folder.LocalPath)}'", "Creating the folder on the server failed.", async () =>
                {
                    foreach (var inside in await CreateRemoteFolderAsync(folder.LocalPath).ConfigureAwait(false))
                    {
                        Follow(inside);
                    }
                }, folder.LocalPath).ConfigureAwait(false);
                underWay.Done(folder.LocalPath);
            }

            // All of them are known now. Before a folder is listed again.
            foreach (var upload in uploads)
            {
                _beingSent[upload.LocalPath] = 0;
            }

            noListing?.Dispose();
            using var slots = new SemaphoreSlim(ParallelUploads);
            await Task.WhenAll(uploads.Select(async upload =>
            {
                if (IsHeld(upload.LocalPath))
                {
                    AddSending(-1);
                    UploadOver(upload.LocalPath);
                    return;
                }

                await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await StepAsync(upload.From, $"Upload failed for '{upload.LocalPath}'", "Upload failed.", async () =>
                    {
                        try
                        {
                            if (await UploadAsync(upload.LocalPath, cancellationToken).ConfigureAwait(false))
                            {
                                sentTo[Path.GetDirectoryName(upload.LocalPath)!] = 0;
                            }
                        }
                        catch (Exception ex) when (ex is not (IOException or OperationCanceledException))
                        {
                            // Not the file here: some of it may have been on
                            // the server for a while.
                            sentTo[Path.GetDirectoryName(upload.LocalPath)!] = 0;
                            throw;
                        }
                        catch (Exception ex) when (ex is LocalFileGoneException || (ex is FileNotFoundException or DirectoryNotFoundException && !File.Exists(upload.LocalPath)))
                        {
                            // Renamed or deleted here while it was sent (or
                            // saved over before rclone read it): that change
                            // was recorded, and the next run sends it.
                            _log?.Invoke($"'{RelativeOf(upload.LocalPath)}' was renamed, deleted or saved over here before it was sent; the next run sends that change.");
                            if (File.Exists(upload.LocalPath))
                            {
                                _changes.Changed(upload.LocalPath);
                                _itemStates.WaitingToUpload(upload.LocalPath);
                            }
                        }
                    }, upload.LocalPath).ConfigureAwait(false);
                    await ShowWaitsForServerVersionAsync(upload.LocalPath).ConfigureAwait(false);
                    UploadOver(upload.LocalPath);
                }
                finally
                {
                    _beingSent.TryRemove(upload.LocalPath, out _);
                    slots.Release();
                }
            })).ConfigureAwait(false);
        }
        catch (Exception ex) when (_server is not null && ServerConnection.IsUnreachable(ex))
        {
            // The step that met it took the drive offline then (StepAsync).
            ReportKeptOffline(LocalChangePlanner.Plan(_changes.Pending(), this, DateTimeOffset.UtcNow));
        }
        finally
        {
            noListing?.Dispose();
            _beingSent.Clear(); // those that did not get their turn
            SetSending(0);
            LookForUnsent();
        }
    }

    /// <summary>
    /// Removes the empty folders Explorer left behind of those the user
    /// deleted (<see cref="LocalChangePlanner.LeftBehind"/>), so that they go
    /// here and, as the folder is gone then, on the server. Only the folder
    /// that was reported (by its file id), and only an empty one: Windows
    /// refuses the others. One Windows has not had listed only looks empty
    /// from here, and stays.
    /// </summary>
    private void FinishFolderDeletes(IReadOnlyList<LocalChange> pending)
    {
        // One still being deleted now is looked at again by the next run.
        foreach (var folder in LocalChangePlanner.LeftBehind(pending, _leftBehind))
        {
            if (_placeholders.QueryState(folder.LocalPath) is not { IsPlaceholder: true, Partial: false } state || state.FileId != folder.FileId)
            {
                continue;
            }

            try
            {
                LocalDelete.EmptyFolder(folder.LocalPath);
                _log?.Invoke($"'{folder.RemotePath}' was deleted here, but Windows left the empty folder: removed it.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not empty, or in use: it stays for now.
            }
        }
    }

    /// <summary>The names a step has to do with; its wait is kept by the last one.</summary>
    private static string[] PathsOf(PlannedStep step) => step switch
    {
        PlannedMove move => [move.OldLocalPath, move.NewLocalPath],
        PlannedDelete delete => [delete.LocalPath],
        _ => [],
    };

    /// <summary>A move of the plan; what it finds still to be sent joins the run's later steps (<paramref name="follow"/>).</summary>
    private Task<bool> MoveStepAsync(PlannedMove move, Action<string> follow) =>
        StepAsync(move.From, $"Rename propagation failed for '{ServerName(move.OldLocalPath, move.IsDirectory)}'", "Renaming it on the server failed.", async () =>
        {
            var moved = await RenameRemoteAsync(move).ConfigureAwait(false);

            // Sent under its new name: a file the server never had. Or one
            // whose edit failed and waits under the old name. Or one with a
            // change not sent yet, as the start of the service would find: an
            // edit made just before the rename. Or renamed while its first
            // upload was on its way, or just as it finished, before it was
            // made a placeholder; the upload step makes it one (and sends it
            // only if it changed since).
            if (!moved || (File.Exists(move.NewLocalPath) &&
                           (_retries.Has(move.OldLocalPath) || HasUnsyncedLocalChanges(move.NewLocalPath))))
            {
                follow(move.NewLocalPath);
                if (File.Exists(move.NewLocalPath))
                {
                    ForgetNotSent(move.OldLocalPath);
                }
            }
        }, waitsAt: move.NewLocalPath);

    private Task<bool> DeleteStepAsync(PlannedDelete delete) =>
        StepAsync(delete.From, $"Delete propagation failed for '{ServerName(delete.LocalPath, delete.IsDirectory)}'", "Deleting it on the server failed.", async () =>
        {
            await HandleRemoteDeleteAsync(delete).ConfigureAwait(false);
            ForgetNotSent(delete.LocalPath);
        }, waitsAt: delete.LocalPath);

    /// <summary>An item of a step, as the store and the log name it (a folder ends in '/').</summary>
    private string ServerName(string localPath, bool isDirectory) => RelativeOf(localPath) + (isDirectory ? "/" : "");

    /// <summary>
    /// How often a file that was lost on its way (the connection broke, and
    /// the server said nothing) is sent again at once: each time looked at
    /// first, which rclone's own tries do not do (see <see cref="ServerChanges"/>).
    /// What fails after that waits (<see cref="UploadRetries"/>).
    /// </summary>
    private const int Resends = 2;

    /// <summary>The drive's rclone, asked over its rc API.</summary>
    private RcloneRcClient Rc => _rc ??= new RcloneRcClient(_rclone);

    /// <summary>
    /// Every change this client makes to the server goes through this: look,
    /// act, and look again when the answer is in doubt, so that nothing
    /// another device put there is written over or deleted (see <see cref="ServerChanges"/>).
    /// </summary>
    private ServerChanges Guarded => _guarded ??= new ServerChanges(
        (path, cancellationToken) => Rc.StatAsync(_remote, path, Listing(), cancellationToken),
        ex => _server is not null && ServerConnection.IsUnreachable(ex),
        _log);

    private ServerChanges? _guarded;

    /// <summary>
    /// Runs something that asks the server. If it fails because the server is
    /// down, it fails as that (<see cref="ServerConnection.AskAsync{T}"/>),
    /// also where a tunnel or a proxy answers in the server's place.
    /// </summary>
    private Task<T> AskServerAsync<T>(Func<Task<T>> request, CancellationToken cancellationToken) =>
        _server is { } server ? server.AskAsync(request, cancellationToken) : request();

    private Task AskServerAsync(Func<Task> request, CancellationToken cancellationToken) =>
        AskServerAsync(
            async () =>
            {
                await request().ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    /// <summary>
    /// One step of the plan. Its changes are done with once it has run, or
    /// failed for any reason but an unreachable server; a move that failed and
    /// could not be undone here keeps them, and is tried again after its wait. A failure is
    /// shown on the file (except while offline, when it is still waiting to
    /// upload). True when it ran.
    /// </summary>
    /// <param name="failure">What failed, for the log.</param>
    /// <param name="failed">What failed, for the user: "Upload failed."</param>
    /// <param name="sent">The file or folder the step sends: tried again later if it fails.</param>
    /// <param name="waitsAt">A move or delete: the path its wait is kept by, if it fails.</param>
    private async Task<bool> StepAsync(IReadOnlyList<LocalChange> from, string failure, string failed, Func<Task> step, string? sent = null, string? waitsAt = null)
    {
        var done = true;
        try
        {
            // Offline since the run began: no more is asked of the server.
            if (_server is { IsOnline: false } offline)
            {
                throw new ServerUnreachableException(offline.OfflineReason ?? "offline");
            }

            await AskServerAsync(step, _stopping.Token).ConfigureAwait(false);
            if (sent is not null)
            {
                _retries.Forget(sent);
                _transfers.RemoveNotSent(path => LocalChanges.Same(LocalPathOf(path), sent));
            }

            if (waitsAt is not null)
            {
                _stepRetries.Forget(waitsAt);
            }

            ClearStates(from);
        }
        catch (IOException ex) when (sent is not null && IsInUse(ex))
        {
            var isNew = _retries.InUse(sent);
            if (File.Exists(sent))
            {
                _itemStates.OpenElsewhere(sent);
                _transfers.NotSent(RelativeOf(sent), SizeOf(sent), TransferState.Waiting, null, null);
            }

            if (isNew)
            {
                _log?.Invoke($"'{RelativeOf(sent)}' is open in another program; it is sent once that closes it.");
            }
        }
        catch (Exception ex) when (_server is not null && ServerConnection.IsUnreachable(ex))
        {
            // Now, not when the run ends: its other uploads can take long, and
            // the server may be back by then. (One that a check found out has
            // taken the drive offline already.)
            if (ex is not ServerUnreachableException && !_stopping.IsCancellationRequested)
            {
                _server.Failed(ex.Message);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A rename or delete that failed is given up. The server keeps
            // its item, and so does this PC (see UndoMoveHere; a deleted one
            // comes back). An upload is tried again after its wait, and so is
            // a rename that could not be undone here.
            var givenUp = ex is GivenUpException;

            // Reported once; a later try that fails the same way is only
            // logged. The user is notified of what is not tried again, or not
            // before a day is over, and of what still fails after a day.
            var told = false;
            var notify = givenUp || (sent is null && waitsAt is null);
            if (sent is not null)
            {
                (var retry, var isNew, notify) = _retries.Failed(sent, ex.Message, ChangedHere(sent));
                told = !isNew;
                if (File.Exists(sent))
                {
                    _transfers.NotSent(RelativeOf(sent), SizeOf(sent), TransferState.Failed, retry.Reason, retry.At);
                }

                _log?.Invoke($"'{RelativeOf(sent)}' is tried again in {retry.Wait}.");
            }
            else if (waitsAt is not null && !givenUp)
            {
                (var retry, var isNew, notify) = _stepRetries.Failed(waitsAt, ex.Message);
                told = !isNew;
                _log?.Invoke($"'{RelativeOf(waitsAt)}' is tried again in {retry.Wait}.");
            }
            else if (waitsAt is not null)
            {
                _stepRetries.Forget(waitsAt);
                _log?.Invoke($"The server keeps it: '{RelativeOf(waitsAt)}' is not tried again.");
            }

            done = waitsAt is null || givenUp;

            // Marked before it is told: the app, told, lists them. What is
            // here as the server has it again needs no mark.
            if (givenUp)
            {
                ClearStates(from);
            }

            var problem = $"{failed} {ProblemText.Reason(ex.Message)}";
            foreach (var localPath in ChangedPaths(from).Append(sent ?? "").Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if ((File.Exists(localPath) || Directory.Exists(localPath)) && !(givenUp && _store.GetByLocalPath(localPath) is not null))
                {
                    _itemStates.CouldNotSync(localPath, ex.Message, problem);
                }
            }

            if (notify)
            {
                ReportGivenUp($"{failure}: {ex.Message}");
            }
            else if (told)
            {
                _log?.Invoke($"{failure}, again: {ex.Message}");
            }
            else
            {
                ReportProblem($"{failure}: {ex.Message}");
            }
        }

        if (done)
        {
            _changes.Complete(from);
        }

        AddSending(-1);
        return done;
    }

    /// <summary>When a file or folder was last written or made here, whichever is later; null if that can't be told.</summary>
    private static DateTimeOffset? ChangedHere(string localPath)
    {
        try
        {
            var (written, made) = (File.GetLastWriteTimeUtc(localPath), File.GetCreationTimeUtc(localPath));
            var changed = written > made ? written : made;
            return changed.Year > 1601 ? changed : null; // 1601: it is not there
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The local paths a plan step touched (a rename has both names).</summary>
    private static IEnumerable<string> ChangedPaths(IReadOnlyList<LocalChange> from)
    {
        foreach (var change in from)
        {
            yield return change.LocalPath;
            if (change.NewLocalPath is not null)
            {
                yield return change.NewLocalPath;
            }
        }
    }

    /// <summary>
    /// Done with <paramref name="from"/>: their files show no state, unless
    /// another change of the file still waits (one reported again while this
    /// was sent, or put back because the file was still downloading), or the
    /// step found a conflict it could not keep a copy of, and marked it.
    /// </summary>
    private void ClearStates(IReadOnlyList<LocalChange> from)
    {
        foreach (var localPath in ChangedPaths(from).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_changes.HasChangeFor(localPath, from) && !_notCopiedAside.ContainsKey(localPath))
            {
                _itemStates.Clear(localPath);
            }
        }
    }

    /// <summary>
    /// The file reached the server, or has nothing to send: it shows no
    /// state, unless a change of it still waits. Inside a plan step that is
    /// the step's own change, so the step clears it once done (ClearStates).
    /// </summary>
    private void ClearState(string localPath)
    {
        _notCopiedAside.TryRemove(localPath, out _);
        if (!_changes.HasChangeFor(localPath))
        {
            _itemStates.Clear(localPath);
        }
    }

    /// <summary>Says once per change what waits for the server, as before, and counts it.</summary>
    private void ReportKeptOffline(LocalChangePlan plan)
    {
        SetWaiting(plan.Steps.Count + plan.Folders.Count +
                   plan.Uploads.Count(u => HasUnsyncedLocalChanges(u.LocalPath)));

        bool First(IReadOnlyList<LocalChange> from)
        {
            lock (_reportedOffline)
            {
                return from.Count(c => _reportedOffline.Add(c.Seq)) > 0;
            }
        }

        foreach (var move in plan.Moves.Where(m => First(m.From)))
        {
            _log?.Invoke($"Offline: '{ServerName(move.OldLocalPath, move.IsDirectory)}' is renamed to '{RelativeOf(move.NewLocalPath)}' on the server once it answers.");
        }

        foreach (var delete in plan.Deletes.Where(d => First(d.From)))
        {
            _log?.Invoke($"Offline: '{ServerName(delete.LocalPath, delete.IsDirectory)}' is deleted on the server once it answers.");
        }

        foreach (var folder in plan.Folders.Where(f => First(f.From)))
        {
            _log?.Invoke($"Offline: folder '{RelativeOf(folder.LocalPath)}' is created on the server once it answers.");
        }

        foreach (var upload in plan.Uploads.Where(u => HasUnsyncedLocalChanges(u.LocalPath) && First(u.From)))
        {
            // FileSystemWatcher is not guaranteed to report edits made through
            // a hydrated Cloud Files placeholder. The offline plan is the
            // authoritative point at which we know the upload is waiting, so
            // also set the Explorer state here.
            _itemStates.WaitingToUpload(upload.LocalPath);
            _log?.Invoke($"Offline: '{RelativeOf(upload.LocalPath)}' is uploaded once the server answers.");
        }
    }

    LocalItem? ILocalSide.Find(string localPath)
    {
        if (Directory.Exists(localPath))
        {
            return new LocalItem(true, _placeholders.QueryState(localPath).FileId);
        }

        return File.Exists(localPath)
            ? new LocalItem(false, _placeholders.QueryState(localPath).FileId)
            : null;
    }

    string? ILocalSide.NameOf(string localPath) => LocalFileVersion.NameAt(localPath);

    bool ILocalSide.Has(long fileId) => LocalFileVersion.FindIn(_syncRootPath, fileId) is not null;

    bool ILocalSide.IsBeingRead(string localPath) => _connection?.IsBeingRead(localPath) == true;

    bool ILocalSide.IsOwnWrite(string localPath) => IsProviderWrite(localPath) && !HasUnsyncedLocalChanges(localPath);

    /// <summary>
    /// A delete Cloud Files reported. One the server made, carried out here,
    /// is not sent back.
    /// </summary>
    private void RecordNotifiedDelete(string localPath, string remotePath, long fileId, bool isDirectory)
    {
        if (!IsServerDelete(remotePath))
        {
            lock (_reporting)
            {
                RecordMoved(LocalChanges.MovedWithFolder(_changes.Pending(), fileId, localPath, IsInNewFolder));
                if (isDirectory)
                {
                    RecordMovedWithFolders(localPath);
                }

                _changes.Deleted(localPath, remotePath, fileId, isDirectory);
            }

            ClearState(localPath);
        }
    }

    /// <summary>Before the delete of a folder is recorded: what went elsewhere with a new folder in it was moved, not deleted.</summary>
    private void RecordMovedWithFolders(string localFolder, bool isNameOfAnother = false) =>
        LocalChanges.MovedWithFolders(
            _changes.Pending(), localFolder, isNameOfAnother ? null : folder => _store.GetWithFileIdIn(ServerPathFor(folder)), id => LocalFileVersion.FindIn(_syncRootPath, id), IsInNewFolder)
            .ForEach(RecordMoved);

    /// <summary>Before a plan, which looks at the drive as it is now: that a new folder was moved is told only after it was.</summary>
    private void RecordMovedWithFolders()
    {
        lock (_reporting)
        {
            LocalChanges.MovedWithFolders(_changes.Pending(), id => LocalFileVersion.FindIn(_syncRootPath, id), IsInNewFolder).ForEach(RecordMoved);
        }
    }

    private void RecordMoved(MovedItem? item)
    {
        if (item is not null)
        {
            _log?.Invoke($"'{RelativeOf(item.From)}' is '{RelativeOf(item.To)}' by now: moved with its folder.");
            _changes.Renamed(item.From, item.To, item.RemotePath, null, item.FileId);
        }
    }

    /// <summary>Whether the folder it is in was made here and is not synced yet. (What is in a synced folder goes with that.)</summary>
    private bool IsInNewFolder(string localPath) =>
        Path.GetDirectoryName(localPath) is { } folder && LocalChanges.IsUnder(folder, _syncRootPath) && !_placeholders.QueryState(folder).IsPlaceholder;

    /// <summary>
    /// A rename Cloud Files reported, before it happens. A file that has the
    /// new name is replaced by it: deleted first, for the server too.
    /// </summary>
    private void RecordNotifiedRename(string oldLocalPath, string newLocalPath, string remotePath, SyncRootConnection.RenameSource? source, long fileId)
    {
        if (!LocalChanges.Same(oldLocalPath, newLocalPath) && File.Exists(newLocalPath))
        {
            // By its own name, which can have another case.
            var replaced = Path.Combine(Path.GetDirectoryName(newLocalPath)!, LocalFileVersion.NameAt(newLocalPath) ?? Path.GetFileName(newLocalPath));
            _changes.Deleted(replaced, RelativeOf(replaced), _placeholders.QueryState(replaced).FileId, isDirectory: false);
        }

        _conflicts.Renamed(oldLocalPath, newLocalPath);
        lock (_reporting)
        {
            RecordMoved(LocalChanges.MovedWithFolder(_changes.Pending(), fileId, oldLocalPath, IsInNewFolder));
            _changes.Renamed(oldLocalPath, newLocalPath, remotePath, source, fileId);
        }
    }

    /// <summary>
    /// One background sync run, the counterpart of a Nextcloud sync run's
    /// remote discovery for the folders this PC has listed. Each is kept
    /// current: listed, parents first, one at a time,
    /// never recursively, and what changed on the server is applied: new items
    /// appear, changed files take the new version (keeping a local edit as a
    /// conflict copy), and deleted ones go. Not every one at every run: the
    /// server has no cheap way to say that nothing changed (Nextcloud asks for
    /// one ETag), so a folder whose listing keeps coming back the same is
    /// listed less and less often, and at every run again once it changes or
    /// is used here (<see cref="FolderPollSchedule"/>). Coming back online makes
    /// it every folder's turn; "sync now" looks at them all beside the runs
    /// (<see cref="CheckNowAsync"/>). Folders that hold something local (the root,
    /// a pinned folder, a downloaded, kept or edited file) come first; of those
    /// that hold nothing, a run takes the few that waited longest
    /// (<see cref="OnlineOnlyPerRun"/>). Folders never opened are left
    /// to be listed when they are; one that was is never given on-demand
    /// population again, as a folder with contents that Windows takes for not
    /// listed cannot be deleted in Explorer: it is not looked into, does not
    /// go, and nothing says so. A folder a window shows is looked at on its
    /// own, whatever it holds (<see cref="ShownFolders"/>). Offline, nothing is
    /// asked; the connection check runs instead.
    /// </summary>
    private async Task SyncRemoteAsync(CancellationToken cancellationToken)
    {
        if (_server is { IsOnline: false })
        {
            _server.CheckNow();
            return;
        }

        // The run sent the local changes before this, so no listing takes
        // what they change for the server's current state.
        var local = LocalDirectories(out var keptNotHere, out var marked);
        FreeMarked(marked);
        var listed = ListedDirectories().ToList();
        var keptCurrent = listed.Where(directory => local.Contains(directory) || IsPinnedFolder(directory)).ToList();
        var onlineOnly = listed.Except(keptCurrent, StringComparer.Ordinal).ToList();
        _keptCurrent = new(keptCurrent, onlineOnly);
        _keptVersions.DropUnless(path => _store.GetByRemotePath(path) is { } row && IsKept(row.LocalPath));
        foreach (var path in _keptFailures.Keys.Concat(_editsAside.Keys).Where(path => !IsKept(path)))
        {
            ForgetKeptFailure(path);
        }

        _pollSchedule.Retain(listed.ToHashSet(StringComparer.OrdinalIgnoreCase));

        // Not the top folder: the watch has it open, and every run lists it.
        _reads?.Follow(listed.Where(directory => directory.Length > 0).Select(LocalPathOf));

        // A folder the server no longer had is not listed any more once the
        // folder above removed it here: forgotten, so one of that name that
        // comes back and goes again is not said to be a problem at once.
        using (await HoldAsync(_listingGate, cancellationToken).ConfigureAwait(false))
        {
            _notFound.IntersectWith(listed);
        }

        // Those that are due; one whose listing has not changed for a while
        // waits longer each time (see FolderPollSchedule).
        if (!await _pollSchedule.RunAsync(keptCurrent, RefreshInTurnAsync, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // What "Always keep on this device" was asked for and is still to come
        // (a download that failed, or a file made by a listing), as each of
        // Nextcloud's runs downloads its kept files that are online-only.
        keptNotHere.ForEach(DownloadIfKept);

        var since = System.Diagnostics.Stopwatch.StartNew();
        await _pollSchedule.CheckAsync(
            _pollSchedule.LongestDue(onlineOnly, OnlineOnlyPerRun)
                .TakeWhile(_ => since.Elapsed <= ListedWhileARunWaits || _scheduler is not { IsRunWaiting: true }),
            RefreshInTurnAsync,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The folders a sync run keeps listing, as server paths ("" for the
    /// root): each holds, at any depth below it, something whose local copy a
    /// server change could not simply replace or drop: a downloaded, kept or
    /// edited file, a plain local file, or a change made here not sent yet.
    /// Any depth, so a server delete or rename of a folder above a downloaded
    /// file is still seen. Worked out once per run (see
    /// <see cref="LocalDirectories(SqliteMetadataStore, Func{string, bool})"/>).
    /// A pinned folder counts too; that is checked per listed folder
    /// (<see cref="IsPinnedFolder"/>).
    /// </summary>
    /// <param name="keptNotHere">The kept files found online-only by the same lookups.</param>
    /// <param name="marked">The files on this PC found marked "Free up space" by them.</param>
    private HashSet<string> LocalDirectories(out List<string> keptNotHere, out List<string> marked)
    {
        var (missing, toFree) = (new List<string>(), new List<string>());
        var keptFolders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var local = LocalDirectories(_store, path =>
        {
            if (CloudPlaceholderService.AttributesOf(path) is not { } attributes)
            {
                return false;
            }

            if (CloudPlaceholderService.HasLocalData(attributes))
            {
                if (IsToFree(attributes))
                {
                    toFree.Add(path);
                }

                return true;
            }

            if (IsKept(path, attributes, keptFolders))
            {
                missing.Add(path);
            }

            return false;
        });
        keptNotHere = missing;
        marked = toFree;
        foreach (var change in _changes.Pending())
        {
            foreach (var path in change.NewLocalPath is null ? [change.LocalPath] : new[] { change.LocalPath, change.NewLocalPath })
            {
                var relative = RelativeOf(path);
                if (!IsOutside(relative))
                {
                    // The item itself, in case it is a folder, and every folder above it.
                    AddWithParents(local, relative);
                }
            }
        }

        return local;
    }

    /// <summary>
    /// The folders holding local data at any depth, from one pass over the
    /// store: a file whose data is on this PC by its attributes (one lookup
    /// each, no handle opened), be it downloaded, edited or a plain file the
    /// store knows.
    /// </summary>
    internal static HashSet<string> LocalDirectories(
        SqliteMetadataStore store,
        Func<string, bool> hasLocalData)
    {
        // The root is always kept current: it is what Explorer opens first.
        var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { string.Empty };
        foreach (var row in store.GetAll())
        {
            if (row.IsDirectory)
            {
                continue;
            }

            if (hasLocalData(row.LocalPath))
            {
                AddWithParents(local, FolderPollSchedule.ParentOf(row.RemotePath));
            }
        }

        return local;
    }

    /// <summary>
    /// "Always keep on this device", on the file itself or on a folder it is
    /// in. The nearest that says either way counts: a file in a kept folder
    /// can be freed up on its own. (Explorer marks what is in a folder too,
    /// and Windows what is made in it later; <c>attrib +P</c> only the folder.)
    /// </summary>
    /// <param name="folders">What is known of folders already, for a look at many files.</param>
    private bool IsKept(string localPath, FileAttributes attributes, Dictionary<string, bool>? folders = null)
    {
        if ((attributes & (PinnedAttribute | UnpinnedAttribute)) != 0)
        {
            return (attributes & PinnedAttribute) != 0;
        }

        if (Path.GetDirectoryName(localPath) is not { } folder || !LocalChanges.IsAtOrUnder(folder, Path.TrimEndingDirectorySeparator(_syncRootPath)))
        {
            return false;
        }

        if (folders is null || !folders.TryGetValue(folder, out var kept))
        {
            kept = CloudPlaceholderService.AttributesOf(folder) is { } own && IsKept(folder, own, folders);
            folders?.Add(folder, kept);
        }

        return kept;
    }

    private bool IsKept(string localPath) =>
        CloudPlaceholderService.AttributesOf(localPath) is { } attributes && IsKept(localPath, attributes);

    /// <summary>"Always keep on this device" on the folder itself.</summary>
    private bool IsPinnedFolder(string directory) => directory.Length > 0 && IsPinned(LocalPathOf(directory));

    /// <summary>"Always keep on this device" on the file or folder itself.</summary>
    private static bool HasPin(string localPath) =>
        CloudPlaceholderService.AttributesOf(localPath) is { } attributes && (attributes & PinnedAttribute) != 0;

    internal static bool IsPinned(string localDirectory)
    {
        try
        {
            return Directory.Exists(localDirectory) && (File.GetAttributes(localDirectory) & PinnedAttribute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: treat it as local rather than risk missing a change.
            return true;
        }
    }

    /// <summary>Adds a folder and every folder above it, up to the root.</summary>
    private static void AddWithParents(HashSet<string> folders, string relative)
    {
        // A folder already there came with its parents.
        for (var folder = relative.Trim('/'); folders.Add(folder) && folder.Length > 0; folder = FolderPollSchedule.ParentOf(folder))
        {
        }
    }

    /// <summary>
    /// The folders Windows has had listed (fully populated directory
    /// placeholders; the platform keeps that state on disk), parents first.
    /// </summary>
    private IEnumerable<string> ListedDirectories() =>
        _store.GetDirectories()
            .Select(row => row.RemotePath.TrimEnd('/'))
            .Prepend(string.Empty)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(directory => directory.Length == 0 ? 0 : directory.Count(c => c == '/') + 1)
            .Where(directory => IsListed(LocalPathOf(directory)));

    private bool IsListed(string localDirectory) =>
        Directory.Exists(localDirectory) &&
        _placeholders.QueryState(localDirectory) is { IsPlaceholder: true, Partial: false };

    private string LocalPathOf(string relative) =>
        relative.Length == 0
            ? _syncRootPath
            : Path.Combine(_syncRootPath, relative.TrimEnd('/').Replace('/', Path.DirectorySeparatorChar));

    private async Task<FolderCheck> RefreshInTurnAsync(string directory, CancellationToken cancellationToken)
    {
        using (await HoldAsync(_listingGate, cancellationToken).ConfigureAwait(false))
        {
            return await RefreshDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IDisposable> HoldAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateHold(gate);
    }

    /// <summary>
    /// A look at a folder a window shows or a program reads (see
    /// <see cref="ShownFolders"/>). One Windows has not had listed yet, or is to
    /// list again when it is read, is left to that: it is read.
    /// </summary>
    private Task<bool> LookAtShownAsync(string directory, CancellationToken cancellationToken) =>
        LookAtNowAsync(directory, leaveToWindows: true, cancellationToken);

    /// <summary>
    /// Lists a folder now, beside the runs, and applies what changed, as a
    /// run does. With <paramref name="leaveToWindows"/>, one Windows has not
    /// had listed yet, or is to list again when it is read, is left to that.
    /// False, to be asked again after the next run, while offline, or while
    /// the folder itself (or one above it) was renamed or deleted here and
    /// that is not sent yet. What was renamed or deleted in it is no reason
    /// to wait, which could be for as long as a large upload takes: the
    /// listing leaves those items alone.
    /// </summary>
    /// <param name="counts">False where it leaves the folder's turns as they are. One that can't be listed is tried again soon all the same.</param>
    private async Task<bool> LookAtNowAsync(string directory, bool leaveToWindows, CancellationToken cancellationToken, bool counts = true)
    {
        await _lookedAtStart.Task.WaitAsync(cancellationToken).ConfigureAwait(false); // as a run does
        if (_server is not { IsOnline: true } server)
        {
            _server?.CheckNow();
            return false;
        }

        using (await HoldAsync(_listingGate, cancellationToken).ConfigureAwait(false))
        {
            var localDirectory = LocalPathOf(directory);
            if (_changes.IsPending(localDirectory))
            {
                return false;
            }

            if (!server.IsOnline)
            {
                return false;
            }

            // False where that finds the server gone: again once it is back.
            return (leaveToWindows && !IsListed(localDirectory)) ||
                   await _pollSchedule.CheckAsync([directory], (folder, token) => RefreshDirectoryAsync(folder, token, counts), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A download found the server has another version of a file than its
    /// placeholder describes, and failed (see <see cref="ServerFileChangedException"/>):
    /// the folder it is in is listed now, so its placeholder takes that
    /// version and the file opens with it next time. Its turn could be far
    /// off (<see cref="FolderPollSchedule"/>). Unlike a look at a folder a
    /// window shows, one Windows has not had listed is listed too: a program
    /// that opens the file by its path does not open the folder. One look per
    /// folder at a time.
    /// </summary>
    private void LookAgainAtFolderOf(string remotePath)
    {
        var directory = FolderPollSchedule.ParentOf(remotePath);
        if (_stopping.IsCancellationRequested || !_lookingAgain.TryAdd(directory, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                _log?.Invoke($"'{remotePath}' changed on the server since '{directory}' was listed; looking at it again.");
                await LookAtNowAsync(directory, leaveToWindows: false, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                // Stopping.
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Looking at '{directory}' again failed: {ex.Message}");
            }
            finally
            {
                _lookingAgain.TryRemove(directory, out _);
            }
        });
    }

    /// <summary>
    /// The server path of a folder a window shows; null when it is not in the
    /// drive, or not known (one made here, or renamed and not sent yet).
    /// </summary>
    private string? ShownDirectoryOf(string localFolder)
    {
        var root = Path.TrimEndingDirectorySeparator(_syncRootPath);
        if (LocalChanges.Same(localFolder, root))
        {
            return string.Empty;
        }

        return LocalChanges.IsUnder(localFolder, root) && _store.GetByLocalPath(localFolder) is { IsDirectory: true } row
            ? row.RemotePath.TrimEnd('/')
            : null;
    }

    /// <summary>
    /// Lists one listed folder and applies what changed.
    /// <see cref="FolderCheck.Unreachable"/> when the server could not be
    /// reached: the drive is offline and the run stops.
    /// <see cref="FolderCheck.NotFound"/> when the server has no such folder
    /// any more: the run then lists the folder above, which removes it here.
    /// </summary>
    /// <param name="counts">False for a "sync now" (see <see cref="ListNewRemoteEntriesAsync"/>).</param>
    private async Task<FolderCheck> RefreshDirectoryAsync(string directory, CancellationToken cancellationToken, bool counts = true)
    {
        if (!Directory.Exists(LocalPathOf(directory)))
        {
            _notFound.Remove(directory);
            return FolderCheck.Gone; // removed by a listing above it in this run
        }

        IReadOnlyList<PlaceholderEntry> entries;
        var askedAt = DateTimeOffset.UtcNow;
        try
        {
            // Only a drive that is stopping has none any more.
            var server = _server ?? throw new OperationCanceledException(cancellationToken);
            entries = await server.RunAsync(
                token => ListNewRemoteEntriesAsync(directory, token, counts: counts),
                SyncRootConnection.BackgroundListingLimit,
                $"the listing of '{directory}'",
                cancellationToken).ConfigureAwait(false);
            _server?.Succeeded();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = ex.Message;
            if (ServerConnection.IsUnreachable(ex))
            {
                _server?.Failed(reason);
                return FolderCheck.Unreachable;
            }

            // Deleted or renamed on the server since the folder above was
            // last listed (which can be a while ago: see
            // FolderPollSchedule): the run lists that one now, and its
            // listing removes this folder here. Said as a problem only
            // if the folder above still lists it. A "sync now" leaves saying
            // so to the folder's own turn: it looks beside the runs, and its
            // look and theirs can both come before that of the folder above.
            if (directory.Length > 0 && IsNotFound(ex) && (!counts || _notFound.Add(directory)))
            {
                _log?.Invoke($"The server no longer has '{directory}'; looking at the folder above it.");
                return FolderCheck.NotFound;
            }

            _openProblems.NotListed(directory, $"The folder could not be checked for changes on the server. {ProblemText.Reason(reason)}");
            ReportProblem($"Background sync could not list '{directory}' ({reason}); the next run tries again.");
            return IsNotFound(ex) && directory.Length > 0 ? FolderCheck.NotFound : FolderCheck.Failed;
        }

        _notFound.Remove(directory);

        if (entries.Count > 0)
        {
            var items = entries
                .Select(entry => new RcloneItemMetadata(
                    entry.FileIdentity,
                    directory.Length == 0 ? entry.RelativeName : $"{directory}/{entry.RelativeName}",
                    entry.Size,
                    entry.ModifiedUtc,
                    entry.IsDirectory))
                .ToList();
            var result = _placeholders.CreatePlaceholders(_syncRootPath, items);
            _log?.Invoke(
                $"Server added in '{directory}': {string.Join(", ", entries.Select(e => e.RelativeName))}" +
                (result.Failed > 0 ? $" ({result.Failed} could not be shown: {string.Join("; ", result.Errors)})." : "."));

            foreach (var (path, why) in result.NotCreated)
            {
                _openProblems.NotTaken(path, $"It is on the server, but could not be shown here. {why}");
            }

            // A window open on the folder would not show them: Explorer is
            // not told of placeholders made this way.
            if (result.Created > 0)
            {
                _folderChanged(LocalPathOf(directory));
            }

            foreach (var item in items.Where(item => !item.IsDirectory))
            {
                DownloadIfKept(LocalPathOf(item.RelativePath));
            }
        }

        await ApplyServerChangesAsync(directory).ConfigureAwait(false);
        MarkFolderInSync(directory, askedAt);
        return FolderCheck.Listed;
    }

    /// <summary>
    /// A folder the server has just listed, with no change of its own waiting,
    /// is in sync. One that is not marked so gets the mark back, whatever took
    /// it, as Nextcloud marks what it finds nothing to do for: Explorer shows
    /// it with the sync arrows until then. What is in the folder is not looked
    /// at: Explorer shows the arrows for that by itself, and all of it can be
    /// in sync while the folder's own rename still waits.
    /// </summary>
    private void MarkFolderInSync(string directory, DateTimeOffset askedAt)
    {
        var localPath = LocalPathOf(directory);
        var serverPath = directory + "/";
        if (directory.Length == 0 ||
            _placeholders.QueryState(localPath) is not { IsPlaceholder: true, InSync: false } ||
            IsOwnChangeInFlight(localPath, serverPath, askedAt) ||
            _placeholders.ServerPathOf(localPath) != serverPath) // another folder, moved here
        {
            return;
        }

        if (_placeholders.MarkInSync(localPath, CloudPlaceholderService.BuildFileIdentity(serverPath)))
        {
            _log?.Invoke($"'{serverPath}' had nothing to sync, but was not marked in sync; it is now.");
            _itemChanged(localPath);
        }
    }

    /// <summary>rclone's answer for a folder the server does not have (404).</summary>
    private static bool IsNotFound(Exception ex) =>
        ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } ||
        (ex.InnerException is { } inner && IsNotFound(inner));

    /// <summary>
    /// True when the server's copy is not the one this client last saw: a
    /// known file changed or gone, or a file at a path this client never saw.
    /// </summary>
    private static bool ServerMovedOn(FileRecord? record, CloudItem? server) =>
        record is null
            ? server is { IsDirectory: false }
            : server is null || server.IsDirectory || DiffersFromServer(record, server);

    private static bool DiffersFromServer(FileRecord record, CloudItem item) =>
        FileVersions.Differs(record.Size, record.ModifiedUtc, record.Hash, item.Size, item.ModifiedTime, item.Hash);

    /// <summary>
    /// Applies what the last listing of a directory found, as Nextcloud does:
    /// files deleted on the server are deleted locally, files changed on the
    /// server get their new size/time and drop their local copy. A local
    /// change that has not reached the server is never lost: an edited file
    /// the server changed too is kept as a conflict copy, and one the server
    /// deleted is uploaded again. Only the client's own upload or rename still
    /// on its way is waited for (the listing may predate it); the upload then
    /// checks the server itself. Explorer is then told that the folder changed,
    /// once: a window open on it is not left to notice by itself.
    /// </summary>
    private async Task ApplyServerChangesAsync(string relativeDirectory)
    {
        if (!_pendingDiffs.TryRemove(relativeDirectory, out var diff))
        {
            return;
        }

        var applied = false;

        // Item by item: one that fails (a file in use, one gone meanwhile)
        // stays as it is, and the next listing finds it again; the rest are
        // applied.
        async Task EachAsync(string remotePath, Func<Task> apply)
        {
            try
            {
                await apply().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _openProblems.NotTaken(remotePath, $"The server's change could not be put in place here. {ProblemText.Reason(ex.Message)}");
                ReportProblem($"Applying the server's change to '{remotePath}' failed: {ex.Message}");
            }
        }

        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var record in diff.Deleted)
            {
                await EachAsync(record.RemotePath, () =>
                {
                    if (record.IsDirectory)
                    {
                        ApplyServerDirectoryDelete(record, diff.ListedAt);
                    }
                    else if (MayNotBeListedYet(record.RemotePath, diff.ListedAt))
                    {
                        _log?.Invoke($"'{record.RemotePath}' was sent only now and is not listed; a later listing tells whether it was deleted.");
                    }
                    else if (!IsOwnChangeInFlight(record.LocalPath, record.RemotePath, diff.ListedAt))
                    {
                        ApplyServerFileDelete(record);
                    }

                    applied |= !Path.Exists(record.LocalPath);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }

            foreach (var change in diff.Changed)
            {
                if (!IsOwnChangeInFlight(change.Record.LocalPath, change.Record.RemotePath, diff.ListedAt))
                {
                    await EachAsync(change.Record.RemotePath, async () =>
                        applied |= await ApplyServerVersionAsync(change.Record.LocalPath, change.Record.RemotePath, change.Size, change.ModifiedUtc, change.Hash).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _applyGate.Release();
        }

        _openProblems.Looked(relativeDirectory, diff.ListedAt);
        if (applied)
        {
            _folderChanged(LocalPathOf(relativeDirectory));
        }
    }

    /// <summary>
    /// The file is gone from the server, so it goes locally too; the local
    /// delete is not sent back. One with local changes the server never got
    /// stays and is uploaded again instead (Nextcloud restores it the same way).
    /// </summary>
    private void ApplyServerFileDelete(FileRecord record)
    {
        if (HasUnsyncedLocalChanges(record.LocalPath))
        {
            RestoreToServer(record, "deleted it");
            return;
        }

        _serverDeletes[record.RemotePath] = DateTimeOffset.UtcNow;
        try
        {
            if (File.Exists(record.LocalPath))
            {
                LocalDelete.File(record.LocalPath);
            }

            _store.DeleteByRemotePath(record.RemotePath);
            _log?.Invoke($"Server deleted '{record.RemotePath}'; removed the local file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Open in another program. The row stays, so the next listing of
            // this directory tries again.
            _serverDeletes.TryRemove(record.RemotePath, out _);
            _openProblems.NotTaken(record.RemotePath, NotRemoved + ProblemText.Reason(ex.Message));
            ReportProblem($"Server deleted '{record.RemotePath}', but the local file could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// A remote without empty folders never lists one: an empty folder here
    /// that is absent there was not deleted.
    /// </summary>
    internal bool IsEmptyFolderTheServerCannotKeep(FileRecord record)
    {
        if (!record.IsDirectory || RemoteKeepsEmptyFolders)
        {
            return false;
        }

        // At every listing of the folder above it, this one would be told as
        // read by a program, and listed as well.
        using var own = _reads?.LetGoOf(record.LocalPath);
        try
        {
            return Directory.Exists(record.LocalPath) && !Directory.EnumerateFileSystemEntries(record.LocalPath).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The folder is gone from the server, so it goes locally too. Files in
    /// it with local changes the server never got stay, with the folders
    /// they are in, and are uploaded again (as Nextcloud keeps them); only
    /// the rest goes. The client's own upload or rename still on its way is
    /// waited for, and what was sent only now may not be listed yet.
    /// </summary>
    internal void ApplyServerDirectoryDelete(FileRecord record, DateTimeOffset listedAt)
    {
        var prefix = record.RemotePath.TrimEnd('/') + "/";

        // Looking through the folder and deleting it lists each one in it. Told
        // as read by a program, they would be looked at on the server, which has
        // none of them, and that would have this one deleted again. The folder
        // above too: .NET looks the one to delete up in it.
        using var above = _reads?.LetGoOf(Path.GetDirectoryName(record.LocalPath)!);
        using var own = _reads?.LetGoUnder(record.LocalPath);

        if (IsEmptyFolderTheServerCannotKeep(record))
        {
            return;
        }

        // Left for a later listing. Until then each look at a folder in there
        // finds it gone again, which is no problem to report.
        void LeaveForNow(string why)
        {
            _log?.Invoke($"Server deleted folder '{prefix}', but {why}; the next listing deletes it.");
            _notFound.RemoveWhere(directory => (directory + "/").StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        if (_changes.IsPending(record.LocalPath) || _changes.IsPendingIn(record.LocalPath))
        {
            LeaveForNow("a rename or delete of it, or in it, is not sent yet");
            return;
        }

        var edited = new List<string>();
        if (Directory.Exists(record.LocalPath))
        {
            // Only enumerations by other processes are forwarded to the
            // provider, so this sees exactly what is on disk.
            foreach (var file in Directory.EnumerateFiles(record.LocalPath, "*", SearchOption.AllDirectories))
            {
                if (MayNotBeListedYet(RelativeOf(file), listedAt))
                {
                    LeaveForNow($"'{RelativeOf(file)}' was sent only now");
                    return;
                }

                if (IsOwnChangeInFlight(file, RelativeOf(file), listedAt))
                {
                    LeaveForNow($"'{RelativeOf(file)}' is still being sent");
                    return;
                }

                if (HasUnsyncedLocalChanges(file))
                {
                    edited.Add(file);
                }
            }
        }

        if (MayNotBeListedYet(record.RemotePath, listedAt))
        {
            LeaveForNow("it was made or renamed only now");
            return;
        }

        if (edited.Count > 0)
        {
            KeepEditedInDeletedFolder(record, prefix, edited);
            return;
        }

        _serverDeletes[prefix] = DateTimeOffset.UtcNow;
        try
        {
            if (Directory.Exists(record.LocalPath))
            {
                LocalDelete.Folder(record.LocalPath);
            }

            _store.DeleteTree(prefix);
            _log?.Invoke($"Server deleted folder '{prefix}'; removed the local folder.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _serverDeletes.TryRemove(prefix, out _);
            _openProblems.NotTaken(prefix, NotRemoved + ProblemText.Reason(ex.Message));
            ReportProblem($"Server deleted folder '{prefix}', but the local folder could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// Deleted folder, edited files: those files and their folders stay and
    /// are uploaded again; every other file goes, and so do folders left
    /// empty. Rows go for what is deleted and for the kept files (which are
    /// new to the server now); the folders kept keep theirs.
    /// </summary>
    private void KeepEditedInDeletedFolder(FileRecord record, string prefix, IReadOnlyList<string> edited)
    {
        var keep = new HashSet<string>(edited, StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(record.LocalPath, "*", SearchOption.AllDirectories).ToList())
        {
            if (keep.Contains(file))
            {
                continue;
            }

            var remotePath = RelativeOf(file);
            _serverDeletes[remotePath] = DateTimeOffset.UtcNow;
            try
            {
                LocalDelete.File(file);
                _store.DeleteByRemotePath(remotePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _serverDeletes.TryRemove(remotePath, out _);
                _openProblems.NotTaken(remotePath, NotRemoved + ProblemText.Reason(ex.Message));
                ReportProblem($"Server deleted '{remotePath}', but the local file could not be removed: {ex.Message}");
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(record.LocalPath, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length)
                     .ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
            {
                var remotePath = RelativeOf(directory) + "/";
                _serverDeletes[remotePath] = DateTimeOffset.UtcNow;
                try
                {
                    LocalDelete.EmptyFolder(directory);
                    _store.DeleteByRemotePath(remotePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _serverDeletes.TryRemove(remotePath, out _);
                }
            }
        }

        // What stays is new to the server now: no rows, so no listing takes
        // it for deleted again; the uploads bring the folders back with them.
        _store.DeleteTree(prefix);
        foreach (var file in edited)
        {
            _log?.Invoke($"Server deleted folder '{prefix}', but '{RelativeOf(file)}' has local changes: it is kept and uploaded again.");
            _changes.Changed(file);
            _itemStates.WaitingToUpload(file);
        }
    }

    /// <summary>
    /// A file with local changes the server lost track of (it deleted the
    /// file, or its folder): the local version stays and is uploaded as new.
    /// </summary>
    private void RestoreToServer(FileRecord record, string what)
    {
        _store.DeleteByRemotePath(record.RemotePath);
        _log?.Invoke($"Server {what} '{record.RemotePath}', which has local changes: they are kept and uploaded again.");
        _changes.Changed(record.LocalPath);
        _itemStates.WaitingToUpload(record.LocalPath);
    }

    /// <summary>
    /// The files marked as not synced because no conflict copy could be made
    /// of them, until they are looked at again: the upload step that found the
    /// conflict must not clear the mark as it ends (<see cref="ClearStates"/>).
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _notCopiedAside = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the local version of a file the server changed too: a copy of
    /// it next to it, named like Nextcloud's conflict copies, which is
    /// uploaded as a file of its own (OneDrive and Nextcloud keep both).
    /// A copy kept already of the file as it is now is used again: the
    /// server's version could not be put in place then (the file was in
    /// use), and this is the next try. Returns the copy's path, or null if it
    /// could not be made.
    /// </summary>
    private string? KeepConflictCopy(string localPath, string remotePath)
    {
        _notCopiedAside.TryRemove(localPath, out _);
        try
        {
            if (ConflictCopies.KeptCopyOf(localPath) is { } kept)
            {
                _conflicts.Found(kept);
                _log?.Invoke($"Conflict: '{remotePath}' changed here and on the server; this PC's version is kept as '{RelativeOf(kept)}' already.");
                return kept;
            }

            var copy = ConflictCopies.PathFor(localPath, File.GetLastWriteTime(localPath));
            File.Copy(localPath, copy);
            _itemStates.ConflictCopy(copy);
            ReportConflict(copy, $"'{remotePath}' changed here and on the server; the server's version keeps the name, this PC's is kept as '{RelativeOf(copy)}'.");
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notCopiedAside[localPath] = 0;
            _itemStates.CouldNotSync(localPath, ex.Message, $"Changed here and on the server, and this PC's version could not be copied aside. {ex.Message}");
            ReportProblem($"{ProblemText.Conflict}'{remotePath}' changed here and on the server, and the local version could not be copied aside ({ex.Message}); it is kept as it is for now.");
            return null;
        }
    }

    /// <summary>
    /// The local copy is replaced by the server's version. A local change
    /// not yet sent is kept first as a conflict copy, and if it cannot be,
    /// nothing is replaced; unless it is the server's content already, which
    /// is no conflict (Nextcloud compares content hashes the same way). The
    /// file becomes a dehydrated placeholder with the server's size and time
    /// (a plain local file is made a placeholder first).
    /// What the file holds goes only if it is still as it was when this was
    /// decided: the step that replaces it checks the file's size and write
    /// time while no other program can open it, so a save made meanwhile is
    /// never thrown away. Such a file is left as it is and looked at again.
    /// </summary>
    /// <param name="hash">The server version's hash, when the remote keeps one.</param>
    /// <param name="compareContent">False when the caller has just found the content differs.</param>
    private async Task<bool> ApplyServerVersionAsync(
        string localPath,
        string remotePath,
        long size,
        DateTimeOffset? modifiedUtc,
        string? hash,
        bool compareContent = true)
    {
        // A kept file's version is put in place by its download, which can be
        // between this being found and its turn here: it is not downloaded again.
        if (_store.GetByRemotePath(remotePath) is { } row &&
            !FileVersions.Differs(row.Size, row.ModifiedUtc, row.Hash, size, modifiedUtc, hash))
        {
            return true;
        }

        // The file as it is when what to do with it is decided.
        if (CloudPlaceholderService.LocalVersion(localPath) is not { } seen)
        {
            return false;
        }

        if (HasUnsyncedLocalChanges(localPath))
        {
            if (compareContent && await IsServerContentAsync(localPath, hash).ConfigureAwait(false))
            {
                TakeAsInSync(localPath, remotePath, size, modifiedUtc, hash, seen);
                ClearState(localPath);
                return true;
            }
        }

        // A kept file stays as it is until the new version is here. One that
        // is being downloaded is left to that: replacing it would wait for all
        // of it, and the run with it.
        string? newVersion = null;
        var isKept = IsKept(localPath);
        if (isKept && (_keptHydrations.ContainsKey(localPath) || _connection?.IsHydrating(localPath) == true))
        {
            _log?.Invoke($"Server changed '{remotePath}' while it is being downloaded; it is looked at again.");
            return false;
        }

        if (isKept && CloudPlaceholderService.HasLocalData(localPath))
        {
            var version = new KeptVersions.Version(size, modifiedUtc, hash);
            newVersion = _keptVersions.Find(remotePath, version);
            if (newVersion is null)
            {
                // An edit is not left waiting for that: its conflict copy is
                // made and uploaded now, as for any other file.
                DownloadNewVersion(localPath, remotePath, version);
                KeepEditAside(localPath, remotePath);
                return false;
            }
        }

        if (HasUnsyncedLocalChanges(localPath) && KeepConflictCopy(localPath, remotePath) is null)
        {
            return false;
        }

        _providerWrites[localPath] = DateTimeOffset.UtcNow;
        if (!_placeholders.QueryState(localPath).IsPlaceholder &&
            !_placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(remotePath), markInSync: false))
        {
            _openProblems.NotTaken(remotePath, NotUpdated + "Windows could not make the file here ready for it.");
            ReportProblem($"Server changed '{remotePath}', but the local file could not be made a placeholder to take it.");
            return false;
        }

        int hr;
        var pinned = HasPin(localPath);
        lock (PinLockOf(localPath))
        {
            using var placing = newVersion is null ? null : _keptVersions.Placing(remotePath, newVersion);
            hr = _placeholders.UpdateFromRemote(
                localPath, size, modifiedUtc, discardLocalChanges: true, unchangedFrom: seen, evenKept: true,
                refilling: newVersion is null ? null : () => _store.UpdateRemoteMetadata(remotePath, size, modifiedUtc, dehydrated: true, hash));
        }

        if (pinned && !HasPin(localPath))
        {
            KeepAgain(localPath);
        }

        var replaced = CfApi.Succeeded(hr) ? Replacement.Done
            : hr == CloudPlaceholderService.ChangedSinceLookedAt ? Replacement.ChangedMeanwhile
            : Replacement.Failed;
        if (replaced == Replacement.Failed)
        {
            // Typically open in another program. The row keeps the old
            // metadata, so the next listing retries.
            _openProblems.NotTaken(remotePath, $"{NotUpdated}{HResult.Describe(hr)}.");
            ReportProblem($"Server changed '{remotePath}', but the local copy could not be updated: {HResult.Describe(hr)}.");
        }

        if (replaced == Replacement.ChangedMeanwhile)
        {
            // Saved again meanwhile: that is a change of its own, which the
            // check before its upload compares with the server again (and,
            // the server's version being newer, keeps as a conflict copy).
            _log?.Invoke($"Server changed '{remotePath}', but the local file changed again meanwhile; it is left as it is and looked at again.");
            _changes.Changed(localPath);
            _itemStates.WaitingToUpload(localPath);
            return false;
        }

        if (replaced != Replacement.Done)
        {
            return false;
        }

        var isHere = newVersion is not null && CloudPlaceholderService.HasLocalData(localPath);
        _store.UpdateRemoteMetadata(remotePath, size, modifiedUtc, dehydrated: !isHere, hash);
        ClearState(localPath);
        _keptVersions.Drop(remotePath);
        ForgetKeptFailure(localPath);
        _openProblems.Taken(remotePath);
        _log?.Invoke($"Server changed '{remotePath}' ({size} bytes); " + (newVersion is not null && isHere
            ? "the new version is on this PC."
            : isKept ? "it is always kept on this device, and is downloaded now."
            : "local copy will be re-downloaded on next open."));
        DownloadIfKept(localPath);
        return true;
    }

    private readonly KeptVersions _keptVersions;

    /// <summary>When a kept file whose download failed is tried again: as an upload is.</summary>
    private readonly UploadRetries _keptRetries = new();

    /// <param name="Version">The version that could not be downloaded; null for the one the file has, online-only.</param>
    /// <param name="NoSpace">It was not begun, for want of space: looked at again at every run.</param>
    private sealed record KeptFailure(KeptVersions.Version? Version, string Reason, bool NoSpace, DateTimeOffset Time);

    /// <summary>The kept files whose last download failed, by local path.</summary>
    private readonly ConcurrentDictionary<string, KeptFailure> _keptFailures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files with an edit copied aside since their download last failed (<see cref="KeepEditAside"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _editsAside = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The kept files Windows is being asked to download, and why that failed.</summary>
    private readonly ConcurrentDictionary<string, Exception?> _keptHydrations = new(StringComparer.OrdinalIgnoreCase);

    // The downloads of kept files under way, by local path, a few at a time
    // (as uploads are); they run beside the sync runs, which a large file
    // would otherwise hold up.
    private readonly ConcurrentDictionary<string, byte> _keptDownloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _keptGate = new(ParallelUploads);
    private readonly CancellationTokenSource _stopping = new();
    private int _newVersionsComing;

    /// <summary>Folders looked at again because a download found a file in them changed (see <see cref="LookAgainAtFolderOf"/>).</summary>
    private readonly ConcurrentDictionary<string, byte> _lookingAgain = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For tests, which set the room on the disks.</summary>
    internal KeptVersions NewVersions => _keptVersions;

    /// <summary>
    /// How often a file that changes on the server while it is downloaded is
    /// downloaded again at once (as Nextcloud's follow-up syncs); after that
    /// the next listing finds the change.
    /// </summary>
    private const int FollowUps = 3;

    /// <summary>
    /// Downloads the server's new version of a kept file, then puts it in
    /// place, if the file is still to take it. The row keeps the old version
    /// until then, so if this fails a later listing finds the change again.
    /// </summary>
    private void DownloadNewVersion(string localPath, string remotePath, KeptVersions.Version version)
    {
        // Another version than the one that failed has no reason to wait.
        if (_keptFailures.TryGetValue(localPath, out var failure) && failure.Version?.Differs(version) != false)
        {
            ForgetKeptFailure(localPath);
        }

        var listedAt = DateTimeOffset.UtcNow;
        DownloadKept(localPath, async cancellationToken =>
        {
            // Not kept any more by its turn: it takes the version as any file does.
            for (var followUps = 0; IsKept(localPath); followUps++)
            {
                try
                {
                    await DownloadVersionAsync(localPath, remotePath, version, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (
                    ex is not (OperationCanceledException or NotEnoughSpaceException) &&
                    _server is not { IsOnline: false } &&
                    !(_server is not null && ServerConnection.IsUnreachable(ex)))
                {
                    var (changed, current) = await ChangedOnServerAsync(remotePath, version, cancellationToken).ConfigureAwait(false);
                    if (!changed)
                    {
                        await CouldNotDownloadAsync(localPath, remotePath, version, ex, cancellationToken).ConfigureAwait(false);
                        return false;
                    }

                    _log?.Invoke($"'{remotePath}' changed again on the server while it was downloaded.");
                    if (current is null || followUps == FollowUps)
                    {
                        // Its change here, if any, is looked at anew with what
                        // the server has now.
                        if (HasUnsyncedLocalChanges(localPath))
                        {
                            _changes.Changed(localPath);
                        }

                        return true;
                    }

                    version = current;
                }
                catch (NotEnoughSpaceException ex)
                {
                    await CouldNotDownloadAsync(localPath, remotePath, version, ex, cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }

            await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsOwnChangeInFlight(localPath, remotePath, listedAt))
                {
                    // Such as the step of an edit that found this version, and
                    // is not over yet: the next run puts it in place.
                    LookAgainAtFolderOf(remotePath);
                }
                else
                {
                    await ApplyServerVersionAsync(localPath, remotePath, version.Size, version.ModifiedUtc, version.Hash).ConfigureAwait(false);
                }
            }
            finally
            {
                _applyGate.Release();
            }

            return true;
        });
    }

    private async Task DownloadVersionAsync(string localPath, string remotePath, KeptVersions.Version version, CancellationToken cancellationToken)
    {
        var serve = _serve ?? throw new ObjectDisposedException(nameof(CloudSyncEngine));
        var transfer = -1L;
        try
        {
            var total = 0L;
            await AskServerAsync(() => _keptVersions.DownloadAsync(
                remotePath,
                version,
                localPath,
                SizeOf(localPath),
                token =>
                {
                    transfer = _transfers.Begin(TransferKind.Download, remotePath, Math.Max(0, version.Size));
                    Interlocked.Increment(ref _newVersionsComing);
                    OnActivityChanged();
                    _log?.Invoke($"Server changed '{remotePath}', which is always kept on this device: downloading the new version, length={version.Size}.");
                    return serve.OpenRangeAsync(remotePath, 0, -1, token);
                },
                received => _transfers.Progress(transfer, total += received, received: received),
                async path =>
                {
                    if (await HasServerContentAsync(path, version.Hash).ConfigureAwait(false) == false)
                    {
                        throw new IOException("What came is not what the server lists: as many bytes, but others.");
                    }
                },
                cancellationToken), cancellationToken).ConfigureAwait(false);
            _transfers.Done(transfer);
            _server?.Succeeded();
        }
        catch (Exception ex) when (transfer >= 0)
        {
            EndDownload(transfer, ex);
            throw;
        }
        finally
        {
            if (transfer >= 0)
            {
                Interlocked.Decrement(ref _newVersionsComing);
                OnActivityChanged();
            }
        }
    }

    /// <summary>
    /// After a download that failed: whether the server has another version by
    /// now (or none), which is why. Nextcloud starts over then too ("File has
    /// changed since discovery"), and tells nobody.
    /// </summary>
    private async Task<(bool Changed, KeptVersions.Version? Current)> ChangedOnServerAsync(
        string remotePath, KeptVersions.Version version, CancellationToken cancellationToken)
    {
        try
        {
            var server = await Rc.StatAsync(_remote, remotePath, Listing(), cancellationToken).ConfigureAwait(false);
            if (server is null or { IsDirectory: true } || !ServerMovedOn(_store.GetByRemotePath(remotePath), server))
            {
                return (true, null); // gone, or back to what is here
            }

            var current = new KeptVersions.Version(server.Size, server.ModifiedTime, server.Hash);
            return (version.Differs(current), current);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null); // the download's own failure is told
        }
    }

    /// <summary>The new version could not be downloaded: told, tried again later, and an edit of the file is not left waiting for it.</summary>
    private async Task CouldNotDownloadAsync(
        string localPath, string remotePath, KeptVersions.Version version, Exception ex, CancellationToken cancellationToken)
    {
        await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            KeptFailed(localPath, ex, version);
            KeepEditAside(localPath, remotePath);
            ShowWaitsForServerVersion(localPath, failed: true);
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// An edit of a kept file that the server changed too stays in place until
    /// the server's version is here, which can take long. Its conflict copy is
    /// made at once, so that the edit is on the server. Once until that version
    /// is in place or its download fails, not for every time the file is saved
    /// meanwhile. Under <see cref="_applyGate"/>.
    /// </summary>
    private void KeepEditAside(string localPath, string remotePath)
    {
        if (HasUnsyncedLocalChanges(localPath) && _editsAside.TryAdd(localPath, 0))
        {
            KeepConflictCopy(localPath, remotePath);
        }
    }

    /// <summary>After its upload step: an edit that waits for the server's version says so, and why if that could not be downloaded.</summary>
    private async Task ShowWaitsForServerVersionAsync(string localPath)
    {
        if (!_keptDownloads.ContainsKey(localPath) && !_keptFailures.ContainsKey(localPath))
        {
            return;
        }

        // Not while the version is put in place, which clears it.
        await _applyGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ShowWaitsForServerVersion(localPath, failed: !_keptDownloads.ContainsKey(localPath));
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private void ShowWaitsForServerVersion(string localPath, bool failed)
    {
        if (!HasUnsyncedLocalChanges(localPath))
        {
            return;
        }

        if (!failed)
        {
            _itemStates.WaitingToUpload(localPath);
        }
        else if (_keptFailures.TryGetValue(localPath, out var failure))
        {
            _itemStates.CouldNotSync(localPath, failure.Reason, $"Changed here and on the server, whose version could not be downloaded. {failure.Reason}");
        }
    }

    /// <summary>Downloads a kept file that is online-only, if it is one.</summary>
    private void DownloadIfKept(string localPath)
    {
        if (!IsKept(localPath) || CloudPlaceholderService.HasLocalData(localPath))
        {
            return;
        }

        // By its turn, "Always keep" can be off again, or the file gone.
        DownloadKept(localPath, async cancellationToken =>
            !IsKept(localPath) || await KeepHereAsync(localPath, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Downloads an online-only file that is kept; false if that failed. Told
    /// then, unless the server has no such file any more, or another version:
    /// its folder is listed by the next run, which finds that.
    /// </summary>
    private async Task<bool> KeepHereAsync(string localPath, CancellationToken cancellationToken)
    {
        if (DownloadToKeep(localPath) is not { } why)
        {
            return true;
        }

        if (why is not NotEnoughSpaceException &&
            _server is not { IsOnline: false } &&
            !(_server is not null && ServerConnection.IsUnreachable(why)) &&
            await ServerHasAnotherAsync(RelativeOf(localPath), cancellationToken).ConfigureAwait(false))
        {
            _keptRetries.Failed(localPath, why.Message);
            TouchFolderOf(localPath);
            _log?.Invoke($"'{RelativeOf(localPath)}' changed on the server before it was downloaded; its folder is looked at again.");
            return false;
        }

        KeptFailed(localPath, why);
        return false;
    }

    /// <summary>Whether the server has not the version of a file that this PC knows; false if it can't be asked.</summary>
    private async Task<bool> ServerHasAnotherAsync(string remotePath, CancellationToken cancellationToken)
    {
        try
        {
            var server = await Rc.StatAsync(_remote, remotePath, Listing(), cancellationToken).ConfigureAwait(false);
            return ServerMovedOn(_store.GetByRemotePath(remotePath), server);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <param name="download">False when it failed, which it has told.</param>
    private void DownloadKept(string localPath, Func<CancellationToken, Task<bool>> download)
    {
        // One at a time for a file: a still newer version is found by the
        // next listing.
        if (_stopping.IsCancellationRequested ||
            _keptRetries.NextTry(localPath) > DateTimeOffset.UtcNow ||
            !_keptDownloads.TryAdd(localPath, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _keptGate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (await download(_stopping.Token).ConfigureAwait(false))
                    {
                        ForgetKeptFailure(localPath);
                    }
                }
                finally
                {
                    _keptGate.Release();
                }
            }
            catch (Exception) when (_stopping.IsCancellationRequested)
            {
                // The service stops; its next start finds the change again.
            }
            catch (Exception ex)
            {
                KeptFailed(localPath, ex);
            }
            finally
            {
                _keptDownloads.TryRemove(localPath, out _);
            }
        });
    }

    /// <summary>
    /// A kept file could not be downloaded. The app lists it until it is; it is
    /// reported when that is new, not at each later try. Offline it is only
    /// the drive that is, and the first run after that tries again.
    /// </summary>
    private void KeptFailed(string localPath, Exception ex, KeptVersions.Version? version = null)
    {
        if (_server is not null && ServerConnection.IsUnreachable(ex))
        {
            _server.Failed(ex.Message);
            return;
        }

        if (_server is { IsOnline: false })
        {
            return;
        }

        var noSpace = ex is NotEnoughSpaceException;
        var stillNoSpace = noSpace && _keptFailures.TryGetValue(localPath, out var before) && before.NoSpace;
        bool isNew;
        string again;
        if (noSpace)
        {
            // Reported for the first file, not for all of a folder that lack it.
            isNew = !_keptFailures.Any(failure => failure.Value.NoSpace);
            _keptRetries.InUse(localPath); // due at every run
            again = "It is downloaded once there is.";
        }
        else
        {
            (var retry, isNew, _) = _keptRetries.Failed(localPath, ex.Message);
            again = $"It is tried again in {retry.Wait.TotalSeconds:0} s.";
        }

        // One that goes on failing the same way keeps its time, and so its place in the list.
        var reason = ProblemText.Reason(ex.Message);
        var known = _keptFailures.GetValueOrDefault(localPath);
        _keptFailures[localPath] = new KeptFailure(version, reason, noSpace, known?.Reason == reason ? known.Time : DateTimeOffset.UtcNow);
        if (known is null)
        {
            OnActivityChanged();
        }

        if (stillNoSpace)
        {
            return; // every run looks: nothing new to say, or to copy aside
        }

        _editsAside.TryRemove(localPath, out _);
        var message = $"'{RelativeOf(localPath)}' is always kept on this device, but could not be downloaded: {ex.Message} {again}";
        if (isNew)
        {
            ReportProblem(message);
        }
        else
        {
            _log?.Invoke(message);
        }
    }

    private void ForgetKeptFailure(string localPath)
    {
        _keptRetries.Forget(localPath);
        if (_keptFailures.TryRemove(localPath, out _))
        {
            OnActivityChanged();
        }

        _editsAside.TryRemove(localPath, out _);
    }

    /// <summary>
    /// The pin is put back with the update (<see cref="CloudPlaceholderService.UpdateFromRemote"/>).
    /// If Windows refused that, it is set as Explorer sets it.
    /// </summary>
    private void KeepAgain(string localPath)
    {
        try
        {
            File.SetAttributes(localPath, File.GetAttributes(localPath) | PinnedAttribute);
            _log?.Invoke($"'{RelativeOf(localPath)}' lost \"Always keep on this device\" in its update; it is set again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportGivenUp($"'{RelativeOf(localPath)}' is not set to \"Always keep on this device\" any more: {ex.Message}");
        }
    }

    /// <summary>Whether a local file surely holds the server's content (<see cref="HasServerContentAsync"/>).</summary>
    private async Task<bool> IsServerContentAsync(string localPath, string? serverHash) =>
        await HasServerContentAsync(localPath, serverHash).ConfigureAwait(false) == true;

    /// <summary>
    /// Whether a local file holds the server's content: its hash, of the
    /// type the remote keeps, made by rclone, equals the server's. Null when
    /// the remote keeps no hash or this version has none, for a file not all
    /// here, which reading would download, and for one that is not there.
    /// </summary>
    private async Task<bool?> HasServerContentAsync(string localPath, string? serverHash)
    {
        if (_capabilities.HashType is not { } hashType || serverHash is null ||
            CloudPlaceholderService.AttributesOf(localPath) is not { } attributes ||
            (attributes & RecallOnDataAccessAttribute) != 0)
        {
            return null;
        }

        try
        {
            var local = await Rc.HashLocalFileAsync(localPath, hashType).ConfigureAwait(false);
            return local is null ? null : FileVersions.SameHash($"{hashType}:{local}", serverHash);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException)
        {
            _log?.Invoke($"Could not hash '{RelativeOf(localPath)}' to compare it with the server's: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The local file is the server's version already, though it changed on
    /// both sides (the same edit made twice, or saved again): it is recorded
    /// as in sync with no copy and nothing sent.
    /// </summary>
    /// <param name="compared">
    /// The file's size and write time from before its content was compared.
    /// They are what is recorded as in sync, not the file's as it is now: if
    /// it was saved again meanwhile, it no longer matches them and still
    /// counts as edited.
    /// </param>
    private void TakeAsInSync(string localPath, string remotePath, long size, DateTimeOffset? modifiedUtc, string? hash, (long Length, DateTime WriteUtc) compared)
    {
        var state = _placeholders.QueryState(localPath);
        _store.UpsertFile(
            remotePath: remotePath,
            localPath: localPath,
            fileIdentity: remotePath,
            fileId: state.FileId != 0 ? state.FileId : _store.GetByRemotePath(remotePath)?.FileId ?? 0,
            isPlaceholder: true,
            isDirectory: false,
            size: size,
            modifiedUtc: modifiedUtc,
            inSync: true,
            localSize: compared.Length,
            localWriteUtc: compared.WriteUtc,
            hash: hash);
        _localChangeAt[remotePath] = DateTimeOffset.UtcNow;

        var identity = CloudPlaceholderService.BuildFileIdentity(remotePath);
        if (state.IsPlaceholder)
        {
            _placeholders.MarkInSync(localPath, identity, compared.Length);
        }
        else
        {
            _placeholders.ConvertToPlaceholder(localPath, identity, markInSync: true);
        }

        _log?.Invoke($"'{remotePath}' changed here and on the server to the same content: no conflict, nothing to send.");
    }

    /// <summary>How putting the server's version in place of a local file went.</summary>
    private enum Replacement
    {
        Done,
        Failed,

        /// <summary>The file changed since it was looked at, and was left as it is.</summary>
        ChangedMeanwhile,
    }

    /// <summary>
    /// What is wrong with what the server has after an upload, or null: the
    /// size or, where the server keeps one, the hash is not the file's. The
    /// hash of the version that was sent, where it is now: at its path, or
    /// under the name it was renamed to meanwhile (<see cref="WhereIsSent"/>).
    /// One deleted here since is compared by its size alone. One saved over or
    /// written since cannot be compared, and is a change of its own, sent next
    /// (rclone may have read either).
    /// </summary>
    /// <returns>What is wrong, and where the version sent is now.</returns>
    private async Task<(string? Wrong, string? SentAt)> FindWhatArrivedWrongAsync(string localPath, LocalFileVersion sent, CloudItem? arrived)
    {
        if (arrived is null)
        {
            return ("The server took the file, but does not have it.", null);
        }

        var at = WhereIsSent(localPath, sent);
        if (at is null && File.Exists(localPath))
        {
            return (null, null);
        }

        // (A size below zero: the server has none to say, as for a Google document.)
        if (arrived.Size >= 0 && arrived.Size != sent.Length)
        {
            return ($"What the server has is not what was sent: {arrived.Size} bytes instead of {sent.Length}.", at);
        }

        return at is not null && await HasServerContentAsync(at, arrived.Hash).ConfigureAwait(false) == false && LocalFileVersion.At(at) == sent
            ? ("What the server has is not what was sent: as many bytes, but others.", at)
            : (null, at);
    }

    /// <summary>
    /// Where the version that was sent is now: at its path, or under the name
    /// it was renamed to in the drive (found by its file id, which a rename
    /// keeps). Null when it is not there as that version: deleted, moved out,
    /// saved over or written since.
    /// </summary>
    private string? WhereIsSent(string localPath, LocalFileVersion sent)
    {
        var at = File.Exists(localPath) ? localPath : LocalFileVersion.FindIn(_syncRootPath, sent.FileId);
        return at is not null && LocalFileVersion.At(at) == sent ? at : null;
    }

    /// <summary>
    /// Whether what the server has after an upload that arrived wrong is
    /// surely from that upload, and no version that another PC put there
    /// since: it has the file's own time, where the server keeps times, or
    /// else is the beginning of the file. And nobody else writes a file under
    /// a conflict copy's name.
    /// </summary>
    /// <param name="readFrom">Where the version sent is now, to compare with the server's: renamed meanwhile, it is not at its path.</param>
    private async Task<bool> IsOwnUploadAsync(
        string localPath, string readFrom, string relative, (long Length, DateTime WriteUtc) sent, CloudItem arrived, CancellationToken cancellationToken)
    {
        if (ConflictCopies.IsConflictCopy(Path.GetFileName(localPath)))
        {
            return true;
        }

        if (_capabilities.KeepsFileTimes)
        {
            return arrived.ModifiedTime is { } time && (time.UtcDateTime - sent.WriteUtc).Duration() < _capabilities.TimeTolerance;
        }

        return arrived.Size >= 0 && arrived.Size < sent.Length &&
               await IsBeginningOfAsync(readFrom, relative, arrived.Size, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the server's file is what got there of an upload that broke
    /// off, on a server that writes a file in place: shorter than the version
    /// sent, and its beginning.
    /// </summary>
    private async ValueTask<bool> IsCutOffAsync(string localPath, LocalFileVersion sent, string relative, CloudItem? found, CancellationToken cancellationToken) =>
        found is { IsDirectory: false, Size: >= 0 } &&
        found.Size < sent.Length &&
        WhereIsSent(localPath, sent) is { } at &&
        await IsBeginningOfAsync(at, relative, found.Size, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Whether the server's file of that size is the beginning of the local
    /// one: its first and last megabyte are compared, so that a large one is
    /// not downloaded for it.
    /// </summary>
    private async Task<bool> IsBeginningOfAsync(string localPath, string relative, long size, CancellationToken cancellationToken)
    {
        const int Part = 1024 * 1024;
        if (_serve is null)
        {
            return false;
        }

        try
        {
            using var local = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (var offset in new[] { 0, Math.Max(0, size - Part) }.Distinct())
            {
                var here = new byte[(int)Math.Min(Part, size - offset)];
                var there = new byte[here.Length];
                if (here.Length == 0)
                {
                    continue;
                }

                await using var server = await _serve.OpenRangeAsync(relative, offset, there.Length, cancellationToken).ConfigureAwait(false);
                local.Position = offset;
                if (await server.ReadAtLeastAsync(there, there.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < there.Length ||
                    await local.ReadAtLeastAsync(here, here.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < here.Length ||
                    !here.AsSpan().SequenceEqual(there))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Could not compare '{relative}' with the server's: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// An upload that arrived wrong: the version of the server's that this
    /// client knows is the one it left there, so the file is sent over it
    /// again, and the version is not taken for someone else's change. The
    /// file stays as it was last in sync, so it still has a change to send.
    /// </summary>
    private void RememberOwnUpload(string localPath, string relative, FileRecord? record, PlaceholderState state, CloudItem arrived)
    {
        var synced = record?.SyncedLocalState ?? (Size: NoVersion, WriteUtc: DateTime.UnixEpoch); // never in sync
        _store.UpsertFile(
            remotePath: relative,
            localPath: localPath,
            fileIdentity: relative,
            fileId: state.FileId != 0 ? state.FileId : record?.FileId ?? 0,
            isPlaceholder: state.IsPlaceholder,
            isDirectory: false,
            size: arrived.Size,
            modifiedUtc: arrived.ModifiedTime,
            inSync: false,
            localSize: synced.Size,
            localWriteUtc: synced.WriteUtc,
            hash: arrived.Hash);
        _localChangeAt[relative] = DateTimeOffset.UtcNow;
    }

    /// <summary>What the server has at a path after an upload; not looked when it could not be asked.</summary>
    private async Task<(bool Looked, CloudItem? Item)> GetServerMetadataAsync(
        string relative,
        CancellationToken cancellationToken)
    {
        try
        {
            // One lookup of the file, not a listing of its whole folder.
            var rc = Rc;
            var item = await AskServerAsync(() => rc.StatAsync(_remote, relative, Listing(), cancellationToken), cancellationToken).ConfigureAwait(false);
            return (true, item is { IsDirectory: false } ? item : null);
        }
        catch (Exception ex) when (_server is not null && ServerConnection.IsUnreachable(ex) && !cancellationToken.IsCancellationRequested)
        {
            // Told once, as the drive going offline.
            _server.Failed(ex.Message);
            _log?.Invoke($"Could not read server metadata for '{relative}': {ex.Message}");
            return (false, null);
        }
        catch (Exception ex)
        {
            ReportProblem($"Could not read server metadata for '{relative}': {ex.Message}");
            return (false, null);
        }
    }

    /// <summary>
    /// True while the client's own change of the file may not show in a
    /// listing yet: a change of it waiting for a run or being sent (an upload
    /// checks the server itself before sending, and the server wins there
    /// too), or an upload or rename that landed around when the listing was
    /// taken. That is not a conflict, just a listing that may predate the change.
    /// So is a version a restarted download took from the server around then
    /// (<see cref="SyncRootConnection.VersionRecordedAt"/>): the listing can
    /// have the one before, which would put that back.
    /// </summary>
    private bool IsOwnChangeInFlight(string localPath, string remotePath, DateTimeOffset listedAt) =>
        _changes.HasChangeFor(localPath) ||
        _beingSent.ContainsKey(localPath) ||
        (_localChangeAt.TryGetValue(remotePath, out var changedAt) && changedAt >= listedAt - TimeSpan.FromSeconds(2)) ||
        (_connection?.VersionRecordedAt(remotePath) is { } recordedAt && recordedAt >= listedAt - TimeSpan.FromSeconds(2));

    /// <summary>
    /// True for an item a listing does not have, but that this PC sent, made
    /// or renamed so shortly before that the server may have it all the same.
    /// It is not taken for deleted: the folder is listed again an interval
    /// later, and one that is gone goes then.
    /// </summary>
    private bool MayNotBeListedYet(string remotePath, DateTimeOffset listedAt) =>
        _localChangeAt.TryGetValue(remotePath, out var sentAt) && MayNotBeListedYet(sentAt, listedAt);

    internal static bool MayNotBeListedYet(DateTimeOffset sentAt, DateTimeOffset listedAt) => sentAt >= listedAt - ListingsLag;

    /// <summary>
    /// True when the local file holds something the server does not have: a
    /// placeholder edited since it was last in sync, or a plain local file.
    /// </summary>
    private bool HasUnsyncedLocalChanges(string localPath)
    {
        if (!File.Exists(localPath))
        {
            return false;
        }

        var state = _placeholders.QueryState(localPath);
        return !state.IsPlaceholder || !state.InSync || !MatchesLastSync(localPath, _store.GetByLocalPath(localPath));
    }

    /// <summary>
    /// Whether a file still has the size and write time it had when it was
    /// last in sync. In-sync alone does not prove a file unchanged: Windows
    /// does not clear it for every write (an append that starts on a page
    /// boundary leaves it set). So, like other sync clients (Nextcloud
    /// compares both with its journal), an edit is also told by these. True
    /// when the record cannot say, which leaves it to in-sync.
    /// </summary>
    private static bool MatchesLastSync(string localPath, FileRecord? record)
    {
        if (record is null || record.IsDirectory || record.SyncedLocalState is not { } synced)
        {
            return true;
        }

        var info = new FileInfo(localPath);
        return info.Exists && info.Length == synced.Size && info.LastWriteTimeUtc == synced.WriteUtc;
    }

    private bool IsProviderWrite(string localPath)
    {
        if (!_providerWrites.TryGetValue(localPath, out var at))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - at <= ProviderWriteGuard)
        {
            return true;
        }

        _providerWrites.TryRemove(localPath, out _);
        return false;
    }

    private bool IsServerDelete(string remotePath)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, at) in _serverDeletes)
        {
            if (now - at > ServerDeleteGuard)
            {
                _serverDeletes.TryRemove(key, out _);
                continue;
            }

            // A folder is guarded as "dir/". Its own local delete may come as
            // "dir" too: once its row is gone, nothing says it was a folder.
            if (string.Equals(key.TrimEnd('/'), remotePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
                (key.EndsWith('/') && remotePath.StartsWith(key, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Pillar 4: watch the sync root and push local edits back to rclone.</summary>
    public void StartWatcher()
    {
        if (_watcher is not null)
        {
            return;
        }

        _watcher = new FileSystemWatcher(_syncRootPath)
        {
            IncludeSubdirectories = true,
            // Attributes: "Always keep on this device" / "Free up space" only
            // set the pinned / unpinned attribute; acting on it is up to us.
            // DirectoryName: folder deletes and renames.
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                           NotifyFilters.Size | NotifyFilters.Attributes,
            InternalBufferSize = 64 * 1024,
            EnableRaisingEvents = true,
        };

        // Like Nextcloud's folder watcher, it only marks what changed for the
        // next sync run; the run reads the drive and decides.
        _watcher.Created += (_, e) => RecordChanged(e.FullPath);
        _watcher.Changed += (_, e) =>
        {
            QueuePinChange(e.FullPath);

            // A folder's write time moves with what is inside it; that is not
            // a folder made here.
            if (!Directory.Exists(e.FullPath))
            {
                RecordChanged(e.FullPath);
            }
        };

        // Cloud Files reports deletes and renames of placeholders itself; the
        // watcher covers items that are not placeholders yet.
        _watcher.Deleted += (_, e) => RecordWatcherDelete(e.FullPath);
        _watcher.Renamed += (_, e) => RecordWatcherRename(e.OldFullPath, e.FullPath);

        // More changes at once than its buffer holds (an archive unpacked, a
        // build): what that burst did is lost. The next run reads the whole
        // drive instead, as Nextcloud's client does then.
        _watcher.Error += (_, e) =>
        {
            _log?.Invoke($"The watch of the drive lost changes ({e.GetException().Message}); the next run reads the whole drive.");
            _wholeDriveDue = true;
            if (_watcher is { EnableRaisingEvents: false } stopped)
            {
                try
                {
                    stopped.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or FileNotFoundException)
                {
                    ReportGivenUp($"Changes made on the drive are not seen any more: {ex.Message}");
                }
            }

            _scheduler?.RequestLocalRun();
        };

        _log?.Invoke($"Watching '{_syncRootPath}' for local changes.");
    }

    internal const FileAttributes PinnedAttribute = (FileAttributes)0x00080000;
    internal const FileAttributes UnpinnedAttribute = (FileAttributes)0x00100000;
    private const FileAttributes RecallOnDataAccessAttribute = (FileAttributes)0x00400000;

    /// <summary>
    /// Explorer's "Always keep on this device" sets the pinned attribute and
    /// "Free up space" sets unpinned (on a folder, also on what is inside);
    /// Storage Sense frees space the same way. The platform only records the
    /// request: the provider downloads (hydrates) or drops (dehydrates) the
    /// local copy.
    /// <para>
    /// "Free up space" goes by the mark of the file itself, as Nextcloud's
    /// client does it, and no mark is ever taken off here. On a file that is
    /// on this PC, the mark says that it is still to be freed; on an
    /// online-only one it says no more than that, and Windows takes it off when
    /// it downloads the file. A folder's is not acted on: Explorer marks each
    /// file in it too, and as Windows never takes it off, what is opened in the
    /// folder later would be freed again and again. Marks Windows did not
    /// report are found by the next full run (<see cref="FreeMarked"/>).
    /// </para>
    /// <para>
    /// "Always keep" stays on. A file that comes to a kept folder later is not
    /// here for that: the next full run downloads it.
    /// </para>
    /// </summary>
    private void QueuePinChange(string localPath)
    {
        if (IsStateFile(localPath) || CloudPlaceholderService.AttributesOf(localPath) is not { } attributes)
        {
            return;
        }

        var isFolder = (attributes & FileAttributes.Directory) != 0;
        var keep = (attributes & PinnedAttribute) != 0;
        if (!keep)
        {
            _keptFolders.TryRemove(localPath, out _);
        }

        if (keep)
        {
            // A kept folder is gone through once, not at each change in it.
            if (!isFolder || _keptFolders.TryAdd(localPath, 0))
            {
                ActOnMark(() => KeepMarkedAsync(localPath, isFolder));
            }
        }
        else if (!IsToFree(attributes))
        {
            _notFreed.TryRemove(localPath, out _);
        }
        else if (CloudPlaceholderService.HasLocalData(attributes) && !_notFreed.ContainsKey(localPath))
        {
            // One that was tried is left to the full runs, not tried again at
            // each write of the program that has it open.
            ActOnMark(() =>
            {
                FreeFile(localPath);
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>Beside the watch of the drive, which is to miss no change meanwhile.</summary>
    private void ActOnMark(Func<Task> act)
    {
        var request = Task.Run(act);
        _pinRequests[request] = 0;
        request.ContinueWith(over => _pinRequests.TryRemove(over, out _), TaskScheduler.Default);
    }

    private async Task KeepMarkedAsync(string localPath, bool isFolder)
    {
        List<string> files;
        try
        {
            files = isFolder ? FilesOfKept(localPath) : [localPath];
        }
        catch (Exception ex)
        {
            _keptFolders.TryRemove(localPath, out _);
            KeepingFailed(localPath, ex);
            return;
        }

        // One that fails keeps none of the others.
        foreach (var file in files)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            try
            {
                if (IsKept(file) && await KeepHereAsync(file, _stopping.Token).ConfigureAwait(false))
                {
                    ForgetKeptFailure(file);
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return; // The service stops; its next start finds what is not here yet.
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Deleted or renamed meanwhile.
            }
            catch (Exception ex)
            {
                KeepingFailed(file, ex);
            }
        }

        // No notification: the next full run downloads what is to be kept.
        void KeepingFailed(string path, Exception ex) =>
            ReportProblem($"\"Always keep on this device\" failed for '{RelativeOf(path)}': {ex.Message}");
    }

    /// <summary>
    /// The files marked "Free up space" and not freed yet, as each full run
    /// finds them: Windows did not tell of the mark (many at once, or the
    /// service was not running), or a file could not be freed when it was tried.
    /// </summary>
    private void FreeMarked(List<string> files)
    {
        // One round at a time: a long one is not doubled by the next run.
        if (files.Count == 0 || Interlocked.Exchange(ref _freeingMarked, 1) != 0)
        {
            return;
        }

        ActOnMark(() =>
        {
            try
            {
                foreach (var file in files.TakeWhile(_ => !_stopping.IsCancellationRequested))
                {
                    FreeFile(file);
                }
            }
            finally
            {
                Volatile.Write(ref _freeingMarked, 0);
            }

            return Task.CompletedTask;
        });
    }

    private int _freeingMarked;

    /// <summary>
    /// The marked files that could not be freed when it was tried, which was
    /// logged. Each full run tries them again.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _notFreed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Frees a marked file. One that is in use, or has changes the server does
    /// not have, stays, and its mark with it: each full run tries it again.
    /// </summary>
    private void FreeFile(string localPath)
    {
        var why = "in use, or not uploaded yet";
        try
        {
            lock (PinLockOf(localPath))
            {
                // An empty one has nothing to free.
                if (CloudPlaceholderService.AttributesOf(localPath) is not { } attributes || !IsToFree(attributes) ||
                    !CloudPlaceholderService.HasLocalData(attributes) || SizeOf(localPath) == 0 || FreeNow(localPath))
                {
                    _notFreed.TryRemove(localPath, out _);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            why = ex.Message;
        }

        if (_notFreed.TryAdd(localPath, 0))
        {
            _log?.Invoke($"Free up space: kept '{RelativeOf(localPath)}' for now ({why}); each sync tries it again.");
        }
    }

    /// <summary>
    /// Never the only copy of a change: only what the server has is freed. The
    /// platform's own refusal covers only what in-sync tells, which is not
    /// every edit. Nor what a program has open: it would be downloaded again.
    /// </summary>
    private bool FreeNow(string localPath)
    {
        // The version first: a write after it is found when it is freed.
        if (CloudPlaceholderService.LocalVersion(localPath) is not { } version || HasUnsyncedLocalChanges(localPath))
        {
            return false;
        }

        _providerWrites[localPath] = DateTimeOffset.UtcNow;
        if (!_placeholders.Dehydrate(localPath, version.Length, unchangedFrom: version))
        {
            return false;
        }

        var relative = RelativeOf(localPath);
        _store.MarkDehydrated(relative);
        _log?.Invoke($"Free up space: removed the local copy of '{relative}'.");
        return true;
    }

    /// <summary>Marked "Free up space" itself; an item with both marks is kept.</summary>
    private static bool IsToFree(FileAttributes attributes) =>
        (attributes & (PinnedAttribute | UnpinnedAttribute)) == UnpinnedAttribute;

    /// <summary>The folders seen with "Always keep" on.</summary>
    private readonly ConcurrentDictionary<string, byte> _keptFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The marks being acted on.</summary>
    private readonly ConcurrentDictionary<Task, byte> _pinRequests = new();

    /// <summary>Until all marks seen so far were acted on, or the engine was stopped before that; for tests.</summary>
    internal Task WhenMarksAreActedOnAsync() => Task.WhenAll(_pinRequests.Keys);

    /// <summary>
    /// The files in a folder that is kept, at any depth. All of them before
    /// the first is downloaded, which can take long: meanwhile no folder in
    /// there is held, as looking through them is no program's read.
    /// </summary>
    private List<string> FilesOfKept(string localFolder)
    {
        using var own = _reads?.LetGoUnder(localFolder);
        var files = Directory.EnumerateFiles(localFolder, "*", SearchOption.AllDirectories).ToList();
        _log?.Invoke($"Always keep on this device: '{RelativeOf(localFolder)}' was marked, with {files.Count} file(s) in it.");
        return files;
    }

    /// <summary>
    /// One pin or unpin at a time per file: the second of two requests (the
    /// file's own, and the one of the folder it is in) then finds the work done.
    /// Two at once would open a file the other just freed with write access,
    /// which downloads it again.
    /// </summary>
    private readonly ConcurrentDictionary<string, object> _pinLocks = new(StringComparer.OrdinalIgnoreCase);

    private object PinLockOf(string localPath) => _pinLocks.GetOrAdd(localPath, _ => new object());

    /// <summary>Downloads a file to keep, if it is online-only.</summary>
    /// <returns>Why it could not be downloaded; null otherwise.</returns>
    private Exception? DownloadToKeep(string localPath)
    {
        lock (PinLockOf(localPath))
        {
            // A file inside a pinned folder can be unpinned on its own; the
            // file's own attribute wins.
            var attributes = File.GetAttributes(localPath);
            if ((attributes & (UnpinnedAttribute | RecallOnDataAccessAttribute)) != RecallOnDataAccessAttribute)
            {
                return null;
            }

            try
            {
                _keptVersions.CheckRoom((Path.GetDirectoryName(localPath)!, SizeOf(localPath)));
            }
            catch (NotEnoughSpaceException ex)
            {
                return ex;
            }

            var relative = RelativeOf(localPath);
            _providerWrites[localPath] = DateTimeOffset.UtcNow;
            _keptHydrations[localPath] = null;
            var hr = _placeholders.Hydrate(localPath);
            _keptHydrations.TryRemove(localPath, out var why);
            _log?.Invoke(CfApi.Succeeded(hr)
                ? $"Always keep on this device: downloaded '{relative}'."
                : $"Always keep on this device: could not download '{relative}': {HResult.Describe(hr)}.");
            return CfApi.Succeeded(hr) ? null : why ?? new IOException($"Windows reports {HResult.Describe(hr)}.");
        }
    }

    /// <summary>A file written or made, or a folder made: for the next run to look at.</summary>
    private void RecordChanged(string localPath)
    {
        // Its state is set by the run that plans it (see SendLocalChangesAsync):
        // many events are the client's own writes, which carry no state.
        if (!IsStateFile(localPath))
        {
            _conflicts.Found(localPath); // one not sent yet, moved to another folder, is only told as made there
            _changes.Changed(localPath);
            if (!_lookedAtStart.Task.IsCompleted && Directory.Exists(localPath))
            {
                _newFoldersAtStart.Enqueue(localPath);
                _log?.Invoke($"'{RelativeOf(localPath)}' is new or renamed since the start: what is in it is looked at once more.");
            }
        }
    }

    private void RecordWatcherDelete(string localPath)
    {
        // Until the look at the start is over, what the store has under this
        // name can be another item. What the server never had, it need not be
        // told of, and what was in a folder is found where it is.
        if (IsStateFile(localPath) || !_lookedAtStart.Task.IsCompleted)
        {
            return;
        }

        // Directory rows carry a trailing '/', so a folder is handled as one.
        var record = _store.GetByLocalPath(localPath);
        var remotePath = record?.RemotePath ?? RelativeOf(localPath);
        if (IsServerDelete(remotePath))
        {
            return;
        }

        lock (_reporting)
        {
            // Cloud Files reports every delete of a placeholder (NOTIFY_DELETE),
            // and reports a move to another folder as a rename. The watcher sees
            // that same move as delete-old + create-new. It only matters for
            // what is no placeholder yet. That can be a new folder with the name
            // of one that Cloud Files reported.
            RecordMovedWithFolders(localPath, isNameOfAnother: _changes.Pending().Any(c => c.FileId != 0 && LocalChanges.Same(c.LocalPath, localPath)));
            if (record is { IsPlaceholder: true })
            {
                return;
            }

            // One that is there again is another one, or came back: the server
            // never had it, and what was moved into it stays.
            if (record is not null || !Path.Exists(localPath))
            {
                _changes.Deleted(localPath, remotePath, 0, record?.IsDirectory == true);
            }
        }

        ClearState(localPath);
    }

    private void RecordWatcherRename(string oldLocalPath, string newLocalPath)
    {
        if (IsStateFile(oldLocalPath) || IsStateFile(newLocalPath) || _movedAside.TryRemove(newLocalPath, out _))
        {
            return;
        }

        // Cloud Files reports every rename of a placeholder (NOTIFY_RENAME,
        // with its state from before the rename). Files that are not
        // placeholders yet are the watcher's.
        if (_placeholders.QueryState(newLocalPath).IsPlaceholder)
        {
            return;
        }

        // Done already: the copy may have been missed at its old path by now.
        _conflicts.Renamed(oldLocalPath, newLocalPath);
        _conflicts.Found(newLocalPath);

        // Until the look at the start is over, what the store has under the
        // old name can be another item, renamed while the service was stopped.
        // So this one is sent as a new one, a folder with what is in it, and
        // nothing is renamed or replaced on the server. (If it was that item
        // after all, a file saved anew while the service was stopped, the
        // server's version comes back beside it.)
        if (!_lookedAtStart.Task.IsCompleted)
        {
            RecordChanged(newLocalPath);
            return;
        }

        var record = _store.GetByLocalPath(oldLocalPath);
        _changes.Renamed(oldLocalPath, newLocalPath, record?.RemotePath ?? RelativeOf(oldLocalPath), null);
    }

    /// <summary>
    /// Where the server has the item a step is about: where the store last saw
    /// it at the local path it had then. The steps before it are made, and
    /// the store followed each. (Not where its placeholder says: that is from
    /// before those steps.) Without a row, the same path as here.
    /// </summary>
    private (string Relative, FileRecord? Record, bool IsDirectory) OnServer(string localPath, bool isDirectory)
    {
        var record = _store.GetByLocalPath(localPath);
        var relative = record?.RemotePath.TrimEnd('/') ?? ServerPathFor(localPath);
        return (relative, record, isDirectory || record?.IsDirectory == true || _store.GetTree(relative).Count > 0);
    }

    /// <summary>
    /// Deletes a file or folder on the server, and forgets it here. Asked for
    /// once: a server that is there and does not do it, whatever the reason,
    /// is not asked again. That is told, and the item comes back here. (One
    /// that is not there was not asked: the delete waits for it.)
    /// </summary>
    private async Task HandleRemoteDeleteAsync(PlannedDelete delete)
    {
        var (relative, record, isDirectory) = OnServer(delete.LocalPath, delete.IsDirectory);
        if (IsServerDelete(relative))
        {
            return; // the local delete came from the server in the first place
        }

        Exception? failed = null;
        try
        {
            await AskServerAsync(
                () => isDirectory ? DeleteRemoteDirectoryAsync(relative) : DeleteRemoteFileAsync(relative, record),
                _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ServerConnection.IsUnreachable(ex))
        {
            failed = ex;
        }

        // What the server still has comes back here with the next listing. A
        // file's row stays then: one saved under its name meanwhile is sent
        // over that version, and is no conflict with it.
        if (isDirectory)
        {
            _store.DeleteTree(relative);
        }
        else if (record is not null && failed is null)
        {
            _store.DeleteByRemotePath(record.RemotePath);
        }

        if (failed is not null)
        {
            throw new GivenUpException(failed);
        }
    }

    /// <summary>
    /// Deletes a file on the server, as one guarded change: only the version
    /// this client last saw goes. A version the server got since (from
    /// another device), or a file at a path this client never had, stays,
    /// and comes back here with the next listing (Nextcloud restores it too,
    /// rather than lose the change).
    /// </summary>
    private async Task DeleteRemoteFileAsync(string relative, FileRecord? record)
    {
        var (fs, remoteFile) = ResolveRemoteFile(relative);
        var result = await Guarded.MakeAsync(new ServerChange(
            $"'{relative}'",
            [new Guard(relative, Before: Expect.Row(record), After: Expect.Nothing)],
            cancellationToken => Rc.TryDeleteFileAsync(fs, remoteFile, cancellationToken))).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case ServerChangeOutcome.Conflict:
                _log?.Invoke($"'{relative}' was deleted here, but the server has a version this client did not see: the server's is kept and comes back.");
                break;
            case ServerChangeOutcome.AlreadyMade:
                _log?.Invoke($"'{relative}' was deleted here, and the server has nothing there already.");
                break;
            default:
                _log?.Invoke($"Deleted remote '{fs}{remoteFile}'.");
                break;
        }
    }

    /// <summary>
    /// A folder deleted here is deleted on the server with all that is in it,
    /// as Nextcloud and OneDrive do: also what another device changed or added
    /// there since, and what this client never listed. Only the folder itself
    /// is looked at first: a file that has its name by now is not it, and
    /// stays. Nor is a folder of that name that this client never knew the
    /// server to have (one made here and deleted before it was sent): that is
    /// removed only if it is empty. (One that it has, and nobody opened here,
    /// does go: Explorer deletes it without asking what is in it.)
    /// Whether it is gone is looked up also when the server says so: Apache
    /// says yes to a delete that left files behind.
    /// </summary>
    private async Task DeleteRemoteDirectoryAsync(string relativeDirectory)
    {
        var (fs, remoteDirectory) = ResolveRemoteFile(relativeDirectory);
        if (_store.GetTree(relativeDirectory).Count == 0)
        {
            await Rc.RemoveEmptyDirectoriesAsync(fs, remoteDirectory).ConfigureAwait(false);
            return;
        }

        var result = await Guarded.MakeAsync(new ServerChange(
            $"'{relativeDirectory}/'",
            [new Guard(relativeDirectory, Before: Expect.Folder, After: Expect.Nothing)],
            async cancellationToken =>
            {
                await Rc.DeleteDirectoryAsync(fs, remoteDirectory, cancellationToken).ConfigureAwait(false);
                if (await Rc.StatAsync(_remote, relativeDirectory, Listing(), cancellationToken).ConfigureAwait(false) is { IsDirectory: true })
                {
                    throw new InvalidOperationException("The server did not delete everything in it.");
                }
            })).ConfigureAwait(false);
        _log?.Invoke(result.Outcome switch
        {
            ServerChangeOutcome.Conflict => $"'{relativeDirectory}/' was deleted here, but the server has a file of that name: it is kept and comes back.",
            ServerChangeOutcome.AlreadyMade => $"'{relativeDirectory}/' was deleted here, and the server has nothing there already.",
            _ => $"Deleted remote folder '{fs}{remoteDirectory}' with all that was in it.",
        });
    }

    /// <summary>
    /// True while the user's own delete, move or rename of the item at
    /// <paramref name="localPath"/> (or of a folder above it) waits for the
    /// server or is being sent: either its old path or, for a rename, its new
    /// one. A listing must not hand such an item out again: the server still
    /// has it, but only because it has not been told yet.
    /// </summary>
    private bool IsLocalChangePending(string localPath) => _changes.IsPending(localPath);

    /// <summary>
    /// Mirrors a local rename/move on the server, as one step of a run's plan.
    /// Moving out of the drive is a delete. False when the server never had
    /// the item (a file or folder made here, renamed before it was sent):
    /// the run then sends it under its new name.
    /// </summary>
    private async Task<bool> RenameRemoteAsync(PlannedMove move)
    {
        var newRelative = ServerPathFor(move.NewLocalPath);
        if (IsOutside(newRelative))
        {
            await HandleRemoteDeleteAsync(new PlannedDelete(move.OldLocalPath, move.IsDirectory, move.From)).ConfigureAwait(false);
            return true;
        }

        var (oldRelative, record, isDirectory) = OnServer(move.OldLocalPath, move.IsDirectory);
        if (string.Equals(newRelative, oldRelative, StringComparison.Ordinal))
        {
            return true;
        }

        // Known by its row (a folder also by what is in it), or by its
        // placeholder, when that says it is there. A folder that says it is
        // elsewhere is one of the client's own renames, and what the server
        // has at that name is not it.
        var known = record is not null ||
                    (isDirectory && (_store.GetTree(oldRelative).Count > 0 || move.From[0].RemotePath?.TrimEnd('/') == oldRelative));
        if (!known)
        {
            // The server has it under its new name already (moved by a run
            // that was stopped, or put back here): the placeholder is told.
            if (_store.GetByLocalPath(move.NewLocalPath) is { } row && row.RemotePath.TrimEnd('/') == newRelative)
            {
                UpdateMovedPlaceholders(move.NewLocalPath, newRelative, row.IsDirectory, move.Source);
            }

            return false;
        }

        // Only its case changes: through a name of its own. A server can
        // ignore case, and the item itself is then what is found at the new
        // name: rclone, moving it there, deletes that first. If the second
        // move fails, the row says where it is, and the next try goes on
        // from there.
        var from = oldRelative;
        try
        {
            await AskServerAsync(
                async () =>
                {
                    if (IsCaseOnly(oldRelative, newRelative))
                    {
                        await RenameTrackedAsync(oldRelative, oldRelative + InBetweenName, move.OldLocalPath, move.NewLocalPath, record, isDirectory, move.Source).ConfigureAwait(false);
                        from = oldRelative + InBetweenName;
                    }

                    await RenameTrackedAsync(from, newRelative, move.OldLocalPath, move.NewLocalPath, record, isDirectory, move.Source).ConfigureAwait(false);
                },
                _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ServerConnection.IsUnreachable(ex) && !oldRelative.EndsWith(InBetweenName, StringComparison.Ordinal) &&
                                   IsStillAt(oldRelative) && UndoMoveHere(move, oldRelative, isDirectory))
        {
            throw new GivenUpException(ex);
        }

        // Its folder may be a new one that is moved before it is sent too (see LocalChanges.MovedWithFolders).
        if (move.From.FirstOrDefault(c => c is { Kind: LocalChangeKind.Renamed, FileId: not 0 }) is { } moved)
        {
            _store.SetFileId(newRelative + (isDirectory ? "/" : ""), moved.FileId);
        }

        return true;
    }

    /// <summary>What the server has an item under, after its name, while only the case of that changes.</summary>
    private const string InBetweenName = ".opencfdrive-rename";

    /// <summary>Whether the store has the item at this server path: a move from it was not made.</summary>
    private bool IsStillAt(string relative) =>
        _store.GetByRemotePath(relative) is not null || _store.GetTree(relative).Count > 0;

    /// <summary>
    /// A move that failed on the server is undone here: the item goes back to
    /// the name the server keeps it under. When that cannot be done (another
    /// item has the name here by now, its folder is gone, a program has it
    /// open, or what was done since would hit it there: its old folder was
    /// deleted, say), a file that is all on this PC goes its own way, sent as
    /// a new one. False for anything else, which this PC may not have all of:
    /// it waits, and is tried again.
    /// </summary>
    private bool UndoMoveHere(PlannedMove move, string oldRelative, bool isDirectory)
    {
        var (here, back) = (move.NewLocalPath, move.OldLocalPath);
        _conflicts.Renamed(here, back); // Windows does not report the service's own
        try
        {
            if (_changes.AreInTheWayOfUndoing(move.From, here, back))
            {
                throw new IOException("More was done there since.");
            }

            if (isDirectory)
            {
                Directory.Move(here, back);
            }
            else
            {
                File.Move(here, back);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"'{RelativeOf(here)}' could not be put back as '{oldRelative}': {ex.Message}");
            if (isDirectory || !HasUnsyncedLocalChanges(here) || _placeholders.QueryState(here).Partial)
            {
                return false;
            }

            // What has the old name here now is sent over the server's. If
            // nothing has, the server's is forgotten: it comes back with the
            // next listing, and nothing done here until then is done to it.
            if (!File.Exists(back))
            {
                _store.DeleteByRemotePath(oldRelative);
            }

            _changes.Changed(here);
            return true;
        }

        _log?.Invoke($"'{RelativeOf(here)}' is '{oldRelative}' here again, as on the server.");
        _changes.AlsoWrittenAt(here, back);
        UpdateMovedPlaceholders(back, oldRelative, isDirectory, move.Source);

        return true;
    }

    /// <summary>What the server did not do and is not asked again: this PC has settled for what the server keeps.</summary>
    private sealed class GivenUpException(Exception refused) : Exception(refused.Message, refused);

    /// <summary>
    /// A file or folder renamed or moved here, moved on the server as one
    /// guarded change (<see cref="MoveOnServerAsync"/>), then re-keyed in the
    /// store and given its new identity. A download of it meanwhile waits,
    /// and one under way is waited for (see <see cref="PrepareDownload"/>);
    /// for a folder, a first listing of it too (see
    /// <see cref="ListFolderForWindowsAsync"/>). The placeholders are updated
    /// after: marking one in sync waits for a download of it.
    /// <list type="bullet">
    /// <item>Something else is at the new name on the server: both are kept.
    /// This PC's item takes its conflict name, here and there, and the
    /// server's comes here under the name with the next listing.</item>
    /// <item>The item is gone from the server (deleted there meanwhile): the
    /// move is recorded all the same, and the server's delete reaches the item
    /// under its new name with the next listing, as any server delete does:
    /// what has local changes stays, and goes back.</item>
    /// </list>
    /// </summary>
    private async Task RenameTrackedAsync(
        string oldRelative,
        string newRelative,
        string oldLocalPath,
        string newLocalPath,
        FileRecord? record,
        bool isDirectory,
        SyncRootConnection.RenameSource? source)
    {
        // The file this one was moved over here (the user replaced it): the
        // server's copy of it may be moved over, if it is the version last
        // seen. (One that moved away itself was moved there first, and has no
        // row at this name any more.)
        var replaced = !isDirectory && _store.GetByRemotePath(newRelative) is { IsDirectory: false } row ? row : null;

        ServerChangeResult result;
        await _moveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            result = await MoveOnServerAsync(oldRelative, newRelative, record, replaced, isDirectory).ConfigureAwait(false);
            if (!IsTakenOnServer(result, newRelative))
            {
                RecordMove(oldRelative, newRelative, newLocalPath, isDirectory);
            }
        }
        finally
        {
            _moveGate.Release();
        }

        if (IsTakenOnServer(result, newRelative))
        {
            // The server's item keeps the name, and comes back here with the
            // next listing, as after a delete it changed since: the row of
            // the file replaced here would say it is here already.
            if (replaced is not null)
            {
                _store.DeleteByRemotePath(replaced.RemotePath);
            }

            var aside = MoveAsideHere(oldRelative, newLocalPath, isDirectory);
            await RenameTrackedAsync(oldRelative, ServerPathFor(aside), oldLocalPath, aside, record, isDirectory, source).ConfigureAwait(false);
            return;
        }

        var (fs, oldRemote) = ResolveRemoteFile(oldRelative);
        var (_, newRemote) = ResolveRemoteFile(newRelative);
        _log?.Invoke(result.Outcome == ServerChangeOutcome.Conflict
            ? $"'{oldRelative}' was moved here to '{newRelative}', but the server no longer has it; it is gone there."
            : $"Renamed remote {(isDirectory ? "folder " : "")}'{fs}{oldRemote}' -> '{newRemote}'.");
        ClearState(newLocalPath);
        UpdateMovedPlaceholders(newLocalPath, newRelative, isDirectory, source);
    }

    /// <summary>
    /// What is at a folder move's new name is that move's own, and the rest
    /// may be moved to it. rclone moves a folder file by file where the
    /// server cannot move it at once, and may have been stopped, or its
    /// answer lost. So it is when nothing is left at the old name; or when
    /// each file there is one this client has in the folder moved, at the
    /// version last seen. A file this client never listed can be another
    /// device's: only a move begun by this service, which found the name
    /// free, may have put it there, and only if it is not at the old name
    /// still as another version. Otherwise the folder is another device's,
    /// and nothing is moved into it.
    /// </summary>
    private async ValueTask<bool> HoldsOnlyWhatMovesAsync(string oldRelative, string newRelative, CloudItem? found, CancellationToken cancellationToken)
    {
        if (found is not { IsDirectory: true })
        {
            return false;
        }

        var (fs, newRemote) = ResolveRemoteFile(newRelative);
        var (_, oldRemote) = ResolveRemoteFile(oldRelative);
        async Task<List<CloudItem>> FilesIn(string remote) =>
            (await Rc.ListFilesAsync(fs + remote, Listing(), cancellationToken).ConfigureAwait(false)).Where(item => !item.IsDirectory).ToList();

        var rows = _store.GetTree(oldRelative).Where(r => !r.IsDirectory).ToDictionary(r => r.RemotePath[(oldRelative.Length + 1)..], StringComparer.Ordinal);
        var unknown = (await FilesIn(newRemote).ConfigureAwait(false))
            .Where(item => !(rows.TryGetValue(item.RelativePath, out var row) &&
                             !FileVersions.Differs(row.Size, row.ModifiedUtc, row.Hash, item.Size, item.ModifiedTime, item.Hash)))
            .ToList();
        if (unknown.Count == 0 || await Rc.StatAsync(_remote, oldRelative, Listing(), cancellationToken).ConfigureAwait(false) is null)
        {
            return true;
        }

        if (!_movesBegun.ContainsKey((oldRelative, newRelative)))
        {
            return false;
        }

        var left = (await FilesIn(oldRemote).ConfigureAwait(false)).ToDictionary(item => item.RelativePath, StringComparer.Ordinal);
        return unknown.All(item =>
            !left.TryGetValue(item.RelativePath, out var still) ||
            !FileVersions.Differs(still.Size, still.ModifiedTime?.UtcDateTime.ToString("O"), still.Hash, item.Size, item.ModifiedTime, item.Hash));
    }

    /// <summary>
    /// Folder moves asked of the server that found the new name free, by their
    /// server paths, until they are made.
    /// </summary>
    private readonly ConcurrentDictionary<(string Old, string New), byte> _movesBegun = new();

    private static bool IsCaseOnly(string oldRelative, string newRelative) =>
        string.Equals(oldRelative, newRelative, StringComparison.OrdinalIgnoreCase);

    /// <summary>A move found something else at its new name on the server.</summary>
    private static bool IsTakenOnServer(ServerChangeResult result, string newRelative) =>
        result.Outcome == ServerChangeOutcome.Conflict && result.At?.Path == newRelative;

    /// <summary>
    /// Moves an item on the server, guarded: rclone moves over whatever is at
    /// the new name, so that is looked at first. It goes over nothing, or
    /// over the version this client last saw of the file it replaced here,
    /// as an upload of it would; not over anything else. That the item is
    /// still at its old name the server checks itself (a move of nothing
    /// fails).
    /// </summary>
    private async Task<ServerChangeResult> MoveOnServerAsync(string oldRelative, string newRelative, FileRecord? record, FileRecord? replaced, bool isDirectory)
    {
        var (fs, oldRemote) = ResolveRemoteFile(oldRelative);
        var (_, newRemote) = ResolveRemoteFile(newRelative);

        var result = await Guarded.MakeAsync(new ServerChange(
            $"'{oldRelative}' -> '{newRelative}'",
            [
                new Guard(
                    newRelative,
                    Before: replaced is not null ? Expect.Row(replaced).Or(Expect.Nothing) : Expect.Nothing,
                    After: isDirectory
                        ? Expect.Where("a folder of what is moved", (found, cancellationToken) => HoldsOnlyWhatMovesAsync(oldRelative, newRelative, found, cancellationToken))
                        : Expect.Row(record)),
                new Guard(oldRelative, Before: isDirectory ? Expect.Folder : Expect.AnyFile, After: Expect.Nothing, ServerRefuses: true),
            ],
            isDirectory
                ? async cancellationToken =>
                {
                    _movesBegun[(oldRelative, newRelative)] = 0;
                    await Rc.MoveDirectoryAsync(fs, oldRemote, newRemote, cancellationToken).ConfigureAwait(false);
                    await Rc.RemoveEmptyDirectoriesAsync(fs, oldRemote, cancellationToken).ConfigureAwait(false);
                }
                : cancellationToken => Rc.MoveFileAsync(fs, oldRemote, newRemote, cancellationToken))).ConfigureAwait(false);
        _movesBegun.TryRemove((oldRelative, newRelative), out _);
        return result;
    }

    /// <summary>The store and what is kept in memory follow a move the server has made.</summary>
    private void RecordMove(string oldRelative, string newRelative, string newLocalPath, bool isDirectory)
    {
        var now = DateTimeOffset.UtcNow;
        if (isDirectory)
        {
            _store.RenameTree(oldRelative, newRelative, newLocalPath);
            foreach (var row in _store.GetTree(newRelative))
            {
                _localChangeAt[row.RemotePath] = now;
            }

            return;
        }

        _store.RenameRemotePath(oldRelative, newRelative, newLocalPath, newRelative);
        _localChangeAt[newRelative] = now;
    }

    /// <summary>
    /// An item moved here onto a name the server has something else at takes
    /// its conflict name here; the move then goes to that name. Its row says
    /// where it is first, so that the rename this makes, reported like any
    /// other, is sent from the server path the item has.
    /// </summary>
    private string MoveAsideHere(string oldRelative, string newLocalPath, bool isDirectory)
    {
        var aside = ConflictCopies.PathFor(newLocalPath, isDirectory ? Directory.GetLastWriteTime(newLocalPath) : File.GetLastWriteTime(newLocalPath));
        if (isDirectory)
        {
            _store.RenameTree(oldRelative, oldRelative, newLocalPath);
            Directory.Move(newLocalPath, aside);
        }
        else
        {
            _store.RenameRemotePath(oldRelative, oldRelative, newLocalPath, oldRelative);
            File.Move(newLocalPath, aside);
            _itemStates.ConflictCopy(aside);
        }

        ReportMovedAside(newLocalPath, aside);
        return aside;
    }

    private void ReportMovedAside(string localPath, string aside) =>
        ReportConflict(aside, $"'{RelativeOf(localPath)}' was moved here onto a name the server has something else at; both are kept, this PC's as '{RelativeOf(aside)}'.");

    /// <summary>
    /// After a rename has reached the server: gives the placeholder its new
    /// identity, and marks it in sync again (the platform clears in-sync on
    /// every rename). A folder always: its name is all there is of it to send,
    /// and what was done in it since, which changes its write time, is sent by
    /// itself. A file if it was unchanged just before the rename (in sync and
    /// as it was synced, see MatchesLastSync) and has not been written since;
    /// it would otherwise look edited, and be downloaded and uploaded again.
    /// One that had local changes keeps waiting for its upload, unless those
    /// were sent while it was renamed: its upload ended with the file under
    /// its new name (<see cref="_sentWhileRenamed"/>), and it is still the
    /// version sent, under its old name, which the server has just taken off.
    /// </summary>
    private void UpdateRenamedPlaceholder(string localPath, string identityPath, SyncRootConnection.RenameSource? source)
    {
        var identity = CloudPlaceholderService.BuildFileIdentity(identityPath);
        var record = _store.GetByRemotePath(identityPath);

        // A rename sent later (it was kept while offline) has no state from
        // before it; the file's size and write time against its last sync
        // tell instead.
        var unchanged = Directory.Exists(localPath) || (source is null
            ? record?.SyncedLocalState is not null && MatchesLastSync(localPath, record)
            : source.InSync &&
              new FileInfo(localPath) is { Exists: true } file &&
              file.LastWriteTimeUtc == source.LastWriteUtc &&
              file.Length == source.Length &&
              MatchesLastSync(localPath, record));

        if (unchanged)
        {
            _placeholders.MarkInSync(localPath, identity);
        }
        else if (record is { IsDirectory: false, FileId: not 0 } &&
                 _sentWhileRenamed.TryRemove(record.FileId, out var sent) &&
                 _placeholders.MarkInSync(localPath, identity, sent.Length, sent))
        {
            _log?.Invoke($"'{identityPath}' was sent as it is while it was renamed: in sync under its new name.");
        }
        else
        {
            _placeholders.UpdateFileIdentity(localPath, identity);
        }
    }

    private void UpdateMovedPlaceholders(string localPath, string relative, bool isDirectory, SyncRootConnection.RenameSource? source)
    {
        if (isDirectory)
        {
            UpdateMovedFolderPlaceholders(relative, source);
        }
        else
        {
            UpdateRenamedPlaceholder(localPath, relative, source);
        }
    }

    /// <summary>
    /// After a folder's move has reached the server: the folder is marked in
    /// sync as <see cref="UpdateRenamedPlaceholder"/> does; what is inside
    /// keeps its in-sync state (only the folder was renamed) and is given its
    /// new identity, so opening a file there still downloads from the right path.
    /// </summary>
    private void UpdateMovedFolderPlaceholders(string newRelative, SyncRootConnection.RenameSource? source)
    {
        foreach (var row in _store.GetTree(newRelative))
        {
            if (!(File.Exists(row.LocalPath) || Directory.Exists(row.LocalPath)))
            {
                continue;
            }

            if (string.Equals(row.RemotePath, newRelative + "/", StringComparison.Ordinal))
            {
                UpdateRenamedPlaceholder(row.LocalPath, row.RemotePath, source);
            }
            else
            {
                _placeholders.UpdateFileIdentity(row.LocalPath, CloudPlaceholderService.BuildFileIdentity(row.RemotePath));
            }
        }
    }

    private string RelativeOf(string localPath) =>
        Path.GetRelativePath(_syncRootPath, localPath).Replace('\\', '/');

    /// <summary>Whether a path made relative to the drive is not in it. A name may start with dots itself.</summary>
    private static bool IsOutside(string relative) =>
        relative == ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative);

    /// <summary>
    /// Where something the server does not have yet goes: into the folder as
    /// the server names it. Windows ignores case, and a change can be reported
    /// under the case a folder had before; on a server that does not, the path
    /// as it is here would then be another folder beside the one meant.
    /// </summary>
    /// <param name="name">Its name, where that is not the one in the path.</param>
    private string ServerPathFor(string localPath, string? name = null)
    {
        name ??= Path.GetFileName(localPath);
        if (Path.GetDirectoryName(localPath) is not { } folder || !LocalChanges.IsUnder(folder, _syncRootPath))
        {
            return RelativeOf(Path.Combine(Path.GetDirectoryName(localPath) ?? "", name));
        }

        return (_store.GetByLocalPath(folder) is { IsDirectory: true } row ? row.RemotePath.TrimEnd('/') : ServerPathFor(folder)) + "/" + name;
    }

    /// <summary>
    /// Maps a sync-root-relative path to the real rclone target. The DB stores
    /// paths relative to the configured remote, which is not a valid rclone
    /// spec on its own: uploadfile/deletefile would treat it as a local path.
    /// </summary>
    private (string Fs, string RemoteFile) ResolveRemoteFile(string relative)
    {
        var (fs, baseRemote) = RcloneRcClient.SplitRemote(_remote);
        var remoteFile = string.IsNullOrEmpty(baseRemote) ? relative : $"{baseRemote}/{relative}";
        return (fs, remoteFile);
    }

    /// <summary>
    /// A folder made here is made on the server too, as Nextcloud and OneDrive
    /// do (uploading a file creates the folders above it, but an empty folder
    /// has nothing to upload). Returns what is in a folder it made: a folder
    /// moved or copied in is reported alone, without what it holds.
    /// </summary>
    private async Task<IReadOnlyList<string>> CreateRemoteFolderAsync(string localPath)
    {
        if (!Directory.Exists(localPath))
        {
            return []; // renamed or deleted meanwhile
        }

        var relative = _store.GetByLocalPath(localPath) is { IsDirectory: true } row
            ? row.RemotePath.TrimEnd('/')
            : ServerPathFor(localPath, LocalFileVersion.NameAt(localPath));
        var remotePath = relative + "/";
        if (_store.GetByRemotePath(remotePath) is not null && _placeholders.QueryState(localPath).IsPlaceholder)
        {
            return []; // a folder the server already has
        }

        // Made over nothing, or over a folder the server has already. Over a
        // file both are kept, this PC's folder under its conflict name. Not
        // every server refuses that by itself (rclone's WebDAV takes the 405
        // of a MKCOL over a file for a folder that is there), so it is looked
        // up first, as any change.
        var (fs, remoteDirectory) = ResolveRemoteFile(relative);
        var result = await Guarded.MakeAsync(new ServerChange(
            $"'{relative}'",
            [new Guard(relative, Before: Expect.NoFile, After: Expect.Folder)],
            cancellationToken => Rc.MakeDirectoryAsync(fs, remoteDirectory, cancellationToken))).ConfigureAwait(false);
        if (result.Outcome == ServerChangeOutcome.Conflict)
        {
            var aside = ConflictCopies.PathFor(localPath, Directory.GetLastWriteTime(localPath));
            Directory.Move(localPath, aside);
            ReportConflict(aside, $"the server has a file at '{relative}', where a folder was made here; both are kept, this PC's as '{RelativeOf(aside)}'.");
            return [aside];
        }

        _store.UpsertFile(
            remotePath: remotePath,
            localPath: localPath,
            fileIdentity: remotePath,
            fileId: 0,
            isPlaceholder: true,
            isDirectory: true,
            size: 0,
            modifiedUtc: null,
            inSync: true);
        _localChangeAt[remotePath] = DateTimeOffset.UtcNow;

        // Everything in it is here, so it is fully populated: listed, and
        // kept current by the background sync from now on.
        if (!_placeholders.QueryState(localPath).IsPlaceholder)
        {
            _placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(remotePath), markInSync: true);
        }

        _log?.Invoke($"Created folder '{relative}' on {fs}.");
        return Directory.EnumerateFileSystemEntries(localPath).ToList();
    }

    /// <summary>
    /// How often a full run reads the whole drive for changes the watch did
    /// not report: Nextcloud's fullLocalDiscoveryInterval, an hour.
    /// </summary>
    private static readonly TimeSpan WholeDriveInterval = TimeSpan.FromHours(1);

    private DateTimeOffset _wholeDriveLookedAt = DateTimeOffset.UtcNow;
    private volatile bool _wholeDriveDue;

    /// <summary>What was changed while the service was not running is found, or never will be (<see cref="LookAtStart"/>).</summary>
    private readonly TaskCompletionSource _lookedAtStart = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set once that failed, or the engine stops: folders are not kept waiting for it (<see cref="MayListAsync"/>).</summary>
    private readonly TaskCompletionSource _waitNoLonger = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _started;
    private int _looksInVain;

    // How far the first look is: the items looked at, of how many, and the
    // percent told last. A later one is no start any more: the drive waits for
    // the user.
    private int _looked;
    private int _toLookAt;
    private int _lookedPercent;

    private void Looked()
    {
        if (_looksInVain > 0)
        {
            return;
        }

        // Never less than told: the drive may be read again (see DiscoverRenames).
        var percent = (int)Math.Min(99, ++_looked * 100L / Math.Max(1, _toLookAt));
        if (percent > _lookedPercent)
        {
            Volatile.Write(ref _lookedPercent, percent);
            OnActivityChanged();
        }
    }

    /// <summary>These, each counted as looked at when it is taken.</summary>
    private IEnumerable<string> Counted(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            Looked();
            yield return path;
        }
    }

    // The first run knows how many local changes there are from before the
    // start: it sends them now, or they wait for the server (Activity).
    private volatile bool _changesCounted;

    private void ChangesCounted()
    {
        if (!_changesCounted)
        {
            _changesCounted = true;
            OnActivityChanged();
        }
    }

    /// <summary>What <see cref="LookAtStart"/> waits for: it can be renamed once no program uses it.</summary>
    private sealed class CannotBeMovedAsideException(string name, Exception failure) : Exception(
        $"Nothing is synced until '{name}' can be renamed here, as the server has something else with that name. " +
        $"Close the programs that use it. {ProblemText.Reason(failure.Message)}", failure);

    /// <summary>The conflict names that look gave.</summary>
    private readonly HashSet<string> _renamedAtStart = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The new folders made, renamed or moved here before that look is over.
    /// Windows asks for none of these, and synced items that were moved into
    /// one while the service was stopped went along: the look can have missed
    /// them, or found them where they are no more.
    /// </summary>
    private readonly ConcurrentQueue<string> _newFoldersAtStart = new();

    /// <summary>
    /// New folders that look gave their conflict name: the watcher tells of
    /// that as of a rename the user made, of what had the name on the server.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _movedAside = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the watch of the drive missed is found by reading the whole
    /// drive, as Nextcloud does: after the watch lost changes, and every
    /// <see cref="WholeDriveInterval"/>.
    /// </summary>
    private void LookAtWholeDriveIfDue(bool full)
    {
        if (!(_wholeDriveDue || (full && DateTimeOffset.UtcNow - _wholeDriveLookedAt >= WholeDriveInterval)))
        {
            return;
        }

        _wholeDriveDue = false;
        try
        {
            using (_reads?.LetGo())
            {
                DiscoverLocalChanges(atStart: false);
            }

            _openProblems.OfDrive(LookForChanges, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _openProblems.OfDrive(LookForChanges, $"Looking at the whole drive for changes failed. {ProblemText.Reason(ex.Message)}");
            ReportProblem($"Looking at the whole drive for changes failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Changes made here while the service was not running, found when it
    /// starts (Nextcloud's local discovery does the same): what was renamed or
    /// moved is renamed on the server, edited or new files are uploaded, new
    /// folders created there, with the first run. Deletes are not taken from
    /// it: unregistering the drive removes every online-only file, and that
    /// must never delete them on the server. What is missing comes back from
    /// the server instead; the deletes made before the service stopped are in
    /// the journal.
    /// </summary>
    /// <param name="atStart">Renames are looked for only then: Windows reports every later one.</param>
    private void DiscoverLocalChanges(bool atStart)
    {
        _wholeDriveLookedAt = DateTimeOffset.UtcNow;
        int files = 0, folders = 0;

        // What failed and waits for its next try is left to that: found
        // again here, it would go at once, whatever its wait (a file the
        // server refuses as too big, once a day, would go every hour).
        var allFolders = Directory.EnumerateDirectories(_syncRootPath, "*", WholeTree).ToList();
        var allFiles = Directory.EnumerateFiles(_syncRootPath, "*", WholeTree);
        if (atStart)
        {
            // Each folder is looked at twice: for its rename, and whether it
            // is new. New files are not in the number, nor what is gone.
            (_looked, _toLookAt) = (0, _store.Count() + allFolders.Count);
            allFiles = Counted(allFiles);
        }

        var unsynced = new List<string>();
        foreach (var file in allFiles)
        {
            if (!IsStateFile(file) && !_retries.Has(file) && HasUnsyncedLocalChanges(file))
            {
                _changes.Changed(file); // at once: a rename reported from here on takes it along
                unsynced.Add(file);
            }
        }

        if ((atStart ? DiscoverRenames(Counted(allFolders).Concat(unsynced)) : 0) is not { } renames)
        {
            DiscoverLocalChanges(atStart);
            return;
        }

        foreach (var folder in atStart ? Counted(allFolders) : allFolders)
        {
            // A new one can have the name of one that was renamed.
            if (!_retries.Has(folder) && (_store.GetByRemotePath(RelativeOf(folder) + "/") is null || _changes.IsPending(folder)) &&
                !_placeholders.QueryState(folder).IsPlaceholder)
            {
                _changes.Changed(folder);
                _itemStates.WaitingToUpload(folder);
                _conflicts.Found(folder);
                folders++;
            }
        }

        foreach (var file in unsynced)
        {
            _itemStates.WaitingToUpload(file);
            _conflicts.Found(file);
            files++;
        }

        // What was not sent before, and need not be now.
        _transfers.RemoveNotSent(path => LocalPathOf(path) is var local && !(File.Exists(local) && HasUnsyncedLocalChanges(local)));

        if (renames + files + folders > 0)
        {
            _log?.Invoke($"Changes found on the drive: {renames} rename(s), {files} file(s) and {folders} folder(s) are sent to the server.");
        }
    }

    /// <summary>
    /// Records what was renamed or moved while the service was not running, as
    /// if Windows had reported it: a placeholder keeps the server path it was
    /// given wherever it goes, so it tells which item it is. Where the server
    /// keeps something else at an item's name, the item gets its conflict name.
    /// </summary>
    /// <param name="localPaths">The folders, each before what is in it, then the files.</param>
    /// <returns>How many; null when one was given its conflict name, or is elsewhere by now: the drive is to be read again.</returns>
    private int? DiscoverRenames(IEnumerable<string> localPaths)
    {
        var found = Synced(localPaths);
        while (!_newFoldersAtStart.IsEmpty)
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (_newFoldersAtStart.TryDequeue(out var folder))
            {
                folders.Add(folder);
            }

            // Where they are now, and no more where they were found before.
            var moved = Synced(folders.Where(folder => !UnreportedRenames.AtAndAbove(folder).Skip(1).Any(folders.Contains)).SelectMany(EntriesIn));
            if (moved.Count > 0)
            {
                var now = moved.Select(item => item.Row.RemotePath).ToHashSet();
                found = found
                    .Where(item => !now.Contains(item.Row.RemotePath))
                    .Concat(moved)
                    .OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase) // each folder before what is in it
                    .ToList();
            }
        }

        // What the server is yet to be told of, but for what Windows refused.
        var waiting = _changes.Pending().Where(c => c.Kind != LocalChangeKind.Changed).ToList();
        var plan = LocalChangePlanner.Plan(waiting, this, DateTimeOffset.UtcNow + LocalChangePlanner.LeaveTimeout);
        var refused = plan.Dropped.Where(d => d.Reason is not null).SelectMany(d => d.Changes).Concat(plan.Later).ToHashSet();

        var (renames, taken) = UnreportedRenames.Find(
            found,
            waiting.Where(c => !refused.Contains(c)).ToList(),
            _store.GetByLocalPath,
            (path, row) => _placeholders.ServerPathOf(path) == row.RemotePath);
        if (renames.Any(rename => _placeholders.ServerPathOf(rename.To) != rename.Row.RemotePath))
        {
            return null; // moved on with a new folder, since it was found
        }

        if (taken is not null && !_changes.WasReportedAt(taken))
        {
            if (_renamedAtStart.Contains(taken))
            {
                throw new InvalidOperationException($"No free name was found for '{taken}'."); // or this could go on for ever
            }

            var aside = ConflictCopies.PathFor(taken, Directory.GetLastWriteTime(taken));
            if (!_placeholders.QueryState(taken).IsPlaceholder)
            {
                _movedAside[aside] = 0;
            }

            try
            {
                Directory.Move(taken, aside); // files too
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CannotBeMovedAsideException(RelativeOf(taken), ex);
            }

            _renamedAtStart.Add(aside);
            ReportMovedAside(taken, aside);
            return null;
        }

        var leftOut = _changes.RenamedUnreported(renames, path => _placeholders.QueryState(path).FileId);
        if ((taken ?? leftOut.FirstOrDefault()?.To) is { } name)
        {
            ReportGivenUp($"What was renamed or moved while OpenCfDrive was not running, such as '{RelativeOf(name)}', was not renamed on the server: something there was renamed or deleted as well.");
        }

        return renames.Count - leftOut.Count;
    }

    /// <summary>Of these, the items the store knows by the server path they were given.</summary>
    private List<UnreportedRenames.Item> Synced(IEnumerable<string> localPaths) =>
        localPaths
            .Select(path => (Path: path, Row: _placeholders.ServerPathOf(path) is { } known ? _store.GetByRemotePath(known) : null))
            .Where(item => item.Row is not null)
            .Select(item => new UnreportedRenames.Item(item.Path, item.Row!))
            .ToList();

    /// <summary>All that is in a folder, at any depth; nothing in one that is gone, or is a file by now.</summary>
    private static List<string> EntriesIn(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder, "*", WholeTree).ToList();
        }
        catch (IOException ex) when (ex is DirectoryNotFoundException || !Directory.Exists(folder))
        {
            return [];
        }
    }

    private static readonly EnumerationOptions WholeTree = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };

    public async Task<bool> UploadAsync(string localPath, CancellationToken cancellationToken = default)
    {
        _notCopiedAside.TryRemove(localPath, out _);
        _conflicts.Found(localPath); // sent or not, it is one: also in a folder not sent yet that was moved
        if (!File.Exists(localPath))
        {
            ClearState(localPath);
            return false;
        }

        // Never read while a download is still writing it: the change waits
        // for the run that the download's end asks for.
        if (_connection?.IsHydrating(localPath) == true)
        {
            _changes.Changed(localPath);
            _itemStates.WaitingToUpload(localPath);
            return false;
        }

        var info = new FileInfo(localPath);
        var version = LocalFileVersion.At(localPath) ?? new LocalFileVersion(0, info.Length, info.LastWriteTimeUtc);
        var record = _store.GetByLocalPath(localPath);
        var relative = record?.RemotePath.TrimEnd('/') ?? ServerPathFor(localPath, LocalFileVersion.NameAt(localPath));

        // Nothing new to send? Size alone cannot tell (a same-size edit is
        // still an edit).
        var state = _placeholders.QueryState(localPath);

        // Unchanged means in sync and still as it was synced (see
        // MatchesLastSync): downloading, freeing space and server updates
        // keep both, and a rename is marked in sync again once it reaches
        // the server. A dehydrated placeholder is unchanged, so its empty
        // local copy is never sent over good server data.
        if (state is { IsPlaceholder: true, InSync: true } && MatchesLastSync(localPath, record))
        {
            ClearState(localPath);
            return false;
        }

        // A plain file still as it was last synced (unregistering leaves
        // downloaded files so): made a placeholder again, not sent again.
        if (!state.IsPlaceholder && record is { IsDirectory: false, SyncedLocalState: not null } && MatchesLastSync(localPath, record))
        {
            _placeholders.ConvertToPlaceholder(localPath, CloudPlaceholderService.BuildFileIdentity(record.RemotePath), markInSync: true);
            ClearState(localPath);
            return false;
        }

        // Sent only over the version this client last saw, or where the
        // server has nothing (see ServerChanges): anything else there is
        // another device's, and both are kept, as in Nextcloud. The server's
        // version gets the name, and this PC's is kept as a conflict copy,
        // which is sent as a file of its own.
        var (fs, remoteFile) = ResolveRemoteFile(relative);
        var remoteDirectory = remoteFile.Contains('/')
            ? remoteFile[..remoteFile.LastIndexOf('/')]
            : string.Empty;
        var transfer = _transfers.Begin(TransferKind.Upload, relative, info.Length);

        // The version this is about: the one whose last upload ended in doubt,
        // else the file as it is now, then as each try opens it. It can be
        // renamed, deleted or saved over while it is sent, so what the server
        // has is compared with this one, not with whatever is at the path by
        // then.
        var opened = _inDoubt.TryGetValue(relative, out var sent);
        if (!opened)
        {
            sent = version;
        }

        var upload = new ServerChange(
            $"'{relative}'",
            [
                new Guard(
                    relative,
                    Before: Expect.Row(record is { IsDirectory: false } ? record : null).Or(Expect.Nothing)
                        .Or(Expect.Where("the part of it that got there", async (found, ct) => opened && await IsCutOffAsync(localPath, sent, relative, found, ct).ConfigureAwait(false))),
                    After: Expect.Where("this PC's version", (found, _) => HoldsVersionAsync(localPath, sent, opened, record, found))),
            ],
            ct => Rc.UploadFileAsync(fs, remoteDirectory, localPath, ct, UploadGroup(transfer), v =>
            {
                (sent, opened) = (v, true);
                _inDoubt[relative] = v;
            }))
        {
            Resends = Resends,
            IsLost = ex => ex is UploadFailedException { Answered: false },
        };

        // What the server has then is its metadata for the store, which is
        // what later listings are compared against, and it must be what was
        // sent. If it is not, nothing is taken from the server: the file only
        // counts as not sent, and goes again later.
        CloudItem? arrived = null;
        ServerChangeResult result;
        try
        {
            result = await Guarded.MakeAsync(upload, cancellationToken).ConfigureAwait(false);
            _inDoubt.TryRemove(relative, out _);
            if (result.Outcome == ServerChangeOutcome.Made)
            {
                (var looked, arrived) = await GetServerMetadataAsync(relative, cancellationToken).ConfigureAwait(false);
                if (looked && await FindWhatArrivedWrongAsync(localPath, sent, arrived).ConfigureAwait(false) is ({ } wrong, var sentAt))
                {
                    if (arrived is not null && await IsOwnUploadAsync(localPath, sentAt ?? localPath, relative, sent.SizeAndTime, arrived, cancellationToken).ConfigureAwait(false))
                    {
                        RememberOwnUpload(localPath, relative, record, state, arrived);
                    }

                    throw new InvalidOperationException(wrong);
                }
            }
        }
        catch
        {
            // What becomes of it, the step says (StepAsync): failed, waiting
            // for a program, or no line at all.
            _transfers.Drop(transfer);
            throw;
        }

        if (result.Outcome == ServerChangeOutcome.Conflict)
        {
            _transfers.Drop(transfer);
            await KeepBothAsync(localPath, relative, record, state, result, cancellationToken).ConfigureAwait(false);
            return false;
        }

        // On the server already, before anything was sent (the same edit made
        // on another PC, or an upload whose answer never came): recorded as
        // if it had been sent now.
        var alreadyThere = result.Outcome == ServerChangeOutcome.AlreadyMade;
        if (alreadyThere)
        {
            arrived = result.Seen.GetValueOrDefault(relative);
            _transfers.Drop(transfer);
        }
        else
        {
            _transfers.Done(transfer);
        }

        // Most remotes stamp their own modification time on upload, so the
        // local one would read as a server-side change. The file's own size
        // and time as sent are kept beside the server's: what an edit is told
        // by from now on. Under the name it was sent as, even if it was
        // renamed or deleted here meanwhile: that change is sent next, and
        // the server has the file under this name until then (Nextcloud
        // records it so too, with the inode its discovery saw).
        _store.UpsertFile(
            remotePath: relative,
            localPath: localPath,
            fileIdentity: relative,
            fileId: sent.FileId != 0 ? sent.FileId : state.FileId != 0 ? state.FileId : record?.FileId ?? 0,
            isPlaceholder: true,
            isDirectory: false,
            size: arrived?.Size ?? sent.Length,
            modifiedUtc: arrived?.ModifiedTime ?? new DateTimeOffset(sent.WriteUtc, TimeSpan.Zero),
            inSync: true,
            localSize: sent.Length,
            localWriteUtc: sent.WriteUtc,
            hash: arrived?.Hash);
        _localChangeAt[relative] = DateTimeOffset.UtcNow;
        ClearState(localPath);

        _log?.Invoke(alreadyThere
            ? $"'{relative}' is on the server already, with the same content: nothing to send."
            : $"Uploaded '{relative}' ({sent.Length} bytes) to {fs}{remoteDirectory}.");

        MarkSent(localPath, relative, state.IsPlaceholder, sent);
        return !alreadyThere;
    }

    /// <summary>
    /// Once the server has it: the file is marked in sync, or made a placeholder (as
    /// Nextcloud does after each upload), if it is still the version that was
    /// sent, checked through the handle that marks it. One renamed or deleted
    /// meanwhile is left as it is: the rename or delete was reported, and its
    /// own step goes next. One saved over or written since was not sent: it
    /// is never marked, and is sent next (Nextcloud's "another sync needed").
    /// </summary>
    /// <param name="wasPlaceholder">
    /// Decided by the file, not the store: a plain file can take a known
    /// placeholder's place (an editor saving through a temp file).
    /// </param>
    private void MarkSent(string localPath, string relative, bool wasPlaceholder, LocalFileVersion sent)
    {
        var identity = CloudPlaceholderService.BuildFileIdentity(relative);

        // With the file's size: the platform's own record of it is what Free
        // up space later downloads back, and an edit in place does not change
        // it (EditedPlaceholderContractTest).
        var marked = wasPlaceholder
            ? _placeholders.MarkInSync(localPath, identity, sent.Length, unchangedFrom: sent)
            : _placeholders.ConvertToPlaceholder(localPath, identity, markInSync: true, unchangedFrom: sent);
        if (marked)
        {
            return;
        }

        if (LocalFileVersion.At(localPath) is not { } there)
        {
            // Renamed or deleted while it was sent. Renamed in the drive, it
            // is in sync under its new name once the rename reaches the server.
            if (sent.FileId != 0 && WhereIsSent(localPath, sent) is not null)
            {
                _sentWhileRenamed[sent.FileId] = sent;
            }

            // A file that was no placeholder has only the file watcher to
            // report that, which leaves out a file the store has as one, as
            // it has since the upload: a delete it reports only now would be
            // lost. A rename it still reports, by the file, and this delete
            // then finds nothing.
            if (!wasPlaceholder && !_changes.IsPendingAt(localPath))
            {
                _changes.Deleted(localPath, relative, sent.FileId, isDirectory: false);
            }
        }
        else if (there != sent)
        {
            _log?.Invoke($"'{relative}' changed while it was sent; it is sent again.");
            _changes.Changed(localPath);
            _itemStates.WaitingToUpload(localPath);
        }
    }

    /// <summary>
    /// The same file on both sides, by Nextcloud's test: equal size and
    /// modification time, to within the remote's precision. Never on a
    /// remote that keeps no file times: its times are its own upload times.
    /// </summary>
    private bool SameAsServer(LocalFileVersion local, CloudItem server) =>
        _capabilities.KeepsFileTimes &&
        local.Length == server.Size &&
        server.ModifiedTime is { } serverTime &&
        (serverTime.UtcDateTime - local.WriteUtc).Duration() < _capabilities.TimeTolerance;

    /// <summary>
    /// The server's item is the version of a file this PC sends: the same
    /// content hash, where the remote keeps one and that version is still here
    /// (<see cref="WhereIsSent"/>). Else the same size and time, where that
    /// surely tells: for a file this client did not have before (both sides
    /// added it), or, once it was being sent (<paramref name="opened"/>), when
    /// the server no longer has the version it had. Not for an edit before
    /// that: one made elsewhere can well have the same size, and the same
    /// second. Nor while the server's version is still the one last seen: an
    /// edit that keeps the file's size and time looks like it.
    /// </summary>
    private async ValueTask<bool> HoldsVersionAsync(string localPath, LocalFileVersion version, bool opened, FileRecord? record, CloudItem? found)
    {
        if (found is not { IsDirectory: false })
        {
            return false;
        }

        if (WhereIsSent(localPath, version) is { } at &&
            await HasServerContentAsync(at, found.Hash).ConfigureAwait(false) is { } same &&
            LocalFileVersion.At(at) == version)
        {
            return same;
        }

        return SameAsServer(version, found) && (record is null || (opened && ServerMovedOn(record, found)));
    }

    /// <summary>
    /// An upload found something other than the version it was to replace, and
    /// not this PC's either: another device's. Both are kept: a folder keeps
    /// the name and the file is kept under its conflict name; a file takes the
    /// name, and this PC's version is kept as a conflict copy (see
    /// <see cref="ApplyServerVersionAsync"/>), each sent as a file of its own.
    /// A file this client never saw gets a row that names no version until
    /// the server's is in place (<see cref="NoVersion"/>): naming it before
    /// that, the next upload would go over it if the file could not be
    /// replaced (it is open in a program) or the service stopped meanwhile.
    /// As it is, the next listing or upload finds the conflict again.
    /// </summary>
    private async Task KeepBothAsync(
        string localPath,
        string relative,
        FileRecord? record,
        PlaceholderState state,
        ServerChangeResult result,
        CancellationToken cancellationToken)
    {
        // Renamed or deleted here meanwhile: that change was recorded, and
        // goes next, with what the server has then looked at first.
        if (result.Seen.GetValueOrDefault(relative) is not { } found || !File.Exists(localPath))
        {
            return;
        }

        if (found.IsDirectory)
        {
            if (KeepConflictCopy(localPath, relative) is not null)
            {
                // The client's own delete: not sent (it would go to the folder).
                _serverDeletes[relative] = DateTimeOffset.UtcNow;
                File.Delete(localPath);
                ClearState(localPath);
                if (record is not null)
                {
                    _store.DeleteByRemotePath(record.RemotePath);
                }
            }

            return;
        }

        if (record is null)
        {
            _store.UpsertFile(
                remotePath: relative,
                localPath: localPath,
                fileIdentity: relative,
                fileId: state.FileId,
                isPlaceholder: state.IsPlaceholder,
                isDirectory: false,
                size: NoVersion,
                modifiedUtc: null,
                inSync: false,
                localSize: NoVersion,
                localWriteUtc: DateTime.UnixEpoch);
        }

        // Its content was compared already. Not while a kept file's download
        // puts this version in place.
        await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ApplyServerVersionAsync(localPath, relative, found.Size, found.ModifiedTime, found.Hash, compareContent: false).ConfigureAwait(false);
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// A row's size when it names no version: the server has a file there,
    /// and this client never had it. No file is like it, on either side (-1
    /// is a size the server cannot say).
    /// </summary>
    private const long NoVersion = long.MinValue;

    public async ValueTask DisposeAsync()
    {
        _scheduler?.Dispose();
        _scheduler = null;

        _reads?.Dispose();
        if (_shown is not null)
        {
            await _shown.DisposeAsync().ConfigureAwait(false);
        }

        _watcher?.Dispose();
        _watcher = null;

        // No more downloads of kept files; one being put in place is let
        // finish, while the drive can still fill it.
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _applyGate.WaitAsync().ConfigureAwait(false);
        _applyGate.Release();
        _keptVersions.Clear();

        _waitNoLonger.TrySetResult();
        _connection?.Dispose();
        _connection = null;

        _server?.Dispose();
        _server = null;

        _serve?.Dispose();
        _serve = null;

        _rc?.Dispose();
        _rc = null;

        _itemStates.Dispose();

        // The drive stays registered: stopping the service (the app's Stop,
        // a restart to apply settings) is not removing the drive. Until the
        // service is back, Explorer still lists it and downloaded files open;
        // online-only ones wait for it. Unregistering is the uninstaller's
        // and --unregister's job, and the app's when the drive moves.
        await Task.CompletedTask;
    }
}
