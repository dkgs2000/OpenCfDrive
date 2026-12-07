using System.Runtime.InteropServices;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Tells Explorer that a folder's contents changed. Placeholders made with
/// CfCreatePlaceholders, outside a request from Windows, raise no change that
/// Explorer sees: a window open on the folder keeps showing it as it was until
/// it is refreshed (seen on Windows 11). One SHCNE_UPDATEDIR has it read the
/// folder again. Told only once the folder is fully populated: a partial one
/// would have Windows ask for its listing again.
/// </summary>
public static class ShellNotify
{
    private const int SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_FLUSHNOWAIT = 0x3000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    /// <summary>Explorer reads <paramref name="folderPath"/> again; returns without waiting for it.</summary>
    public static void FolderChanged(string folderPath) =>
        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, folderPath, IntPtr.Zero);
}
