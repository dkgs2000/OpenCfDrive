using System.Globalization;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.App;

/// <summary>
/// The window the notification area icon opens, laid out as Windows 11's
/// Settings and OneDrive's settings window are: a navigation pane with the
/// drives, each with its state and remote, and the pages. The first adds a
/// drive. Three are about the
/// drive chosen: Status says how it is doing and what it did lately; Settings
/// chooses what it syncs with; Troubleshooting has what its sync service and
/// rclone report, and the logs. Two are about the app: General has its own
/// settings and how rclone runs, for all drives; About has the version and
/// updates, the project's links, and the credits. Closing it only hides it;
/// the icon stays.
/// </summary>
/// <remarks>
/// No size in it is fixed. Text wraps to the width there is, cards grow with
/// what they hold, pages scroll when the window is short, and the window
/// opens as big as its pages want within the screen it opens on. Spacing is
/// given at 96 DPI; WinForms scales it to each screen's scale, but only when
/// the window is told how to scale after what it holds is added (as the
/// designer writes it), and it takes a size given to the window itself
/// before it opens in the main screen's pixels. So the window's own size is
/// set once it knows its screen (see <see cref="FitToScreen"/>).
/// </remarks>
internal sealed partial class MainForm : Form
{
    private readonly IDriveApp _app;
    private readonly Font _titleFont;
    private readonly Font _headingFont;

    private readonly TableLayoutPanel _nav = new()
    {
        Dock = DockStyle.Left,
        ColumnCount = 1,
        Padding = new Padding(12, 16, 12, 12),
        BackColor = Theme.Page,
    };

    private readonly NavItem _addNav = new("Add a drive", Theme.AddGlyph);
    private readonly NavItem _statusNav = new("Status", Theme.SyncGlyph);
    private readonly NavItem _settingsNav = new("Settings", Theme.SettingsGlyph);
    private readonly NavItem _troubleshootingNav = new("Troubleshooting", Theme.RepairGlyph);
    private readonly NavItem _generalNav = new("General", Theme.GeneralGlyph);
    private readonly NavItem _aboutNav = new("About", Theme.InfoGlyph);
    private readonly DriveRows _drives = new(LineOf) { Dock = DockStyle.Top, BackColor = Theme.Page, Whole = RemoteOf };
    private readonly NavLine _belowDrives = new();
    private readonly Panel _pages = new() { Dock = DockStyle.Fill, BackColor = Theme.Page };

    private Panel _addPage = null!;
    private Panel _statusPage = null!;
    private Panel _settingsPage = null!;
    private Panel _troubleshootingPage = null!;
    private Panel _generalPage = null!;
    private Panel _aboutPage = null!;
    private bool _exiting;
    private bool _placed;
    private DriveIndicator? _indicator;
    private (int Dpi, int Line) _metrics;

    public MainForm(IDriveApp app)
    {
        _app = app;
        Drive = app.Drives[0];

        // Nothing is laid out until all of it is built: then once.
        var building = Theme.OneLayout(this);

        Text = "OpenCfDrive";
        Icon = AppIcon.Large;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Page;
        _titleFont = Theme.Title(Font);
        _headingFont = Theme.Heading(Font);

        _pages.Controls.Add(BuildStatusPage());
        _pages.Controls.Add(BuildSettingsPage());
        _pages.Controls.Add(BuildAddPage());
        _pages.Controls.Add(BuildTroubleshootingPage());
        _pages.Controls.Add(BuildGeneralPage());
        _pages.Controls.Add(BuildAboutPage());
        BuildNav();
        Controls.Add(_pages);
        Controls.Add(_nav);
        Theme.ColorLinks(this);
        _nav.TabIndex = 0;
        _pages.TabIndex = 1;

        // Last, as the designer writes it: the sizes above are at 96 DPI, and
        // the window scales them to its screen's once it is created.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        building.Dispose();

        _statusNav.Checked = true;
        ShowDrives();
        FormClosing += (_, e) =>
        {
            if (!_exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    // --- the window ----------------------------------------------------------

    private void BuildNav()
    {
        _nav.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        // The drives at the top, as Settings shows the account, and one more;
        // the pages of the chosen one; and the app's own.
        Control[] rows = [_drives, _addNav, _belowDrives, _statusNav, _settingsNav, _troubleshootingNav, new NavLine(), _generalNav, _aboutNav];
        _drives.Picked += drive => BeginInvoke(() =>
        {
            // Not while the focus still moves to it: a question may come
            // first. Also the chosen one, clicked again to go back to it.
            if (_app.Drives.Contains(drive) && Choose(drive) && (_addNav.Checked || _generalNav.Checked || _aboutNav.Checked))
            {
                ShowStatusPage(); // these say nothing of a drive
            }
        });
        _nav.RowCount = rows.Length + 1;
        foreach (var row in rows)
        {
            _nav.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _nav.Controls.Add(row);
        }

        _nav.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        foreach (var item in NavItems)
        {
            item.CheckedChanged += (_, _) => ShowPage();
        }
    }

    /// <summary>The pages in the navigation pane, in its order.</summary>
    private NavItem[] NavItems => [_addNav, _statusNav, _settingsNav, _troubleshootingNav, _generalNav, _aboutNav];

    private Panel[] Pages => [_addPage, _statusPage, _settingsPage, _troubleshootingPage, _generalPage, _aboutPage];

    /// <summary>A line between the parts of the navigation pane.</summary>
    private sealed class NavLine : Control
    {
        public NavLine()
        {
            Dock = DockStyle.Top;
            Height = 13;
            Margin = Padding.Empty;
            TabStop = false;
            SetStyle(ControlStyles.Selectable, false);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using var line = new Pen(Theme.CardBorder);
            e.Graphics.DrawLine(line, 0, Height / 2, Width, Height / 2);
        }
    }

    private void ShowPage()
    {
        var page = Pages[Math.Max(0, Array.FindIndex(NavItems, i => i.Checked))];
        _pages.SuspendLayout();
        foreach (Control other in _pages.Controls)
        {
            other.Visible = other == page;
        }

        _pages.ResumeLayout(performLayout: true);
    }

    /// <summary>
    /// Sizes that follow the font, and pictures drawn for the screen's scale:
    /// again whenever the window moves to a screen with another scale.
    /// </summary>
    private void ApplyMetrics()
    {
        // A new scale changes the font and the DPI: both say so.
        if ((DeviceDpi, Font.Height) == _metrics)
        {
            return;
        }

        _metrics = (DeviceDpi, Font.Height);
        using var batch = Theme.OneLayout(this);
        var glyphs = Theme.Icons(Font);
        foreach (var item in NavItems)
        {
            item.GlyphFont?.Dispose();
            item.GlyphFont = glyphs is null ? null : (Font)glyphs.Clone();
            item.Invalidate();
        }

        glyphs?.Dispose();

        FitNavigation();

        // Measured in this screen's pixels, so after the window scaled what it holds.
        foreach (var page in Pages)
        {
            Theme.LineUpCaptions(page);
        }

        _indicator = null; // drawn again at the new size
        if (Drive.Latest is { } latest)
        {
            ShowIndicator(latest);
        }

        using (var icon = AppIcon.Load(Square(48)))
        {
            _aboutIcon.Image = Swap(_aboutIcon.Image, icon.ToBitmap());
        }

        FitActivityColumns();
    }

    private Size Square(int logical) => new(LogicalToDeviceUnits(logical), LogicalToDeviceUnits(logical));

    private static Image Swap(Image? old, Image image)
    {
        old?.Dispose();
        return image;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (IsHandleCreated)
        {
            ApplyMetrics();
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyMetrics();
    }

    /// <summary>Showing it does not take the focus; the app activates it when the user asked for it.</summary>
    protected override bool ShowWithoutActivation => true;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ApplyMetrics();
        FitToScreen();
        _placed = true;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);

        // Shown again after the screens changed: back onto one.
        if (Visible && _placed && !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(Bounds)))
        {
            FitToScreen();
        }
    }

    /// <summary>
    /// Before the window first opens: on the screen with the pointer (where
    /// the notification area icon was clicked), so it opens at that screen's
    /// scale.
    /// </summary>
    public void PlaceOn(Screen screen)
    {
        if (!_placed)
        {
            var area = screen.WorkingArea;
            Location = new Point(area.Left + (area.Width / 4), area.Top + (area.Height / 4));
        }
    }

    /// <summary>
    /// As big as the pages want, in this screen's pixels: the navigation pane
    /// beside a page 40 lines of text wide (640 pixels at 100%), as tall as
    /// the taller of the pages with fields; never more than nine tenths of the screen, never
    /// less than what keeps every page usable. Centred on the screen.
    /// </summary>
    private void FitToScreen()
    {
        var area = Screen.FromControl(this).WorkingArea;
        var line = Font.Height;
        var page = Theme.PagePadding.Horizontal;

        var smallest = SizeFromClientSize(new Size(_nav.Width + LogicalToDeviceUnits(page) + (line * 26), line * 28));
        var wanted = SizeFromClientSize(new Size(
            _nav.Width + LogicalToDeviceUnits(page) + (line * 40),
            Math.Clamp(SettingsHeight(LogicalToDeviceUnits(page) + (line * 40)), line * 34, line * 44)));

        var most = new Size(area.Width * 9 / 10, area.Height * 9 / 10);
        MinimumSize = new Size(Math.Min(smallest.Width, most.Width), Math.Min(smallest.Height, most.Height));
        var size = new Size(Math.Clamp(wanted.Width, MinimumSize.Width, most.Width), Math.Clamp(wanted.Height, MinimumSize.Height, most.Height));
        Bounds = new Rectangle(
            area.Left + ((area.Width - size.Width) / 2),
            area.Top + ((area.Height - size.Height) / 2),
            size.Width,
            size.Height);
    }

    // --- showing the state ---------------------------------------------------

    public void ShowStatusPage() => _statusNav.Checked = true;

    public void ShowSettingsPage() => _settingsNav.Checked = true;

    public void ShowTroubleshootingPage() => _troubleshootingNav.Checked = true;

    public void ShowGeneralPage() => _generalNav.Checked = true;

    /// <summary>The drive that the Status, Settings and Troubleshooting pages are about.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IDrive Drive { get; private set; }

    /// <summary>Another drive was chosen: its files are asked for.</summary>
    public event Action? DriveChosen;

    /// <summary>To a drive and a page, when given.</summary>
    public void Go(IDrive? drive, WindowPage? page)
    {
        if (drive is not null && _app.Drives.Contains(drive) && !Choose(drive))
        {
            return;
        }

        if (page is { } to)
        {
            (to == WindowPage.Settings ? _settingsNav : _statusNav).Checked = true;
        }
    }

    /// <summary>Shows another drive, unless the user would rather keep what they typed for this one.</summary>
    private bool Choose(IDrive drive)
    {
        if (drive == Drive)
        {
            return true;
        }

        if (Edited && !_app.Ask(
                "Unsaved changes",
                $"What you changed in the settings of {Drive.Name} is not saved. Show {drive.Name} and discard the changes?"))
        {
            _drives.FocusChosen();
            return false;
        }

        Turn(drive);
        return true;
    }

    private void Turn(IDrive drive)
    {
        using var batch = Theme.OneLayout(this);
        Drive = drive;
        _drives.Chosen = drive;

        // Nothing of the one before stays.
        _fields.Forget();
        _driveSave.Clear();
        _shownActivity = (-1, default);
        ShowTransfers(null);
        ShowChosen();
        DriveChosen?.Invoke();
    }

    /// <summary>Lists the drives there are now, and shows the one chosen as it is.</summary>
    public void ShowDrives()
    {
        using var batch = Theme.OneLayout(this);
        _drives.Show(_app.Drives);
        FitNavigation();

        // The first is set up on its Settings page. What the environment sets
        // is the only drive there is.
        var add = !OnlyOneToSetUp && _app.Drives[0].Settings.FromEnvironment.Count == 0;
        _addNav.Visible = _belowDrives.Visible = add;
        _drives.Margin = new Padding(0, 0, 0, add ? LogicalToDeviceUnits(2) : LogicalToDeviceUnits(8));
        if (!add && _addNav.Checked)
        {
            ShowStatusPage();
        }

        if (_app.Drives.Contains(Drive))
        {
            _drives.Chosen = Drive;
            ShowChosen();
        }
        else
        {
            // Not to the settings of another one: they look the same.
            Turn(_app.Drives[0]);
            if (_settingsNav.Checked)
            {
                ShowStatusPage();
            }
        }
    }

    /// <summary>Wide enough for the longest page name, and for a remote's name; beside a scroll bar too.</summary>
    private void FitNavigation()
    {
        _drives.Fit();
        var items = NavItems.Max(i => i.GetPreferredSize(Size.Empty).Width);
        var scrollBar = _app.Drives.Count > DriveRows.Most ? SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi) : 0;
        _nav.Width = Math.Max(items, (Font.Height * 10) + scrollBar) + _nav.Padding.Horizontal;
    }

    /// <summary>Shows a drive as it is now.</summary>
    public void ShowDrive(IDrive drive)
    {
        using var batch = Theme.OneLayout(this);
        _drives.Show(drive);
        if (drive == Drive)
        {
            ShowChosen();
        }
        else
        {
            ShowIdle();
        }
    }

    /// <summary>Shows how far a drive's "Sync now" is, and no more: this comes often.</summary>
    public void ShowCheck(IDrive drive)
    {
        _drives.Show(drive);
        if (drive == Drive)
        {
            ShowProgress();
        }
    }

    private void ShowChosen()
    {
        UseWaitCursor = Drive.Doing is not null;
        if (Drive.Latest is { } snapshot)
        {
            ShowIndicator(snapshot);
            ShowStatus(snapshot);
            ShowTroubleshooting(snapshot);
            ShowAbout(snapshot);
            ShowSettingsState(snapshot);
            ShowGeneral();
        }

        ShowIdle();
    }

    /// <summary>Nothing is under way with any drive: what concerns all of them can be done.</summary>
    private bool AllIdle => _app.Drives.All(drive => drive.Idle);

    private void ShowIdle()
    {
        _installUpdate.Enabled = _updateNow.Enabled = AllIdle;
        ShowRcloneButtons();
    }

    /// <summary>What stands below a drive's name: its remote, or how far a "Sync now" is, in the few words there is room for.</summary>
    private static string LineOf(IDrive drive) => drive.Checked is { } percent ? $"Checking ({percent}%)" : Shortened(RemoteOf(drive));

    private static string RemoteOf(IDrive drive) =>
        drive.Latest is { } latest && (latest.Settings.HasRemote || latest.Status is not null) ? latest.Remote
        : drive.Settings.HasRemote ? drive.Settings.Remote.Value
        : drive.Latest is { NotSetUp: false } ? "Settings problem"
        : "Not set up";

    /// <summary>A long remote by its name and the last folder of its path: "photos:…/edited".</summary>
    private static string Shortened(string remote)
    {
        const int Most = 28;
        var colon = remote.IndexOf(':');
        if (remote.Length <= Most || colon < 0)
        {
            return remote;
        }

        var last = remote[(colon + 1)..].TrimEnd('/').Split('/')[^1];
        return $"{remote[..(colon + 1)]}…/{last}";
    }

    /// <summary>The drive's state as the notification area icon's picture, on the Status page.</summary>
    private void ShowIndicator(DriveSnapshot snapshot)
    {
        var indicator = snapshot.Indicator;
        if (indicator == _indicator)
        {
            return;
        }

        _indicator = indicator;
        _heroIcon.Image = Swap(_heroIcon.Image, TrayIcons.Draw(indicator, Square(48)));
    }

    /// <summary>
    /// In the colours the app draws with now, once it turned light or dark
    /// (see <see cref="Theme.UseColorMode"/>), keeping all it shows and all
    /// that is typed in it.
    /// </summary>
    public void FollowColorMode()
    {
        Theme.FollowColorMode(this);
        _updateBar.BackColor = UpdateBarColor;
    }

    /// <summary>Closes for real: the app is exiting.</summary>
    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    // --- shared pieces ---------------------------------------------------------

    /// <summary>A page: a heading for each card, in a column that scrolls when the window is short.</summary>
    private static (Panel Page, TableLayoutPanel Column) Page()
    {
        var page = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Page, Visible = false };
        var column = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Padding = Theme.PagePadding,
            BackColor = Theme.Page,
        };
        Theme.HoldWhileBuilding(page);
        Theme.HoldWhileBuilding(column);
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.Controls.Add(column);
        return (page, column);
    }

    private static void Add(TableLayoutPanel column, params Control[] rows)
    {
        foreach (var row in rows)
        {
            column.RowCount++;
            column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            column.Controls.Add(row, 0, column.RowCount - 1);
        }
    }

    private Label Heading(string text) => Theme.Heading(text, _headingFont);

    internal static Color ColorOf(Health health) => health switch
    {
        Health.Good => Theme.Good,
        Health.Busy => Theme.Busy,
        Health.Problem => Theme.Problem,
        _ => SystemColors.ControlText,
    };

    private static string SourceText(string? source) => source switch
    {
        nameof(RcloneSource.Chosen) => "chosen on the General page",
        nameof(RcloneSource.Path) => "found on PATH",
        nameof(RcloneSource.Downloaded) => "downloaded from rclone.org",
        _ => "found",
    };

    /// <summary>"3.1 GB used, 6.9 GB free of 10 GB", or why there is no number.</summary>
    internal static string SpaceText(RemoteInfo info)
    {
        if (info.Space is not { } space || (space.Total, space.Used, space.Free) == (null, null, null))
        {
            return info.SpaceProblem ?? "Not reported by the server.";
        }

        var parts = new List<string>();
        if (space.Used is { } used)
        {
            parts.Add($"{FormatBytes(used)} used");
        }

        if (space.Free is { } free)
        {
            parts.Add($"{FormatBytes(free)} free");
        }

        var text = string.Join(", ", parts);
        return space.Total is { } total
            ? text.Length == 0 ? $"{FormatBytes(total)} in all" : $"{text} of {FormatBytes(total)}"
            : text;
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Format(CultureInfo.CurrentCulture, "{0:N0} bytes", bytes)
            : string.Format(CultureInfo.CurrentCulture, "{0:N1} {1}", value, units[unit]);
    }

    /// <summary>Lists in the look Explorer gives its own: a soft highlight, no lines.</summary>
    private static void UseExplorerLook(Control control)
    {
        control.HandleCreated += (_, _) => SetWindowTheme(control.Handle, "Explorer", null);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string? subApplication, string? idList);
}
