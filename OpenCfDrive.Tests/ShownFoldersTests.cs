using System.Collections.Concurrent;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// When the folders windows show are looked at on the server: as they are
/// opened or refreshed, and every interval while they stay open. Windows and
/// time are the test's; each look ends when the test says so.
/// </summary>
public sealed class ShownFoldersTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const string Root = @"C:\drive";

    private readonly TestWindows _windows = new();
    private readonly BlockingCollection<(string Directory, TaskCompletionSource<bool> Done)> _looks = [];
    private readonly ShownFolders _shown;

    public ShownFoldersTests()
    {
        _shown = new ShownFolders(
            _windows,
            folder => folder == Root ? "" : folder.StartsWith(Root + "\\") ? folder[(Root.Length + 1)..].Replace('\\', '/') : null,
            (directory, token) =>
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() => done.TrySetCanceled(token));
                _looks.Add((directory, done));
                return done.Task;
            },
            Interval,
            time: _windows.Time);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _shown.DisposeAsync();

    private static string At(string directory) => $@"{Root}\{directory.Replace('/', '\\')}";

    private TaskCompletionSource<bool> Look(string directory)
    {
        Assert.True(_looks.TryTake(out var look, Timeout), $"'{directory}' was not looked at.");
        Assert.Equal(directory, look.Directory);
        return look.Done;
    }

    /// <summary>
    /// Nothing is looked at but another folder asked for now: looks are one
    /// at a time, so one asked for before it would have come after it. The
    /// look before it is over then, and timed.
    /// </summary>
    private void OnlyAMarkerIsLookedAt()
    {
        var marker = $"marker{Guid.NewGuid():N}";
        _windows.Open(At(marker));
        var first = Look(marker);
        var last = $"last{Guid.NewGuid():N}";
        _windows.Open(At(last));
        first.SetResult(true);
        Look(last).SetResult(true);
        Assert.Empty(_looks);
        _windows.Close(At(marker));
        _windows.Close(At(last));
    }

    private void Ticks()
    {
        _windows.Time.Pass(Interval);
        _shown.Find();
    }

    [Fact]
    public void AFolderAWindowOpensOn_IsLookedAt()
    {
        _windows.Open(At("a/b"));
        Look("a/b").SetResult(true);
        Assert.True(_shown.Contains("a/b"));
        Assert.True(_shown.Contains("A/B"));
        Assert.False(_shown.Contains("a"));
    }

    [Fact]
    public void AFolderThatIsNotTheDrives_IsNot()
    {
        _windows.Open(@"C:\Windows");
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>A window says twice that it went to a folder, the second time while the first look may be under way.</summary>
    [Fact]
    public void ToldTwice_ItIsLookedAtOnce()
    {
        _windows.Open(At("a"));
        var look = Look("a");
        _windows.Open(At("a"));
        look.SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>
    /// F5 just after a look, as after opening the folder or by the interval:
    /// what was added in between is found at the end of the two seconds, with
    /// one look for however many times it was pressed.
    /// </summary>
    [Fact]
    public void RefreshedJustAfterALook_ItIsLookedAtTwoSecondsAfterThat()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(0.5));
        _windows.Refresh(At("a"));
        Assert.Equal(TimeSpan.FromSeconds(1.5), _windows.Time.DueInFor(1));
        _windows.Time.Pass(TimeSpan.FromSeconds(1));
        _windows.Refresh(At("a"));
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(0.5));
        _windows.Time.Fire(1);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
        Assert.Null(_windows.Time.DueInFor(1));
    }

    [Fact]
    public void RefreshedJustAfterALook_ThenListedByARun_ItNeedsNoLook()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Refresh(At("a"));
        _windows.Time.Pass(ShownFolders.RefreshedAgain);
        _shown.Listed("a", TimeSpan.Zero);
        _windows.Time.Fire(1);
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public void OpenedAgain_ItIsLookedAtAfterTenSeconds_AndRefreshedAfterTwo()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(2));
        _windows.Open(At("a"));
        OnlyAMarkerIsLookedAt();
        _windows.Refresh(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(10));
        _windows.Open(At("a"));
        Look("a").SetResult(true);
    }

    /// <summary>Refreshed while a slow listing is under way: that one may have missed what the user looks for.</summary>
    [Fact]
    public void RefreshedDuringALongLook_ItIsLookedAtAgain()
    {
        _windows.Open(At("a"));
        var look = Look("a");
        _windows.Time.Pass(TimeSpan.FromSeconds(3));
        _windows.Refresh(At("a"));
        look.SetResult(true);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public void ListedByASyncRun_ItIsNotLookedAtAgainAtOnce()
    {
        _shown.Listed("a", TimeSpan.FromSeconds(1));
        _windows.Open(At("a"));
        _shown.Find();
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public async Task OneThatStaysOpen_IsLookedAtEveryInterval_UntilItIsClosed()
    {
        _windows.OpenSilently(At("a"));
        _shown.Find();
        Look("a").SetResult(true);
        Assert.Equal(Interval, _windows.Time.DueIn);

        for (var i = 0; i < 3; i++)
        {
            OnlyAMarkerIsLookedAt();
            _windows.Time.Pass(Interval);
            var scheduled = _windows.Time.NextSchedule();
            _windows.Time.Fire();
            Look("a").SetResult(true);
            await scheduled.WaitAsync(Timeout);
        }

        _windows.Close(At("a"));
        Ticks();
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>Every sync run lists the top folder: it has its turn only when no run comes to it.</summary>
    [Fact]
    public void TheTopFolder_IsLookedAtWhenNoRunListedItForAWhile()
    {
        _windows.Open(Root);
        Look("").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(Interval);
        _shown.Listed("", TimeSpan.Zero);
        _windows.Time.Pass(Interval);
        _shown.Find();
        OnlyAMarkerIsLookedAt();

        Ticks();
        Look("").SetResult(true);
    }

    /// <summary>A server that needs 20 s to list a folder is asked for it every 200 s, not all the time.</summary>
    [Fact]
    public void OneThatTakesLongToList_IsLookedAtForATenthOfTheTime()
    {
        _windows.Open(At("slow"));
        var look = Look("slow");
        _windows.Time.Pass(TimeSpan.FromSeconds(20));
        look.SetResult(true);

        for (var i = 0; i < 5; i++)
        {
            OnlyAMarkerIsLookedAt();
            Ticks(); // up to 170 s after it began
        }

        OnlyAMarkerIsLookedAt();
        Ticks();
        Look("slow").SetResult(true);
    }

    [Fact]
    public void TheFolderAskedForLast_IsFirst_AndOneLeftMeanwhileIsNotLookedAt()
    {
        _windows.Open(At("first"));
        var look = Look("first");
        _windows.Open(At("left"));
        _windows.Open(At("second"));
        _windows.Close(At("left"));
        _windows.Open(At("now"));
        look.SetResult(true);

        Look("now").SetResult(true);
        Look("second").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>A rename or delete made in it is not sent yet: it waits for the run that sends it.</summary>
    [Fact]
    public void OneThatHasToWaitForARun_IsLookedAtAfterIt()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(false);
        OnlyAMarkerIsLookedAt();

        _shown.RunDone();
        Look("a").SetResult(true);
        _shown.RunDone();
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public void ALookThatFails_IsNotRepeatedAtOnce_AndTheOthersGoOn()
    {
        _windows.Open(At("a"));
        Look("a").SetException(new InvalidOperationException("no"));
        _shown.Find();
        OnlyAMarkerIsLookedAt();

        Ticks();
        Look("a").SetResult(true);
    }

    [Fact]
    public void WindowsThatCannotBeAsked_AreAskedAgain()
    {
        _windows.Finding = () => throw new InvalidOperationException("Explorer is gone");
        _shown.Find();
        Assert.Equal(Interval, _windows.Time.DueIn);
    }

    [Fact]
    public async Task Disposed_ItStopsTheLookUnderWay_AndLetsTheWindowsGo()
    {
        _windows.Open(At("a"));
        Look("a");
        _windows.Open(At("b"));

        await _shown.DisposeAsync().AsTask().WaitAsync(Timeout);

        Assert.True(_windows.Disposed);
        Assert.Empty(_looks);
        Assert.Null(_windows.Time.DueIn);
        _windows.Open(At("c"));
        _shown.Find();
        Assert.Empty(_looks);
    }
}
