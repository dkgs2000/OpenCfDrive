using System.Runtime.InteropServices;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Service;

/// <summary>
/// The service is a Windows app (no console window), so the installed copy
/// runs in the background. Its output still reaches a redirected stream (the
/// scripts and tests) or the console it was started from; with neither (the
/// Start Menu shortcut, the installer), it goes to a log file.
/// </summary>
internal static class ConsoleOutput
{
    private const int AttachParentProcess = -1;
    private const long MaxLogBytes = 5 * 1024 * 1024;

    /// <summary>The log file the output goes to, or null when it goes to a console or stream.</summary>
    public static string? ActiveLogPath { get; private set; }

    /// <param name="syncRoot">The drive whose log it is; null for what is said before one is known, or of all of them (OpenCfDrive.log).</param>
    public static void Connect(string? syncRoot = null)
    {
        // Not Console.IsOutputRedirected: a Windows app started without any
        // output handle reports that as redirected, and its output is lost.
        if (HasStandardOutput() || AttachConsole(AttachParentProcess))
        {
            // UTF-8 like the service's own log file, or names in other
            // scripts (Arabic, Hebrew) come out as '?' in the console code page.
            try
            {
                Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            }
            catch (IOException)
            {
                // A console that refuses it keeps its own code page.
            }

            return;
        }

        var path = syncRoot is null ? Path.Combine(SyncStatePaths.LogFolder, "OpenCfDrive.log") : SyncStatePaths.LogPath(syncRoot);
        try
        {
            Directory.CreateDirectory(SyncStatePaths.LogFolder);
            if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
            {
                File.Delete(path);
            }

            var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true,
            };
            Console.SetOut(writer);
            Console.SetError(writer);
            ActiveLogPath = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No log then; the service itself still runs.
        }
    }

    private static bool HasStandardOutput()
    {
        var handle = GetStdHandle(StdOutputHandle);
        return handle != IntPtr.Zero && handle != new IntPtr(-1);
    }

    private const int StdOutputHandle = -11;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int stdHandle);
}
