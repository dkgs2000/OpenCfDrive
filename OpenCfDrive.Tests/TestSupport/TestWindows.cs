using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests.TestSupport;

/// <summary>Folder windows a test opens, refreshes and closes, with the clock the looks at them go by.</summary>
internal sealed class TestWindows : IFolderWindows
{
    private readonly object _gate = new();
    private readonly List<string> _folders = [];

    public event Action<string, bool>? Shown;

    public ManualTime Time { get; } = new();

    public bool Disposed { get; private set; }

    public IReadOnlyCollection<string> Folders
    {
        get
        {
            lock (_gate)
            {
                return _folders.ToList();
            }
        }
    }

    /// <summary>What a look for windows does (by default they have all told already).</summary>
    public Action Finding { get; set; } = () => { };

    public void Find() => Finding();

    /// <summary>A window opens on the folder, or goes to it.</summary>
    public void Open(string folder)
    {
        OpenSilently(folder);
        Shown?.Invoke(folder, false);
    }

    /// <summary>A window is on the folder, and that was said before anyone listened.</summary>
    public void OpenSilently(string folder)
    {
        lock (_gate)
        {
            _folders.Add(folder);
        }
    }

    /// <summary>F5.</summary>
    public void Refresh(string folder) => Shown?.Invoke(folder, true);

    public void Close(string folder)
    {
        lock (_gate)
        {
            _folders.Remove(folder);
        }
    }

    public void Dispose() => Disposed = true;
}
