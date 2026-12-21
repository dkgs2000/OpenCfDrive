using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>The folders file windows show (see <see cref="ExplorerWindows"/>; tests have their own).</summary>
public interface IFolderWindows : IDisposable
{
    /// <summary>
    /// A window shows this folder (a full path): it was opened on it or went
    /// to it, or, when the second argument is true, it was refreshed (F5).
    /// Raised on any thread, and no window waits for the handler.
    /// </summary>
    event Action<string, bool>? Shown;

    /// <summary>The folders shown now, as far as the windows have told. Asks no window.</summary>
    IReadOnlyCollection<string> Folders { get; }

    /// <summary>
    /// Looks for windows not known yet, and for those that are gone. May take
    /// as long as a window that hangs does: not for a thread others wait for.
    /// </summary>
    void Find();
}

/// <summary>
/// Which folders Explorer's windows and tabs show. Cloud Files tells the
/// provider nothing when a folder it has listed already is opened, or
/// refreshed with F5, so this asks Explorer, through the interfaces it has for
/// other programs: ShellWindows lists its windows, each tab as one, and each
/// says when it has gone to a folder or been refreshed. A window opened from
/// the drive's entry in the navigation pane gives the drive's folders too, not
/// the entry.
///
/// Explorer waits while it tells something, so what it tells is only noted
/// here, and passed on from another thread. Nothing here is needed for the
/// drive to work: without Explorer, or when it does not answer, no folder is
/// known to be shown.
/// </summary>
public sealed class ExplorerWindows(Action<string>? log = null) : IFolderWindows
{
    private static readonly Guid ShellWindowsClass = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");

    /// <summary>One look at a time; never taken by what Explorer calls.</summary>
    private readonly object _finding = new();

    private volatile IReadOnlyList<Window> _windows = [];
    private object? _shell;
    private Connection? _shellEvents;
    private int _findsWanted;
    private bool _failed;
    private volatile bool _disposed;

    public event Action<string, bool>? Shown;

    /// <summary>For tests: Explorer was looked at, and <see cref="Folders"/> is what it shows.</summary>
    internal event Action? Found;

    public IReadOnlyCollection<string> Folders =>
        _windows.Select(window => window.Folder).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void Find()
    {
        lock (_finding)
        {
            // Without Explorer there are no windows, and asking for them
            // would have COM start a stand-in for it.
            if (_disposed || GetShellWindow() == IntPtr.Zero)
            {
                Forget();
                return;
            }

            // Explorer that was started again does not know what the last one
            // was asked: from the start then, at once.
            var startedAgain = _shell is not null;
            while (true)
            {
                try
                {
                    FindWindows();
                    _failed = false;
                    return;
                }
                catch (Exception ex) when (IsComFailure(ex))
                {
                    Forget();
                    if (startedAgain && GetShellWindow() != IntPtr.Zero)
                    {
                        startedAgain = false;
                        continue;
                    }

                    if (!_failed)
                    {
                        _failed = true;
                        log?.Invoke($"Explorer does not say which folders it shows ({ex.Message}); it is asked again.");
                    }

                    return;
                }
            }
        }
    }

    private void FindWindows()
    {
        if (_shell is null)
        {
            var shell = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellWindowsClass, throwOnError: true)!)!;
            _shellEvents = Connection.To(shell, typeof(DShellWindowsEvents).GUID, new ShellWindowsSink(FindSoon));
            _shell = shell;
        }

        var known = _windows;
        var found = new List<Window>();
        var opened = new List<Window>();
        try
        {
            var count = Get(_shell, "Count") as int? ?? 0;
            for (var i = 0; i < count; i++)
            {
                if (_shell.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, _shell, [i]) is not { } browser)
                {
                    continue; // Closed meanwhile.
                }

                var window = known.FirstOrDefault(w => !w.Closed && ReferenceEquals(w.Browser, browser));
                var isNew = window is null;
                if (window is null)
                {
                    window = new Window(browser, Tell);
                    try
                    {
                        window.Events = Connection.To(browser, typeof(DWebBrowserEvents2).GUID, window);
                    }
                    catch (Exception ex) when (IsComFailure(ex))
                    {
                        continue; // Closed as it was looked at, or no folder window.
                    }
                }

                found.Add(window);
                if (!window.HasTold)
                {
                    try
                    {
                        window.AskFolder();
                        isNew = true;
                    }
                    catch (Exception ex) when (IsComFailure(ex))
                    {
                        // Still opening: it tells once it has, or is asked next time.
                    }
                }

                // Also one that told by itself just now: it was not among the
                // windows yet.
                if (isNew)
                {
                    opened.Add(window);
                }
            }
        }
        catch
        {
            // Not among the windows yet, so no one else lets go of them.
            foreach (var window in found.Except(known))
            {
                window.LetGo();
            }

            throw;
        }

        _windows = found;
        foreach (var gone in known.Except(found))
        {
            gone.LetGo();
        }

        foreach (var window in opened)
        {
            Tell(window.Folder, refreshed: false);
        }

        Found?.Invoke();
    }

    /// <summary>A window came or went. Looked for from another thread: Explorer waits for this one.</summary>
    private void FindSoon()
    {
        if (Interlocked.Increment(ref _findsWanted) > 1)
        {
            return; // The look under way starts again once done.
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            int wanted;
            do
            {
                wanted = Volatile.Read(ref _findsWanted);
                Quietly(Find);
            }
            while (Interlocked.CompareExchange(ref _findsWanted, 0, wanted) != wanted);
        });
    }

    private void Tell(string? folder, bool refreshed)
    {
        if (folder is not null && !_disposed)
        {
            ThreadPool.QueueUserWorkItem(_ => Quietly(() => Shown?.Invoke(folder, refreshed)));
        }
    }

    /// <summary>On a thread of the pool, where what is thrown would end the service.</summary>
    private void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            log?.Invoke($"Following the folders Explorer shows failed: {ex.Message}");
        }
    }

    private void Forget()
    {
        foreach (var window in _windows)
        {
            window.LetGo();
        }

        _windows = [];
        _shellEvents?.End();
        _shellEvents = null;
        _shell = null;
    }

    /// <summary>
    /// Ends it. Explorer is told from another thread, which is not waited for:
    /// one that hangs must not keep the service from stopping.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            ThreadPool.QueueUserWorkItem(_ => Quietly(Find));
        }
    }

    private static bool IsComFailure(Exception ex) =>
        ex is TargetInvocationException or ExternalException or InvalidComObjectException or InvalidCastException or
            MissingMemberException or UnauthorizedAccessException or NotImplementedException or ArgumentException;

    /// <summary>A property of one of Explorer's objects, by name; null when there is no object.</summary>
    private static object? Get(object? source, string property) =>
        source?.GetType().InvokeMember(property, BindingFlags.GetProperty, null, source, null);

    /// <summary>A full path of the file system, or null for what is none (This PC, a search, a web page).</summary>
    private static string? FolderFrom(string? location)
    {
        if (string.IsNullOrEmpty(location))
        {
            return null;
        }

        if (location.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(location, UriKind.Absolute, out var uri))
        {
            location = uri.LocalPath;
        }

        return Path.IsPathFullyQualified(location) ? Path.TrimEndingDirectorySeparator(location) : null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    /// <summary>One window or tab, and what it tells.</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Window(object browser, Action<string?, bool> tell) : DWebBrowserEvents2
    {
        /// <summary>Held for a moment only, and never while the window is asked something: it waits for what it tells.</summary>
        private readonly object _telling = new();

        private bool _wentSomewhere;
        private volatile string? _folder;
        private volatile bool _hasTold;

        public object Browser { get; } = browser;

        public Connection? Events { get; set; }

        /// <summary>The folder it shows; null when that is none, or not known yet.</summary>
        public string? Folder => _folder;

        /// <summary>It said where it is, by itself or asked.</summary>
        public bool HasTold => _hasTold;

        public volatile bool Closed;

        /// <summary>Asks the window what it shows. What it tells by itself meanwhile is newer, and stays.</summary>
        public void AskFolder()
        {
            var folder = FolderFrom(Get(Get(Get(Get(Browser, "Document"), "Folder"), "Self"), "Path") as string);
            lock (_telling)
            {
                if (!_hasTold)
                {
                    IsAt(folder);
                }
            }
        }

        private void IsAt(string? folder)
        {
            lock (_telling)
            {
                _folder = Closed ? null : folder;
                _hasTold = true;
            }
        }

        public void NavigateComplete2(object? browser, ref object? url)
        {
            IsAt(FolderFrom(url as string));
            _wentSomewhere = true;
        }

        /// <summary>
        /// Comes before and after <see cref="NavigateComplete2"/> when the
        /// window goes to a folder, and alone when it is refreshed.
        /// </summary>
        public void DocumentComplete(object? browser, ref object? url)
        {
            var folder = FolderFrom(url as string);
            var refreshed = !_wentSomewhere && folder is not null && string.Equals(folder, Folder, StringComparison.OrdinalIgnoreCase);
            _wentSomewhere = false;
            IsAt(folder);
            tell(folder, refreshed);
        }

        public void OnQuit()
        {
            Closed = true;
            IsAt(null);
        }

        public void LetGo()
        {
            Closed = true;
            IsAt(null);
            Events?.End();
            Events = null;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ShellWindowsSink(Action changed) : DShellWindowsEvents
    {
        public void WindowRegistered(int cookie) => changed();

        public void WindowRevoked(int cookie) => changed();
    }

    /// <summary>Events asked for, until <see cref="End"/>.</summary>
    private sealed class Connection
    {
        private readonly IConnectionPoint _point;
        private readonly int _cookie;

        private Connection(IConnectionPoint point, int cookie) => (_point, _cookie) = (point, cookie);

        public static Connection To(object source, Guid events, object sink)
        {
            ((IConnectionPointContainer)source).FindConnectionPoint(ref events, out var point);
            point!.Advise(sink, out var cookie);
            return new Connection(point, cookie);
        }

        public void End()
        {
            try
            {
                _point.Unadvise(_cookie);
            }
            catch (Exception ex) when (IsComFailure(ex))
            {
                // Its window, or Explorer itself, is gone.
            }
        }
    }
}

// What is used of the events Explorer's windows send (exdisp.h), each by its number.

[ComVisible(true), Guid("FE4106E0-399A-11D0-A48C-00A0C90A8F39"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface DShellWindowsEvents
{
    [DispId(200)]
    void WindowRegistered(int cookie);

    [DispId(201)]
    void WindowRevoked(int cookie);
}

[ComVisible(true), Guid("34A715A0-6587-11D0-924A-0020AFC7AC4D"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface DWebBrowserEvents2
{
    [DispId(252)]
    void NavigateComplete2([MarshalAs(UnmanagedType.IDispatch)] object? browser, ref object? url);

    [DispId(259)]
    void DocumentComplete([MarshalAs(UnmanagedType.IDispatch)] object? browser, ref object? url);

    [DispId(253)]
    void OnQuit();
}
