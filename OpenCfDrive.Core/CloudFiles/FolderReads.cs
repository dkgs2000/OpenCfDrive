using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Tells when a program lists one of the folders it follows. Cloud Files says
/// nothing when a folder that was listed before is read again; an oplock does.
/// A folder is held open in a way that conflicts with listing it, with an
/// oplock that has Windows ask the holder to let go rather than refuse the
/// program. That program waits meanwhile, so letting go is all that is done
/// then, by a thread that does nothing else; what follows from the read comes
/// after, on another.
///
/// Asking for the folder's attributes tells nothing, nor does listing the
/// folder it is in. Renaming or deleting it, or changing what is in it, has it
/// let go too, and is not told as a read. It is held again a while later. A
/// folder that is open in a program (a window that shows it, a command prompt
/// that is in it) cannot be held, and nothing is told of it until it is closed.
///
/// Renaming a folder has Windows ask for all that are held below it, one after
/// another, and it refuses the rename if one below is held again before it is
/// through. So no folder is taken for a while after any was asked for to be
/// changed; and where many are, all are let go together.
///
/// Windows sets no limit to how long a program waits. Where this process ends,
/// however it does, Windows lets go for it; but one that is frozen lets go of
/// nothing, as does one that crashed while Windows writes the report of it,
/// and Windows freezes programs in Modern Standby. That begins with
/// the screen going off (<see cref="DisplayState"/>), and while it is off no
/// folder is held.
/// </summary>
public sealed class FolderReads : IDisposable
{
    /// <summary>
    /// A folder that was read is held again after this: no sooner would what it
    /// tells be of use. That is counted from when the folder was listed on the
    /// server, a moment after the read; a read before it would be told for
    /// nothing, and the next one only this much later. One that could not be
    /// held is tried again after it too.
    /// </summary>
    internal static readonly TimeSpan AfterARead = ShownFolders.OpenedAgain + TimeSpan.FromSeconds(2);

    /// <summary>One let go for another reason is, after this: a program that copies files into it is asked for each.</summary>
    internal static readonly TimeSpan AfterAChange = TimeSpan.FromSeconds(1);

    /// <summary>All are let go when this many are asked for to be changed within <see cref="AtOnce"/>...</summary>
    internal const int Many = 10;
    internal static readonly TimeSpan AtOnce = TimeSpan.FromMilliseconds(200);

    /// <summary>...and held again after this.</summary>
    internal static readonly TimeSpan AfterMany = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly ITimer _timer;
    private readonly IDisposable? _display;
    private readonly IntPtr _port;
    private readonly Thread _thread;

    /// <summary>The folders held, by the address of what Windows writes to when one is wanted...</summary>
    private readonly ConcurrentDictionary<IntPtr, Hold> _holds = new();

    /// <summary>...and by their path.</summary>
    private readonly ConcurrentDictionary<string, Hold> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When a folder that was let go may be held again.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _notBefore = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One at a time takes hold of folders. The thread that lets go never waits for it.</summary>
    private readonly object _taking = new();
    private readonly HashSet<string> _followed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What this process reads now.</summary>
    private readonly List<OwnReads> _ownReads = [];
    private volatile bool _screenOff;

    /// <summary>What the log has of the screen: on (1), off (0) or nothing. Windows tells also when it is dimmed.</summary>
    private int _said = -1;
    private volatile bool _disposed;

    /// <summary>No folder is taken before this (UTC ticks).</summary>
    private long _quietUntil;

    /// <summary>The changes asked for lately, and since when. Of the thread that lets go only.</summary>
    private (int Count, DateTimeOffset Since) _changes;

    private readonly object _timerGate = new();
    private DateTimeOffset? _timerAt;

    /// <param name="whileScreenIsOff">Folders are held also while the screen is off (tests: a build machine may have none).</param>
    public FolderReads(Action<string>? log = null, TimeProvider? time = null, bool whileScreenIsOff = false)
    {
        _log = log;
        _time = time ?? TimeProvider.System;
        _screenOff = !whileScreenIsOff; // until Windows says that it is on
        _timer = _time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _port = CreateIoCompletionPort(NoFile, IntPtr.Zero, IntPtr.Zero, 1);
        if (_port == IntPtr.Zero)
        {
            throw new Win32Exception();
        }

        _thread = new Thread(LetGoAsAsked) { IsBackground = true, Name = "Folder reads", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _display = whileScreenIsOff ? null : DisplayState.Follow(on => Screen(off: !on), log);
    }

    /// <summary>A program lists this local folder. On a thread of the pool.</summary>
    public event Action<string>? Read;

    /// <summary>These local folders, and no others, from now on.</summary>
    public void Follow(IEnumerable<string> folders)
    {
        lock (_taking)
        {
            _followed.Clear();
            _followed.UnionWith(folders);
            foreach (var (folder, hold) in _held)
            {
                if (!_followed.Contains(folder))
                {
                    LetGo(hold);
                }
            }

            foreach (var folder in _notBefore.Keys.Where(folder => !_followed.Contains(folder)))
            {
                _notBefore.TryRemove(folder, out _);
            }

            Take();
        }
    }

    /// <summary>
    /// Holds nothing until what it gives is disposed: this process is going to
    /// list many of the folders itself, which would be told as a program's.
    /// </summary>
    public IDisposable LetGo() => LetGoFor(new OwnReads(this, _ => true, all: true));

    /// <summary>The same for one folder: this process is going to list it.</summary>
    public IDisposable LetGoOf(string folder) => LetGoFor(new OwnReads(this, held => LocalChanges.Same(held, folder)));

    /// <summary>The same for a folder and all below it: this process is going to walk through it.</summary>
    public IDisposable LetGoUnder(string folder) => LetGoFor(new OwnReads(this, held => LocalChanges.IsAtOrUnder(held, folder)));

    private OwnReads LetGoFor(OwnReads own)
    {
        lock (_taking)
        {
            _ownReads.Add(own);
            LetGoOfAll(own.Of);
        }

        return own;
    }

    /// <summary>Whether a program that lists the folder now would be told of (tests).</summary>
    internal bool IsHeld(string folder) => _held.ContainsKey(folder);

    /// <summary>The screen went off, or on.</summary>
    internal void Screen(bool off)
    {
        // Before the lock: whoever has it now holds no more folders.
        _screenOff = off;
        if (Interlocked.Exchange(ref _said, off ? 0 : 1) != (off ? 0 : 1))
        {
            _log?.Invoke(off
                ? "The screen is off: which folders programs read is not followed until it is on."
                : "The screen is on: the opened folders that programs read are looked at on the server.");
        }

        if (!off)
        {
            TakeIn(TimeSpan.Zero);
            return;
        }

        lock (_taking)
        {
            LetGoOfAll();
        }
    }

    /// <summary>
    /// A folder above before those in it: letting go of a folder changes the
    /// one it is in (the times it keeps of it), which would be asked for then
    /// as if a program changed it.
    /// </summary>
    private void LetGoOfAll(Func<string, bool>? of = null)
    {
        foreach (var hold in _held.Values.Where(hold => of is null || of(hold.Folder)).OrderBy(hold => hold.Folder.Length))
        {
            LetGo(hold);
        }
    }

    /// <summary>Lets go of a folder of its own accord: it can be held again at once.</summary>
    private void LetGo(Hold hold)
    {
        hold.LetGo();
        _held.TryRemove(new KeyValuePair<string, Hold>(hold.Folder, hold));
    }

    /// <summary>Holds the folders followed that are not held, but for those let go only now.</summary>
    private void Take()
    {
        lock (_taking)
        {
            var now = _time.GetUtcNow();
            TimeSpan? next = null;
            foreach (var folder in _followed)
            {
                if (_screenOff || _disposed || _ownReads.Exists(own => own.All))
                {
                    return;
                }

                // Asked for each: it may begin while folders are taken.
                if (new DateTimeOffset(Interlocked.Read(ref _quietUntil), TimeSpan.Zero) is var quiet && quiet > now)
                {
                    next = quiet - now;
                    break;
                }

                if (_held.ContainsKey(folder) || _ownReads.Exists(own => own.Of(folder)))
                {
                    continue;
                }

                if (_notBefore.TryGetValue(folder, out var at) && at > now)
                {
                    next = next is { } soonest && soonest <= at - now ? next : at - now;
                    continue;
                }

                _notBefore.TryRemove(folder, out _);
                if (!Hold.Take(this, folder))
                {
                    _notBefore[folder] = now + AfterARead;
                    next = next is { } sooner && sooner <= AfterARead ? next : AfterARead;
                }
            }

            if (next is { } wait)
            {
                TakeIn(wait);
            }
        }
    }

    private void TakeIn(TimeSpan wait)
    {
        lock (_timerGate)
        {
            var at = _time.GetUtcNow() + wait;
            if (!_disposed && !(_timerAt <= at))
            {
                _timerAt = at;
                _timer.Change(wait, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnTimer()
    {
        lock (_timerGate)
        {
            _timerAt = null;
        }

        try
        {
            Take();
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Following the folders programs read failed: {ex.Message}");
        }
    }

    /// <summary>The thread that lets go. A program is waiting, which may be this one: it opens nothing and tells no one.</summary>
    private void LetGoAsAsked()
    {
        while (!(_disposed && _holds.IsEmpty))
        {
            GetQueuedCompletionStatus(_port, out _, out _, out var overlapped, Timeout.Infinite);
            if (overlapped == IntPtr.Zero || !_holds.TryRemove(overlapped, out var hold))
            {
                continue; // woken by Dispose
            }

            var why = hold.WantedBy();
            if (why == Wanted.ToBeChanged)
            {
                KeepQuiet();
            }

            hold.LetGoAsAsked();
            if (why != Wanted.ByNone)
            {
                _notBefore[hold.Folder] = _time.GetUtcNow() + After(why);
            }

            _held.TryRemove(new KeyValuePair<string, Hold>(hold.Folder, hold));
            if (why != Wanted.ByNone)
            {
                ThreadPool.QueueUserWorkItem(_ => Tell(hold.Folder, why));
            }
        }
    }

    /// <summary>
    /// A folder is about to be changed, and with it maybe one above it (see the
    /// class). Before it is let go: the program goes on at once then.
    /// </summary>
    private void KeepQuiet()
    {
        var now = _time.GetUtcNow();
        _changes = now - _changes.Since > AtOnce ? (1, now) : (_changes.Count + 1, _changes.Since);
        var many = _changes.Count % Many == 0;
        Interlocked.Exchange(ref _quietUntil, Math.Max(Interlocked.Read(ref _quietUntil), (now + (many ? AfterMany : AfterAChange)).UtcTicks));
        if (many)
        {
            LetGoOfAll();
        }
    }

    private static TimeSpan After(Wanted why) => why == Wanted.ToBeRead ? AfterARead : AfterAChange;

    private void Tell(string folder, Wanted why)
    {
        TakeIn(After(why));
        if (why != Wanted.ToBeRead)
        {
            return;
        }

        try
        {
            Read?.Invoke(folder);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Following up on a program that read '{folder}' failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _display?.Dispose();
        lock (_taking)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            LetGoOfAll();
        }

        _timer.Dispose();
        PostQueuedCompletionStatus(_port, 0, IntPtr.Zero, IntPtr.Zero);

        // Windows writes to each hold's memory until it says it is done with
        // it; the port has to be there for that.
        if (_thread.Join(TimeSpan.FromSeconds(5)))
        {
            CloseHandle(_port);
        }
    }

    /// <summary>What this process reads itself, until it is disposed.</summary>
    /// <param name="of">Whether it reads this folder.</param>
    /// <param name="all">It reads all of them.</param>
    private sealed class OwnReads(FolderReads reads, Func<string, bool> of, bool all = false) : IDisposable
    {
        public Func<string, bool> Of => of;

        public bool All => all;

        public void Dispose()
        {
            lock (reads._taking)
            {
                if (!reads._ownReads.Remove(this))
                {
                    return;
                }

                if (all)
                {
                    reads.Take();
                    return;
                }
            }

            // Not at once: the next file of many may be about to have its turn.
            reads.TakeIn(AfterAChange);
        }
    }

    /// <summary>Why Windows asked for a folder.</summary>
    private enum Wanted
    {
        /// <summary>It did not: the folder was let go here.</summary>
        ByNone,
        ToBeRead,
        ToBeChanged,
    }

    /// <summary>
    /// One folder held, by two handles. The first has the oplock and keeps no
    /// one from anything; the second, opened once the oplock is there, is what
    /// conflicts with listing the folder. With one handle for both, a program
    /// that lists the folder before the oplock is there would be told that it
    /// is in use. They are closed in the opposite order, for the same reason.
    /// </summary>
    private sealed class Hold
    {
        private const int InputAt = 32, OutputAt = 48, Size = 72; // after the OVERLAPPED

        private readonly object _gate = new();
        private readonly SafeFileHandle _oplock;
        private readonly IntPtr _memory;
        private SafeFileHandle? _conflict;
        private bool _letGo;

        private Hold(string folder, SafeFileHandle oplock, IntPtr memory) => (Folder, _oplock, _memory) = (folder, oplock, memory);

        public string Folder { get; }

        /// <summary>Holds the folder. False where that cannot be: it is open in a program, or gone.</summary>
        public static bool Take(FolderReads reads, string folder)
        {
            var oplock = CreateFileW(
                folder, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint | FileFlagOverlapped, IntPtr.Zero);
            if (oplock.IsInvalid || CreateIoCompletionPort(oplock, reads._port, IntPtr.Zero, 0) == IntPtr.Zero)
            {
                oplock.Dispose();
                return false;
            }

            var memory = Marshal.AllocHGlobal(Size);
            Marshal.Copy(new byte[Size], 0, memory, Size);
            Marshal.WriteInt16(memory, InputAt, 1); // version
            Marshal.WriteInt16(memory, InputAt + 2, 12); // length
            Marshal.WriteInt32(memory, InputAt + 4, OplockLevelCacheRead | OplockLevelCacheHandle);
            Marshal.WriteInt32(memory, InputAt + 8, RequestOplockInputFlagRequest);

            // Known before Windows may ask for it. Whoever is to let go of it
            // waits for the gate, until it is held.
            var hold = new Hold(folder, oplock, memory);
            lock (hold._gate)
            {
                reads._holds[memory] = hold;
                reads._held[folder] = hold;
                if (!DeviceIoControl(oplock, FsctlRequestOplock, memory + InputAt, 12, memory + OutputAt, 24, IntPtr.Zero, memory) &&
                    Marshal.GetLastWin32Error() != ErrorIoPending)
                {
                    // No oplock: Windows is done with the memory, and says no more of it.
                    reads._holds.TryRemove(memory, out _);
                    reads._held.TryRemove(new KeyValuePair<string, Hold>(folder, hold));
                    oplock.Dispose();
                    Marshal.FreeHGlobal(memory);
                    return false;
                }

                hold._conflict = OpenAgain(oplock);
                if (hold._conflict is null)
                {
                    reads.LetGo(hold);
                    return false;
                }

                return true;
            }
        }

        /// <summary>
        /// The folder a handle is open on, to list it, shared with no one. Null
        /// where it is open in a program. That asks for the oplock as well, and
        /// <c>CreateFile</c> would wait until it is let go, by whoever waits for
        /// this: only <c>NtCreateFile</c> can be told not to.
        /// </summary>
        private static SafeFileHandle? OpenAgain(SafeFileHandle folder)
        {
            var noName = Marshal.AllocHGlobal(16); // an empty UNICODE_STRING: the folder itself
            try
            {
                Marshal.Copy(new byte[16], 0, noName, 16);
                var attributes = new ObjectAttributes
                {
                    Length = Marshal.SizeOf<ObjectAttributes>(),
                    RootDirectory = folder.DangerousGetHandle(),
                    ObjectName = noName,
                };
                var status = NtCreateFile(
                    out var again, FileListDirectory | Synchronize, ref attributes, out _, IntPtr.Zero, 0, 0, FileOpen,
                    FileDirectoryFile | FileCompleteIfOplocked | FileOpenForBackupIntent | FileOpenReparsePoint, IntPtr.Zero, 0);
                if (status == 0)
                {
                    return again;
                }

                again.Dispose();
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(noName);
            }
        }

        /// <summary>Lets go of its own accord. Windows then says that the oplock is over (<see cref="LetGoAsAsked"/>).</summary>
        public void LetGo()
        {
            lock (_gate)
            {
                _letGo = true;
                Close();
            }
        }

        /// <summary>Windows is done with the oplock: says why. Before <see cref="LetGoAsAsked"/>.</summary>
        public Wanted WantedBy()
        {
            var access = Marshal.ReadInt32(_memory, OutputAt + 16);
            return Volatile.Read(ref _letGo) ? Wanted.ByNone : (access & FileListDirectory) != 0 ? Wanted.ToBeRead : Wanted.ToBeChanged;
        }

        /// <summary>Windows is done with the oplock: lets go.</summary>
        public void LetGoAsAsked()
        {
            lock (_gate)
            {
                Close();
            }

            Marshal.FreeHGlobal(_memory);
        }

        private void Close()
        {
            _conflict?.Dispose();
            _oplock.Dispose();
        }
    }

    private const int FileListDirectory = 0x1;
    private const int FileReadAttributes = 0x80;
    private const int Synchronize = 0x00100000;
    private const int ShareAll = 7;
    private const int OpenExisting = 3;
    private const int FileFlagBackupSemantics = 0x02000000;
    private const int FileFlagOpenReparsePoint = 0x00200000;
    private const int FileFlagOverlapped = 0x40000000;
    private const int FileOpen = 1;
    private const int FileDirectoryFile = 0x1;
    private const int FileCompleteIfOplocked = 0x100;
    private const int FileOpenForBackupIntent = 0x4000;
    private const int FileOpenReparsePoint = 0x200000;
    private const int FsctlRequestOplock = 0x00090240;
    private const int OplockLevelCacheRead = 0x1;
    private const int OplockLevelCacheHandle = 0x2;
    private const int RequestOplockInputFlagRequest = 0x1;
    private const int ErrorIoPending = 997;

    private static readonly SafeFileHandle NoFile = new(new IntPtr(-1), ownsHandle: false);

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public int Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out SafeFileHandle handle, int access, ref ObjectAttributes attributes, out IoStatusBlock status, IntPtr size,
        int fileAttributes, int share, int disposition, int options, IntPtr extendedAttributes, int extendedLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, int access, int share, IntPtr security, int disposition, int flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateIoCompletionPort(SafeFileHandle file, IntPtr port, IntPtr key, int threads);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetQueuedCompletionStatus(IntPtr port, out int bytes, out IntPtr key, out IntPtr overlapped, int timeout);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostQueuedCompletionStatus(IntPtr port, int bytes, IntPtr key, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, int code, IntPtr input, int inputLength, IntPtr output, int outputLength, IntPtr returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
