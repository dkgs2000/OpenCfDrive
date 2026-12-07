namespace OpenCfDrive.Tests.TestSupport;

/// <summary>
/// A clock whose timers fire only when the test says so, and which signals
/// when a timer is next scheduled. Timers are numbered in the order they were
/// created; <see cref="DueIn"/> and <see cref="Fire()"/> are for the first.
/// The time of day moves only by <see cref="Pass"/>, which fires no timer:
/// like an app that Windows froze while the PC was in standby.
/// </summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private readonly Dictionary<int, TaskCompletionSource> _scheduledOne = [];
    private TaskCompletionSource? _scheduled;
    private DateTimeOffset _now = new(2026, 1, 1, 8, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    /// <summary>Moves the time of day on by <paramref name="time"/>, firing no timer.</summary>
    public void Pass(TimeSpan time)
    {
        lock (_gate)
        {
            _now += time;
        }
    }

    /// <summary>When the first timer is due, or null while it is off.</summary>
    public TimeSpan? DueIn => DueInFor(0);

    /// <summary>When timer <paramref name="index"/> is due, or null while it is off.</summary>
    public TimeSpan? DueInFor(int index)
    {
        lock (_gate)
        {
            return index < _timers.Count ? _timers[index].Due : null;
        }
    }

    /// <summary>Completes when any timer is next scheduled.</summary>
    public Task NextSchedule()
    {
        lock (_gate)
        {
            _scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _scheduled.Task;
        }
    }

    /// <summary>Completes once timer <paramref name="index"/> is scheduled; at once if it is.</summary>
    public Task Scheduled(int index)
    {
        lock (_gate)
        {
            if (index < _timers.Count && _timers[index].Due is not null)
            {
                return Task.CompletedTask;
            }

            if (!_scheduledOne.TryGetValue(index, out var waiter))
            {
                _scheduledOne[index] = waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            return waiter.Task;
        }
    }

    public void Fire() => Fire(0);

    public void Fire(int index)
    {
        ManualTimer timer;
        lock (_gate)
        {
            if (index >= _timers.Count)
            {
                throw new InvalidOperationException("No timer.");
            }

            timer = _timers[index];
            Assert.NotNull(timer.Due);
        }

        timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ManualTimer timer;
        lock (_gate)
        {
            timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
        }

        // One made already due, as Task.Delay makes its own, is scheduled.
        timer.Change(dueTime, period);
        return timer;
    }

    private void OnChanged(ManualTimer timer, TimeSpan? due)
    {
        if (due is not null)
        {
            lock (_gate)
            {
                _scheduled?.TrySetResult();
                if (_scheduledOne.Remove(_timers.IndexOf(timer), out var waiter))
                {
                    waiter.TrySetResult();
                }
            }
        }
    }

    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == global::System.Threading.Timeout.InfiniteTimeSpan ? null : dueTime;
            owner.OnChanged(this, Due);
            return true;
        }

        public void Fire()
        {
            Due = null;
            callback(state);
        }

        public void Dispose() => Due = null;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
