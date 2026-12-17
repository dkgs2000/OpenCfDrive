using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>The room a kept file's new version needs, on the disk it is downloaded to and on the drive's.</summary>
public sealed class KeptVersionsTests : IDisposable
{
    private const string Here = @"C:\";
    private const string Drive = @"D:\";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-kept", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, long> _free = new() { [Here] = 0, [Drive] = 0 };
    private readonly KeptVersions _versions;

    public KeptVersionsTests()
    {
        _versions = new KeptVersions(_folder)
        {
            RoomOf = folder => Path.GetPathRoot(folder) is { } disk && _free.TryGetValue(disk, out var free)
                ? new DiskSpace.Room(disk, DiskSpace.Reserve + free)
                : null,
        };
    }

    [Fact]
    public void EachDisk_NeedsRoomForItsOwnPart()
    {
        _free[Here] = 100;
        _free[Drive] = 40;
        _versions.CheckRoom((@"C:\state", 100), (@"D:\drive", 40));
        Assert.Throws<NotEnoughSpaceException>(() => _versions.CheckRoom((@"C:\state", 101), (@"D:\drive", 40)));
        var lacking = Assert.Throws<NotEnoughSpaceException>(() => _versions.CheckRoom((@"C:\state", 100), (@"D:\drive", 41)));
        Assert.Contains(Drive, lacking.Message);
    }

    /// <summary>On one disk the new version is there twice for a moment, less what the old one gives back.</summary>
    [Fact]
    public void OnOneDisk_TheNeedsAddUp()
    {
        _free[Here] = 100;
        _versions.CheckRoom((@"C:\state", 60), (@"C:\drive", 60 - 20));
        Assert.Throws<NotEnoughSpaceException>(() => _versions.CheckRoom((@"C:\state", 60), (@"C:\drive", 60 - 19)));
    }

    [Fact]
    public void AFileThatGetsSmaller_AndADiskWindowsCannotTellOf_AreLetThrough()
    {
        _free[Drive] = -DiskSpace.Reserve;
        _versions.CheckRoom((@"D:\drive", -5), (@"E:\other", long.MaxValue / 2));
    }

    /// <summary>What a download under way is still to write is not there for another one.</summary>
    [Fact]
    public async Task ADownloadUnderWay_TakesItsRoom_UntilItEnds()
    {
        _free[Path.GetPathRoot(_folder)!] = 150;
        _free[Drive] = 1000;
        var content = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = DownloadAsync("a.txt", 100, _ => content.Task);
        await Assert.ThrowsAsync<NotEnoughSpaceException>(() => DownloadAsync("b.txt", 60, _ => throw new InvalidOperationException("It was begun.")));

        content.SetResult(new MemoryStream(new byte[100]));
        await download;
        await DownloadAsync("b.txt", 60, _ => Task.FromResult<Stream>(new MemoryStream(new byte[60])));

        // Nor does one that failed keep it.
        await Assert.ThrowsAsync<IOException>(() => DownloadAsync("c.txt", 100, _ => throw new IOException("refused")));
        await DownloadAsync("d.txt", 150, _ => Task.FromResult<Stream>(new MemoryStream(new byte[150])));
    }

    [Fact]
    public void Windows_TellsTheRoomOfARealFolder()
    {
        var room = DiskSpace.Of(Path.GetTempPath());
        Assert.NotNull(room);
        Assert.True(room.Free > 0);
        Assert.StartsWith(room.Volume, Path.GetTempPath(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(DiskSpace.Of(@"Q:\no such disk\folder"));
    }

    private Task DownloadAsync(string remotePath, long size, Func<CancellationToken, Task<Stream>> open) =>
        _versions.DownloadAsync(
            remotePath, new KeptVersions.Version(size, null, null), @"D:\drive\" + remotePath, 0, open, _ => { }, _ => Task.CompletedTask, CancellationToken.None);

    public void Dispose() => _versions.Clear();
}
