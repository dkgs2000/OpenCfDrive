namespace OpenCfDrive.App;

/// <summary>
/// Whether a sync service that ended is started again. Only a crash is: a
/// stop that the app, the installer or the user asked for is left alone, as
/// systemd's <c>Restart=on-abnormal</c> does. Like Windows' recovery of a
/// service that ends unexpectedly, it starts again at once, a few times; one
/// that keeps crashing is left stopped, and the user told.
/// </summary>
internal sealed class ServiceRestarts
{
    /// <summary>At most this many restarts within <see cref="Period"/>.</summary>
    public const int MaxRestarts = 3;

    public static readonly TimeSpan Period = TimeSpan.FromHours(1);

    /// <summary>
    /// STATUS_CONTROL_C_EXIT: the end of a console program by Ctrl+C or its
    /// window closing, and by Windows when the user signs out or it shuts down.
    /// </summary>
    private const uint ControlCExit = 0xC000013A;

    private static readonly Dictionary<uint, string> Names = new()
    {
        [0xC0000005] = "access violation",
        [0xC00000FD] = "stack overflow",
        [0xC0000374] = "heap corruption",
        [0xC0000409] = "security check failure",
        [0xC0000602] = "fail-fast",
        [0xE0434352] = "unhandled .NET exception",
    };

    private readonly Queue<DateTime> _restarts = new();

    /// <summary>
    /// The exit code of a crash: a negative one, which is what Windows ends a
    /// process with when it crashes (an exception code such as 0xC0000374,
    /// heap corruption, or 0xE0434352, a .NET exception nothing caught) and
    /// what the .NET runtime ends with on a fatal error of its own (0x8013...).
    /// Not one: the service's own codes (0 when it stopped as asked, 1 when it
    /// could not start), -1 (what <see cref="System.Diagnostics.Process.Kill()"/>
    /// gives: the app's Stop when the service does not answer, and the
    /// installer's <c>--stop</c>), and STATUS_CONTROL_C_EXIT.
    /// </summary>
    public static bool IsCrash(int exitCode) =>
        exitCode < 0 && exitCode != -1 && unchecked((uint)exitCode) != ControlCExit;

    /// <summary>The exit code as Windows shows it, with what it means when it is a common one.</summary>
    public static string Describe(int exitCode)
    {
        var code = unchecked((uint)exitCode);
        return Names.TryGetValue(code, out var name) ? $"0x{code:X8}, {name}" : $"0x{code:X8}";
    }

    /// <summary>
    /// Whether a crash at <paramref name="now"/> gets another start: not after
    /// <see cref="MaxRestarts"/> in the last <see cref="Period"/>. Counts it if so.
    /// </summary>
    public bool TryRestart(DateTime now)
    {
        while (_restarts.Count > 0 && now - _restarts.Peek() >= Period)
        {
            _restarts.Dequeue();
        }

        if (_restarts.Count >= MaxRestarts)
        {
            return false;
        }

        _restarts.Enqueue(now);
        return true;
    }
}
