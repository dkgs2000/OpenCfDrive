using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.App;

/// <summary>What a drive needs of the app (<see cref="TrayApp"/>), all on the UI thread.</summary>
internal interface IDriveHost
{
    /// <summary>The app's window is open: rclone is asked more often.</summary>
    bool WindowOpen { get; }

    /// <summary>What is known of the drive changed.</summary>
    /// <param name="pulse">Only its state and activity, as a watched service tells them: this may come often.</param>
    void DriveChanged(Drive drive, bool pulse);

    /// <summary>A start, stop or save began, with what it is called, or ended (null).</summary>
    void DriveBusy(Drive drive, string? what);

    /// <summary>Tells the user of trouble, in a notification that leads to the drive's status.</summary>
    void Warn(Drive drive, string title, string text);

    /// <summary>Tells the user why something they asked for did not work.</summary>
    void ShowProblem(string problem);

    /// <summary>Keeps what went wrong in the app's log.</summary>
    void Log(string message);

    /// <summary>Opens a web page, or a file or folder, as Explorer would.</summary>
    void Open(string target);
}

/// <summary>
/// One drive as the app runs it: what is known of it, its start, stop and
/// "Sync now", its start again after a crash, and the user told of each
/// failure. What is shown of it is the app's (<see cref="IDriveHost"/>).
/// </summary>
internal sealed class Drive : IDisposable
{
    /// <summary>
    /// How long an offline drive is given to say that the server answers
    /// again, after a "Sync now" had it try: a little more than the service
    /// gives the server's check (a request for one name).
    /// </summary>
    private static readonly TimeSpan BackOnlineWait = ServerConnection.CheckTimeout + TimeSpan.FromSeconds(2);

    private readonly IDriveHost _host;
    private readonly SynchronizationContext _ui;
    private readonly DriveMonitor _monitor = new();
    private readonly ProblemNotifier _problems = new();
    private readonly ServiceRestarts _restarts = new();
    private readonly ServiceWatch _service = new();
    private readonly CancellationTokenSource _closing = new();
    private int _serviceLookedAt;
    private string? _stateTold;
    private bool _watching;
    private int _actions;
    private bool _closed;

    public Drive(IDriveHost host, SynchronizationContext ui)
    {
        _host = host;
        _ui = ui;
        _monitor.Updated += OnUpdated;
        _monitor.Pulsed += _ => _host.DriveChanged(this, pulse: true);
        _service.Ended += exitCode => _ui.Post(async _ => await OnServiceEndedAsync(exitCode), null);
    }

    /// <summary>What was read last, or null before the first read.</summary>
    public DriveSnapshot? Latest => _monitor.Latest;

    /// <summary>A start, stop or save is under way.</summary>
    public bool Busy { get; private set; }

    /// <summary>A "Sync now" is under way: the service is looking at the server.</summary>
    public bool Checking { get; private set; }

    /// <summary>Lets go of the service, which goes on syncing.</summary>
    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _closing.Cancel();
        _service.Dispose();
    }

    // --- what is known of it ---------------------------------------------------

    /// <param name="probeRclone">Asks rclone too, however lately it answered.</param>
    public async Task RefreshAsync(bool probeRclone = false)
    {
        try
        {
            await _monitor.RefreshAsync(
                rcloneMaxAge: probeRclone ? TimeSpan.Zero : _host.WindowOpen ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(1),
                remoteMaxAge: probeRclone ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Refresh failed: {ex}");
        }
    }

    /// <summary>The files on their way and the last that ended; null when the service does not say.</summary>
    public async Task<TransferList?> TransfersAsync() => Latest is { Running: true } latest
        ? await ServiceControl.GetTransfersAsync(latest.Settings.SyncRoot.Value, TimeSpan.FromSeconds(5), _closing.Token)
        : null;

    private void OnUpdated(DriveSnapshot snapshot)
    {
        if (_closed)
        {
            return;
        }

        _host.DriveChanged(this, pulse: false);
        TellProblems(snapshot);
        Watch(snapshot);
        Follow(snapshot);
    }

    /// <summary>
    /// Follows a running service the app did not start itself (it was
    /// running before the app), to learn how it ends; one the app starts is
    /// followed from its start (<see cref="StartServiceAsync"/>).
    /// </summary>
    private void Follow(DriveSnapshot snapshot)
    {
        if (snapshot.Status is not { } status ||
            status.ProcessId == _service.ProcessId || status.ProcessId == _serviceLookedAt)
        {
            return;
        }

        _serviceLookedAt = status.ProcessId;
        if (SyncService.Open(status.ProcessId) is { } process)
        {
            _service.Follow(process);
        }
    }

    /// <summary>
    /// The service ended. A crash (see <see cref="ServiceRestarts.IsCrash"/>)
    /// starts it again and says so, unless it keeps crashing. A stop someone
    /// asked for is left alone, as is any end during the app's own start,
    /// stop or save, which starts the service again itself where it should.
    /// </summary>
    private async Task OnServiceEndedAsync(int exitCode)
    {
        _serviceLookedAt = 0;
        if (_closed || Busy || !ServiceRestarts.IsCrash(exitCode) ||
            Latest is not { SettingsProblem: null, Settings.HasRemote: true } latest)
        {
            return;
        }

        var crash = ServiceRestarts.Describe(exitCode);
        if (!_restarts.TryRestart(DateTime.UtcNow))
        {
            _host.Log($"The sync service crashed ({crash}). Not started again: it crashed {ServiceRestarts.MaxRestarts} times within an hour before.");
            _host.Warn(
                this,
                "OpenCfDrive: the sync service keeps crashing",
                $"It crashed again ({crash}), so it was left stopped. Start it again from the menu.");
            await RefreshAsync();
            return;
        }

        _host.Log($"The sync service crashed ({crash}). Starting it again.");
        _host.Warn(
            this,
            "OpenCfDrive: syncing started again",
            $"The sync service crashed ({crash}) and was started again.");
        await RunAsync("Starting again", () => StartServiceAsync(latest.Settings.SyncRoot.Value));
    }

    /// <summary>
    /// While the service runs, it tells the app each change as it happens
    /// (see <see cref="ServiceControl.WatchAsync"/>), so the icon shows
    /// syncing when it starts and stops, not at the next refresh. Once the
    /// service ends, the app looks again at once, and watches the next one;
    /// one that does not answer is tried again at the next refresh.
    /// </summary>
    private void Watch(DriveSnapshot snapshot)
    {
        if (_watching || snapshot.Status is null)
        {
            return;
        }

        _watching = true;
        _ = WatchAsync(snapshot.Settings.SyncRoot.Value);
    }

    private async Task WatchAsync(string syncRoot)
    {
        bool heard;
        try
        {
            heard = await ServiceControl.WatchAsync(
                syncRoot, pulse => _ui.Post(_ => OnPulse(pulse), null), TimeSpan.FromSeconds(2), _closing.Token);
        }
        finally
        {
            _watching = false;
        }

        if (heard && !_closed)
        {
            await RefreshAsync();
        }
    }

    /// <summary>
    /// A change the service told: the icon follows at once. A new state, a
    /// new sync problem, or another number of files not synced or of conflicts
    /// also reads the whole status, which says more (which files, and why)
    /// and notifies the user.
    /// </summary>
    private void OnPulse(ServicePulse pulse)
    {
        if (_closed)
        {
            return;
        }

        var before = Latest?.Status;
        _monitor.Apply(pulse);
        if (before is not null && before.ProcessId == pulse.ProcessId &&
            (pulse.State != before.State || pulse.ProblemsReported != before.ProblemsReported ||
             pulse.Activity.Failing != (before.Activity?.Failing ?? 0) ||
             pulse.Activity.Conflicts != (before.Activity?.Conflicts ?? 0)))
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// Tells the user about every failure: the drive itself in trouble or
    /// offline (once per new state), and each file or folder that could not
    /// be synced or is in conflict (see <see cref="ProblemNotifier"/>).
    /// </summary>
    private void TellProblems(DriveSnapshot snapshot)
    {
        var (health, headline, detail) = snapshot.Summary;
        var troubled = health == Health.Problem || snapshot.Status?.State == ServiceState.Offline;
        if (!troubled)
        {
            _stateTold = null;
        }
        else if (headline != _stateTold)
        {
            _stateTold = headline;
            _host.Warn(this, $"OpenCfDrive: {headline}", detail);
            return;
        }

        if (_problems.Next(snapshot.Status) is { } notice)
        {
            _host.Warn(this, notice.Title, notice.Text);
        }
    }

    // --- what can be done with it ----------------------------------------------

    /// <summary>Starts the drive's service, and follows it once it runs.</summary>
    public Task<string?> StartServiceAsync(string syncRoot) => SyncService.StartAsync(syncRoot, _service.Follow);

    public async Task StartAsync()
    {
        if (Latest is { } latest)
        {
            await RunAsync("Starting", () => StartServiceAsync(latest.Settings.SyncRoot.Value));
        }
    }

    /// <param name="what">What the window says meanwhile.</param>
    /// <returns>Why it did not stop, which the user was told; null once it has.</returns>
    public async Task<string?> StopAsync(string what = "Stopping") => Latest is { } latest
        ? await RunAsync(what, () => SyncService.StopAsync(latest.Settings.SyncRoot.Value))
        : null;

    public async Task RestartAsync()
    {
        if (Latest?.Settings.SyncRoot.Value is { } root)
        {
            await RunAsync("Restarting", async () => await SyncService.StopAsync(root) ?? await StartServiceAsync(root));
        }
    }

    /// <summary>
    /// "Sync now": the service looks at the server at once, at every folder
    /// it keeps current, without waiting for each one's turn. Meanwhile the
    /// icon's tooltip, its menu and the window's button say that it is
    /// checking; syncing can still be stopped. A run that did not finish is
    /// told. So is a drive that is offline afterwards (the server cannot be
    /// reached), in the notification a drive going offline always gets.
    /// </summary>
    public async Task SyncNowAsync()
    {
        if (Busy || Checking || Latest is not { CanSyncNow: true } latest)
        {
            return;
        }

        var root = latest.Settings.SyncRoot.Value;
        var wasOffline = latest.Status?.State == ServiceState.Offline;
        var (actions, told) = (_actions, _stateTold);
        ShowChecking(true);
        bool finished;
        try
        {
            finished = await ServiceControl.RequestSyncAsync(root, ServiceControl.SyncRequestTimeout);

            // Offline, the run only has the service try the server again,
            // and is answered before the server is: whether it answers shows
            // when the service says the drive is back online.
            if (finished && wasOffline)
            {
                await BackOnlineAsync(BackOnlineWait);
            }
        }
        finally
        {
            ShowChecking(false);
        }

        if (_closed)
        {
            return;
        }

        // The user asked, so a drive in trouble is told again, even one that
        // was offline before; not twice, when this run's result was told as
        // it came.
        if (finished && _stateTold == told)
        {
            _stateTold = null;
        }

        await RefreshAsync();

        // A start, stop or save meanwhile ends the run: the user's own doing.
        if (!finished && _actions == actions)
        {
            _host.ShowProblem(ServiceControl.IsRunning(root)
                ? "OpenCfDrive could not finish checking the server: the sync run failed or took too long. The log may say why."
                : "OpenCfDrive could not check the server: the sync service stopped.");
        }
    }

    /// <summary>
    /// Waits until the service says its drive is no longer offline (it tells
    /// a watching app each change), at most for <paramref name="wait"/>.
    /// </summary>
    private async Task BackOnlineAsync(TimeSpan wait)
    {
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look(DriveSnapshot snapshot)
        {
            if (snapshot.Status?.State != ServiceState.Offline)
            {
                back.TrySetResult();
            }
        }

        _monitor.Pulsed += Look;
        _monitor.Updated += Look;
        try
        {
            if (Latest is { } latest)
            {
                Look(latest);
            }

            await back.Task.WaitAsync(wait, _closing.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Still offline, which is told next, or the app is closing.
        }
        finally
        {
            _monitor.Pulsed -= Look;
            _monitor.Updated -= Look;
        }
    }

    /// <summary>Marks a "Sync now" under way (or over): the icon's tooltip and the window say so.</summary>
    private void ShowChecking(bool checking)
    {
        Checking = checking;
        if (!_closed && Latest is not null)
        {
            _host.DriveChanged(this, pulse: false);
        }
    }

    /// <summary>Runs one start, stop or save at a time; returns why it failed, or null.</summary>
    /// <param name="report">Tell the user why it failed; not when who asked shows it.</param>
    public async Task<string?> RunAsync(string what, Func<Task<string?>> action, bool report = true)
    {
        if (Busy)
        {
            return "OpenCfDrive is busy with something else; try again in a moment.";
        }

        Busy = true;
        _actions++;
        _host.DriveBusy(this, what);
        string? problem;
        try
        {
            problem = await action();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            problem = ex.Message;
        }
        finally
        {
            Busy = false;
        }

        await RefreshAsync(probeRclone: true);
        _host.DriveBusy(this, null);
        if (problem is not null && report)
        {
            _host.ShowProblem(problem);
        }

        return problem;
    }

    // --- its folder and logs ---------------------------------------------------

    public void OpenFolder()
    {
        if (Latest?.Settings.SyncRoot.Value is { } root && Directory.Exists(root))
        {
            _host.Open(root);
        }
    }

    /// <summary>Shows a file of the drive in Explorer (its path in the drive, with forward slashes).</summary>
    public void ShowItem(string path)
    {
        if (Latest?.Settings.SyncRoot.Value is not { } root)
        {
            return;
        }

        var local = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(local) || Directory.Exists(local))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{local}\"") { UseShellExecute = false })?.Dispose();
        }
        else if (Path.GetDirectoryName(local) is { } folder && Directory.Exists(folder))
        {
            _host.Open(folder); // renamed or deleted since
        }
        else
        {
            OpenFolder();
        }
    }

    public void OpenLog() => OpenLog(Latest?.LogPath, "There is no log yet");

    public void OpenRcloneLog() => OpenLog(Latest?.RcloneLogPath, "There is no rclone log yet");

    private void OpenLog(string? log, string none)
    {
        if (log is null)
        {
            _host.ShowProblem("OpenCfDrive is still looking at the drive. Try again in a moment.");
        }
        else if (File.Exists(log))
        {
            _host.Open(log);
        }
        else
        {
            _host.ShowProblem($"{none} ({log}).");
        }
    }
}
