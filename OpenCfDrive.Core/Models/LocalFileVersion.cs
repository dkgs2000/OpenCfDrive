using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OpenCfDrive.Core.Models;

/// <summary>
/// One version of a file on this PC: which file it is, by its NTFS file id,
/// which a rename keeps and a save over it from another file does not
/// (Nextcloud keeps the inode for the same reason), and its size and write
/// time.
/// </summary>
public readonly record struct LocalFileVersion(long FileId, long Length, DateTime WriteUtc)
{
    public (long Length, DateTime WriteUtc) SizeAndTime => (Length, WriteUtc);

    /// <summary>Of the file that a handle is open on, wherever it is now.</summary>
    public static LocalFileVersion? Of(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) ? From(info) : null;

    /// <summary>Of the file that a handle is open on, wherever it is now.</summary>
    public static LocalFileVersion? Of(IntPtr handle) =>
        GetFileInformationByHandle(handle, out var info) ? From(info) : null;

    /// <summary>
    /// Of the file at a path now; null when none is there. Through a handle
    /// with attribute access only: no file of the drive is downloaded for it,
    /// and Windows gives it whoever has the file open.
    /// </summary>
    public static LocalFileVersion? At(string path)
    {
        using var handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);
        return handle.IsInvalid ? null : Of(handle);
    }

    private static LocalFileVersion From(BY_HANDLE_FILE_INFORMATION info) =>
        new(((long)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            DateTime.FromFileTimeUtc(((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow));

    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr handle, out BY_HANDLE_FILE_INFORMATION info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}
