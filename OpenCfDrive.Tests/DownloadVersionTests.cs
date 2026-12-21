using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// Which version of a file a download hands over as the one its placeholder
/// describes, told by the rule the engine tells a server change by: the size
/// the placeholder has, then the server's time recorded for it, to within a
/// second (rclone gives the time to the second). A restarted download records
/// the version it was restarted as for the server's, so Windows' next request
/// for it is told by the same rule. Where no time is recorded (a remote listed
/// without times), or rclone gives none, the size alone tells. Any other
/// version is refused, and the download is restarted as it
/// (<c>DownloadContractTest</c>).
/// </summary>
public sealed class DownloadVersionTests
{
    private const string Path = "docs/a.txt";
    private static readonly DateTimeOffset Recorded = new(2026, 12, 1, 10, 20, 30, 456, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2026, 12, 1, 10, 25, 30, TimeSpan.Zero);

    private static FileRecord Row(DateTimeOffset? modified, long? localSize = null, DateTime? localWriteUtc = null) => new()
    {
        RemotePath = Path,
        Size = 6,
        ModifiedUtc = modified?.UtcDateTime.ToString("O"),
        LocalSize = localSize,
        LocalWriteUtc = localWriteUtc,
    };

    /// <summary>rclone's time is the recorded one cut to the second: the same version.</summary>
    [Fact]
    public void TheVersionRecorded_IsTaken()
    {
        SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(6, new DateTimeOffset(2026, 12, 1, 10, 20, 30, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(4)]
    [InlineData(0)]
    public void AnotherSize_IsRefused(long sizeThere)
    {
        var changed = Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(sizeThere, Recorded)));

        Assert.Equal((Path, 6L, sizeThere), (changed.RemotePath, changed.ExpectedSize, changed.Served.Size));
        Assert.Equal($"{sizeThere} bytes there, 6 here", changed.Difference());
    }

    /// <summary>The same size, rewritten on the server later: a size check alone took it.</summary>
    [Fact]
    public void TheSameSize_AtAnotherTime_IsRefused()
    {
        var changed = Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(6, Later)));

        Assert.Equal(Recorded, changed.ExpectedModified);
        Assert.Equal("last changed 2026-12-01 10:25:30 UTC there, 2026-12-01 10:20:30 UTC here", changed.Difference());
    }

    /// <summary>
    /// A file uploaded from this PC keeps its own write time, which is not the
    /// server's: the server's recorded time tells the version, not the file's.
    /// </summary>
    [Fact]
    public void TheFilesOwnTime_DoesNotTellTheServersVersion()
    {
        var uploaded = Row(Recorded, localSize: 6, localWriteUtc: Later.UtcDateTime);

        SyncRootConnection.CheckVersion(Path, 6, uploaded, new ServedVersion(6, Recorded));
        Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 6, uploaded, new ServedVersion(6, Later)));
    }

    [Fact]
    public void TheSameSize_WithNoTimeRecorded_IsTaken()
    {
        SyncRootConnection.CheckVersion(Path, 6, Row(null), new ServedVersion(6, Recorded.AddDays(1)));
        SyncRootConnection.CheckVersion(Path, 6, null, new ServedVersion(6, Recorded.AddDays(1)));
    }

    [Fact]
    public void AnAnswerThatSaysNothing_IsTaken()
    {
        SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(null, null));
    }

    /// <summary>The size is the placeholder's, what Windows shows, whatever the row says.</summary>
    [Fact]
    public void TheSizeComparedIsThePlaceholders()
    {
        Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 7, Row(Recorded), new ServedVersion(6, Recorded)));
    }
}
