using System.Globalization;
using System.Runtime.InteropServices;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>How much room a disk has left for downloads nobody is waiting for.</summary>
internal static class DiskSpace
{
    /// <summary>What stays free: Nextcloud's limit (owncloudpropagator.cpp, freeSpaceLimit).</summary>
    public const long Reserve = 1000L * 1000 * 1000;

    /// <param name="Volume">Where the disk is mounted: <c>C:\</c>, or a folder.</param>
    /// <param name="Free">What this user may still write there.</param>
    public sealed record Room(string Volume, long Free);

    /// <summary>The disk a folder is on; null where Windows can't say.</summary>
    public static Room? Of(string folder)
    {
        var volume = new char[Math.Max(folder.Length + 1, 260)];
        if (!GetVolumePathNameW(folder, volume, volume.Length) || !GetDiskFreeSpaceExW(folder, out var free, IntPtr.Zero, IntPtr.Zero))
        {
            return null;
        }

        return new Room(new string(volume, 0, Array.IndexOf(volume, '\0')), (long)Math.Min(free, long.MaxValue));
    }

    public static string Words(long bytes) =>
        (bytes >= 1_000_000_000 ? $"{(bytes / 1e9).ToString("0.#", CultureInfo.InvariantCulture)} GB" : $"{Math.Ceiling(bytes / 1e6).ToString("0", CultureInfo.InvariantCulture)} MB");

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, int bufferLength);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directoryName, out ulong freeBytesAvailable, IntPtr totalBytes, IntPtr totalFreeBytes);
}

/// <summary>A download was not begun: it would fill the disk. Asking again costs nothing, so every run does.</summary>
internal sealed class NotEnoughSpaceException(DiskSpace.Room room, long needed) : IOException(
    $"Not enough space on {room.Volume}: it needs {DiskSpace.Words(needed)}, {DiskSpace.Words(room.Free)} are free, and {DiskSpace.Words(DiskSpace.Reserve)} stay free.");
