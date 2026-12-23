namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Looks at the server for the folders a window shows (<see cref="IFolderWindows"/>),
/// so what changed there turns up where it is looked at: as a folder is opened
/// or gone to, as it is refreshed, once the uploads to it are over, and every
/// poll interval for as long as a window shows it. The window shows what is on
/// this PC at once, and what the look finds is added to it. So does a folder a
/// program reads, once, as that says nothing of how long it is of use
/// (<see cref="Read"/>). Any other is left to the background sync, which looks
/// less and less often (<see cref="FolderPollSchedule"/>).
///
/// One look at a time, the folder asked for last first, those of windows before
/// those programs read (they can be many), and none for a folder a window does
/// not show any more once it has its turn. A server that takes long to
/// list a folder is not asked all the time: a folder that stays open is looked
/// at for a tenth of the time at most.
/// </summary>
internal sealed class ShownFolders : IAsyncDisposable
{
    /// <summary>A folder opened or gone to is not looked at again within this time.</summary>
    internal static readonly TimeSpan OpenedAgain = TimeSpan.FromSeconds(10);

    /// <summary>
    /// One that is refreshed within this time is looked at once it is over:
    /// holding F5 down is not a request each time, and what was added on the
    /// server since the last look is still found.
    /// </summary>
    internal static readonly TimeSpan RefreshedAgain = TimeSpan.FromSeconds(2);

    /// <summary>One that stays open waits this many times as long as its last look took...</summary>
    internal const int LooksApart = 10;

    /// <summary>...but no longer than this, as any other folder.</summary>
    internal static readonly TimeSpan LongestApart = FolderPollSchedule.DefaultMaxInterval;

    private readonly IFolderWindows _windows;
    private readonly Func<string, string?> _directoryOf;
    private readonly Func<string, CancellationToken, Task<bool>> _look;
    private readonly TimeSpan _interval;
    private readonly Action<string>? _log;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly ITimer _refreshTimer;
    private readonly CancellationTokenSource _stopping = new();

    private readonly object _gate = new();
    private readonly List<Asked> _asked = [];
    private readonly List<Asked> _waiting = [];
    private readonly List<(string Directory, DateTimeOffset At)> _refreshed = [];
    private readonly Dictionary<string, (DateTimeOffset At, TimeSpan Took)> _listed = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When each was last looked at because the uploads to it were over.</summary>
    private readonly Dictionary<string, DateTimeOffset> _uploadsOver = new(StringComparer.OrdinalIgnoreCase);
    private Task _looking = Task.CompletedTask;
    private bool _busy;
    private int _finding;

    /// <param name="windows">Disposed with this.</param>
    /// <param name="directoryOf">The server path ("" for the top folder) of a local folder; null for one that is not the drive's.</param>
    /// <param name="look">
    /// Lists one folder and applies what changed. False when it has to wait
    /// for a sync run (see <see cref="RunDone"/>).
    /// </param>
    /// <param name="interval">The poll interval: how often a folder that stays open is looked at.</param>
    public ShownFolders(
        IFolderWindows windows,
        Func<string, string?> directoryOf,
        Func<string, CancellationToken, Task<bool>> look,
        TimeSpan interval,
        Action<string>? log = null,
        TimeProvider? time = null)
    {
        (_windows, _directoryOf, _look, _interval, _log) = (windows, directoryOf, look, interval, log);
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => Find(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _refreshTimer = _time.CreateTimer(_ => AskRefreshed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _windows.Shown += OnShown;
    }

    /// <summary>
    /// Finds the windows open now, then every interval the new ones, and looks
    /// at the folders that are due. Takes as long as Explorer takes to answer;
    /// the folders known already have their turn all the same.
    /// </summary>
    public void Find()
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            _timer.Change(_interval, Timeout.InfiniteTimeSpan);
        }

        try
        {
            var known = Directories();
            AskDue(known);
            if (Interlocked.Exchange(ref _finding, 1) == 1)
            {
                return; // Explorer has not answered the last time yet.
            }

            try
            {
                _windows.Find();
            }
            finally
            {
                Volatile.Write(ref _finding, 0);
            }

            AskDue(Directories().Except(known, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Looking for the folders that are open failed: {ex.Message}");
        }
    }

    private void AskDue(IEnumerable<string> directories)
    {
        foreach (var directory in directories.Where(IsDue))
        {
            Ask(directory);
        }
    }

    /// <summary>Whether a window shows the folder at this server path.</summary>
    public bool Contains(string directory) => Directories().Contains(directory);

    /// <summary>Whether a window shows this local folder.</summary>
    public bool ContainsFolder(string localFolder) => _windows.Folders.Any(folder => Same(folder, localFolder));

    /// <summary>
    /// The folder was listed just now, for whatever reason, and that took
    /// <paramref name="took"/>: its windows show what the server had then.
    /// </summary>
    public void Listed(string directory, TimeSpan took)
    {
        lock (_gate)
        {
            _listed[directory] = (_time.GetUtcNow() - took, took);
        }
    }

    /// <summary>A sync run sent the local changes, and the server answers: what waited for that is looked at now.</summary>
    public void RunDone()
    {
        lock (_gate)
        {
            _asked.InsertRange(0, _waiting);
            _waiting.Clear();
            LookSoon();
        }
    }

    private HashSet<string> Directories() =>
        _windows.Folders.Select(_directoryOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The uploads to this local folder are over. What else the server has
    /// there may have changed with them (rclone can send a file under a
    /// temporary name, which an earlier look then showed), so a window that
    /// shows the folder has it looked at as if it was refreshed. Where a look
    /// takes so long that the folder waits for its turn, only the first such
    /// look comes at once, and the next no sooner than that wait: a program
    /// that saves there all the time does not have it listed all the time.
    /// </summary>
    public void UploadsOver(string folder)
    {
        if (!ContainsFolder(folder) || DirectoryOf(folder) is not { } directory)
        {
            return;
        }

        lock (_gate)
        {
            // The last look may have been slow only because the upload took the
            // whole connection, so that alone is no reason to wait.
            var now = _time.GetUtcNow();
            var apart = _listed.TryGetValue(directory, out var last) ? Apart(last.Took) : TimeSpan.Zero;
            if (apart > _interval && _uploadsOver.TryGetValue(directory, out var before) && now - before < apart)
            {
                return;
            }

            _uploadsOver[directory] = now;
        }

        AskShown(directory, refreshed: true);
    }

    private void OnShown(string folder, bool refreshed)
    {
        if (DirectoryOf(folder) is { } directory)
        {
            AskShown(directory, refreshed);
        }
    }

    /// <summary>
    /// A program lists this local folder (<see cref="FolderReads"/>): it is
    /// looked at as one a window goes to, though no window may show it.
    /// </summary>
    public void Read(string folder)
    {
        if (DirectoryOf(folder) is { } directory)
        {
            AskShown(directory, refreshed: false, read: true);
        }
    }

    /// <summary>The server path of a folder a window shows; null where it has none, or it cannot be told now.</summary>
    private string? DirectoryOf(string folder)
    {
        try
        {
            return _directoryOf(folder);
        }
        catch (Exception ex)
        {
            // A window tells on a thread of its own, where it would end the service.
            _log?.Invoke($"Looking at the open folder '{folder}' failed: {ex.Message}");
            return null;
        }
    }

    private void AskShown(string directory, bool refreshed, bool read = false)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var age = _listed.TryGetValue(directory, out var last) ? now - last.At : TimeSpan.MaxValue;
            if (age >= (refreshed ? RefreshedAgain : OpenedAgain))
            {
                Ask(directory, read: read);
            }
            else if (refreshed && !_stopping.IsCancellationRequested)
            {
                _refreshed.RemoveAll(other => Same(other.Directory, directory));
                _refreshed.Add((directory, now));
                if (_refreshed.Count == 1)
                {
                    _refreshTimer.Change(age > TimeSpan.Zero ? RefreshedAgain - age : RefreshedAgain, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    /// <summary>The folders refreshed too soon after their last look have their turn, but for one listed since.</summary>
    private void AskRefreshed()
    {
        lock (_gate)
        {
            foreach (var (directory, at) in _refreshed)
            {
                Ask(directory, at);
            }

            _refreshed.Clear();
        }
    }

    /// <summary>
    /// Whether a folder that stays open has its turn: at the look nearest to
    /// the end of its wait (looks are an interval apart). The top folder is
    /// listed by every sync run anyway; it has its turn only where runs do not
    /// come to it, while a long upload is under way.
    /// </summary>
    private bool IsDue(string directory)
    {
        lock (_gate)
        {
            if (!_listed.TryGetValue(directory, out var last))
            {
                return true;
            }

            var wait = directory.Length == 0 ? _interval * 2 : _interval;
            var apart = Apart(last.Took);
            return _time.GetUtcNow() - last.At >= (apart > wait ? apart : wait) - _interval / 2;
        }
    }

    private static TimeSpan Apart(TimeSpan took) => took < LongestApart / LooksApart ? took * LooksApart : LongestApart;

    private void Ask(string directory, DateTimeOffset? at = null, bool read = false)
    {
        lock (_gate)
        {
            // One that waits for a run does not have to wait for its end: the
            // server may be back, long before a large upload is over.
            var waited = _waiting.RemoveAll(waiting => Same(waiting.Directory, directory)) > 0;
            var before = _asked.Find(asked => Same(asked.Directory, directory));
            _asked.RemoveAll(asked => Same(asked.Directory, directory));
            _asked.Add(new(
                directory,
                waited ? DateTimeOffset.MaxValue : at ?? _time.GetUtcNow(),
                ByWindow: !read || waited || before.ByWindow,
                ByProgram: read || before.ByProgram));
            LookSoon();
        }
    }

    /// <summary>Under the lock.</summary>
    private void LookSoon()
    {
        if (!_busy && _asked.Count > 0 && !_stopping.IsCancellationRequested)
        {
            _busy = true;
            _looking = Task.Run(LookAsync);
        }
    }

    private async Task LookAsync()
    {
        while (true)
        {
            Asked next;
            lock (_gate)
            {
                if (_asked.Count == 0 || _stopping.IsCancellationRequested)
                {
                    _busy = false;
                    return;
                }

                var turn = _asked.FindLastIndex(asked => asked.ByWindow);
                turn = turn < 0 ? _asked.Count - 1 : turn;
                next = _asked[turn];
                _asked.RemoveAt(turn);
                if (_listed.TryGetValue(next.Directory, out var last) && last.At >= next.At)
                {
                    continue; // Listed since it was asked for.
                }
            }

            try
            {
                var shown = Contains(next.Directory);
                if (!shown && !next.ByProgram)
                {
                    continue;
                }

                // From its start: what is told again while it is under way (a
                // window says twice that it went to a folder) needs no second.
                var startedAt = _time.GetUtcNow();
                (DateTimeOffset At, TimeSpan Took) underWay;
                lock (_gate)
                {
                    underWay = (startedAt, _listed.TryGetValue(next.Directory, out var before) ? before.Took : default);
                    _listed[next.Directory] = underWay;
                }

                if (await _look(next.Directory, _stopping.Token).ConfigureAwait(false))
                {
                    // What the listing itself took is told as it ends (see
                    // Listed). Where it never did, it counts from the start:
                    // a look that times out is not started again and again.
                    lock (_gate)
                    {
                        if (_listed[next.Directory] == underWay)
                        {
                            _listed[next.Directory] = (startedAt, _time.GetUtcNow() - startedAt);
                        }
                    }

                    continue;
                }

                // Not listed, but looked at: how soon it may be asked for again
                // counts from now. After the run it is, however soon that is,
                // for a window; the program has long read what it read.
                lock (_gate)
                {
                    _waiting.RemoveAll(waiting => Same(waiting.Directory, next.Directory));
                    if (shown)
                    {
                        _waiting.Add(new(next.Directory, DateTimeOffset.MaxValue, ByWindow: true, ByProgram: false));
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _log?.Invoke($"Looking at the open folder '{next.Directory}' failed: {ex.Message}");
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder that is to have its turn, since when, and for whom.</summary>
    private readonly record struct Asked(string Directory, DateTimeOffset At, bool ByWindow, bool ByProgram);

    public async ValueTask DisposeAsync()
    {
        _windows.Shown -= OnShown;
        Task looking;
        lock (_gate)
        {
            _stopping.Cancel();
            looking = _looking;
        }

        await looking.ConfigureAwait(false);

        // Not waited for: the timer may be asking Explorer, which may hang.
        _timer.Dispose();
        _refreshTimer.Dispose();
        _windows.Dispose();
    }
}
