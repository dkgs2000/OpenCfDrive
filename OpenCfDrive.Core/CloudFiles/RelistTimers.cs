namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Marks each folder to be listed again a while after it was listed (the
/// relist age), so that a program reading it then asks the server. Windows
/// says nothing to the provider about a folder that is fully populated: it is
/// read from disk, an Explorer refresh included, and the platform reports no
/// folder opens (it reports file opens only). A folder given on-demand
/// population again is asked for (FETCH_PLACEHOLDERS) the next time anything
/// reads it, and an Explorer window open on it reads it again at once. So
/// opening or refreshing a folder lists it once its last listing is that old,
/// and a window left open on it lists it once per relist age.
///
/// One timer per folder, made again by each of its listings. A folder whose
/// timer went off stays marked until it is read.
/// </summary>
public sealed class RelistTimers : IDisposable
{
    private readonly Action<string> _mark;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <param name="age">How long after its listing a folder is marked.</param>
    /// <param name="mark">Marks one folder (its server path, "" for the top).</param>
    public RelistTimers(TimeSpan age, Action<string> mark, TimeProvider? time = null)
    {
        Age = age;
        _mark = mark;
        _time = time ?? TimeProvider.System;
    }

    public TimeSpan Age { get; }

    /// <summary>How many folders wait to be marked.</summary>
    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>The folder was just listed: it is marked once <see cref="Age"/> has passed, unless it is listed again first.</summary>
    public void Listed(string directory)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_entries.Remove(directory, out var earlier))
            {
                earlier.Timer?.Dispose();
            }

            // In the table before its timer exists: a timer due at once may
            // go off before CreateTimer returns, and then waits for the gate.
            var entry = new Entry();
            _entries[directory] = entry;
            entry.Timer = _time.CreateTimer(_ => Fire(directory, entry), null, Age, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire(string directory, Entry entry)
    {
        lock (_gate)
        {
            // A later listing replaced this timer, or all were stopped.
            if (_disposed || !_entries.TryGetValue(directory, out var current) || current != entry)
            {
                return;
            }

            _entries.Remove(directory);
            entry.Timer?.Dispose();
        }

        // Nothing may escape a timer callback: it would end the process. A
        // folder left unmarked is marked by the next full run.
        try
        {
            _mark(directory);
        }
        catch
        {
            // ignored
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                entry.Timer?.Dispose();
            }

            _entries.Clear();
        }
    }

    private sealed class Entry
    {
        public ITimer? Timer { get; set; }
    }
}
