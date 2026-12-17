using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>Which files of a listing are rclone's temporary ones of an upload of this client.</summary>
public sealed class OwnUploadsTests
{
    private readonly ManualTime _time = new();
    private readonly OwnUploads _uploads;

    public OwnUploadsTests() => _uploads = new OwnUploads(_time);

    private bool IsTemporary(string path) => _uploads.IsTemporaryFile(path, _time.GetUtcNow());

    [Fact]
    public void OnlyTheTemporaryFileOfTheUploadUnderWay_IsTold()
    {
        using var upload = _uploads.Begin("docs/big.bin");

        Assert.True(IsTemporary("docs/big.bin.hekakok1.partial"));
        Assert.True(IsTemporary("docs/big.bin.0a1b2c3d.partial"));

        Assert.False(IsTemporary("docs/big.bin"));
        Assert.False(IsTemporary("docs/big.bin.partial"));
        Assert.False(IsTemporary("docs/big.bin.hekakok1.partial.txt"));
        Assert.False(IsTemporary("docs/big.bin.hekakok.partial"));
        Assert.False(IsTemporary("docs/other.bin.hekakok1.partial"));
        Assert.False(IsTemporary("docs/big.bin2.hekakok1.partial"));
        Assert.False(IsTemporary("docs/big.hekakok1.partial"));
        Assert.False(IsTemporary("big.bin.hekakok1.partial"));
        Assert.False(IsTemporary("docs/sub/big.bin.hekakok1.partial"));
    }

    /// <summary>A listing asked for before the upload ended can hold it; one asked for later holds one that was left behind.</summary>
    [Fact]
    public void AfterTheUpload_OnlyAListingFromBeforeItsEnd()
    {
        var upload = _uploads.Begin("big.bin");
        var before = _time.GetUtcNow();
        _time.Pass(TimeSpan.FromSeconds(1));
        upload.Dispose();
        _time.Pass(TimeSpan.FromSeconds(1));
        upload.Dispose();

        Assert.True(_uploads.IsTemporaryFile("big.bin.hekakok1.partial", before));
        Assert.False(IsTemporary("big.bin.hekakok1.partial"));

        using var again = _uploads.Begin("big.bin");
        Assert.True(IsTemporary("big.bin.hekakok1.partial"));
    }

    /// <summary>rclone cuts a name of more than 100 bytes so that the temporary one is as long.</summary>
    [Fact]
    public void ALongName_IsToldByItsBeginning()
    {
        var name = new string('a', 90) + "-the-end.bin";
        using var upload = _uploads.Begin("docs/" + name);
        var temporary = name[..^".hekakok1.partial".Length] + ".hekakok1.partial";
        Assert.Equal(name.Length, temporary.Length);

        Assert.True(IsTemporary("docs/" + temporary));
        Assert.False(IsTemporary(temporary));

        // One that is short enough is never cut.
        using var other = _uploads.Begin("docs/report-2026.txt");
        Assert.False(IsTemporary("docs/report.hekakok1.partial"));
    }

    [Fact]
    public void UploadsThatEndedLongAgo_AreForgotten()
    {
        var start = _time.GetUtcNow();
        _uploads.Begin("big.bin").Dispose();
        _time.Pass(OwnUploads.Kept + TimeSpan.FromSeconds(1));
        using var other = _uploads.Begin("other.bin");

        Assert.False(_uploads.IsTemporaryFile("big.bin.hekakok1.partial", start));
    }
}
