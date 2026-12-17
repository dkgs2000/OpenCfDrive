namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Looks at the server for the folders a window shows (<see cref="IFolderWindows"/>),
/// so what changed there turns up where it is looked at: as a folder is opened
/// or gone to, as it is refreshed, and every poll interval for as long as a
/// window shows it. The window shows what is on this PC at once, and what the
/// look finds is added to it. A folder no window shows is left to the
/// background sync, which looks less and less often
/// (<see cref="FolderPollSchedule"/>).
///
/// One look at a time, the folder asked for last first, and none for a folder
/// that is not shown any more once it has its turn. A server that takes long to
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
    private readonly List<(string Directory, DateTimeOffset At)> _asked = [];
    private readonly List<(string Directory, DateTimeOffset At)> _waiting = [];
    private readonly List<(string Directory, DateTimeOffset At)> _refreshed = [];
    private readonly Dictionary<string, (DateTimeOffset At, TimeSpan Took)> _listed = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>A sync run sent the local changes: what waited for that is looked at now.</summary>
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

    private void OnShown(string folder, bool refreshed)
    {
        string? directory;
        try
        {
            directory = _directoryOf(folder);
        }
        catch (Exception ex)
        {
            // On a thread of its own, where it would end the service.
            _log?.Invoke($"Looking at the folder that was opened failed: {ex.Message}");
            return;
        }

        if (directory is null)
        {
            return;
        }

        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var age = _listed.TryGetValue(directory, out var last) ? now - last.At : TimeSpan.MaxValue;
            if (age >= (refreshed ? RefreshedAgain : OpenedAgain))
            {
                Ask(directory);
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
            var apart = last.Took < LongestApart / LooksApart ? last.Took * LooksApart : LongestApart;
            return _time.GetUtcNow() - last.At >= (apart > wait ? apart : wait) - _interval / 2;
        }
    }

    private void Ask(string directory, DateTimeOffset? at = null)
    {
        lock (_gate)
        {
            if (_waiting.Any(waiting => Same(waiting.Directory, directory)))
            {
                return; // Looked at as the run is over.
            }

            _asked.RemoveAll(asked => Same(asked.Directory, directory));
            _asked.Add((directory, at ?? _time.GetUtcNow()));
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
            (string Directory, DateTimeOffset At) next;
            lock (_gate)
            {
                if (_asked.Count == 0 || _stopping.IsCancellationRequested)
                {
                    _busy = false;
                    return;
                }

                next = _asked[^1];
                _asked.RemoveAt(_asked.Count - 1);
                if (_listed.TryGetValue(next.Directory, out var last) && last.At >= next.At)
                {
                    continue; // Listed since it was asked for.
                }
            }

            try
            {
                if (!Contains(next.Directory))
                {
                    continue;
                }

                // From its start: what is told again while it is under way (a
                // window says twice that it went to a folder) needs no second.
                var startedAt = _time.GetUtcNow();
                (DateTimeOffset At, TimeSpan Took)? before;
                (DateTimeOffset At, TimeSpan Took) underWay;
                lock (_gate)
                {
                    before = _listed.TryGetValue(next.Directory, out var earlier) ? earlier : null;
                    _listed[next.Directory] = underWay = (startedAt, before?.Took ?? default);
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

                lock (_gate)
                {
                    if (before is { } was)
                    {
                        _listed[next.Directory] = was;
                    }
                    else
                    {
                        _listed.Remove(next.Directory);
                    }

                    _waiting.RemoveAll(waiting => Same(waiting.Directory, next.Directory));
                    _waiting.Add(next);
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
