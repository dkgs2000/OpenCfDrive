using System.Drawing.Drawing2D;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The notification area icon's menu, in the look of the app's window (see
/// <see cref="Theme"/>): how the drive is doing on top, with the icon's own
/// picture, then what can be done, each with its glyph, a soft round
/// highlight under the pointer and round corners as Windows 11's own menus
/// have. With several drives, as in Nextcloud's: a line for each, with the
/// same in a submenu. High contrast keeps the system's colours.
/// </summary>
internal sealed class TrayMenu : ContextMenuStrip
{
    private readonly IDriveApp _app;
    private readonly TrayMenuHeader _header = new();
    private readonly List<DriveItems> _drives = [];
    private Font? _glyphs;

    public TrayMenu(IDriveApp app)
    {
        _app = app;
        Font = SystemFonts.MessageBoxFont ?? Control.DefaultFont;
        BackColor = Theme.Card;
        ForeColor = SystemColors.ControlText;
        Padding = new Padding(LogicalToDeviceUnits(4));
        ShowImageMargin = true;
        ShowCheckMargin = false;
        Renderer = new TrayMenuRenderer(this);
        OpenWindow.Font = new Font(Font, FontStyle.Bold);
        OpenWindow.Click += (_, _) => _app.ShowWindow();
        InstallUpdate.Click += async (_, _) => await _app.InstallUpdateAsync();
    }

    /// <summary>What can be done with one drive.</summary>
    private sealed class DriveItems
    {
        private readonly IDriveApp _app;
        private readonly DriveLine? _line;

        /// <param name="several">It has a line of its own, with the rest in its submenu.</param>
        public DriveItems(IDriveApp app, IDrive drive, bool several)
        {
            _app = app;
            Drive = drive;
            NotSynced.Click += (_, _) => _app.ShowWindow(drive, WindowPage.Status);
            Conflicts.Click += (_, _) => _app.ShowWindow(drive, WindowPage.Status);
            OpenFolder.Click += (_, _) => drive.OpenFolder();
            SyncNow.Click += async (_, _) =>
            {
                if (drive.Checking)
                {
                    drive.CancelSyncNow();
                    return;
                }

                await drive.SyncNowAsync();
            };
            Start.Click += async (_, _) => await drive.StartAsync();
            Stop.Click += async (_, _) => await drive.StopAsync();
            Restart.Click += async (_, _) => await drive.RestartAsync();
            OpenLog.Click += (_, _) => drive.OpenLog();
            if (several)
            {
                OpenFolder.Text = "Open the folder";
                _line = new DriveLine();
                _line.DropDownItems.AddRange(
                [
                    NotSynced, Conflicts, OpenFolder, new ToolStripSeparator(),
                    SyncNow, Start, Stop, Restart, new ToolStripSeparator(),
                    OpenLog,
                ]);
            }
        }

        public IDrive Drive { get; }

        public ToolStripItem? Line => _line;

        /// <summary>Shown while files could not be synced: the Status page lists them, and why.</summary>
        public ToolStripMenuItem NotSynced { get; } = Item("See the files not synced", Theme.WarningGlyph);

        /// <summary>Shown while there are conflicts to settle: the Status page lists them, and what to do.</summary>
        public ToolStripMenuItem Conflicts { get; } = Item("See the conflicts", Theme.WarningGlyph);

        public ToolStripMenuItem OpenFolder { get; } = Item("Open the OpenCfDrive folder", Theme.FolderGlyph);

        public ToolStripMenuItem SyncNow { get; } = Item(TrayApp.SyncNowText, Theme.SyncGlyph);

        public ToolStripMenuItem Start { get; } = Item("Start syncing", Theme.PlayGlyph);

        public ToolStripMenuItem Stop { get; } = Item("Stop syncing", Theme.StopGlyph);

        public ToolStripMenuItem Restart { get; } = Item("Restart syncing", Theme.RestartGlyph);

        public ToolStripMenuItem OpenLog { get; } = Item("View the log", Theme.DocumentGlyph);

        /// <summary>What is said and offered for the drive as it is now.</summary>
        public void Show()
        {
            var (latest, busy) = (Drive.Latest, Drive.Busy);

            // Only when the service says which (one from before does not).
            var failing = Math.Max(latest?.Status?.Activity?.NotSynced ?? 0, latest?.Status?.NotSynced?.Count ?? 0);
            NotSynced.Visible = latest?.Status?.NotSynced is { Count: > 0 };
            NotSynced.Text = failing == 1 ? "See the file not synced, and why" : $"See the {failing:N0} files not synced, and why";
            var conflicts = Math.Max(latest?.Status?.Activity?.Conflicts ?? 0, latest?.Status?.Conflicts?.Count ?? 0);
            Conflicts.Visible = latest?.Status?.Conflicts is { Count: > 0 };
            Conflicts.Text = conflicts == 1 ? "See the conflict, and what to do" : $"See the {conflicts:N0} conflicts, and what to do";

            OpenFolder.Enabled = latest is not null && Directory.Exists(latest.Settings.SyncRoot.Value);
            var running = latest?.Running ?? false;
            (SyncNow.Text, SyncNow.Tag) = Drive.Checking ? (TrayApp.CancelCheckText, Theme.CloseGlyph) : (TrayApp.SyncNowText, Theme.SyncGlyph);
            SyncNow.Enabled = !busy && (Drive.Checking || latest is { CanSyncNow: true });
            Start.Enabled = !busy && latest is { Running: false, Entry.MayRun: true };
            Stop.Enabled = !busy && running;
            Restart.Enabled = !busy && latest is { Running: true, Entry.MayRun: true };
            OpenLog.Enabled = latest is not null;
            if (_line is not null)
            {
                Start.Visible = !running;
                Stop.Visible = Restart.Visible = running;
                _line.Show(Drive);
            }
        }
    }

    /// <summary>What a double click on the icon would do: bold, as Windows marks it.</summary>
    public ToolStripMenuItem OpenWindow { get; } = Item("Status and settings", Theme.SettingsGlyph);

    public ToolStripMenuItem InstallUpdate { get; } = Item("Restart and update", Theme.DownloadGlyph);

    public ToolStripMenuItem Exit { get; } = Item("Exit", Theme.CloseGlyph);

    /// <summary>The icons' font at the menu's scale, or null without one.</summary>
    internal Font? Glyphs => _glyphs ??= Theme.Icons(Font, 7f / 6);

    /// <summary>
    /// What the menu says and offers for the drives as they are now. Before
    /// the first time it is empty, and Windows Forms opens no empty menu.
    /// </summary>
    public void Follow()
    {
        if (!_drives.Select(items => items.Drive).SequenceEqual(_app.Drives))
        {
            Build();
        }

        foreach (var items in _drives)
        {
            items.Show();
        }

        var latest = _app.Drives[0].Latest;
        var (health, headline, _) = latest?.Summary ?? (Health.Idle, "Checking...", "");
        _header.Show(
            headline,
            latest?.Settings.HasRemote == true ? latest.Remote : "OpenCfDrive",
            SystemInformation.HighContrast ? SystemColors.MenuText : MainForm.ColorOf(health),
            latest?.Indicator ?? DriveIndicator.NotSetUp);

        var update = _app.UpdateStatus;
        InstallUpdate.Visible = update.Stage == UpdateStage.Ready;
        InstallUpdate.Text = update.Available is { } version ? $"Restart and update to {GitHubReleases.Format(version)}" : "Restart and update";
        InstallUpdate.Enabled = !_app.Drives.Any(drive => drive.Busy);
        Exit.Text = _app.Drives.Any(drive => drive.Latest is { Running: true }) ? "Exit (syncing continues)" : "Exit";
    }

    /// <summary>The lines for the drives there are now.</summary>
    private void Build()
    {
        // The window's lines are used again; what belongs to a drive goes.
        ToolStripItem[] kept = [_header, OpenWindow, InstallUpdate, Exit];
        var gone = Items.Cast<ToolStripItem>().Except(kept).ToList();
        Items.Clear();
        gone.ForEach(item => item.Dispose());
        _drives.Clear();
        _drives.AddRange(_app.Drives.Select(drive => new DriveItems(_app, drive, several: _app.Drives.Count > 1)));
        if (_drives is [var only])
        {
            Items.AddRange(
            [
                _header, new ToolStripSeparator(),
                only.NotSynced, only.Conflicts, only.OpenFolder, OpenWindow, new ToolStripSeparator(),
                only.SyncNow, only.Start, only.Stop, only.Restart, new ToolStripSeparator(),
                only.OpenLog, InstallUpdate, Exit,
            ]);
        }
        else
        {
            foreach (var items in _drives)
            {
                Items.Add(items.Line!);
                Dress((ToolStripDropDownMenu)((ToolStripMenuItem)items.Line!).DropDown);
            }

            Items.AddRange([new ToolStripSeparator(), OpenWindow, InstallUpdate, Exit]);
        }
    }

    /// <summary>A submenu in the menu's look; it draws with the menu's renderer already.</summary>
    private void Dress(ToolStripDropDownMenu submenu)
    {
        submenu.Font = Font;
        submenu.BackColor = BackColor;
        submenu.ForeColor = ForeColor;
        submenu.Padding = Padding;
        submenu.ShowImageMargin = true;
        submenu.ShowCheckMargin = false;
        submenu.HandleCreated += (_, _) => RoundCorners(submenu.Handle);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RoundCorners(Handle);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _glyphs?.Dispose();
        _glyphs = null;
        base.OnFontChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _glyphs?.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Windows 11's round corners; earlier ones have none, and the call says so.</summary>
    internal static bool RoundCorners(IntPtr window)
    {
        const int DwmwaWindowCornerPreference = 33;
        var round = 2;
        return Theme.DwmSetWindowAttribute(window, DwmwaWindowCornerPreference, ref round, sizeof(int)) >= 0;
    }

    // The glyph goes in the item's Tag: the renderer draws it, so it takes
    // the item's colour and follows the menu's scale.
    private static ToolStripMenuItem Item(string text, string glyph) => new(text) { Tag = glyph };

    /// <summary>One of several drives: its state in the glyphs' column, its name, and what can be done with it in a submenu.</summary>
    internal sealed class DriveLine : ToolStripMenuItem
    {
        /// <summary>The menu does not get as wide as the longest name.</summary>
        private const int Longest = 40;

        private DriveIndicator _indicator;
        private Bitmap? _picture;

        public void Show(IDrive drive)
        {
            _indicator = DriveTexts.IndicatorOf(drive);
            Text = DriveTexts.Cut(drive.Name, Longest);
            AccessibleName = $"{drive.Name}, {DriveTexts.State(drive)}";
            _picture?.Dispose();
            _picture = null;
            Invalidate();
        }

        /// <param name="column">Where the other lines have their glyph.</param>
        public void DrawPicture(Graphics g, Rectangle column)
        {
            var size = Font.Height * 5 / 4;
            if (_picture is null || _picture.Width != size)
            {
                _picture?.Dispose();
                _picture = TrayIcons.Draw(_indicator, new Size(size, size));
            }

            g.DrawImageUnscaled(_picture, column.Left + ((column.Width - size) / 2), column.Top + ((column.Height - size) / 2));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _picture?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>The drive's picture, how it is doing, and which remote.</summary>
    private sealed class TrayMenuHeader : ToolStripItem
    {
        private string _headline = "OpenCfDrive";
        private string _remote = "";
        private Color _color = SystemColors.ControlText;
        private DriveIndicator _indicator = DriveIndicator.NotSetUp;
        private Bitmap? _picture;

        public TrayMenuHeader()
        {
            AutoSize = true;
            AccessibleRole = AccessibleRole.StaticText;
        }

        public override bool CanSelect => false;

        public void Show(string headline, string remote, Color color, DriveIndicator indicator)
        {
            (_headline, _remote, _color) = (headline, remote, color);
            if (indicator != _indicator)
            {
                _indicator = indicator;
                _picture?.Dispose();
                _picture = null;
            }

            AccessibleName = $"{headline}, {remote}";
            Text = AccessibleName;
            Invalidate();
        }

        private int Icon => Font.Height * 2;

        private int Gap => Font.Height * 3 / 4;

        public override Size GetPreferredSize(Size constrainingSize)
        {
            using var bold = new Font(Font, FontStyle.Bold);
            var headline = TextRenderer.MeasureText(_headline, bold, Size.Empty, TextFormatFlags.NoPrefix);
            var remote = TextRenderer.MeasureText(_remote, Font, Size.Empty, TextFormatFlags.NoPrefix);

            // A long remote is cut with an ellipsis rather than widening the menu without end.
            var text = Math.Min(Math.Max(headline.Width, remote.Width), Font.Height * 18);
            return new Size(Icon + text, Icon + (Gap * 2));
        }

        /// <summary>
        /// Drawn by the menu, across all of it: the item itself starts after
        /// the column of the glyphs.
        /// </summary>
        public void Draw(Graphics g, int width)
        {
            var picture = _picture is { } made && made.Width == Icon ? made : _picture = Redraw();
            g.DrawImageUnscaled(picture, Gap, Bounds.Top + ((Height - Icon) / 2));

            var left = (Gap * 2) + Icon;
            var line = Font.Height + 1;
            var top = Bounds.Top + ((Height - (line * 2)) / 2);
            using var bold = new Font(Font, FontStyle.Bold);
            const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, _headline, bold, new Rectangle(left, top, width - left - Gap, line), _color, Flags);
            TextRenderer.DrawText(g, _remote, Font, new Rectangle(left, top + line, width - left - Gap, line), Theme.Subtle, Flags);
        }

        private Bitmap Redraw()
        {
            _picture?.Dispose();
            return TrayIcons.Draw(_indicator, new Size(Icon, Icon));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _picture?.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class TrayMenuRenderer(TrayMenu menu) : ToolStripRenderer
    {
        private int Inset => menu.LogicalToDeviceUnits(1);

        protected override void InitializeItem(ToolStripItem item)
        {
            base.InitializeItem(item);
            if (item is ToolStripMenuItem)
            {
                // Room around each line to point at, as Windows 11's menus have.
                item.Padding = new Padding(0, menu.LogicalToDeviceUnits(4), 0, menu.LogicalToDeviceUnits(4));
            }
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(menu.BackColor);
            if (e.ToolStrip == menu && menu.Items.Contains(menu._header))
            {
                menu._header.Draw(e.Graphics, menu.Width);
            }
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // No band behind the glyphs.
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(Theme.CardBorder);
            e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled)
            {
                return;
            }

            var bounds = new RectangleF(Inset + 0.5f, 0.5f, e.Item.Width - (Inset * 2) - 1, e.Item.Height - 1);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var highlight = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Highlight : Theme.Shade(Theme.Card, 0.18f));
            using var path = Card.RoundRectangle(bounds, menu.LogicalToDeviceUnits(4));
            e.Graphics.FillPath(highlight, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = ColorOf(e.Item);
            var column = new Rectangle(0, 0, e.TextRectangle.Left, e.Item.Height);
            if (e.Item is DriveLine line)
            {
                line.DrawPicture(e.Graphics, column);
            }
            else if (e.Item.Tag is string glyph && menu.Glyphs is { } glyphs)
            {
                TextRenderer.DrawText(
                    e.Graphics, glyph, glyphs, column, e.TextColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }

            TextRenderer.DrawText(
                e.Graphics, e.Text, e.TextFont, new Rectangle(e.TextRectangle.Left, 0, e.Item.Width - e.TextRectangle.Left, e.Item.Height),
                e.TextColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            if (e.Item is not null)
            {
                e.ArrowColor = ColorOf(e.Item);
            }

            base.OnRenderArrow(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(Theme.CardBorder);
            var y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 0, y, e.Item.Width, y);
        }

        private static Color ColorOf(ToolStripItem item) =>
            !item.Enabled ? SystemColors.GrayText
            : item.Selected && SystemInformation.HighContrast ? SystemColors.HighlightText
            : SystemColors.ControlText;
    }
}
