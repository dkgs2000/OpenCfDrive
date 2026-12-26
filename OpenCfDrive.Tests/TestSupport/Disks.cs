namespace OpenCfDrive.Tests.TestSupport;

internal static class Disks
{
    /// <summary>The root of a disk this PC does not have, as of one that was unplugged.</summary>
    public static string Missing =>
        Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => $@"{(char)letter}:\").Except(DriveInfo.GetDrives().Select(disk => disk.Name)).Last();
}
