using OpenCfDrive.Core.CloudFiles;

namespace OpenCfDrive.Tests;

/// <summary>How far a "sync now" is: of the folders it is to look at, those it has come to.</summary>
public sealed class SyncNowProgressTests
{
    private readonly List<int?> _told = [];
    private readonly SyncNowProgress _progress;

    public SyncNowProgressTests() => _progress = new SyncNowProgress(() => _told.Add(_progress!.Percent));

    [Fact]
    public void ItCountsTheFolders_AndIsGoneOnceItIsOver()
    {
        Assert.Null(_progress.Percent);
        _progress.Begin();
        _progress.ToLookAt(["", "a", "b", "b/c"]);
        foreach (var folder in new[] { "", "a", "b", "b/c" })
        {
            _progress.CameTo(folder);
        }

        _progress.End();
        Assert.Equal([0, 25, 50, 75, 100, null], _told);
    }

    /// <summary>A run that lets another have its turn leaves the rest to it. The top folder is looked at by each.</summary>
    [Fact]
    public void OverSeveralRuns_ItGoesOn_AndNeverBack()
    {
        _progress.Begin();
        _progress.ToLookAt(["", "a", "b", "c"]);
        _progress.CameTo("");
        _progress.CameTo("a");

        // "b" is gone or was looked at meanwhile; "new" was opened since.
        _progress.ToLookAt(["", "c", "new"]);
        _progress.CameTo("");
        _progress.CameTo("new");
        _progress.CameTo("c");
        Assert.Equal([0, 25, 50, 75, 100], _told);
    }

    /// <summary>The runs the interval starts say nothing, and have no folders counted.</summary>
    [Fact]
    public void WithoutASyncNow_ThereIsNone()
    {
        _progress.ToLookAt(Enumerable.Range(0, 3).Select<int, string>(_ => throw new InvalidOperationException("counted")));
        _progress.CameTo("a");
        Assert.Null(_progress.Percent);
        Assert.Empty(_told);
    }

    /// <summary>A second one has every folder looked at again, and lasts as long as the first does.</summary>
    [Fact]
    public void ASecondOneMeanwhile_CountsAnew()
    {
        _progress.Begin();
        _progress.ToLookAt(["", "a"]);
        _progress.CameTo("");
        _progress.Begin();
        _progress.ToLookAt(["", "a"]);
        _progress.CameTo("");
        _progress.End();
        Assert.Equal(50, _progress.Percent);
        _progress.End();
        Assert.Equal([0, 50, 0, 50, null], _told);
    }

    /// <summary>A large drive does not have the app told of each folder.</summary>
    [Fact]
    public void ItIsToldOncePerPercent()
    {
        var folders = Enumerable.Range(0, 5000).Select(i => $"f{i}").ToList();
        _progress.Begin();
        _progress.ToLookAt(folders);
        folders.ForEach(_progress.CameTo);
        Assert.Equal(Enumerable.Range(0, 101).Select(i => (int?)i), _told);
    }
}
