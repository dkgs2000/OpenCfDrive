using System.Diagnostics;
using Microsoft.Win32;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The icon in the notification area (behind the arrow next to the clock,
/// unless the user pins it to the taskbar), its menu, and the window it opens.
/// </summary>
internal sealed class TrayApp : ApplicationContext, IDriveApp, IDriveHost
{
    private static readonly TimeSpan VisibleRefresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HiddenRefresh = TimeSpan.FromSeconds(15);

    /// <summary>How often the files are asked for while their window is open: of the service, and by it of rclone; never of the server.</summary>
    private static readonly TimeSpan TransfersRefresh = TimeSpan.FromSeconds(1);

    private readonly SingleInstance _instance;
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _tray;
    private readonly TrayMenu _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly System.Windows.Forms.Timer _transfersTimer = new() { Interval = (int)TransfersRefresh.TotalMilliseconds };
    private readonly WindowsNotifications _notifications = WindowsNotifications.Create();
    private readonly TrayIcons _icons = new(SystemInformation.SmallIconSize);
    private readonly UpdateNotifier _updateNotices;
    private readonly Drive _drive;
    private DriveIndicator? _indicatorShown;
    private MainForm? _window;
    private TrayFlyout? _flyout;
    private bool _readingTransfers;
    private Action? _balloonClicked;
    private bool _exiting;
    private bool _followingColors;

    public TrayApp(SingleInstance instance, bool showWindow)
    {
        _instance = instance;

        _menu.OpenFolder.Click += (_, _) => _drive!.OpenFolder();
        _menu.OpenWindow.Click += (_, _) => ShowWindow();
        _menu.NotSynced.Click += (_, _) => ShowStatus();
        _menu.Conflicts.Click += (_, _) => ShowStatus();
        _menu.SyncNow.Click += async (_, _) => await _drive!.SyncNowAsync();
        _menu.Start.Click += async (_, _) => await _drive!.StartAsync();
        _menu.Stop.Click += async (_, _) => await _drive!.StopAsync();
        _menu.Restart.Click += async (_, _) => await _drive!.RestartAsync();
        _menu.OpenLog.Click += (_, _) => _drive!.OpenLog();
        _menu.InstallUpdate.Click += async (_, _) => await InstallUpdateAsync();
        _menu.Exit.Click += (_, _) => Exit();
        _menu.Opening += (_, _) => UpdateMenu();

        // Creating the menu installed the UI thread's synchronization context.
        _ui = SynchronizationContext.Current!;
        _drive = new Drive(this, _ui);

        _tray = new NotifyIcon
        {
            Icon = AppIcon.Small,
            Text = "OpenCfDrive",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleFlyout();
            }
        };
        _tray.BalloonTipClicked += (_, _) => (_balloonClicked ?? (() => ShowWindow(settings: _drive.Latest?.NotSetUp ?? true)))();

        _instance.OnSignal(_instance.ShowRequested, () => _ui.Post(_ => ShowWindow(), null));
        _instance.OnSignal(_instance.QuitRequested, () => _ui.Post(_ => Exit(), null));

        // Only the copy the installer put in place updates itself: the MSI
        // installs there, not over a build someone runs from elsewhere.
        Updates = new Updater(
            AppVersion.Current,
            AppVersion.UpdateRepository,
            Updater.DefaultFolder,
            automatic: () => DriveSettingsFile.Load().CheckForUpdates != false,
            unavailable: SignInStartup.IsInstalledCopy
                ? null
                : $"Only the installed copy updates itself; this one runs from {Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}.");
        _updateNotices = new UpdateNotifier(Updates.Status.Stage);
        Updates.Changed += status => _ui.Post(_ => OnUpdateChanged(status), null);

        _timer.Interval = (int)HiddenRefresh.TotalMilliseconds;
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _transfersTimer.Tick += async (_, _) => await RefreshTransfersAsync();

        // Windows' app mode turned light or dark (or high contrast on or off).
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

        _ui.Post(async _ => await StartupAsync(showWindow), null);
    }

    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => _ui.Post(_ => FollowColorMode(), null);

    /// <summary>
    /// Light or dark again as Windows' app mode is now, or as
    /// <paramref name="mode"/> asks (a choice just saved), at once, as
    /// OneDrive does: the window as it is, the flyout and the menu at their
    /// next opening. A mode chosen as always light or always dark stays so.
    /// </summary>
    private void FollowColorMode(SystemColorMode? mode = null)
    {
        // Setting the colours tells the app's windows, which may call back here.
        if (_exiting || _followingColors)
        {
            return;
        }

        _followingColors = true;
        try
        {
            if (!Theme.UseColorMode(mode ?? Theme.Mode))
            {
                return;
            }

            CloseFlyout();
            _menu.Close();
            if (_window is { IsDisposed: false } window)
            {
                window.FollowColorMode();
            }
        }
        finally
        {
            _followingColors = false;
        }
    }

    public Updater Updates { get; }

    public bool Busy => _drive.Busy;

    public bool Checking => _drive.Checking;

    /// <summary>What "Sync now" is called, in the menu and on the window's button.</summary>
    public const string SyncNowText = "Sync now";

    /// <summary>What it says instead while the service looks at the server.</summary>
    public const string CheckingText = "Checking the server...";

    public DriveSnapshot? Latest => _drive.Latest;

    public Version CurrentVersion => Updates.Current;

    public UpdateStatus UpdateStatus => Updates.Status;

    public Task CheckForUpdatesAsync() => Updates.CheckNowAsync();

    private async Task StartupAsync(bool showWindow)
    {
        ApplyDefaultSignInStartup();
        await RefreshAsync(probeRclone: true);

        var latest = _drive.Latest!;
        if (latest.SettingsProblem is null && latest.Settings.HasRemote && !latest.Running)
        {
            await _drive.StartAsync();
        }

        if (showWindow)
        {
            ShowWindow(settings: latest.NotSetUp);
        }
        else if (latest.NotSetUp)
        {
            ShowBalloon("OpenCfDrive is not set up", "Click here to choose your rclone remote.", ToolTipIcon.Info);
        }

        // After the drive: what an earlier update left, then the checks.
        Updates.Start();
    }

    /// <summary>
    /// The installed app starts at sign-in unless the user turned that off.
    /// Decided once, on its first start; a build someone runs from the
    /// repository never adds itself.
    /// </summary>
    private static void ApplyDefaultSignInStartup()
    {
        try
        {
            var saved = DriveSettingsFile.Load();
            if (saved.StartAtSignIn is null && SignInStartup.IsInstalledCopy)
            {
                SignInStartup.Enable();
                DriveSettingsFile.Save(saved with { StartAtSignIn = true });
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // The window shows the settings problem.
        }
    }

    public async Task RefreshAsync(bool probeRclone = false)
    {
        // The files that could not be synced come with the status: read as
        // often while the window at the icon shows them.
        _timer.Interval = (int)(WindowOpen || FlyoutListsFiles ? VisibleRefresh : HiddenRefresh).TotalMilliseconds;
        await _drive.RefreshAsync(probeRclone);
    }

    public bool WindowOpen => _window is { Visible: true };

    public void DriveChanged(Drive drive, bool pulse)
    {
        if (_exiting || drive.Latest is not { } snapshot)
        {
            return;
        }

        ShowOnTray(snapshot);
        if (!pulse)
        {
            _window?.ShowSnapshot(snapshot);
        }
    }

    public void DriveBusy(Drive drive, string? what) => _window?.ShowBusy(what);

    public void Warn(Drive drive, string title, string text) => ShowBalloon(title, text, ToolTipIcon.Warning, ShowStatus);

    public void Log(string message) => CrashLog.Write(message);

    /// <summary>
    /// The icon for the drive's state (see <see cref="TrayIcons"/>), and a
    /// tooltip with the headline and, while it syncs, is offline or has
    /// files it could not sync or in conflict, what it is doing. During a "Sync now", that
    /// it is checking the server.
    /// </summary>
    private void ShowOnTray(DriveSnapshot snapshot)
    {
        var indicator = snapshot.Indicator;
        if (indicator != _indicatorShown)
        {
            _tray.Icon = _icons.For(indicator);
            _indicatorShown = indicator;
        }

        var (_, headline, _) = snapshot.Summary;
        var text = $"OpenCfDrive: {headline}";
        if (_drive.Checking)
        {
            text += "\n" + CheckingText;
        }
        else if (indicator == DriveIndicator.Warning && snapshot.Status?.NotSynced is { Count: > 0 })
        {
            text += "\nClick to see which, and what went wrong.";
        }
        else if (indicator == DriveIndicator.Warning && snapshot.Status?.Conflicts is { Count: > 0 })
        {
            text += "\nClick to see which, and what to do.";
        }
        else if (indicator is DriveIndicator.Syncing or DriveIndicator.Offline or DriveIndicator.Warning &&
                 snapshot.Status?.Activity?.Describe() is { Length: > 0 } doing)
        {
            text += "\n" + doing;
        }

        if (_flyout is { IsDisposed: false, Visible: true } flyout)
        {
            flyout.ShowSnapshot(snapshot);
        }

        // Windows takes 127 characters.
        _tray.Text = text.Length <= 127 ? text : text[..126] + "…";
    }

    private void UpdateMenu() => _menu.Show(_drive.Latest, Updates.Status, _drive.Busy, _drive.Checking);

    private void OnUpdateChanged(UpdateStatus status)
    {
        if (_exiting)
        {
            return;
        }

        _window?.ShowUpdate(status);

        // A download ready to install, or a version out that could not be
        // downloaded (see UpdateNotifier for when each is said).
        if (_updateNotices.Next(status) is { } notice)
        {
            ShowBalloon(
                notice.Title,
                notice.Text,
                ToolTipIcon.Info,
                notice.Install
                    ? async () => await InstallUpdateAsync(ask: true)
                    : notice.Page is { } page ? () => Open(page) : null);
        }
    }

    public void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowProblem($"{target} could not be opened: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops syncing, so nothing the installer replaces is in use, starts the
    /// downloaded installer and exits; the installer opens the app again,
    /// which starts syncing.
    /// </summary>
    public async Task InstallUpdateAsync(bool ask = false)
    {
        var status = Updates.Status;
        if (status.Stage != UpdateStage.Ready || status.Available is not { } version)
        {
            return;
        }

        if (ask && MessageBox.Show(
                $"Install OpenCfDrive {GitHubReleases.Format(version)} now?\n\nOpenCfDrive closes, stops syncing for the moment " +
                "the installer takes, and opens again.",
                "Update OpenCfDrive",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information) != DialogResult.OK)
        {
            return;
        }

        if (_drive.Latest is { Running: true } && await _drive.StopAsync("Stopping syncing for the update") is not null)
        {
            return;
        }

        if (Updates.BeginInstall() is not { } installer)
        {
            ShowProblem("The downloaded update is gone; check for updates again.");
            return;
        }

        try
        {
            Process.Start(Updater.InstallCommand(installer, Updates.InstallLog, Environment.ProcessPath!))?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            ShowProblem($"The installer could not be started: {ex.Message}");
            return;
        }

        Exit();
    }

    /// <summary>
    /// The click on the icon: the window of the drive's files, or away with
    /// it. Without a remote there is nothing to show yet: the app's window,
    /// to choose one.
    /// </summary>
    private void ToggleFlyout()
    {
        if (_drive.Latest is { Settings.HasRemote: false } none)
        {
            ShowWindow(settings: none.NotSetUp);
            return;
        }

        // The press that comes before the click already took it away.
        if (_flyout is { IsDisposed: false } before &&
            (before.Visible || Environment.TickCount64 - before.HiddenAt < SystemInformation.DoubleClickTime))
        {
            before.Hide();
            CloseFlyout();
            return;
        }

        CloseFlyout();
        var flyout = _flyout = new TrayFlyout(this);
        flyout.VisibleChanged += (_, _) => FollowTransfers();
        if (_drive.Latest is { } latest)
        {
            flyout.ShowSnapshot(latest);
        }

        flyout.PlaceNear(Cursor.Position);
        flyout.Show();
        flyout.Activate();
        _ = RefreshTransfersAsync();
        _ = RefreshAsync(); // the files not synced, as they are now
    }

    private void CloseFlyout()
    {
        _flyout?.Dispose();
        _flyout = null;
        FollowTransfers();
    }

    private bool FlyoutListsFiles => _flyout is { IsDisposed: false, Visible: true };

    private bool WindowListsFiles => _window is { IsDisposed: false, ShowsFiles: true };

    /// <summary>The files are asked for while a window that can list them is open.</summary>
    private void FollowTransfers() => _transfersTimer.Enabled = FlyoutListsFiles || _window is { IsDisposed: false, Visible: true };

    private async Task RefreshTransfersAsync()
    {
        if (_readingTransfers || !(FlyoutListsFiles || WindowListsFiles))
        {
            return;
        }

        _readingTransfers = true;
        try
        {
            var transfers = await _drive.TransfersAsync();
            if (FlyoutListsFiles)
            {
                _flyout!.ShowTransfers(transfers);
            }

            if (WindowListsFiles)
            {
                _window!.ShowTransfers(transfers);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
        finally
        {
            _readingTransfers = false;
        }
    }

    public void ShowItem(string path) => _drive.ShowItem(path);

    /// <summary>The window's Status page: how the drive is doing, which files could not be synced and why.</summary>
    public void ShowStatus()
    {
        ShowWindow();
        _window?.ShowStatusPage();
    }

    public void ShowWindow(bool settings = false)
    {
        if (_window is null || _window.IsDisposed)
        {
            _window = new MainForm(this);
            _window.VisibleChanged += async (_, _) =>
            {
                FollowTransfers();
                _ = RefreshTransfersAsync();
                await RefreshAsync(probeRclone: _window.Visible);
            };
        }

        // The first time, where the icon was clicked.
        _window.PlaceOn(Screen.FromPoint(Cursor.Position));

        if (_drive.Latest is { } latest)
        {
            _window.ShowSnapshot(latest);
        }

        _window.ShowUpdate(Updates.Status);
        if (settings)
        {
            _window.ShowSettingsPage();
        }

        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized)
        {
            _window.WindowState = FormWindowState.Normal;
        }

        _window.Activate();
    }

    public Task StartAsync() => _drive.StartAsync();

    public Task StopAsync() => _drive.StopAsync();

    public Task RestartAsync() => _drive.RestartAsync();

    public Task SyncNowAsync() => _drive.SyncNowAsync();

    public void OpenFolder() => _drive.OpenFolder();

    public void OpenLog() => _drive.OpenLog();

    public void OpenRcloneLog() => _drive.OpenRcloneLog();

    /// <summary>
    /// Saves new settings and carries them out: a moved drive is unregistered
    /// from its old folder (left as an ordinary folder, and what was known about
    /// its files is deleted), and a running service restarts with them. Returns
    /// why it could not, or null.
    /// </summary>
    public async Task<string?> ApplySettingsAsync(DriveSettings settings, DriveChange change)
    {
        var before = _drive.Latest!.Settings;
        var after = DriveSettingsFile.Resolve(settings);
        var syncChanged =
            !string.Equals(before.SyncRoot.Value, after.SyncRoot.Value, StringComparison.OrdinalIgnoreCase) ||
            before.Remote.Value != after.Remote.Value ||
            // The service gives the drive its name as it starts.
            before.DisplayName != after.DisplayName ||
            before.ManageRclone != after.ManageRclone ||
            (after.ManageRclone
                ? before.RclonePath != after.RclonePath || before.RcloneConfig != after.RcloneConfig
                : before.RcUrl.Value != after.RcUrl.Value || before.RcUser != after.RcUser || before.RcPassword != after.RcPassword);

        return await _drive.RunAsync("Applying the settings", async () =>
        {
            // Not over a file someone else broke meanwhile, nor over drives
            // someone added to it that these settings know nothing of.
            settings = settings with { MoreDrives = DriveSettingsFile.Load().MoreDrives };

            // The new folder's too: after the settings were lost, its drive may
            // still run.
            foreach (var root in syncChanged ? new[] { before.SyncRoot.Value, after.SyncRoot.Value } : [])
            {
                if (await SyncService.StopAsync(root) is { } notStopped)
                {
                    return notStopped;
                }
            }

            // First, while nothing else has changed yet: the state of a folder
            // that held another remote's drive no longer applies. It starts
            // with a new one, as the service takes a missing one for lost.
            if (change.DiscardOldState)
            {
                var database = SyncStatePaths.DatabasePath(after.SyncRoot.Value);
                SqliteMetadataStore.Delete(database);
                new SqliteMetadataStore(database).Initialize();
            }

            // One on a disk that is not there stays a drive: the files in it
            // that are only online can't be removed now. A folder that was
            // deleted leaves nothing behind: made again, it would be this
            // drive still, and send the deletes from back then.
            var gone = change.OldSyncRootToUnregister is { } moved && DriveChange.IsDiskThere(moved) ? moved : null;
            if (gone is not null && SyncRootRegistrar.IsRegistered(gone))
            {
                var result = await Task.Run(() => new SyncRootRegistrar().Unregister(gone));
                if (!result.Success)
                {
                    return $"The old drive folder could not be unregistered: {result.Message}";
                }
            }

            DriveSettingsFile.Save(settings);
            FollowColorMode(Theme.ModeFor(settings.Theme));
            if (settings.StartAtSignIn == true)
            {
                SignInStartup.Enable();
            }
            else
            {
                SignInStartup.Disable();
            }

            // Last, when nothing needs it any more. Left there it does no harm:
            // a folder that is no drive any more starts with a new one.
            string? leftOver = null;
            if (gone is not null)
            {
                try
                {
                    SqliteMetadataStore.Delete(SyncStatePaths.DatabasePath(gone));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    leftOver = $"The drive moved, but the old folder's database could not be deleted; it is not used any more. {ex.Message}";
                }
            }

            return (syncChanged && after.HasRemote ? await _drive.StartServiceAsync(after.SyncRoot.Value) : null) ?? leftOver;
        }, report: false);
    }

    /// <summary>
    /// Downloads rclone from rclone.org into OpenCfDrive's own folder (it is
    /// used when none was chosen and none is on PATH), then lets a service
    /// that was missing it start again. Returns why it failed, or null.
    /// </summary>
    public async Task<string?> DownloadRcloneAsync(IProgress<string> progress)
    {
        return await _drive.RunAsync("Downloading rclone", async () =>
        {
            try
            {
                await RcloneDownloader.DownloadAsync(RcloneLocator.DownloadFolder, progress);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or IOException
                                           or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return $"rclone could not be downloaded: {ex.Message}";
            }

            var latest = _drive.Latest;
            if (latest is null || !latest.Settings.HasRemote || !latest.Settings.ManageRclone)
            {
                return null;
            }

            var root = latest.Settings.SyncRoot.Value;
            return latest.Status?.Rclone?.State is "NotFound" or "Failed"
                ? await SyncService.StopAsync(root) ?? await _drive.StartServiceAsync(root)
                : latest.Running ? null : await _drive.StartServiceAsync(root);
        }, report: false);
    }

    public void ShowProblem(string problem)
    {
        if (_window is { Visible: true })
        {
            MessageBox.Show(_window, problem, "OpenCfDrive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            ShowBalloon("OpenCfDrive", problem, ToolTipIcon.Warning);
        }
    }

    /// <summary>
    /// A Windows notification (kept in the notification centre); clicking it
    /// runs <paramref name="clicked"/>, or opens the window. Where Windows
    /// refuses one, the tray icon's balloon.
    /// </summary>
    private void ShowBalloon(string title, string text, ToolTipIcon icon, Action? clicked = null)
    {
        var onClick = clicked ?? (() => ShowWindow(settings: _drive.Latest?.NotSetUp ?? true));
        if (_notifications.Show(title, text, () => _ui.Post(_ => onClick(), null)))
        {
            return;
        }

        _balloonClicked = clicked;

        // What Windows takes: 63 characters of title, 255 of text.
        title = title.Length <= 63 ? title : title[..62] + "…";
        text = string.IsNullOrWhiteSpace(text) ? " " : text.Length <= 255 ? text : text[..254] + "…";
        _tray.ShowBalloonTip(10_000, title, text, icon);
    }

    private void Exit()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        _timer.Stop();
        _drive.Dispose();
        Updates.Dispose();
        _window?.CloseForExit();
        _tray.Visible = false;
        _tray.Dispose();
        _icons.Dispose();
        CloseFlyout();
        _transfersTimer.Dispose();
        _menu.Dispose();
        ExitThread();
    }
}
