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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private const string Root = @"C:\drive";

    private readonly TestWindows _windows = new();
    private readonly BlockingCollection<(string Directory, TaskCompletionSource<bool> Done)> _looks = [];
    private readonly ShownFolders _shown;

    public ShownFoldersTests()
    {
        _shown = new ShownFolders(
            _windows,
            folder => folder == At("unreadable") ? throw new InvalidOperationException("the store is locked") :
                folder == Root ? "" : folder.StartsWith(Root + "\\") ? folder[(Root.Length + 1)..].Replace('\\', '/') : null,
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

    [Fact]
    public void AFolderAProgramReads_IsLookedAt_ThoughNoWindowShowsIt()
    {
        _shown.Read(At("a"));
        Look("a").SetResult(true);
        _shown.Read(@"C:\Windows");
        _shown.Read(At("unreadable"));
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>
    /// What a look finds has Explorer read the folder again, and a program may
    /// read it all the time: that is no look each time.
    /// </summary>
    [Fact]
    public void AFolderReadAgain_IsLookedAtAfterTenSeconds()
    {
        _shown.Read(At("a"));
        var look = Look("a");
        _shown.Read(At("a"));
        look.SetResult(true);
        _shown.Read(At("a"));
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(10));
        _shown.Read(At("a"));
        Look("a").SetResult(true);
        Ticks();
        OnlyAMarkerIsLookedAt(); // read, not shown: no look every interval
    }

    /// <summary>
    /// The look lists the folder a moment after the read (another was being
    /// listed). A program that reads it all the time is told of again once a
    /// next look may be, not just before, when it would be for nothing.
    /// </summary>
    [Fact]
    public void AFolderReadAllTheTime_IsLookedAtEachTimeTheReadIsTold()
    {
        var late = TimeSpan.FromSeconds(1.5);
        _shown.Read(At("a"));
        var look = Look("a");
        _windows.Time.Pass(late);
        _shown.Listed("a", TimeSpan.Zero);
        look.SetResult(true);

        _windows.Time.Pass(FolderReads.AfterARead - late);
        _shown.Read(At("a"));
        Look("a").SetResult(true);
    }

    /// <summary>A program that goes through the drive reads many folders; the one a window opens on does not wait for them.</summary>
    [Fact]
    public void AFolderAWindowOpensOn_IsLookedAtBeforeThoseThatWereRead()
    {
        _shown.Read(At("under way"));
        var underWay = Look("under way");
        _shown.Read(At("a"));
        _windows.Open(At("window"));
        _shown.Read(At("window")); // by the window itself
        _shown.Read(At("b"));
        underWay.SetResult(true);
        Look("window").SetResult(true);
        Look("b").SetResult(true);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public void AFolderReadAndShown_WhoseWindowIsClosed_IsStillLookedAt()
    {
        _shown.Read(At("under way"));
        var underWay = Look("under way");
        _windows.Open(At("a"));
        _shown.Read(At("a"));
        _windows.Close(At("a"));
        underWay.SetResult(true);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>Offline, what programs read is not kept for later, as what windows show is: they have read it.</summary>
    [Fact]
    public void AFolderReadThatHasToWaitForARun_IsLeftToTheRuns()
    {
        _shown.Read(At("read"));
        Look("read").SetResult(false);
        _windows.Open(At("shown"));
        Look("shown").SetResult(false);
        OnlyAMarkerIsLookedAt();
        _shown.RunDone();
        Look("shown").SetResult(true);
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

    /// <summary>
    /// The uploads to it are over: looked at now, not at its next turn, also
    /// where the last look is under way still, which may have been too early.
    /// </summary>
    [Fact]
    public void OnceTheUploadsToItAreOver_ItIsLookedAt()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(2));
        _shown.UploadsOver(At("a"));
        var look = Look("a");
        _windows.Time.Pass(TimeSpan.FromSeconds(2));
        _shown.UploadsOver(At("a"));
        look.SetResult(true);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>A program that saves one file after the other: one look for those of two seconds.</summary>
    [Fact]
    public void UploadsOverJustAfterALook_ItIsLookedAtTwoSecondsAfterThat()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(0.5));
        _shown.UploadsOver(At("a"));
        _windows.Time.Pass(TimeSpan.FromSeconds(0.5));
        _shown.UploadsOver(At("a"));
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(1));
        _windows.Time.Fire(1);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
    }

    [Fact]
    public void UploadsOver_WhereNoWindowShowsIt_ItIsNotLookedAt()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        _windows.Close(At("a"));
        _windows.Time.Pass(Interval);
        _shown.UploadsOver(At("a"));
        _shown.UploadsOver(At("b"));

        // Nor does one that cannot be looked up stop the uploads.
        _windows.OpenSilently(At("unreadable"));
        _shown.UploadsOver(At("unreadable"));
        _windows.Close(At("unreadable"));
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>
    /// A listing that took 20 s may have been slow only because of the upload:
    /// it is looked at once that is over. A server that is always that slow is
    /// not asked after every file saved there: the next has its turn after 200 s.
    /// </summary>
    [Fact]
    public void UploadsOver_WhereAListingTakesLong_ItIsLookedAtOnce_ThenWaitsForItsTurn()
    {
        _windows.Open(At("slow"));
        SlowLook();
        _windows.Time.Pass(TimeSpan.FromSeconds(10));
        _shown.UploadsOver(At("slow"));
        SlowLook();

        _windows.Time.Pass(TimeSpan.FromSeconds(100));
        _shown.UploadsOver(At("slow"));
        OnlyAMarkerIsLookedAt();

        _windows.Time.Pass(TimeSpan.FromSeconds(80));
        _shown.Find();
        SlowLook();
        _shown.UploadsOver(At("slow"));
        SlowLook();

        void SlowLook()
        {
            var look = Look("slow");
            _windows.Time.Pass(TimeSpan.FromSeconds(20));
            look.SetResult(true);
            OnlyAMarkerIsLookedAt();
        }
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

    /// <summary>
    /// What it waits for may be over long before the run is, which a large
    /// upload can keep busy for hours (the server was gone for a moment): F5
    /// and the interval have it looked at again, no more often than otherwise.
    /// </summary>
    [Fact]
    public void RefreshedWhileItWaitsForARun_ItIsLookedAtAgain()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(false);
        OnlyAMarkerIsLookedAt();

        _windows.Open(At("a"));
        _windows.Refresh(At("a"));
        OnlyAMarkerIsLookedAt();
        _windows.Time.Pass(ShownFolders.RefreshedAgain);
        _windows.Time.Fire(1);
        Look("a").SetResult(false);
        OnlyAMarkerIsLookedAt();

        Ticks();
        Look("a").SetResult(true);
        _shown.RunDone();
        OnlyAMarkerIsLookedAt();
    }

    /// <summary>
    /// A look waits for another listing, or for a run that deletes a folder of
    /// many files, before its own listing begins. That the server took long
    /// is told by that one alone.
    /// </summary>
    [Fact]
    public void TheTimeALookWaitsForItsTurn_IsNotTheServers()
    {
        _windows.Open(At("a"));
        var look = Look("a");
        _windows.Time.Pass(TimeSpan.FromMinutes(5));
        _shown.Listed("a", TimeSpan.FromSeconds(0.2));
        look.SetResult(true);
        OnlyAMarkerIsLookedAt();

        Ticks();
        Look("a").SetResult(true);
    }

    /// <summary>However long a look took (the PC may have slept meanwhile), the folder has its turn again.</summary>
    [Fact]
    public void AfterALookOfHours_TheFolderIsLookedAtWithinHalfAnHour()
    {
        _windows.Open(At("a"));
        var look = Look("a");
        _windows.Time.Pass(TimeSpan.FromHours(8));
        look.SetResult(true);
        OnlyAMarkerIsLookedAt();

        Assert.Equal(TimeSpan.FromMinutes(30), ShownFolders.LongestApart);
        _shown.Listed("a", TimeSpan.FromHours(8));
        _windows.Time.Pass(-TimeSpan.FromHours(8) + ShownFolders.LongestApart - Interval);
        _shown.Find();
        OnlyAMarkerIsLookedAt();
        Ticks();
        Look("a").SetResult(true);
    }

    /// <summary>A window that hangs keeps Explorer from answering: the folders known keep their turn.</summary>
    [Fact]
    public async Task WhileExplorerHangs_TheFoldersKnownAreLookedAt()
    {
        _windows.Open(At("a"));
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();

        using var hanging = new ManualResetEventSlim();
        _windows.Finding = hanging.Wait;
        _windows.Time.Pass(Interval);
        var find = Task.Run(_shown.Find);
        Look("a").SetResult(true);
        OnlyAMarkerIsLookedAt();
        Assert.Equal(Interval, _windows.Time.DueIn);

        // Not asked a second time meanwhile.
        _windows.Time.Pass(Interval);
        await Task.Run(_shown.Find).WaitAsync(Timeout);
        Look("a").SetResult(true);
        Assert.False(find.IsCompleted);
        hanging.Set();
        await find.WaitAsync(Timeout);
    }

    /// <summary>On the real clock, whose timers can be waited for.</summary>
    [Fact]
    public async Task WhileExplorerHangs_ItCanBeStopped()
    {
        var windows = new TestWindows();
        using var hanging = new ManualResetEventSlim();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = new ShownFolders(windows, _ => null, (_, _) => Task.FromResult(true), TimeSpan.FromMilliseconds(20));
        shown.Find();
        windows.Finding = () =>
        {
            asked.TrySetResult();
            hanging.Wait();
        };
        await asked.Task.WaitAsync(Timeout);

        await shown.DisposeAsync().AsTask().WaitAsync(Timeout);

        Assert.True(windows.Disposed);
        hanging.Set();
    }

    /// <summary>Told on a thread of its own, where what is thrown would end the service.</summary>
    [Fact]
    public void AFolderThatCannotBeLookedUp_IsLeftOut()
    {
        _windows.Open(At("unreadable"));
        _windows.Close(At("unreadable"));
        _windows.Open(At("a"));
        Look("a").SetResult(true);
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
