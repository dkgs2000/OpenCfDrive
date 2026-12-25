using System.Diagnostics;
using Microsoft.Win32;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The icon in the notification area (behind the arrow next to the clock,
/// unless the user pins it to the taskbar), its menu, and the window it opens,
/// for every drive in the settings (<see cref="DriveList"/>).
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
    private readonly TrayMenu _menu;
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly System.Windows.Forms.Timer _transfersTimer = new() { Interval = (int)TransfersRefresh.TotalMilliseconds };
    private readonly WindowsNotifications _notifications = WindowsNotifications.Create();
    private readonly TrayIcons _icons = new(SystemInformation.SmallIconSize);
    private readonly UpdateNotifier _updateNotices;
    private readonly DriveList _drives;
    private DriveIndicator? _indicatorShown;
    private MainForm? _window;
    private TrayFlyout? _flyout;
    private bool _readingTransfers;
    private bool _transfersAgain;
    private Action? _balloonClicked;
    private bool _exiting;
    private bool _followingColors;

    public TrayApp(SingleInstance instance, bool showWindow)
    {
        _instance = instance;

        _menu = new TrayMenu(this);
        _menu.Exit.Click += (_, _) => Exit();
        _menu.Opening += (_, _) => _menu.Follow();

        // Creating the menu installed the UI thread's synchronization context.
        _ui = SynchronizationContext.Current!;
        _drives = new DriveList(this, _ui);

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
        _tray.BalloonTipClicked += (_, _) => (_balloonClicked ?? ShowWindowOrSetUp)();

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

        // What the menu and the windows list, should one open before the drives were looked at.
        _drives.Read();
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

    public IReadOnlyList<IDrive> Drives => _drives.All;

    public DriveSettings Saved => _drives.Saved;

    public string? SettingsProblem => _drives.Problem;

    /// <summary>What "Sync now" is called, in the menu and on the window's button.</summary>
    public const string SyncNowText = "Sync now";

    /// <summary>What it says instead while the service looks at the server.</summary>
    public const string CheckingText = "Checking the server...";

    public Version CurrentVersion => Updates.Current;

    public UpdateStatus UpdateStatus => Updates.Status;

    public Task CheckForUpdatesAsync() => Updates.CheckNowAsync();

    private async Task StartupAsync(bool showWindow)
    {
        ApplyDefaultSignInStartup();
        await RefreshAsync(anew: true);
        await _drives.StartAllAsync();
        if (showWindow)
        {
            ShowWindowOrSetUp();
        }
        else if (NotSetUp)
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

    /// <summary>No remote is chosen for any drive.</summary>
    private bool NotSetUp => SettingsProblem is null && !_drives.All.Any(drive => drive.Settings.HasRemote);

    public async Task RefreshAsync(bool anew = false)
    {
        // The files that could not be synced come with the status: read as
        // often while the window at the icon shows them.
        _timer.Interval = (int)(WindowOpen || FlyoutListsFiles ? VisibleRefresh : HiddenRefresh).TotalMilliseconds;
        await _drives.RefreshAsync(anew);
    }

    public bool WindowOpen => _window is { Visible: true };

    public string Called(Drive drive) => _drives.Called(drive);

    public void DriveChanged(Drive drive, bool pulse)
    {
        if (_exiting)
        {
            return;
        }

        ShowOnTray();
        if (FlyoutListsFiles)
        {
            _flyout!.ShowDrive(drive);
        }

        if (!pulse)
        {
            _window?.ShowDrive(drive);
        }
    }

    public void DrivesChanged()
    {
        if (_exiting)
        {
            return;
        }

        // It is as high as its drives, and the menu's lines are theirs.
        CloseFlyout();
        _menu.Close();
        _menu.Follow();
        _window?.ShowDrives();
        ShowOnTray();
    }

    public void Warn(Drive? drive, string title, string text) => ShowBalloon(title, text, ToolTipIcon.Warning, () => ShowWindow(drive, WindowPage.Status));

    /// <summary>
    /// One notification for all drives that are offline, in the place of the
    /// last: a lost network takes them all, one after the other.
    /// </summary>
    public void WentOffline(Drive drive, string why)
    {
        var (title, text) = DriveTexts.Offline(drive, Called(drive), why, _drives.All);
        ShowBalloon(title, text, ToolTipIcon.Warning, () => ShowWindow(drive, WindowPage.Status), tag: "offline");
    }

    public void Log(string message) => CrashLog.Write(message);

    /// <summary>
    /// The icon for the worst state of the drives (see <see cref="TrayIcons"/>),
    /// and how they are doing in its tooltip.
    /// </summary>
    private void ShowOnTray()
    {
        // Not before the first look at any of them.
        if (!_drives.All.Any(drive => drive.Latest is not null))
        {
            return;
        }

        var indicator = DriveTexts.IndicatorOf(DriveTexts.WorstFirst(_drives.All.Where(drive => drive.Latest is not null)).First());
        if (indicator != _indicatorShown)
        {
            _tray.Icon = _icons.For(indicator);
            _indicatorShown = indicator;
        }

        _tray.Text = DriveTexts.Tooltip(_drives.All);
    }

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
            Tell($"{target} could not be opened: {ex.Message}");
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

        if (ask && !Ask(
                "Update OpenCfDrive",
                $"Install OpenCfDrive {GitHubReleases.Format(version)} now?\n\nOpenCfDrive closes, stops syncing for the moment " +
                "the installer takes, and opens again."))
        {
            return;
        }

        if (await _drives.WithAllStoppedAsync("Stopping syncing for the update", StartInstaller) is { } problem)
        {
            Tell(problem);
        }
    }

    private string? StartInstaller()
    {
        if (Updates.BeginInstall() is not { } installer)
        {
            return "The downloaded update is gone; check for updates again.";
        }

        try
        {
            Process.Start(Updater.InstallCommand(installer, Updates.InstallLog, Environment.ProcessPath!))?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return $"The installer could not be started: {ex.Message}";
        }

        Exit();
        return null;
    }

    /// <summary>
    /// The click on the icon: the window of the drives' files, or away with
    /// it. Without a remote there is nothing to show yet: the app's window,
    /// to choose one.
    /// </summary>
    private void ToggleFlyout()
    {
        if (!_drives.All.Any(drive => drive.Settings.HasRemote))
        {
            ShowWindowOrSetUp();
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
        _drives.Read(); // the drives there are now: a change found later would close it again
        var flyout = _flyout = new TrayFlyout(this);
        flyout.VisibleChanged += (_, _) => FollowTransfers();
        flyout.DriveChosen += async () => await RefreshTransfersAsync();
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

    /// <summary>The files of the drive that each of the two windows shows.</summary>
    private async Task RefreshTransfersAsync()
    {
        if (_readingTransfers)
        {
            _transfersAgain = true; // another drive was chosen meanwhile, maybe
            return;
        }

        _readingTransfers = true;
        try
        {
            do
            {
                _transfersAgain = false;
                var shown = new[] { FlyoutListsFiles ? _flyout!.Drive : null, WindowListsFiles ? _window!.Drive : null };
                await Task.WhenAll(shown.OfType<Drive>().Distinct().Select(ReadTransfersAsync));
            }
            while (_transfersAgain);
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

    private async Task ReadTransfersAsync(Drive drive)
    {
        var transfers = await drive.TransfersAsync();
        if (FlyoutListsFiles && _flyout!.Drive == drive)
        {
            _flyout.ShowTransfers(transfers);
        }

        if (WindowListsFiles && _window!.Drive == drive)
        {
            _window.ShowTransfers(transfers);
        }
    }

    /// <summary>The window; on the Settings page while no remote is chosen.</summary>
    private void ShowWindowOrSetUp() => ShowWindow(page: NotSetUp ? WindowPage.Settings : null);

    public void ShowWindow(IDrive? drive = null, WindowPage? page = null)
    {
        if (_window is null || _window.IsDisposed)
        {
            _window = new MainForm(this);
            _window.VisibleChanged += async (_, _) =>
            {
                FollowTransfers();
                _ = RefreshTransfersAsync();
                await RefreshAsync(anew: _window.Visible);
            };
            _window.DriveChosen += async () => await RefreshTransfersAsync();
        }

        // The first time, where the icon was clicked.
        _window.PlaceOn(Screen.FromPoint(Cursor.Position));

        _window.ShowUpdate(Updates.Status);

        // Another drive may have to ask about unsaved changes: then over the window.
        var ask = _window.Edited;
        if (!ask)
        {
            _window.Go(drive, page);
        }

        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized)
        {
            _window.WindowState = FormWindowState.Normal;
        }

        _window.Activate();
        if (ask)
        {
            _window.Go(drive, page);
        }
    }

    public Task<string?> SaveDriveAsync(IDrive drive, SavedDrive saved) => _drives.SaveDriveAsync((Drive)drive, saved);

    public async Task<(IDrive? Added, string? Problem)> AddDriveAsync(SavedDrive saved) => await _drives.AddDriveAsync(saved);

    public Task<string?> RemoveDriveAsync(IDrive drive) => _drives.RemoveDriveAsync((Drive)drive);

    public Task<string?> SaveRcloneAsync(Func<DriveSettings, DriveSettings> change) => _drives.SaveRcloneAsync(change);

    public string? SaveGeneral(Func<DriveSettings, DriveSettings> change)
    {
        if (_drives.Save(change) is { } problem)
        {
            return problem;
        }

        // Not while the click on the choice is still being handled: the
        // window's controls are made again in the other colours.
        _ui.Post(_ => FollowColorMode(Theme.ModeFor(Saved.Theme)), null);
        return null;
    }

    public string? SetSignInStart(bool start)
    {
        if (_drives.Save(settings => settings with { StartAtSignIn = start }) is { } problem)
        {
            return problem;
        }

        try
        {
            if (start)
            {
                SignInStartup.Enable();
            }
            else
            {
                SignInStartup.Disable();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return $"Windows did not let OpenCfDrive change what starts at sign-in: {ex.Message}";
        }

        return null;
    }

    public Task CheckRcloneAsync() => _drives.CheckRcloneAsync();

    public Task<string?> DownloadRcloneAsync(IProgress<string> progress) => _drives.DownloadRcloneAsync(progress);

    public void ShowProblem(string problem, Drive drive) => Tell(problem, Called(drive), () => ShowWindow(drive, WindowPage.Status));

    public bool Ask(string title, string question) => MessageBox.Show(
        _window is { Visible: true } window ? window : null,
        question,
        title,
        MessageBoxButtons.OKCancel,
        MessageBoxIcon.Information) == DialogResult.OK;

    public void Tell(string problem, string title = "OpenCfDrive") => Tell(problem, title, clicked: null);

    /// <param name="clicked">Where a click on the notification leads, when it is one.</param>
    private void Tell(string problem, string title, Action? clicked)
    {
        if (_window is { Visible: true })
        {
            MessageBox.Show(_window, problem, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            ShowBalloon(title, problem, ToolTipIcon.Warning, clicked);
        }
    }

    /// <summary>
    /// A Windows notification (kept in the notification centre); clicking it
    /// runs <paramref name="clicked"/>, or opens the window. Where Windows
    /// refuses one, the tray icon's balloon.
    /// </summary>
    /// <param name="tag">It takes the place of the last one with this tag.</param>
    private void ShowBalloon(string title, string text, ToolTipIcon icon, Action? clicked = null, string? tag = null)
    {
        if (_exiting)
        {
            return;
        }

        var onClick = clicked ?? ShowWindowOrSetUp;
        if (_notifications.Show(title, text, () => _ui.Post(_ => onClick(), null), tag))
        {
            return;
        }

        _balloonClicked = clicked;

        // What Windows takes: 63 characters of title, 255 of text.
        text = string.IsNullOrWhiteSpace(text) ? " " : DriveTexts.Cut(text, 255);
        _tray.ShowBalloonTip(10_000, DriveTexts.Cut(title, 63), text, icon);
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
        _drives.Dispose();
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
