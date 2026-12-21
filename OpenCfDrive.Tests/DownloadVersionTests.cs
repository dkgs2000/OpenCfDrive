using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// Which version a download hands to Windows, told from the recorded one by
/// the rule the engine tells a server change by: the size the placeholder
/// has, then the server's time recorded with it, to within a second (rclone
/// gives the time to the second). Another size is never handed over. The
/// same size at another time is, when the whole file is asked for, and its
/// time comes back to be recorded; for a part of the file it is not. Where no
/// time is recorded (a remote listed without times), or rclone gives none,
/// the size alone tells.
/// </summary>
public sealed class DownloadVersionTests
{
    private const string Path = "docs/a.txt";
    private static readonly DateTimeOffset Recorded = new(2026, 12, 1, 10, 20, 30, 456, TimeSpan.Zero);

    private static FileRecord Row(DateTimeOffset? modified) => new()
    {
        RemotePath = Path,
        Size = 6,
        ModifiedUtc = modified?.UtcDateTime.ToString("O"),
    };

    /// <summary>rclone's time is the recorded one cut to the second: the same version, nothing to record.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheVersionRecorded_IsTaken(bool wholeFile)
    {
        Assert.Null(SyncRootConnection.CheckVersion(
            Path, 6, Row(Recorded), new ServedVersion(6, new DateTimeOffset(2026, 12, 1, 10, 20, 30, TimeSpan.Zero)), wholeFile));
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(4, true)]
    [InlineData(15, false)]
    public void AnotherSize_IsRefused(long sizeThere, bool wholeFile)
    {
        var changed = Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(sizeThere, Recorded), wholeFile));

        Assert.Equal((Path, 6L, sizeThere), (changed.RemotePath, changed.ExpectedSize, changed.Served.Size));
        Assert.Contains($"{sizeThere} bytes there, 6 here", changed.Message);
    }

    /// <summary>The same size, rewritten on the server later, all of it asked for: handed over, and its time comes back to be recorded.</summary>
    [Fact]
    public void TheSameSize_AtAnotherTime_IsTaken_ForTheWholeFile()
    {
        var later = Recorded.AddMinutes(5);

        Assert.Equal(later, SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(6, later), wholeFile: true));
    }

    /// <summary>For a part of the file it is refused: the rest is, or will be, the recorded version.</summary>
    [Fact]
    public void TheSameSize_AtAnotherTime_IsRefused_ForAPart()
    {
        var later = Recorded.AddMinutes(5);

        var changed = Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(6, later), wholeFile: false));

        Assert.Equal(Recorded, changed.ExpectedModified);
        Assert.Contains("last changed 2026-12-01 10:25:30 UTC there, 2026-12-01 10:20:30 UTC here", changed.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheSameSize_WithNoTimeRecorded_IsTaken(bool wholeFile)
    {
        Assert.Null(SyncRootConnection.CheckVersion(Path, 6, Row(null), new ServedVersion(6, Recorded.AddDays(1)), wholeFile));
        Assert.Null(SyncRootConnection.CheckVersion(Path, 6, null, new ServedVersion(6, Recorded.AddDays(1)), wholeFile));
    }

    [Fact]
    public void AnAnswerThatSaysNothing_IsTaken()
    {
        Assert.Null(SyncRootConnection.CheckVersion(Path, 6, Row(Recorded), new ServedVersion(null, null), wholeFile: false));
    }

    /// <summary>The size is the placeholder's, what Windows shows, whatever the row says.</summary>
    [Fact]
    public void TheSizeComparedIsThePlaceholders()
    {
        Assert.Throws<ServerFileChangedException>(
            () => SyncRootConnection.CheckVersion(Path, 7, Row(Recorded), new ServedVersion(6, Recorded), wholeFile: true));
    }
}
