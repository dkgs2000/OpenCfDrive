using Windows.Storage;
using Windows.Storage.Provider;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// One state Explorer shows for a file: the text of the custom state column and
/// the stock icon shown in the Status column.
/// </summary>
/// <param name="Failure">A sync step failed for the file.</param>
internal sealed record ItemState(string Value, string IconResource, bool Failure = false)
{
    public static ItemState WaitingToUpload { get; } =
        new("Waiting to upload", StockIcon("shell32.dll", 238));

    /// <summary>It waits too, but for a program to let go of it.</summary>
    public static ItemState OpenElsewhere { get; } =
        new("Open in another program", StockIcon("shell32.dll", 238));

    public static ItemState ConflictCopy { get; } =
        new("Conflict copy", StockIcon("imageres.dll", 79));

    public static ItemState CouldNotSync(string reason) =>
        new(reason, StockIcon("imageres.dll", 89), Failure: true);

    /// <summary>A Windows icon, in the "path,index" form the shell takes.</summary>
    private static string StockIcon(string module, int index) =>
        Path.Combine(Environment.SystemDirectory, module) + "," + index;
}

/// <summary>How a state is written to the shell; replaced in tests.</summary>
internal interface IItemStateWriter
{
    /// <summary>Sets <paramref name="state"/>, or clears it when null.</summary>
    Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken);
}

/// <summary>
/// The per-file states Explorer shows in its Status column. Requests are
/// applied on a background task, so a sync step (which must not wait on the
/// shell) only records what the file's state should be; requests made while
/// it writes are merged per path, so a burst for one file is written once.
/// A conflict copy is told by its name (<see cref="ConflictCopies"/>) and is
/// shown as one until it is renamed or deleted, across restarts too. A state
/// that cannot be applied is logged once per path; it never fails a sync step.
/// The files marked as not synced are counted too, for the app's icon, in
/// mock mode as well (where nothing is shown).
/// </summary>
public sealed class ItemStates : IDisposable
{
    private readonly IItemStateWriter _writer;
    private readonly Action<string>? _log;
    private readonly bool _enabled;

    private readonly object _gate = new();
    private readonly Dictionary<string, ItemState?> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reportedFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Failure> _failing = new(StringComparer.OrdinalIgnoreCase);
    private long _failures;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;

    /// <param name="log">Told each state shown, and what could not be.</param>
    /// <param name="enabled">False: nothing is shown, only counted.</param>
    /// <param name="listing">Called with a folder before the shell lists it, to find a file in it; what it gives is disposed once that is over.</param>
    public ItemStates(Action<string>? log = null, bool enabled = true, Func<string, IDisposable?>? listing = null)
        : this(new ShellItemStateWriter(listing: listing), log, enabled)
    {
    }

    internal ItemStates(IItemStateWriter writer, Action<string>? log = null, bool enabled = true)
    {
        _writer = writer;
        _log = log;
        _enabled = enabled;
        _idle.SetResult(); // nothing to apply yet
        _worker = Task.Run(RunAsync);
    }

    /// <summary>The file has a local change that the server does not have yet.</summary>
    public void WaitingToUpload(string localPath)
    {
        // A conflict copy says more; an edit to it does not make it an
        // ordinary upload.
        Set(localPath, IsConflictCopy(localPath) ? ItemState.ConflictCopy : ItemState.WaitingToUpload);
    }

    /// <summary>The file has a local change, and another program holds it open: it is sent once that is closed.</summary>
    public void OpenElsewhere(string localPath) => Set(localPath, ItemState.OpenElsewhere);

    /// <summary>The file was kept as a conflict copy of a server version.</summary>
    public void ConflictCopy(string localPath) => Set(localPath, ItemState.ConflictCopy);

    /// <summary>A sync step failed for the file; <paramref name="reason"/> is shown as the state.</summary>
    /// <param name="problem">What went wrong, for the app's list (see <see cref="NotSynced"/>); the reason when not given.</param>
    public void CouldNotSync(string localPath, string reason, string? problem = null) =>
        Set(localPath, ItemState.CouldNotSync(reason), problem ?? reason);

    /// <summary>
    /// The file reached the server, or has nothing to send: no state is shown
    /// for it, but a conflict copy stays one until it is renamed or deleted
    /// (its rename clears it under the new name).
    /// </summary>
    public void Clear(string localPath) => Set(localPath, IsConflictCopy(localPath) ? ItemState.ConflictCopy : null);

    private static bool IsConflictCopy(string localPath) => ConflictCopies.IsConflictCopy(Path.GetFileName(localPath));

    /// <summary>Raised when a file is marked as not synced, or no longer is.</summary>
    public event Action? FailingChanged;

    /// <summary>
    /// The files marked as not synced that are still there: one deleted or
    /// renamed since is no longer counted (a rename is a change, sent anew).
    /// </summary>
    public int Failing
    {
        get
        {
            lock (_gate)
            {
                ForgetGone();
                return _failing.Count;
            }
        }
    }

    /// <summary>A file marked as not synced: what went wrong, and when.</summary>
    public sealed record FailingItem(string LocalPath, string Problem, DateTimeOffset Time);

    /// <summary>The files <see cref="Failing"/> counts, newest first: at most <paramref name="most"/>.</summary>
    public IReadOnlyList<FailingItem> NotSynced(int most)
    {
        lock (_gate)
        {
            ForgetGone();
            return _failing
                .OrderByDescending(pair => pair.Value.Order)
                .Take(most)
                .Select(pair => new FailingItem(pair.Key, pair.Value.Problem, pair.Value.Time))
                .ToList();
        }
    }

    /// <summary>Must be called under <see cref="_gate"/>.</summary>
    private void ForgetGone()
    {
        foreach (var path in _failing.Keys.Where(path => !File.Exists(path) && !Directory.Exists(path)).ToList())
        {
            _failing.Remove(path);
        }
    }

    private sealed record Failure(string Problem, DateTimeOffset Time, long Order);

    private void Set(string localPath, ItemState? state, string? problem = null)
    {
        if (_disposed || string.IsNullOrEmpty(localPath))
        {
            return;
        }

        bool changed;
        lock (_gate)
        {
            if (state is { Failure: true })
            {
                // A file that fails again says why this time.
                changed = !_failing.ContainsKey(localPath);
                _failing[localPath] = new Failure(problem ?? state.Value, DateTimeOffset.UtcNow, ++_failures);
            }
            else
            {
                changed = _failing.Remove(localPath);
            }
        }

        if (changed)
        {
            FailingChanged?.Invoke();
        }

        if (!Wanted(localPath))
        {
            return;
        }

        lock (_gate)
        {
            Request(localPath, state);
        }

        Wake();
    }
    private bool Wanted(string localPath) =>
        _enabled && !_disposed && !string.IsNullOrEmpty(localPath);

    /// <summary>Must be called under <see cref="_gate"/>.</summary>
    private void Request(string localPath, ItemState? state)
    {
        // The first request after all were applied starts a new idle signal;
        // one made while others are being applied is waited for with them.
        if (_idle.Task.IsCompleted)
        {
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _pending[localPath] = state;
    }

    private void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the request and the wake-up.
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await _signal.WaitAsync(_stop.Token).ConfigureAwait(false);

                Dictionary<string, ItemState?> batch;
                lock (_gate)
                {
                    batch = new Dictionary<string, ItemState?>(_pending, StringComparer.OrdinalIgnoreCase);
                    _pending.Clear();
                }

                foreach (var (localPath, state) in batch)
                {
                    try
                    {
                        await _writer.ApplyAsync(localPath, state, _stop.Token).ConfigureAwait(false);
                        _log?.Invoke(state is null
                            ? $"Cleared Explorer state for '{localPath}'."
                            : $"Explorer state for '{localPath}': {state.Value}.");
                        lock (_gate)
                        {
                            _reportedFailures.Remove(localPath);
                        }
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        bool first;
                        lock (_gate)
                        {
                            first = _reportedFailures.Add(localPath);
                        }

                        if (first)
                        {
                            _log?.Invoke($"Could not show the sync state of '{localPath}': {ex.Message}");
                        }
                    }
                }

                // Under the lock: with a request made meanwhile it is not idle yet.
                lock (_gate)
                {
                    if (_pending.Count == 0)
                    {
                        _idle.TrySetResult();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
        finally
        {
            _idle.TrySetResult();
        }
    }

    /// <summary>The number of paths with a state still to apply, one entry per path.</summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Waits until everything recorded so far has been applied; for tests.</summary>
    internal async Task WhenIdleAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            Task idle;
            lock (_gate)
            {
                idle = _idle.Task;
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("The item states were not applied in time.");
            }

            var finished = await Task.WhenAny(idle, Task.Delay(remaining)).ConfigureAwait(false);
            if (finished == idle)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        Wake();
        try
        {
            _worker.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Best effort: a writer that ignores cancellation must not hang shutdown.
        }
    }
}

/// <summary>
/// Writes a state through the Cloud Files item-property API, and tells
/// Explorer of it, as Microsoft's CloudMirror sample does: the API raises no
/// change Explorer sees, so a state cleared just after it had looked at the
/// item stayed on show until a refresh (seen on a new, empty folder).
/// </summary>
/// <param name="itemChanged">Told the item's path once its state is written (default <see cref="ShellNotify.ItemChanged"/>).</param>
/// <param name="listing">See <see cref="ItemStates"/>: the shell lists the folder an item is in to find it, as a program would.</param>
internal sealed class ShellItemStateWriter(Action<string>? itemChanged = null, Func<string, IDisposable?>? listing = null) : IItemStateWriter
{
    private readonly Action<string> _itemChanged = itemChanged ?? ShellNotify.ItemChanged;

    public async Task ApplyAsync(string localPath, ItemState? state, CancellationToken cancellationToken)
    {
        // Renamed, deleted or freed between recording and applying.
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var listed = Path.GetDirectoryName(localPath) is { } folder ? listing?.Invoke(folder) : null;
        IStorageItem item = File.Exists(localPath)
            ? await StorageFile.GetFileFromPathAsync(localPath)
            : await StorageFolder.GetFolderFromPathAsync(localPath);

        IEnumerable<StorageProviderItemProperty> properties = state is null
            ? []
            :
            [
                new StorageProviderItemProperty
                {
                    Id = SyncRootRegistrar.StatePropertyId,
                    Value = state.Value,
                    IconResource = state.IconResource,
                },
            ];

        await StorageProviderItemProperties.SetAsync(item, properties);
        _itemChanged(localPath);
    }
}
