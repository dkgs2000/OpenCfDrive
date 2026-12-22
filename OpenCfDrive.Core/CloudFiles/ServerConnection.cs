using System.Net.NetworkInformation;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// Whether the server answers, kept the way Nextcloud's desktop client keeps
/// its account state. A request that cannot reach the server puts the drive
/// offline: folders then show what is on this PC at once, and nothing waits
/// for the network (as in Nextcloud and OneDrive). While offline it checks
/// again when Windows reports a network change, when the drive is used, and
/// on Nextcloud's schedule: 62 s after going offline, then 62 s more after
/// each failed check, at most 8 × 62 s. A check that reaches the server puts
/// the drive back online.
///
/// A request that is only slow, such as the listing of a big folder, is not
/// taken for a server that is gone (<see cref="RunAsync{T}"/>): like
/// Nextcloud's ConnectionValidator, a small check of its own tells. It tells
/// too of a request that failed without saying whether the server is there
/// (<see cref="WhyFailedAsync"/>).
/// </summary>
public sealed class ServerConnection : IDisposable
{
    /// <summary>Nextcloud's ConnectionValidator::DefaultCallingIntervalMsec.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(62);

    /// <summary>
    /// How long a request goes without an answer before the server is
    /// checked (<see cref="RunAsync{T}"/>).
    /// </summary>
    public static readonly TimeSpan CheckAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long a check may take before the server counts as unreachable.</summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Nextcloud's cap: DefaultCallingIntervalMaxMsec is 8 intervals.</summary>
    private const int MaxIntervals = 8;

    private readonly Func<CancellationToken, Task> _check;
    private readonly TimeSpan _checkTimeout;
    private readonly Action<string>? _log;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private bool _online = true;
    private bool _checking;
    private bool _disposed;
    private int _failedChecks;
    private string? _offlineReason;

    /// <summary>The check that a slow or failed request started while online, shared by all that wait on it.</summary>
    private Task<string?>? _onlineCheck;

    /// <param name="check">A small request to the server; throws when it cannot be reached.</param>
    /// <param name="checkTimeout">How long a check may take before it counts as unreachable.</param>
    public ServerConnection(
        Func<CancellationToken, Task> check,
        TimeSpan checkTimeout,
        Action<string>? log = null,
        TimeProvider? time = null)
    {
        _check = check;
        _checkTimeout = checkTimeout;
        _log = log;
        _time = time ?? TimeProvider.System;
        _timer = _time.CreateTimer(_ => CheckNow(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    public bool IsOnline
    {
        get
        {
            lock (_gate)
            {
                return _online;
            }
        }
    }

    /// <summary>Why the server could not be reached, while offline.</summary>
    public string? OfflineReason
    {
        get
        {
            lock (_gate)
            {
                return _online ? null : _offlineReason;
            }
        }
    }

    /// <summary>Raised with true when the server answers again, false when it stops answering.</summary>
    public event Action<bool>? Changed;

    /// <summary>A request reached the server.</summary>
    public void Succeeded()
    {
        lock (_gate)
        {
            if (_online || _disposed)
            {
                return;
            }

            _online = true;
            _failedChecks = 0;
            _offlineReason = null;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        _log?.Invoke("The server answers again; working online.");
        Changed?.Invoke(true);
    }

    /// <summary>A request could not reach the server (see <see cref="IsUnreachable"/>).</summary>
    public void Failed(string reason)
    {
        lock (_gate)
        {
            if (!_online || _disposed)
            {
                return;
            }

            _online = false;
            _failedChecks = 0;
            _offlineReason = reason;
            _timer.Change(CheckInterval, Timeout.InfiniteTimeSpan);
        }

        _log?.Invoke($"The server cannot be reached ({reason}); working offline until it answers.");
        Changed?.Invoke(false);
    }

    /// <summary>While offline, checks the server now, unless a check is already running.</summary>
    public void CheckNow()
    {
        lock (_gate)
        {
            if (_online || _checking || _disposed)
            {
                return;
            }

            _checking = true;
        }

        _ = RunCheckAsync();
    }

    private async Task RunCheckAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(_checkTimeout);
            await _check(timeout.Token).ConfigureAwait(false);
            lock (_gate)
            {
                _checking = false;
            }

            Succeeded();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _checking = false;
                if (_online || _disposed)
                {
                    return;
                }

                _failedChecks++;
                _timer.Change(NextCheckAfter(_failedChecks), Timeout.InfiniteTimeSpan);
            }

            _log?.Invoke($"The server still cannot be reached: {Describe(ex)}");
        }
    }

    /// <summary>
    /// Runs a request that may take long, such as a big folder's listing,
    /// without taking a slow server for one that is gone. Once the request
    /// has gone <see cref="CheckAfter"/> without an answer, the server is
    /// checked. No answer to the check: the drive goes offline and the
    /// request is cancelled (<see cref="ServerUnreachableException"/>). An
    /// answer: the request is waited for, up to <paramref name="limit"/> from
    /// its start (<see cref="TooSlowException"/> past it, and the drive stays
    /// online). A request that fails is told as <see cref="WhyFailedAsync"/> says.
    /// </summary>
    /// <param name="what">What the request is, for the log.</param>
    public async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> request,
        TimeSpan limit,
        string what,
        CancellationToken cancellationToken = default)
    {
        var started = _time.GetTimestamp();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = request(cancel.Token);
        try
        {
            if (!await AnswersWithinAsync(running, CheckAfter, cancellationToken).ConfigureAwait(false))
            {
                if (await CheckWhileOnlineAsync().WaitAsync(cancellationToken).ConfigureAwait(false) is { } reason)
                {
                    throw new ServerUnreachableException(reason);
                }

                _log?.Invoke($"No answer yet to {what} after {Describe(CheckAfter)}, but the server answers: it is waited for, up to {Describe(limit)}.");
                var left = limit - _time.GetElapsedTime(started);
                if (left <= TimeSpan.Zero || !await AnswersWithinAsync(running, left, cancellationToken).ConfigureAwait(false))
                {
                    throw new TooSlowException(limit);
                }
            }

            return await AskAsync(() => running, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!running.IsCompleted)
            {
                cancel.Cancel();
                // How it ends is of no interest now.
                _ = running.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// Runs something that asks the server; if that fails, it fails for the
    /// reason <see cref="WhyFailedAsync"/> finds.
    /// </summary>
    public async Task<T> AskAsync<T>(Func<Task<T>> request, CancellationToken cancellationToken = default)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (Exception ex) when (LeavesOpen(ex))
        {
            if (await WhyFailedAsync(ex, cancellationToken).ConfigureAwait(false) is ServerUnreachableException gone)
            {
                throw gone;
            }

            throw;
        }
    }

    /// <summary>
    /// Why a request failed. A server that is down is not always silent: a
    /// tunnel or a proxy in front of it answers in its place (Cloudflare: 530,
    /// "error code: 1033"; others: 502), and rclone passes that on as it does
    /// any answer it cannot use. Taken for a failure of what was asked for,
    /// every folder and file is a problem of its own while the server is down.
    /// So the server is checked then, as it is for a slow request. The check
    /// fails too: the drive goes offline, and that is why
    /// (<see cref="ServerUnreachableException"/>). The server answers it: the
    /// failure is of that one request, and stands. (Nextcloud's client means
    /// to do the same: see the 503 in its classifyError.)
    /// </summary>
    public async Task<Exception> WhyFailedAsync(Exception failure, CancellationToken cancellationToken = default) =>
        LeavesOpen(failure) &&
        await CheckWhileOnlineAsync().WaitAsync(cancellationToken).ConfigureAwait(false) is { } reason
            ? new ServerUnreachableException(reason, failure)
            : failure;

    /// <summary>
    /// Whether a failure leaves open if the server is there: rclone answered
    /// that it could not do it, or its answer broke off. A 404 does too:
    /// rclone's file server gives it for any file it could not open, whatever
    /// the reason. Not one that says so itself (<see cref="IsUnreachable"/>),
    /// or a failure of this PC.
    /// </summary>
    private static bool LeavesOpen(Exception ex) =>
        !IsUnreachable(ex) &&
        ex is RcloneFailedException or HttpIOException or HttpRequestException;

    /// <summary>Whether <paramref name="task"/> ends within <paramref name="wait"/>; throws if the caller cancels.</summary>
    private async Task<bool> AnswersWithinAsync(Task task, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var waited = Task.Delay(wait, _time, stop.Token);
        var first = await Task.WhenAny(task, waited).ConfigureAwait(false);
        stop.Cancel();
        cancellationToken.ThrowIfCancellationRequested();
        return first == task;
    }

    /// <summary>
    /// Checks the server while online, for a request that is slow or failed: one check
    /// at a time, shared by all that ask meanwhile. No answer puts the drive
    /// offline. Returns why it could not be reached, or null when it answered.
    /// </summary>
    private Task<string?> CheckWhileOnlineAsync()
    {
        lock (_gate)
        {
            if (!_online || _disposed)
            {
                return Task.FromResult<string?>(_offlineReason ?? "offline");
            }

            // Run apart, so it never ends inside this lock and clears the
            // field before it is set.
            return _onlineCheck ??= Task.Run(RunOnlineCheckAsync);
        }
    }

    private async Task<string?> RunOnlineCheckAsync()
    {
        string? reason = null;
        using (var timeout = new CancellationTokenSource(_checkTimeout))
        {
            try
            {
                await _check(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                reason = timeout.IsCancellationRequested ? $"no answer within {Describe(_checkTimeout)}" : Describe(ex);
            }
        }

        lock (_gate)
        {
            _onlineCheck = null;
        }

        if (reason is not null)
        {
            Failed(reason);
        }

        return reason;
    }

    /// <summary>"10 s", "5 min".</summary>
    private static string Describe(TimeSpan time) =>
        time >= TimeSpan.FromMinutes(1) && time.Seconds == 0 ? $"{time.TotalMinutes:0} min" : $"{time.TotalSeconds:0} s";

    /// <summary>Nextcloud's backoff: one interval per failed check, at least one, at most eight.</summary>
    public static TimeSpan NextCheckAfter(int failedChecks) =>
        CheckInterval * Math.Clamp(failedChecks, 1, MaxIntervals);

    /// <summary>
    /// Whether a failed request means the server cannot be reached, as opposed
    /// to an answer it gave (a missing file, a refused login): no answer in
    /// time, no connection to rclone, or rclone's own report of a network
    /// failure on its way to the server.
    /// </summary>
    public static bool IsUnreachable(Exception ex) => ex switch
    {
        ServerUnreachableException => true,
        TooSlowException => false,
        TimeoutException or OperationCanceledException => true,
        System.Net.Http.HttpRequestException { StatusCode: null } => true,
        _ when ex.InnerException is { } inner && IsUnreachable(inner) => true,
        _ => NetworkFailures.Any(text => ex.Message.Contains(text, StringComparison.OrdinalIgnoreCase)),
    };

    /// <summary>How Go's network stack, under rclone, words a server it cannot reach.</summary>
    private static readonly string[] NetworkFailures =
    [
        "dial tcp", "no such host", "i/o timeout", "deadline exceeded", "network is unreachable",
        "connection refused", "connection reset", "TLS handshake timeout", "No connection could be made",
    ];

    private static string Describe(Exception ex) =>
        ex is OperationCanceledException ? "no answer in time" : ex.Message;

    private void OnNetworkChanged(object? sender, EventArgs e) => CheckNow();

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _timer.Dispose();
    }
}

/// <summary>A request that got no answer, or failed, and so did a check of the server: it cannot be reached.</summary>
/// <param name="reason">What the check met.</param>
/// <param name="failure">The request's own failure, if it had one.</param>
public sealed class ServerUnreachableException(string reason, Exception? failure = null) : Exception(reason, failure);

/// <summary>
/// A request that got no answer within its limit, though the server answers a
/// check: it is slow, not gone, and the drive stays online.
/// </summary>
public sealed class TooSlowException(TimeSpan limit)
    : Exception($"no answer within {(limit >= TimeSpan.FromMinutes(1) ? $"{limit.TotalMinutes:0.#} min" : $"{limit.TotalSeconds:0} s")}, though the server answers")
{
    public TimeSpan Limit => limit;
}
