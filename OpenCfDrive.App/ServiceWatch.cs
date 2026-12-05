using System.ComponentModel;
using System.Diagnostics;

namespace OpenCfDrive.App;

/// <summary>
/// Holds the running sync service's process to learn how it ends: its exit
/// code, which says whether it crashed (see <see cref="ServiceRestarts"/>).
/// Holding it from the start keeps that code even if it ends unseen.
/// </summary>
internal sealed class ServiceWatch : IDisposable
{
    private Process? _process;
    private volatile int _processId;

    /// <summary>The id of the process followed, or 0.</summary>
    public int ProcessId => _processId;

    /// <summary>The followed process ended, with this exit code. Raised on a thread-pool thread.</summary>
    public event Action<int>? Ended;

    /// <summary>
    /// Follows <paramref name="process"/>, which it now owns, and lets go of
    /// the one before. One that has ended already is told at once.
    /// </summary>
    public void Follow(Process process)
    {
        Interlocked.Exchange(ref _process, process)?.Dispose();
        _processId = process.Id;
        process.Exited += (_, _) => OnExited(process);
        try
        {
            process.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Cannot be waited for: its end goes unseen.
        }
    }

    private void OnExited(Process process)
    {
        // Let go of meanwhile: another one is followed now.
        if (Interlocked.CompareExchange(ref _process, null, process) != process)
        {
            return;
        }

        _processId = 0;
        int exitCode;
        try
        {
            exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        finally
        {
            process.Dispose();
        }

        Ended?.Invoke(exitCode);
    }

    public void Dispose()
    {
        _processId = 0;
        Interlocked.Exchange(ref _process, null)?.Dispose();
    }
}
