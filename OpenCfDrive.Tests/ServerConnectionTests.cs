using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// The connection state copied from Nextcloud's desktop client: offline after
/// a request that cannot reach the server, checked again on use and on its
/// schedule (62 s, then one more interval per failed check, at most eight),
/// online again when a check reaches the server. Time is driven by hand.
/// </summary>
public sealed class ServerConnectionTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly ManualTime _time = new();
    private readonly List<TaskCompletionSource> _checks = [];
    private readonly SemaphoreSlim _checkStarted = new(0);
    private readonly ServerConnection _server;

    public ServerConnectionTests()
    {
        _server = new ServerConnection(_ =>
        {
            var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_checks)
            {
                _checks.Add(check);
            }

            _checkStarted.Release();
            return check.Task;
        }, TimeSpan.FromSeconds(10), time: _time);
    }

    private async Task<TaskCompletionSource> NextCheckAsync()
    {
        Assert.True(await _checkStarted.WaitAsync(Timeout), "No check was started.");
        lock (_checks)
        {
            return _checks[^1];
        }
    }

    private Task<bool> NextChangeAsync()
    {
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<bool> handler = null!;
        handler = online =>
        {
            _server.Changed -= handler;
            changed.TrySetResult(online);
        };
        _server.Changed += handler;
        return changed.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task AFailedRequest_GoesOffline_AndACheckThatAnswers_GoesOnline()
    {
        Assert.True(_server.IsOnline);

        var offline = NextChangeAsync();
        _server.Failed("no answer in time");
        Assert.False(await offline);
        Assert.False(_server.IsOnline);
        Assert.Equal("no answer in time", _server.OfflineReason);

        var online = NextChangeAsync();
        _server.CheckNow();
        (await NextCheckAsync()).SetResult();
        Assert.True(await online);
        Assert.True(_server.IsOnline);
        Assert.Null(_server.OfflineReason);
    }

    [Fact]
    public async Task OnlyOneCheckRuns_AtATime()
    {
        _server.Failed("down");

        _server.CheckNow();
        var first = await NextCheckAsync();
        _server.CheckNow();
        _server.CheckNow();
        Assert.False(await _checkStarted.WaitAsync(TimeSpan.Zero), "A second check started while one was running.");

        // Once it has failed (it schedules the next one), another may start.
        var scheduled = _time.NextSchedule();
        first.SetException(new TimeoutException());
        await scheduled.WaitAsync(Timeout);
        var online = NextChangeAsync();
        _server.CheckNow();
        (await NextCheckAsync()).SetResult();
        Assert.True(await online);
    }

    [Fact]
    public async Task ChecksFollowNextcloudsSchedule()
    {
        _server.Failed("down");
        Assert.Equal<TimeSpan?>(TimeSpan.FromSeconds(62), _time.DueIn);

        for (var failed = 1; failed <= 10; failed++)
        {
            _time.Fire();
            var scheduled = _time.NextSchedule();
            (await NextCheckAsync()).SetException(new TimeoutException());
            await scheduled.WaitAsync(Timeout);
            Assert.Equal<TimeSpan?>(TimeSpan.FromSeconds(62 * Math.Min(failed, 8)), _time.DueIn);
        }

        var online = NextChangeAsync();
        _time.Fire();
        (await NextCheckAsync()).SetResult();
        Assert.True(await online);
        Assert.Null(_time.DueIn);
    }

    [Fact]
    public void Online_NothingIsChecked()
    {
        _server.CheckNow();
        _server.Succeeded();

        Assert.True(_server.IsOnline);
        Assert.Null(_time.DueIn);
        Assert.Equal(0, _checkStarted.CurrentCount);
    }

    [Theory]
    [InlineData("couldn't list files: Propfind \"http://127.0.0.1:5000/\": dial tcp 127.0.0.1:5000: connectex: No connection could be made because the target machine actively refused it.", true)]
    [InlineData("couldn't list files: Get \"https://example.invalid/\": dial tcp: lookup example.invalid: no such host", true)]
    [InlineData("operations/list failed (500): {\"error\":\"context deadline exceeded\"}", true)]
    [InlineData("operations/list failed (500): {\"error\":\"directory not found\"}", false)]
    [InlineData("operations/stat failed (500): {\"error\":\"401 Unauthorized\"}", false)]
    public void TellsAServerThatCannotBeReached_FromOneThatAnswered(string message, bool unreachable)
    {
        Assert.Equal(unreachable, ServerConnection.IsUnreachable(new InvalidOperationException(message)));
    }

    [Fact]
    public void TimeoutsAndNoConnectionToRclone_AreUnreachable()
    {
        Assert.True(ServerConnection.IsUnreachable(new TaskCanceledException()));
        Assert.True(ServerConnection.IsUnreachable(new HttpRequestException("No connection could be made")));
        Assert.False(ServerConnection.IsUnreachable(
            new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound)));
    }

    /// <summary>A request the test answers by hand, as a big folder's listing on a slow server.</summary>
    private sealed class SlowRequest
    {
        public TaskCompletionSource<int> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token { get; private set; }

        public Task<int> Start(CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            return Answer.Task.WaitAsync(cancellationToken);
        }
    }

    // Timer 0 is the connection's own schedule; RunAsync's waits come after.
    private const int CheckAfterTimer = 1;
    private const int LimitTimer = 2;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(50);

    /// <summary>Starts <paramref name="request"/> through RunAsync and returns once it waits for its first answer.</summary>
    private async Task<Task<int>> RunSlowAsync(SlowRequest request)
    {
        var scheduled = _time.NextSchedule();
        var run = _server.RunAsync(request.Start, Limit, "the test's listing");
        await scheduled.WaitAsync(Timeout);
        Assert.Equal<TimeSpan?>(ServerConnection.CheckAfter, _time.DueInFor(CheckAfterTimer));
        return run;
    }

    [Fact]
    public async Task AQuickAnswer_NeedsNoCheck()
    {
        var answer = await _server.RunAsync(_ => Task.FromResult(7), Limit, "the test's listing").WaitAsync(Timeout);

        Assert.Equal(7, answer);
        Assert.Equal(0, _checkStarted.CurrentCount);
        Assert.Null(_time.DueInFor(CheckAfterTimer));
    }

    /// <summary>The service stops while a silent server is being checked: nothing waits for the check.</summary>
    [Fact]
    public async Task Cancelled_WhileTheServerIsChecked_ItEndsAtOnce()
    {
        using var stopping = new CancellationTokenSource();
        var scheduled = _time.NextSchedule();
        var run = _server.RunAsync(new SlowRequest().Start, Limit, "the test's listing", stopping.Token);
        await scheduled.WaitAsync(Timeout);
        _time.Fire(CheckAfterTimer);
        var check = await NextCheckAsync();

        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Timeout));
        check.SetResult();
    }

    [Fact]
    public async Task ASlowAnswer_IsWaitedFor_WhileTheServerAnswersACheck()
    {
        var request = new SlowRequest();
        var run = await RunSlowAsync(request);

        // 10 s without an answer: the server is checked, and answers.
        _time.Fire(CheckAfterTimer);
        var waiting = _time.NextSchedule();
        (await NextCheckAsync()).SetResult();
        await waiting.WaitAsync(Timeout);
        Assert.InRange(_time.DueInFor(LimitTimer)!.Value, Limit - TimeSpan.FromSeconds(5), Limit);

        // The answer comes later: it is the one returned, and the drive never went offline.
        request.Answer.SetResult(42);
        Assert.Equal(42, await run.WaitAsync(Timeout));
        Assert.True(_server.IsOnline);
        Assert.False(request.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ASlowAnswer_WhereTheCheckGetsNone_GoesOffline_AndIsCancelled()
    {
        var request = new SlowRequest();
        var run = await RunSlowAsync(request);
        var offline = NextChangeAsync();

        _time.Fire(CheckAfterTimer);
        (await NextCheckAsync()).SetException(new HttpRequestException("dial tcp 127.0.0.1:5000: i/o timeout"));

        var failure = await Assert.ThrowsAsync<ServerUnreachableException>(() => run.WaitAsync(Timeout));
        Assert.True(ServerConnection.IsUnreachable(failure));
        Assert.False(await offline);
        Assert.Equal("dial tcp 127.0.0.1:5000: i/o timeout", _server.OfflineReason);
        Assert.True(request.Token.IsCancellationRequested);
    }

    /// <summary>What rclone says when a tunnel answers for a server that is down: nothing in it says so.</summary>
    private static HttpRequestException Refused(string error = "read metadata failed: error code: 1033: 530 ") =>
        new($"operations/list failed (500): {{\"error\":\"{error}\"}}", null, System.Net.HttpStatusCode.InternalServerError);

    [Fact]
    public async Task AFailedAnswer_WhereTheCheckFailsToo_GoesOffline()
    {
        var offline = NextChangeAsync();
        var run = _server.RunAsync(_ => Task.FromException<int>(Refused()), Limit, "the test's listing");
        (await NextCheckAsync()).SetException(Refused());

        var failure = await Assert.ThrowsAsync<ServerUnreachableException>(() => run.WaitAsync(Timeout));
        Assert.True(ServerConnection.IsUnreachable(failure));
        Assert.False(await offline);
        Assert.Contains("530", _server.OfflineReason);
    }

    [Fact]
    public async Task AFailedAnswer_WhereTheServerAnswersACheck_IsOfThatRequestAlone()
    {
        var refused = Refused("423 Locked");
        var run = _server.RunAsync(_ => Task.FromException<int>(refused), Limit, "the test's listing");
        (await NextCheckAsync()).SetResult();

        Assert.Same(refused, await Assert.ThrowsAsync<HttpRequestException>(() => run.WaitAsync(Timeout)));
        Assert.True(_server.IsOnline);
    }

    /// <summary>One check for all that fail at once, and one change to tell.</summary>
    [Fact]
    public async Task SeveralThatFailAtOnce_GoOfflineOnce()
    {
        var changes = 0;
        _server.Changed += _ => Interlocked.Increment(ref changes);
        var runs = Enumerable.Range(0, 5)
            .Select(_ => _server.RunAsync(_ => Task.FromException<int>(Refused()), Limit, "the test's listing"))
            .ToList();
        (await NextCheckAsync()).SetException(Refused());

        foreach (var run in runs)
        {
            await Assert.ThrowsAsync<ServerUnreachableException>(() => run.WaitAsync(Timeout));
        }

        Assert.Equal(1, changes);
        Assert.False(await _checkStarted.WaitAsync(TimeSpan.Zero), "The server was checked more than once.");
    }

    /// <summary>
    /// rclone's file server answers 404 for any file it could not open, also
    /// when the server is down: only a check tells which it is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANotFound_IsBelievedOnlyOfAServerThatAnswers(bool answers)
    {
        var missing = new HttpRequestException("Not Found", null, System.Net.HttpStatusCode.NotFound);
        var asked = _server.AskAsync(() => Task.FromException<int>(missing));
        var check = await NextCheckAsync();
        if (answers)
        {
            check.SetResult();
            Assert.Same(missing, await Assert.ThrowsAsync<HttpRequestException>(() => asked.WaitAsync(Timeout)));
        }
        else
        {
            check.SetException(Refused());
            await Assert.ThrowsAsync<ServerUnreachableException>(() => asked.WaitAsync(Timeout));
        }

        Assert.Equal(answers, _server.IsOnline);
    }

    [Fact]
    public async Task ASlowAnswer_PastItsLimit_IsGivenUp_AndTheDriveStaysOnline()
    {
        var request = new SlowRequest();
        var run = await RunSlowAsync(request);

        _time.Fire(CheckAfterTimer);
        var waiting = _time.NextSchedule();
        (await NextCheckAsync()).SetResult();
        await waiting.WaitAsync(Timeout);
        _time.Fire(LimitTimer);

        var failure = await Assert.ThrowsAsync<TooSlowException>(() => run.WaitAsync(Timeout));
        Assert.Equal(Limit, failure.Limit);
        Assert.Equal("no answer within 50 s, though the server answers", failure.Message);
        Assert.False(ServerConnection.IsUnreachable(failure));
        Assert.True(_server.IsOnline);
        Assert.True(request.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task ASlowAnswer_WhileOffline_IsNotWaitedFor()
    {
        var request = new SlowRequest();
        var run = await RunSlowAsync(request);
        _server.Failed("down");

        _time.Fire(CheckAfterTimer);

        await Assert.ThrowsAsync<ServerUnreachableException>(() => run.WaitAsync(Timeout));
        Assert.Equal(0, _checkStarted.CurrentCount);
        Assert.True(request.Token.IsCancellationRequested);
    }

    public void Dispose()
    {
        _server.Dispose();
        _checkStarted.Dispose();
    }
}
