using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// On a remote where each file's time costs a request (S3), a folder is
/// listed without times: only a time a change is told by is asked for, and
/// anything else shows the time it was listed at.
/// </summary>
public class ListingTimesTests
{
    private static readonly DateTimeOffset ListedAt = new(2026, 12, 7, 12, 30, 15, TimeSpan.Zero);
    private static readonly DateTimeOffset ServerTime = new(2021, 6, 1, 8, 0, 0, TimeSpan.Zero);

    private static CloudItem Listed(string? hash, DateTimeOffset? time = null, long size = 5) =>
        new() { Path = "photos/a.jpg", Name = "a.jpg", Size = size, Hash = hash, ModifiedTime = time };

    private static CloudItem ListedFolder() =>
        new() { Path = "photos/sub", Name = "sub", IsDirectory = true };

    private static FileRecord Row(string? hash, string? modifiedUtc = null, long size = 5) =>
        new() { RemotePath = "photos/a.jpg", LocalPath = @"C:\drive\photos\a.jpg", Size = size, Hash = hash, ModifiedUtc = modifiedUtc };

    [Fact]
    public void ANewFile_WithAHash_IsNotAskedForItsTime() =>
        Assert.False(ListingTimes.Needed(Listed("md5:aa"), known: null, present: false));

    [Fact]
    public void AFileWithoutAHash_IsAskedForItsTime_WhichIsWhatTellsAChange()
    {
        Assert.True(ListingTimes.Needed(Listed(hash: null), known: null, present: false));
        Assert.True(ListingTimes.Needed(Listed(hash: null), Row(hash: null), present: true));
    }

    [Fact]
    public void AFileWhoseHashChanged_IsAskedForItsTime_AnUnchangedOneIsNot()
    {
        Assert.True(ListingTimes.Needed(Listed("md5:bb"), Row("md5:aa"), present: true));
        Assert.False(ListingTimes.Needed(Listed("md5:aa"), Row("md5:aa"), present: true));
    }

    [Fact]
    public void AFileKnownFromBeforeHashesWereKept_IsAskedForItsTime() =>
        Assert.True(ListingTimes.Needed(Listed("md5:aa"), Row(hash: null), present: true));

    [Fact]
    public void AKnownFileHandedOutAgain_IsNotAskedForItsTime() =>
        Assert.False(ListingTimes.Needed(Listed("md5:bb"), Row("md5:aa"), present: false));

    [Fact]
    public void AFolder_IsNeverAskedForItsTime() =>
        Assert.False(ListingTimes.Needed(ListedFolder(), known: null, present: false));

    [Fact]
    public void AFileLeftOutForItsName_IsNeverAskedForItsTime() =>
        Assert.False(ListingTimes.Needed(new() { Path = "photos/what?.jpg", Name = "what?.jpg", Size = 5 }, known: null, present: false));

    [Fact]
    public void ListedWithItsTime_ThePlaceholderShowsIt_AndItIsTheServers()
    {
        var time = ListingTimes.ForPlaceholder(Listed("md5:aa", ServerTime), known: null, ListedAt);

        Assert.Equal((ServerTime, (DateTimeOffset?)ServerTime, (DateTime?)null), time);
    }

    [Fact]
    public void ListedWithoutItsTime_ANewFileShowsTheListingsTime_KeptAsItsOwnNeverAsTheServers()
    {
        var time = ListingTimes.ForPlaceholder(Listed("md5:aa"), known: null, ListedAt);

        Assert.Equal(ListedAt, time.Shown);
        Assert.Null(time.Server);
        // Recorded as what the placeholder holds, so an edit here, which
        // changes its time, is still told.
        Assert.Equal(ListedAt.UtcDateTime, time.LocalWriteUtc);
    }

    [Fact]
    public void ListedWithoutItsTime_AFileHandedOutAgainKeepsTheServerTimeRecordedForTheSameVersion()
    {
        var recorded = ServerTime.UtcDateTime.ToString("O");

        Assert.Equal((ServerTime, (DateTimeOffset?)ServerTime, (DateTime?)null),
            ListingTimes.ForPlaceholder(Listed("md5:aa"), Row("md5:aa", recorded), ListedAt));
        // Another version: what was recorded is not its time.
        Assert.Equal(ListedAt, ListingTimes.ForPlaceholder(Listed("md5:bb"), Row("md5:aa", recorded), ListedAt).Shown);
        Assert.Equal(ListedAt, ListingTimes.ForPlaceholder(Listed("md5:aa", size: 6), Row("md5:aa", recorded), ListedAt).Shown);
    }

    [Fact]
    public void ListedWithoutItsTime_AFolderShowsTheListingsTime()
    {
        var time = ListingTimes.ForPlaceholder(ListedFolder(), known: null, ListedAt);

        Assert.Equal((ListedAt, (DateTimeOffset?)null, (DateTime?)null), time);
    }
}
