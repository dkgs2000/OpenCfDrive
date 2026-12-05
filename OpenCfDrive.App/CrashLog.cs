using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>Unexpected errors go to %LOCALAPPDATA%\OpenCfDrive\logs\OpenCfDrive.App.log.</summary>
internal static class CrashLog
{
    public static string Path =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SyncStatePaths.StateRoot)!, "logs", "OpenCfDrive.App.log");

    public static void Write(Exception? exception) => Write(exception?.ToString());

    /// <summary>Something that went wrong without an exception here, such as the sync service crashing.</summary>
    public static void Write(string? message)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nowhere to report it.
        }
    }
}
