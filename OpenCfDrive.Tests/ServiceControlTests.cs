using System.Threading.Channels;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Tests;

/// <summary>
/// The pipe between the app and the running service: status comes back
/// whole, a stop request reaches the service, a sync request is answered
/// when its run has finished, a watching app is told each change, and
/// nothing answering means "not running" rather than a hang.
/// </summary>
public sealed class ServiceControlTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static ServiceStatus SampleStatus(string syncRoot) => new(
        ProcessId: 4242,
        StartedAt: new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero),
        Version: "1.2.3",
        SyncRoot: syncRoot,
        Remote: "box:",
        RcUrl: "http://127.0.0.1:5572",
        State: ServiceState.Syncing,
        Detail: "Connected.",
        Registered: true,
        Connected: true,
        ItemsTracked: 17,
        BytesDownloaded: 1234,
        LogPath: @"C:\logs\OpenCfDrive.log",
        RecentActivity: [new ActivityEntry(new DateTimeOffset(2026, 11, 2, 10, 1, 0, TimeSpan.Zero), "Information", "Uploaded 'a.txt'")],
        Activity: new SyncActivity(Sending: 2, Downloading: 1, Failing: 1, Conflicts: 1),
        Revision: 7,
        FoldersKeptCurrent: 40,
        FoldersDueSoon: 3,
        NotSynced: [new NotSyncedItem("Documents/report.docx", "Upload failed. The server answered 507 Insufficient Storage.",
            new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 2, 10, 5, 0, TimeSpan.Zero))],
        Conflicts: [new ConflictItem("Documents/plan (conflicted copy 2026-11-02 095900).docx")]);

    private static ServicePulse Pulse(long revision, SyncActivity? activity = null) =>
        new(4242, revision, ServiceState.Syncing, "Connected.", activity ?? SyncActivity.None, ProblemsReported: 0);

    private static string UniqueRoot() => Path.Combine(Path.GetTempPath(), "opencfdrive-control", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task GetTransfers_ReturnsTheFiles()
    {
        var root = UniqueRoot();
        var now = DateTimeOffset.UtcNow;
        var expected = new TransferList(
            [new Transfer(3, TransferKind.Upload, "Photos/a.jpg", 100, TransferState.Active, now, 40, 10)],
            [new Transfer(2, TransferKind.Download, "b.txt", 5, TransferState.Failed, now, Problem: "why"), new Transfer(1, TransferKind.Upload, "c.txt", 5, TransferState.Done, now, 5)]);
        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { }, transfers: _ => Task.FromResult(expected));
        server.Start();

        var list = await ServiceControl.GetTransfersAsync(root, Timeout);

        Assert.NotNull(list);
        Assert.Equal(expected.Active, list.Active);
        Assert.Equal(expected.Recent, list.Recent);
    }

    /// <summary>A service older than the app does not know the request.</summary>
    [Fact]
    public async Task GetTransfers_OfAServiceTooOld_IsNull()
    {
        var root = UniqueRoot();
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => { });
        server.Start();

        Assert.Null(await ServiceControl.GetTransfersAsync(root, Timeout));
    }

    [Fact]
    public async Task GetStatus_ReturnsWhatTheServiceReports()
    {
        var root = UniqueRoot();
        var expected = SampleStatus(root);
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => expected, () => { });
        server.Start();

        var status = await ServiceControl.GetStatusAsync(root, Timeout);

        Assert.NotNull(status);
        Assert.Equal(
            expected with { RecentActivity = [], NotSynced = null, Conflicts = null },
            status with { RecentActivity = [], NotSynced = null, Conflicts = null });
        Assert.Equal(expected.RecentActivity, status.RecentActivity);
        Assert.Equal(expected.NotSynced, status.NotSynced);
        Assert.Equal(expected.Conflicts, status.Conflicts);
    }

    [Fact]
    public async Task Stop_ReachesTheService()
    {
        var root = UniqueRoot();
        var stopped = new TaskCompletionSource();
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => stopped.TrySetResult());
        server.Start();

        Assert.True(await ServiceControl.RequestStopAsync(root, Timeout));
        await stopped.Task.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(ServiceControl.CheckRequest, "check")]
    [InlineData(ServiceControl.SyncRequest, "now")]
    [InlineData(ServiceControl.ScheduledSyncRequest, "scheduled")]
    public async Task ASyncRequest_RunsItsKindOfSyncRun_AndIsAnsweredWhenThatHasFinished(string request, string expected)
    {
        var root = UniqueRoot();
        var ran = new List<string>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Run(string kind)
        {
            ran.Add(kind);
            started.TrySetResult();
            return finish.Task;
        }

        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { },
            checkNow: _ => Run("check"),
            syncNow: _ => Run("now"),
            scheduledSync: () => Run("scheduled"));
        server.Start();

        var answer = ServiceControl.SendAsync(ServiceControl.PipeName(root), request, Timeout, CancellationToken.None);
        await started.Task.WaitAsync(Timeout);
        Assert.False(answer.IsCompleted);
        finish.SetResult();

        Assert.Equal("""{"synced":true}""", await answer.WaitAsync(Timeout));
        Assert.Equal([expected], ran);
    }

    [Fact]
    public async Task ManyRequests_AreAllAnswered()
    {
        // The service and its clients are one process only here, and each client
        // that waits to connect holds a thread: the service needs one as well.
        ThreadPool.GetMinThreads(out var threads, out var ports);
        ThreadPool.SetMinThreads(Math.Max(threads, 32), ports);

        var root = UniqueRoot();
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => { });
        server.Start();

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ServiceControl.GetStatusAsync(root, Timeout)));

        Assert.All(answers, Assert.NotNull);
    }

    [Fact]
    public async Task WithoutAService_ThereIsNoStatus()
    {
        var root = UniqueRoot();

        Assert.False(ServiceControl.IsRunning(root));
        Assert.Null(await ServiceControl.GetStatusAsync(root, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task RequestCheck_IsAnsweredOnceItHasFinished()
    {
        var root = UniqueRoot();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { },
            checkNow: _ =>
            {
                started.TrySetResult();
                return finish.Task;
            });
        server.Start();

        var synced = ServiceControl.RequestCheckAsync(root);
        await started.Task.WaitAsync(Timeout);
        Assert.False(synced.IsCompleted);

        finish.SetResult();
        Assert.True(await synced.WaitAsync(Timeout));
    }

    /// <summary>Whoever asked for it cancels it by leaving; the service goes on, and takes the next one.</summary>
    [Fact]
    public async Task ACancelledCheck_IsCancelledInTheService()
    {
        var root = UniqueRoot();
        var checks = System.Threading.Channels.Channel.CreateUnbounded<CancellationToken>();
        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { },
            checkNow: cancellationToken =>
            {
                checks.Writer.TryWrite(cancellationToken);
                return Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            });
        server.Start();
        for (var time = 0; time < 2; time++)
        {
            using var cancel = new CancellationTokenSource();
            var check = ServiceControl.RequestCheckAsync(root, cancel.Token);
            var inTheService = await checks.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var told = inTheService.Register(cancelled.SetResult);
            Assert.False(inTheService.IsCancellationRequested);

            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(Timeout));
            await cancelled.Task.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task RequestCheck_OfOneThatFails_ReturnsFalse()
    {
        var root = UniqueRoot();
        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { },
            checkNow: _ => Task.FromException(new IOException("The run failed.")));
        server.Start();

        Assert.False(await ServiceControl.RequestCheckAsync(root).WaitAsync(Timeout));
    }

    [Fact]
    public async Task RequestCheck_ReturnsFalse_WhenTheServiceStopsMeanwhile()
    {
        var root = UniqueRoot();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { },
            checkNow: _ =>
            {
                started.TrySetResult();
                return never.Task;
            });
        server.Start();
        var synced = ServiceControl.RequestCheckAsync(root);
        await started.Task.WaitAsync(Timeout);

        await server.DisposeAsync();

        Assert.False(await synced.WaitAsync(Timeout));
    }

    [Fact]
    public async Task RequestCheck_OfAServiceThatDoesNotKnowIt_ReturnsFalse()
    {
        var root = UniqueRoot();
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => { });
        server.Start();

        Assert.False(await ServiceControl.RequestCheckAsync(root).WaitAsync(Timeout));
    }

    [Fact]
    public async Task ARequestWhoseAnswerMayTakeLong_StillLearnsSoonThatNoServiceIsThere()
    {
        var answer = ServiceControl.SendAsync(
            ServiceControl.PipeName(UniqueRoot()), ServiceControl.CheckRequest, System.Threading.Timeout.InfiniteTimeSpan, CancellationToken.None,
            connectTimeout: TimeSpan.FromMilliseconds(300));

        Assert.Null(await answer.WaitAsync(Timeout));
    }

    [Fact]
    public void IsRunning_FollowsWhoOwnsTheMutex()
    {
        var root = UniqueRoot();
        using var mutex = new Mutex(initiallyOwned: false, ServiceControl.InstanceMutexName(root));

        // It exists but nobody owns it: the app's own look must not count.
        Assert.False(ServiceControl.IsRunning(root));

        var owned = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            mutex.WaitOne();
            owned.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        owner.Start();
        owned.Wait();
        try
        {
            Assert.True(ServiceControl.IsRunning(root));
        }
        finally
        {
            release.Set();
            owner.Join();
        }

        Assert.False(ServiceControl.IsRunning(root));
    }

    [Fact]
    public async Task Watch_GetsAPulseAtOnce_ThenOneAtEachChange()
    {
        var root = UniqueRoot();
        var current = Pulse(1);
        await using var server = new ServiceControlServer(
            ServiceControl.PipeName(root), () => SampleStatus(root), () => { }, pulse: () => Volatile.Read(ref current));
        server.Start();

        var received = Channel.CreateUnbounded<ServicePulse>();
        using var leave = new CancellationTokenSource();
        var watching = ServiceControl.WatchAsync(root, pulse => received.Writer.TryWrite(pulse), Timeout, leave.Token);

        Assert.Equal(Pulse(1), await received.Reader.ReadAsync().AsTask().WaitAsync(Timeout));

        Volatile.Write(ref current, Pulse(2, new SyncActivity(Sending: 3)));
        server.NotifyChanged();
        Assert.Equal(Pulse(2, new SyncActivity(Sending: 3)), await received.Reader.ReadAsync().AsTask().WaitAsync(Timeout));

        // The app leaving ends the watch on its side; it heard the service.
        leave.Cancel();
        Assert.True(await watching.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Watch_Ends_WhenTheServiceStops()
    {
        var root = UniqueRoot();
        var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => { }, pulse: () => Pulse(1));
        server.Start();
        var heard = new TaskCompletionSource();
        var watching = ServiceControl.WatchAsync(root, _ => heard.TrySetResult(), Timeout);
        await heard.Task.WaitAsync(Timeout);

        await server.DisposeAsync();

        Assert.True(await watching.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Watch_OfAServiceThatDoesNotKnowIt_EndsAtOnce()
    {
        var root = UniqueRoot();
        await using var server = new ServiceControlServer(ServiceControl.PipeName(root), () => SampleStatus(root), () => { });
        server.Start();

        Assert.False(await ServiceControl.WatchAsync(root, _ => Assert.Fail("An error is no pulse."), Timeout).WaitAsync(Timeout));
    }

    [Fact]
    public async Task Watch_WithoutAService_ReturnsAtOnce()
    {
        Assert.False(await ServiceControl.WatchAsync(UniqueRoot(), _ => { }, TimeSpan.FromMilliseconds(300)).WaitAsync(Timeout));
    }
}
