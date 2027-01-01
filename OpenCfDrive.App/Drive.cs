using System.Data.Common;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.App;

/// <summary>What a drive needs of the app (<see cref="TrayApp"/>), all on the UI thread.</summary>
internal interface IDriveHost
{
    /// <summary>The app's window is open: rclone is asked more often.</summary>
    bool WindowOpen { get; }

    /// <summary>What a notification calls the drive.</summary>
    string Called(Drive drive);

    /// <summary>What is known of the drive, or what is done with it, changed.</summary>
    /// <param name="pulse">Only its state and activity, as a watched service tells them: this may come often.</param>
    void DriveChanged(Drive drive, bool pulse);

    /// <summary>There are others in the settings, or what they say of one changed.</summary>
    void DrivesChanged();

    /// <summary>
    /// Tells the user of trouble that nothing gets over by itself, in a
    /// notification that leads to the drive's status. All else is the icon's.
    /// </summary>
    /// <param name="drive">Null when it is not about one of them.</param>
    void Warn(Drive? drive, string title, string text);

    /// <summary>Tells the user why something they asked for did not work.</summary>
    void ShowProblem(string problem, Drive drive);

    /// <summary>Keeps what went wrong in the app's log.</summary>
    void Log(string message);

    /// <summary>Opens a web page, or a file or folder, as Explorer would.</summary>
    void Open(string target);
}

/// <summary>
/// One drive as the app runs it: what is known of it, its start, stop and
/// "Sync now", its start again after a crash, and the user told of what
/// nothing gets over by itself. What is shown of it is the app's (<see cref="IDriveHost"/>).
/// </summary>
internal sealed class Drive : IDrive, IDisposable
{
    /// <summary>
    /// How long an offline drive is given to say that the server answers
    /// again, after a "Sync now" had it try: a little more than the service
    /// gives the server's check (a request for one name).
    /// </summary>
    private static readonly TimeSpan BackOnlineWait = ServerConnection.CheckTimeout + TimeSpan.FromSeconds(2);

    private readonly IDriveHost _host;
    private readonly SynchronizationContext _ui;
    private readonly DriveMonitor _monitor;
    private readonly RcloneChecks _rclone;
    private readonly ProblemNotifier _problems = new();
    private readonly ServiceRestarts _restarts = new();
    private readonly ServiceWatch _service = new();
    private readonly CancellationTokenSource _closing = new();
    private int _serviceLookedAt;
    private string? _stateTold;
    private bool _watching;
    private int _actions;
    private CancellationTokenSource? _check;
    private bool _closed;

    public Drive(IDriveHost host, SynchronizationContext ui, DriveEntry entry, RcloneChecks rclone)
    {
        _host = host;
        _ui = ui;
        _rclone = rclone;
        _monitor = new DriveMonitor(entry, rclone);
        _monitor.Updated += OnUpdated;
        _monitor.Pulsed += _ => _host.DriveChanged(this, pulse: true);
        _service.Ended += exitCode => _ui.Post(async _ => await OnServiceEndedAsync(exitCode), null);
    }

    /// <summary>What the settings say of it.</summary>
    public DriveEntry Entry
    {
        get => _monitor.Entry;
        set => _monitor.Entry = value;
    }

    public EffectiveSettings Settings => Entry.Settings;

    public string Name => Settings.DisplayName;

    /// <summary>What was read last, or null before the first read.</summary>
    public DriveSnapshot? Latest => _monitor.Latest;

    /// <summary>Its service runs, right now.</summary>
    public bool IsRunning => !Entry.FolderTaken && ServiceControl.IsRunning(Entry.Folder);

    /// <summary>A start, stop or save is under way.</summary>
    public bool Busy { get; private set; }

    public string? Doing { get; private set; }

    /// <summary>A "Sync now" is under way: the service is looking at the server.</summary>
    public bool Checking => _check is not null;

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

    /// <param name="anew">Asks about the remote too, however lately rclone told.</param>
    public async Task RefreshAsync(bool anew = false)
    {
        try
        {
            await _monitor.RefreshAsync(
                rcloneMaxAge: _host.WindowOpen ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(1),
                remoteMaxAge: anew ? TimeSpan.Zero : TimeSpan.FromMinutes(5));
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
    /// starts it again, which only the log says, unless it keeps crashing:
    /// then it stays stopped, and the user is told. A stop someone
    /// asked for is left alone, as is any end during the app's own start,
    /// stop or save, which starts the service again itself where it should.
    /// </summary>
    private async Task OnServiceEndedAsync(int exitCode)
    {
        _serviceLookedAt = 0;
        if (_closed || Busy || !ServiceRestarts.IsCrash(exitCode) ||
            Latest is null || !Entry.MayRun)
        {
            return;
        }

        var crash = ServiceRestarts.Describe(exitCode);
        if (!_restarts.TryRestart(DateTime.UtcNow))
        {
            _host.Log($"The sync service of {Name} crashed ({crash}). Not started again: it crashed {ServiceRestarts.MaxRestarts} times within an hour before.");
            _host.Warn(
                this,
                $"{_host.Called(this)}: the sync service keeps crashing",
                $"It crashed again ({crash}), so it was left stopped. Start it again from the menu.");
            await RefreshAsync();
            return;
        }

        _host.Log($"The sync service of {Name} crashed ({crash}). Starting it again.");
        Tell(await RunAsync("Starting again", StartServiceAsync));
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
    /// new problem the user is to be told of, or another number of files not
    /// synced or of conflicts also reads the whole status, which says more
    /// (which files, and why).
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
             pulse.Activity.NotSynced != (before.Activity?.NotSynced ?? 0) ||
             pulse.Activity.Conflicts != (before.Activity?.Conflicts ?? 0)))
        {
            _ = RefreshAsync();
        }
    }

    /// <summary>
    /// Tells the user what nothing gets over by itself: that the drive does
    /// not sync until they do something (<see cref="DriveSnapshot.NeedsTheUser"/>,
    /// once per new state), and each change that was given up (see
    /// <see cref="ProblemNotifier"/>). The icon shows everything else that is
    /// wrong for as long as it is: a server that can't be reached, what is
    /// tried again, conflicts.
    /// </summary>
    private void TellProblems(DriveSnapshot snapshot)
    {
        var (_, headline, detail) = snapshot.Summary;
        if (snapshot.SettingsProblem is not null)
        {
            // Every drive's: told once (DriveList). The files of one that runs are still its own.
        }
        else if (!snapshot.NeedsTheUser)
        {
            _stateTold = null;
        }
        else if (headline != _stateTold)
        {
            _stateTold = headline;
            _host.Warn(this, $"{_host.Called(this)}: {headline}", detail);
            return;
        }

        if (_problems.Next(snapshot.Status, _host.Called(this)) is { } notice)
        {
            _host.Warn(this, notice.Title, notice.Text);
        }
    }

    // --- what can be done with it ----------------------------------------------

    /// <summary>Starts the drive's service, and follows it once it runs. Returns why it did not start, or null.</summary>
    public Task<string?> StartServiceAsync() => Entry.MayRun
        ? SyncService.StartAsync(Entry.Folder, _service.Follow)
        : Task.FromResult<string?>(Entry.SettingsProblem ?? Entry.Overlap ?? "Choose a remote for it first.");

    /// <summary>Stops the drive's service. Returns why it did not stop, or null.</summary>
    public Task<string?> StopServiceAsync() => Entry.FolderTaken
        ? Task.FromResult<string?>(null) // what runs there is another drive's
        : SyncService.StopAsync(Entry.Folder);

    public async Task StartAsync() => Tell(await RunAsync("Starting", StartServiceAsync));

    public async Task StopAsync() => Tell(await RunAsync("Stopping", StopServiceAsync));

    public async Task RestartAsync() =>
        Tell(await RunAsync("Restarting", async () => await StopServiceAsync() ?? await StartServiceAsync()));

    private void Tell(string? problem)
    {
        if (problem is not null && !_closed)
        {
            _host.ShowProblem(problem, this);
        }
    }

    /// <summary>
    /// "Sync now": the service looks at the server at once, at every folder
    /// it keeps current, without waiting for each one's turn. Meanwhile the
    /// icon's tooltip and the window say that it is checking, and it can be
    /// cancelled (<see cref="CancelSyncNow"/>). One that did not finish is
    /// told, as the user asked for it. That the server cannot be reached, the
    /// icon shows.
    /// </summary>
    public async Task SyncNowAsync()
    {
        if (Busy || Checking || Latest is not { CanSyncNow: true } latest)
        {
            return;
        }

        var root = latest.Settings.SyncRoot.Value;
        var wasOffline = latest.Status?.State == ServiceState.Offline;
        var actions = _actions;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        ShowCheck(check);
        bool finished;
        try
        {
            finished = await ServiceControl.RequestCheckAsync(root, check.Token);

            // Offline, that only has the service try the server again, and is
            // answered before the server is: whether it answers shows when the
            // service says the drive is back online. Then it can be looked at.
            if (finished && wasOffline && await BackOnlineAsync(BackOnlineWait, check.Token))
            {
                finished = await ServiceControl.RequestCheckAsync(root, check.Token);
            }
        }
        catch (OperationCanceledException)
        {
            finished = true; // as far as the user wanted it
        }
        finally
        {
            ShowCheck(null);
        }

        if (_closed)
        {
            return;
        }

        await RefreshAsync();

        // A start, stop or save meanwhile ends the run: the user's own doing.
        if (!finished && _actions == actions)
        {
            Tell(ServiceControl.IsRunning(root)
                ? "OpenCfDrive could not finish checking the server. The log may say why."
                : "OpenCfDrive could not check the server: the sync service stopped.");
        }
    }

    /// <summary>
    /// Ends a "Sync now": no more folders are looked at. What is being sent or
    /// downloaded goes on, and each folder still has its normal checks.
    /// </summary>
    public void CancelSyncNow() => _check?.Cancel();

    /// <summary>
    /// Waits until the service says its drive is no longer offline (it tells
    /// a watching app each change), at most for <paramref name="wait"/>;
    /// whether it did.
    /// </summary>
    private async Task<bool> BackOnlineAsync(TimeSpan wait, CancellationToken cancellationToken)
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

            await back.Task.WaitAsync(wait, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false; // as the icon shows
        }
        finally
        {
            _monitor.Pulsed -= Look;
            _monitor.Updated -= Look;
        }
    }

    /// <summary>Marks a "Sync now" under way, or over (null): the icon's tooltip and the window say so.</summary>
    private void ShowCheck(CancellationTokenSource? check)
    {
        _check = check;
        Changed();
    }

    private void Changed()
    {
        if (!_closed)
        {
            _host.DriveChanged(this, pulse: false);
        }
    }

    /// <summary>Runs one start, stop or save of the drive at a time; returns why it failed, or null.</summary>
    /// <param name="what">What the window says meanwhile.</param>
    public Task<string?> RunAsync(string what, Func<Task<string?>> action) => RunAsync([this], _rclone, what, action);

    /// <summary>The same with several drives: only when none of them is busy, and all of them are meanwhile.</summary>
    public static async Task<string?> RunAsync(IReadOnlyList<Drive> drives, RcloneChecks rclone, string what, Func<Task<string?>> action)
    {
        if (drives.Any(drive => drive.Busy))
        {
            return BusyWithSomethingElse;
        }

        foreach (var drive in drives)
        {
            drive.Busy = true;
            drive.Doing = what;
            drive._actions++;
            drive.Changed();
        }

        // One may be done before the others, and be at something else by the end.
        var actions = drives.Select(drive => (Drive: drive, Own: drive._actions)).ToList();

        string? problem;
        try
        {
            problem = await action();
        }
        catch (Exception ex) when (IsForTheUser(ex))
        {
            problem = ex.Message;
        }
        finally
        {
            foreach (var (drive, own) in actions)
            {
                drive.Busy &= drive._actions != own;
            }
        }

        rclone.Forget();
        await Task.WhenAll(actions.Where(a => a.Drive._actions == a.Own).Select(a => a.Drive.LookAgainAsync()));
        return problem;
    }

    public const string BusyWithSomethingElse = "OpenCfDrive is busy with something else; try again in a moment.";

    /// <summary>What a start, stop or save may throw that the user is told, as nothing in the app is wrong.</summary>
    public static bool IsForTheUser(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or DbException;

    /// <summary>
    /// Its own part of what is done with several drives is over: it is as
    /// free as any other, and a crash is no longer the action's, while the
    /// others are still at it.
    /// </summary>
    public void Done()
    {
        Busy = false;
        _ = LookAgainAsync();
    }

    /// <summary>After a start, stop or save: only then is the window told that it is over.</summary>
    private async Task LookAgainAsync()
    {
        if (_closed)
        {
            return;
        }

        var action = _actions;
        await RefreshAsync(anew: true);
        if (action == _actions)
        {
            Doing = null;
            Changed();
        }
    }

    // --- its folder and logs ---------------------------------------------------

    public void OpenFolder()
    {
        if (Directory.Exists(Entry.Folder))
        {
            _host.Open(Entry.Folder);
        }
    }

    /// <summary>Shows a file of the drive in Explorer (its path in the drive, with forward slashes).</summary>
    public void ShowItem(string path)
    {
        var local = Path.Combine(Entry.Folder, path.Replace('/', Path.DirectorySeparatorChar));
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
            Tell("OpenCfDrive is still looking at the drive. Try again in a moment.");
        }
        else if (File.Exists(log))
        {
            _host.Open(log);
        }
        else
        {
            Tell($"{none} ({log}).");
        }
    }
}
