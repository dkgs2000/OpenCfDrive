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
        using var handle = Look(path);
        return handle.IsInvalid ? null : Of(handle);
    }

    /// <summary>
    /// The name the file or folder at a path has, with its own upper and lower
    /// case, which Windows ignores in the path; null when none is there. As
    /// <see cref="At"/>, and without listing its folder, which Windows may
    /// have to ask the server for.
    /// </summary>
    public static string? NameAt(string path)
    {
        using var handle = Look(path);
        var name = handle.IsInvalid ? null : Path.GetFileName(FinalPathOf(handle));
        return string.Equals(name, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? name : null; // else a link's target
    }

    private static SafeFileHandle Look(string path) =>
        CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

    /// <summary>
    /// Where the file with that id is now, if it is in <paramref name="folder"/>
    /// or below it: a path under the folder as given. Null when no file has
    /// that id there (deleted, or moved out).
    /// </summary>
    public static string? FindIn(string folder, long fileId)
    {
        if (fileId == 0)
        {
            return null;
        }

        using var root = Look(folder);
        if (root.IsInvalid)
        {
            return null;
        }

        var descriptor = new FILE_ID_DESCRIPTOR { Size = (uint)Marshal.SizeOf<FILE_ID_DESCRIPTOR>(), FileId = fileId };
        using var file = OpenFileById(
            root,
            ref descriptor,
            FILE_READ_ATTRIBUTES,
            FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero,
            FILE_FLAG_BACKUP_SEMANTICS);

        // Both as Windows names them (a folder may be reached through a
        // junction), so that the one can be told to be under the other.
        if (file.IsInvalid || FinalPathOf(root) is not { } rootPath || FinalPathOf(file) is not { } filePath ||
            !filePath.StartsWith(rootPath.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.Combine(folder, filePath[(rootPath.TrimEnd('\\').Length + 1)..]);
    }

    private static string? FinalPathOf(SafeFileHandle handle)
    {
        var buffer = new char[32 * 1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        return length == 0 || length >= buffer.Length ? null : new string(buffer, 0, (int)length);
    }

    private static LocalFileVersion From(BY_HANDLE_FILE_INFORMATION info) =>
        new(((long)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            DateTime.FromFileTimeUtc(((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow));

    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    /// <summary>FILE_ID_DESCRIPTOR with a 64-bit file id (FileIdType); the union is 16 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ID_DESCRIPTOR
    {
        public uint Size;
        public int Type;
        public long FileId;
        public long Rest;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenFileById(
        SafeFileHandle volumeHint,
        ref FILE_ID_DESCRIPTOR fileId,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        uint flagsAndAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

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
