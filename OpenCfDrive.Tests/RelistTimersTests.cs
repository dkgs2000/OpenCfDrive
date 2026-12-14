using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// When a listed folder is marked to be listed again on access: one relist
/// age after its last listing, each folder on its own timer. The clock's
/// timers go off only when the test says so.
/// </summary>
public sealed class RelistTimersTests
{
    private static readonly TimeSpan Age = TimeSpan.FromSeconds(10);

    private readonly ManualTime _time = new();
    private readonly List<string> _marked = [];

    private RelistTimers NewTimers() => new(Age, directory => _marked.Add(directory), _time);

    [Fact]
    public void AListedFolder_IsMarkedOnceTheAgeHasPassed()
    {
        using var timers = NewTimers();
        timers.Listed("a");

        Assert.Equal(Age, _time.DueInFor(0));
        Assert.Empty(_marked);
        _time.Fire(0);

        Assert.Equal(["a"], _marked);
        Assert.Equal(0, timers.Waiting);
    }

    [Fact]
    public void AFolderListedAgain_WaitsTheWholeAgeFromThatListing()
    {
        using var timers = NewTimers();
        timers.Listed("a");
        timers.Listed("a");

        Assert.Null(_time.DueInFor(0));
        Assert.Equal(Age, _time.DueInFor(1));
        Assert.Equal(1, timers.Waiting);
        _time.Fire(1);

        Assert.Equal(["a"], _marked);
    }

    [Fact]
    public void EachFolder_HasItsOwnTimer()
    {
        using var timers = NewTimers();
        timers.Listed("a");
        timers.Listed("a/b");

        _time.Fire(1);
        Assert.Equal(["a/b"], _marked);
        Assert.Equal(1, timers.Waiting);

        _time.Fire(0);
        Assert.Equal(["a/b", "a"], _marked);
    }

    [Fact]
    public void FolderNames_DifferingOnlyInCase_AreOneFolder()
    {
        using var timers = NewTimers();
        timers.Listed("Docs");
        timers.Listed("docs");

        Assert.Equal(1, timers.Waiting);
        Assert.Null(_time.DueInFor(0));
    }

    [Fact]
    public void Stopped_MarksNothingMore_AndTakesNoNewFolder()
    {
        var timers = NewTimers();
        timers.Listed("a");
        timers.Dispose();

        Assert.Null(_time.DueInFor(0));
        Assert.Equal(0, timers.Waiting);

        timers.Listed("b");
        Assert.Null(_time.DueInFor(1));
        Assert.Empty(_marked);
    }

    [Fact]
    public void AMarkThatFails_LeavesTheOtherFoldersWaiting()
    {
        var marked = new List<string>();
        using var timers = new RelistTimers(
            Age,
            directory =>
            {
                marked.Add(directory);
                if (directory == "a")
                {
                    throw new IOException("in use");
                }
            },
            _time);
        timers.Listed("a");
        timers.Listed("b");

        _time.Fire(0);
        _time.Fire(1);

        Assert.Equal(["a", "b"], marked);
    }
}
