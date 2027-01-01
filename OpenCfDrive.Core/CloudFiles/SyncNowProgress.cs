namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// How far a "sync now" is with its look at the server, in percent: of the
/// folders it is to look at, those it has come to. It counts folders, as no
/// one knows before how long each takes. Where several runs share the work,
/// it goes on over all of them and never goes back.
/// </summary>
/// <param name="changed">Told when <see cref="Percent"/> is another one. Must not block.</param>
internal sealed class SyncNowProgress(Action changed)
{
    private readonly object _gate = new();
    private readonly HashSet<string> _left = new(StringComparer.Ordinal);
    private int _asked;
    private int _all;
    private int? _percent;

    /// <summary>Null while no "sync now" is under way; 0 until its first run knows the folders.</summary>
    public int? Percent
    {
        get
        {
            lock (_gate)
            {
                return _percent;
            }
        }
    }

    /// <summary>A "sync now" was asked for. One that comes while another is under way has every folder looked at again: it counts anew.</summary>
    public void Begin() => Change(() =>
    {
        _asked++;
        Forget();
    });

    /// <summary>It is over, however it ended.</summary>
    public void End() => Change(() =>
    {
        if (--_asked == 0)
        {
            Forget();
        }
    });

    /// <summary>
    /// A run begins its look at the server. The first one says which folders
    /// there are to look at; of those, a later one only still has these.
    /// </summary>
    /// <param name="folders">Gone through only while a "sync now" is under way.</param>
    public void ToLookAt(IEnumerable<string> folders) => Change(() =>
    {
        if (_asked == 0)
        {
            return;
        }

        if (_all == 0)
        {
            _left.UnionWith(folders);
            _all = _left.Count;
        }
        else
        {
            _left.IntersectWith(folders);
        }
    });

    /// <summary>The folder was looked at, or could not be.</summary>
    public void CameTo(string folder) => Change(() => _left.Remove(folder));

    private void Forget()
    {
        _left.Clear();
        _all = 0;
    }

    private void Change(Action change)
    {
        lock (_gate)
        {
            change();
            int? percent = _asked == 0 ? null : _all == 0 ? 0 : (int)((_all - _left.Count) * 100L / _all);
            if (percent == _percent)
            {
                return;
            }

            _percent = percent;
        }

        changed();
    }
}
