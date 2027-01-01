using System.Drawing.Drawing2D;
using System.Globalization;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>
/// What a click on the notification area icon opens, as OneDrive's and
/// Nextcloud's do: how the drive is doing, its problems (files not synced,
/// and conflicts), the files on their way and those lately sent or
/// downloaded, and the things done most. It stands at the
/// taskbar and goes when something else is clicked. With several drives they
/// are listed on top, and the rest is about the one chosen: at first the one
/// that needs the user's attention, if one does.
/// </summary>
internal sealed class TrayFlyout : Form
{
    private readonly IDriveApp _app;
    private readonly GlyphButton _settings = new("Settings", Theme.SettingsGlyph, showText: false);
    private readonly GlyphButton _folder = new("Open folder", Theme.FolderGlyph);
    private readonly GlyphButton _sync = new(TrayApp.SyncNowText, Theme.SyncGlyph);
    private readonly GlyphButton _status = new("Status", Theme.InfoGlyph);
    private readonly TransferListBox _list = new();

    // With several drives, in the place of what is said about the only one.
    private readonly DriveRows? _rows;
    private readonly Label _nothing = new()
    {
        TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Theme.Subtle,
        BackColor = Theme.Card,
        UseMnemonic = false,
    };

    private Font? _heading;
    private string _headline = "Checking...";
    private string _detail = "";
    private Color _color = SystemColors.ControlText;
    private int? _progress;
    private DriveIndicator _indicator = DriveIndicator.NotSetUp;
    private Bitmap? _picture;
    private Point _near;
    private TransferList? _transfers;
    private long _syncPressed;
    private IReadOnlyList<NotSyncedItem> _notSynced = [];
    private IReadOnlyList<ConflictItem> _conflicts = [];

    public TrayFlyout(IDriveApp app)
    {
        _app = app;
        Drive = DriveTexts.ToShow(app.Drives);
        Text = "OpenCfDrive";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Card;
        DoubleBuffered = true;
        _settings.Click += (_, _) => Go(() => _app.ShowWindow(Drive, WindowPage.Settings));
        _folder.Click += (_, _) => Go(Drive.OpenFolder);
        _status.Click += (_, _) => Go(() => _app.ShowWindow(Drive, app.Drives.Count > 1 ? WindowPage.Status : null));
        _sync.Click += async (_, _) => await SyncOrCancelAsync();
        _list.Chosen += transfer => Go(() => Drive.ShowItem(transfer.Path));
        _list.TabIndex = 0;
        Controls.AddRange([_list, _nothing, _folder, _sync, _status, _settings]);
        if (app.Drives.Count > 1)
        {
            _rows = new DriveRows(DriveTexts.State, drive => Go(() => _app.ShowWindow(drive, WindowPage.Settings))) { BackColor = Theme.Card };
            _rows.Picked += Choose;
            _rows.Show(app.Drives);
            _rows.Chosen = Drive;
            Controls.Add(_rows);
            _settings.Visible = false;
        }

        ShowTransfers(null);
        ShowDrive(Drive);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    /// <summary>The drive whose files it lists, and that its buttons are about.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IDrive Drive { get; private set; }

    /// <summary>Another drive was chosen: its files are asked for.</summary>
    public event Action? DriveChosen;

    private void Choose(IDrive drive)
    {
        if (drive == Drive)
        {
            return;
        }

        Drive = drive;
        _rows!.Chosen = drive;
        (_notSynced, _conflicts) = ([], []);
        ShowTransfers(null);
        _nothing.Text = ""; // until they are here
        ShowDrive(drive);
        DriveChosen?.Invoke();
    }

    /// <summary>
    /// While the server is checked, the button that started it ends it. Not
    /// with the second half of a double click, which would end it at once.
    /// </summary>
    private async Task SyncOrCancelAsync()
    {
        if (!Drive.Checking)
        {
            _syncPressed = Environment.TickCount64;
            await Drive.SyncNowAsync();
        }
        else if (Environment.TickCount64 - _syncPressed > SystemInformation.DoubleClickTime)
        {
            Drive.CancelSyncNow();
        }
    }

    /// <summary>When it went away, in <see cref="Environment.TickCount64"/>: the click that closes it must not open it again.</summary>
    public long HiddenAt { get; private set; }

    internal TransferListBox List => _list;

    /// <summary>Shows a drive as it is now.</summary>
    public void ShowDrive(IDrive drive)
    {
        _rows?.Show(drive);
        if (drive == Drive && drive.Latest is { } latest)
        {
            ShowSnapshot(latest);
        }
    }

    private void ShowSnapshot(DriveSnapshot snapshot)
    {
        var (health, headline, detail) = snapshot.Summary;
        (_headline, _color) = (headline, SystemInformation.HighContrast ? SystemColors.WindowText : MainForm.ColorOf(health));
        _progress = Drive.Progress;

        // The drive's own problem first. Then what it does now, which says
        // more than that it is connected. Files that could not be synced and
        // conflicts are listed first: the headline counts them.
        var activity = snapshot.Status?.Activity;
        var notSynced = snapshot.Status?.NotSynced ?? [];
        var conflicts = snapshot.Status?.Conflicts ?? [];
        var quiet = activity is { Busy: false, Waiting: 0 } && snapshot.Status!.State == ServiceState.Syncing;
        _detail = health == Health.Problem ? detail
            : quiet && activity!.Conflicts > 0 && conflicts.Count > 0 ? SeeBelowWhatToDo
            : quiet && activity!.NotSynced > 0 && notSynced.Count > 0 ? SeeBelow
            : activity?.Describe() is { Length: > 0 } doing ? doing
            : health == Health.Good ? snapshot.Remote : detail;
        if (Drive.Checking)
        {
            _detail = DriveTexts.Checking(Drive);
        }

        if (!notSynced.SequenceEqual(_notSynced) || !conflicts.SequenceEqual(_conflicts))
        {
            _notSynced = notSynced;
            _conflicts = conflicts;
            ShowList();
        }

        if (snapshot.Indicator != _indicator)
        {
            _indicator = snapshot.Indicator;
            _picture?.Dispose();
            _picture = null;
        }

        _folder.Enabled = Directory.Exists(snapshot.Settings.SyncRoot.Value);
        var (sync, glyph, says) = Drive.Checking ? ("Cancel", Theme.CloseGlyph, TrayApp.CancelCheckText) : (TrayApp.SyncNowText, Theme.SyncGlyph, TrayApp.SyncNowText);
        if (_sync.Text != sync)
        {
            (_sync.Glyph, _sync.Text, _sync.AccessibleName) = (glyph, sync, says);
            PerformLayout(); // the buttons are as wide as their words
        }

        _sync.Enabled = !Drive.Busy && (Drive.Checking || snapshot.CanSyncNow);
        AccessibleName = $"{(_rows is null ? "OpenCfDrive" : Drive.Name)}: {_headline}. {_detail}";
        Invalidate();
    }

    /// <summary>What the header says under a count of files not synced: they are listed.</summary>
    internal const string SeeBelow = "See below what went wrong.";

    /// <summary>The same with conflicts among them.</summary>
    internal const string SeeBelowWhatToDo = "See below what to do.";

    /// <summary>The files; null when the service does not say.</summary>
    public void ShowTransfers(TransferList? transfers)
    {
        _transfers = transfers;
        ShowList();
    }

    private void ShowList()
    {
        _list.ShowTransfers(_transfers, _notSynced, _conflicts);
        _nothing.Text = _transfers is null ? "The files you add or open show here while the sync service runs." : "The files you add or open show here.";

        // Not read back from the list: a control in a hidden window says it is not visible.
        var any = _list.Items.Count > 0;
        _list.Visible = any;
        _nothing.Visible = !any;
    }

    /// <summary>
    /// To open at the taskbar's edge nearest <paramref name="cursor"/>, whole
    /// on its screen. On that screen first: its scale gives the sizes, once
    /// the window is created there.
    /// </summary>
    public void PlaceNear(Point cursor)
    {
        _near = cursor;
        var area = Screen.FromPoint(cursor).WorkingArea;
        Location = new Point(area.Left + (area.Width / 4), area.Top + (area.Height / 4));
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromPoint(_near).WorkingArea;
        var line = Font.Height;
        _rows?.Fit();

        // Higher with several drives: the files keep their room.
        var height = (line * 32) + HeaderHeight - (IconSize + (Gap * 2));
        var size = new Size(Math.Min(line * 24, area.Width * 9 / 10), Math.Min(height, area.Height * 9 / 10));
        Bounds = new Rectangle(PlaceFor(area, size, _near, LogicalToDeviceUnits(12)), size);

        // Measured again: the lines were added at another scale, maybe.
        _list.Remeasure();
    }

    /// <summary>
    /// Where a window of <paramref name="size"/> goes for a click at
    /// <paramref name="cursor"/>: against the edge of the screen the click is
    /// nearer to (the taskbar's, wherever it is), centred on the click as far
    /// as the screen goes.
    /// </summary>
    internal static Point PlaceFor(Rectangle area, Size size, Point cursor, int gap)
    {
        var y = cursor.Y < area.Top + (area.Height / 2) ? area.Top + gap : area.Bottom - size.Height - gap;
        var x = cursor.X - (size.Width / 2);
        return new Point(
            Math.Clamp(x, area.Left + gap, Math.Max(area.Left + gap, area.Right - size.Width - gap)),
            Math.Max(area.Top, y));
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int ToolWindow = 0x80; // not in Alt+Tab
            const int DropShadow = 0x20000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= ToolWindow;
            parameters.ClassStyle |= DropShadow;
            return parameters;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        TrayMenu.RoundCorners(Handle);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        HiddenAt = Environment.TickCount64;
        Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            Hide();
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    private int Gap => Font.Height * 3 / 4;

    private int IconSize => Font.Height * 2;

    private int HeaderHeight => _rows is null ? IconSize + (Gap * 2) : _rows.Height + (Font.Height * 2 / 3);

    private int FooterHeight => Font.Height * 3;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var button = Font.Height * 2;
        _settings.Bounds = new Rectangle(ClientSize.Width - Gap - button, (HeaderHeight - button) / 2, button, button);
        if (_rows is not null)
        {
            var edge = Font.Height / 3;
            _rows.Bounds = new Rectangle(edge, edge, Math.Max(0, ClientSize.Width - (edge * 2)), _rows.Height);
        }

        _list.Bounds = new Rectangle(1, HeaderHeight + 1, Math.Max(0, ClientSize.Width - 2), Math.Max(0, ClientSize.Height - HeaderHeight - FooterHeight - 2));
        _nothing.Bounds = Rectangle.Inflate(_list.Bounds, -Font.Height, 0);

        // As wide as their words, spread over the footer.
        Control[] footer = [_folder, _sync, _status];
        var top = ClientSize.Height - FooterHeight + ((FooterHeight - button) / 2);
        var widths = footer.Select(b => b.GetPreferredSize(Size.Empty).Width).ToArray();
        var space = Math.Max(0, (ClientSize.Width - widths.Sum()) / (footer.Length + 1));
        var left = space;
        for (var i = 0; i < footer.Length; i++)
        {
            footer[i].Bounds = new Rectangle(left, top, widths[i], button);
            left += widths[i] + space;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        if (_rows is null)
        {
            DrawHeader(g);
        }

        using var pen = new Pen(Theme.CardBorder);
        g.DrawLine(pen, 0, HeaderHeight, ClientSize.Width, HeaderHeight);
        g.DrawLine(pen, 0, ClientSize.Height - FooterHeight - 1, ClientSize.Width, ClientSize.Height - FooterHeight - 1);
        g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    /// <summary>How the only drive is doing.</summary>
    private void DrawHeader(Graphics g)
    {
        var picture = _picture is { } made && made.Width == IconSize ? made : _picture = Redraw();
        g.DrawImageUnscaled(picture, Gap, Gap);

        var left = (Gap * 2) + IconSize;
        var width = _settings.Left - left - (Gap / 2);
        var line = Font.Height + 1;
        const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        var heading = _heading ??= Theme.Heading(Font);
        var tall = TextRenderer.MeasureText("X", heading).Height;
        var top = (HeaderHeight - (tall + line)) / 2;
        TextRenderer.DrawText(g, _headline, heading, new Rectangle(left, top, width, tall), _color, Flags | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, _detail, Font, new Rectangle(left, top + tall, width, line), Theme.Subtle, Flags | TextFormatFlags.NoPadding);
        if (_progress is { } percent)
        {
            DriveBar.Draw(g, new Rectangle(left, top + tall + line + LogicalToDeviceUnits(2), width, LogicalToDeviceUnits(DriveBar.Thickness)), percent, Theme.Accent, BackColor);
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _heading?.Dispose();
        _heading = null;
        base.OnFontChanged(e);
    }

    private Bitmap Redraw()
    {
        _picture?.Dispose();
        return TrayIcons.Draw(_indicator, new Size(IconSize, IconSize));
    }

    private void Go(Action action)
    {
        Hide();
        action();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _picture?.Dispose();
            _heading?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>A flat button: a glyph, and its words beside it.</summary>
internal sealed class GlyphButton : Button
{
    private readonly bool _showText;
    private Font? _glyphs;
    private bool _hover;

    public GlyphButton(string text, string glyph, bool showText = true)
    {
        (Glyph, _showText) = (glyph, showText);
        Text = text;
        AccessibleName = text;
        Cursor = Cursors.Hand;

        // Drawn here, light or dark: in dark mode WinForms leaves a standard
        // button to Windows, which would draw it instead.
        FlatStyle = FlatStyle.Flat;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    /// <summary>Drawn with the words: set it before them, which has it drawn anew.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Glyph { get; set; }

    public override Size GetPreferredSize(Size proposedSize) =>
        new((Font.Height * 2) + (_showText ? TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix).Width + (Font.Height / 2) : 0), Font.Height * 2);

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _glyphs?.Dispose();
        _glyphs = null;
        base.OnFontChanged(e);
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.Clear((Parent as ChoiceItem)?.Back ?? Parent?.BackColor ?? Theme.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_hover && Enabled)
        {
            using var highlight = new SolidBrush(Theme.Hover);
            using var path = Card.RoundRectangle(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), LogicalToDeviceUnits(4));
            g.FillPath(highlight, path);
        }

        var color = Enabled ? SystemColors.ControlText : SystemColors.GrayText;
        var icon = new Rectangle(0, 0, Font.Height * 2, Height);
        if ((_glyphs ??= Theme.Icons(Font, 7f / 6)) is { } glyphs)
        {
            TextRenderer.DrawText(g, Glyph, glyphs, icon, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        if (_showText)
        {
            TextRenderer.DrawText(g, Text, Font, new Rectangle(icon.Right, 0, Width - icon.Right, Height), color, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }

        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(SystemColors.ControlText, LogicalToDeviceUnits(1));
            using var outline = Card.RoundRectangle(new RectangleF(1, 1, Width - 3, Height - 3), LogicalToDeviceUnits(4));
            g.DrawPath(focus, outline);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _glyphs?.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// The files that could not be synced, the conflicts, the files on their way,
/// and those lately sent or downloaded. A list box underneath, so the arrow keys, the wheel and screen readers work as in any
/// list; each line is drawn in memory first, so one that changes every second
/// does not flicker.
/// </summary>
internal sealed class TransferListBox : ListBox
{
    private readonly FileIcons _icons = new();
    private int _hot = -1;
    private int _measuredWidth = -1;

    public TransferListBox()
    {
        DrawMode = DrawMode.OwnerDrawVariable;
        BorderStyle = BorderStyle.None;
        BackColor = Theme.Card;
        IntegralHeight = false;
        AccessibleName = "Recent files";
    }

    /// <summary>A line was clicked, or Enter pressed on it.</summary>
    public event Action<Transfer>? Chosen;

    /// <summary>The lines were measured anew (others, another width or scale): see <see cref="HeightOfLines"/>.</summary>
    public event Action? Measured;

    /// <summary>A line of the list, and the heading above the first of each part.</summary>
    /// <param name="IsProblem">A file or folder that could not be synced, or a conflict: its folder is said too.</param>
    internal sealed record Row(Transfer Transfer, string? Heading, bool IsProblem = false)
    {
        // What a screen reader says.
        public override string ToString() =>
            $"{Transfer.Name}, {Describe(Transfer, DateTimeOffset.Now)}{(NoteOf(this, DateTimeOffset.Now) is { } note ? $" {note}." : "")}";
    }

    internal IEnumerable<Row> Rows => Items.Cast<Row>();

    /// <param name="notSynced">
    /// The files and folders that could not be synced, newest first: shown
    /// first, as failed lines, and not again among the recent ones.
    /// </param>
    /// <param name="conflicts">The conflicts still to be settled: shown next, as problems too, with what to do.</param>
    /// <param name="headings">A heading above each part; without, where the list has one of its own.</param>
    public void ShowTransfers(
        TransferList? transfers, IReadOnlyList<NotSyncedItem>? notSynced = null, IReadOnlyList<ConflictItem>? conflicts = null, bool headings = true)
    {
        var rows = new List<Row>();
        var failing = notSynced ?? [];
        rows.AddRange(failing.Select((item, i) => new Row(AsTransfer(item, i), headings && i == 0 ? HeadingOf(failing) : null, IsProblem: true)));
        if (conflicts is { Count: > 0 })
        {
            rows.AddRange(conflicts.Select((item, i) => new Row(AsTransfer(item, failing.Count + i), headings && i == 0 ? HeadingOf(conflicts) : null, IsProblem: true)));
        }

        if (transfers is not null)
        {
            var others = transfers.Without(failing);
            rows.AddRange(others.Active.Select((t, i) => new Row(t, i == 0 ? "In progress" : null)));
            rows.AddRange(others.Recent.Select((t, i) => new Row(t, i == 0 ? "Recent" : null)));
        }

        if (rows.Count == Items.Count && rows.Zip(Rows).All(p => p.First.Transfer.Id == p.Second.Transfer.Id && p.First.Heading == p.Second.Heading &&
                                                                  p.First.Transfer.State == p.Second.Transfer.State &&
                                                                  HeightOf(p.First) == HeightOf(p.Second)))
        {
            // The same lines: only those that say something else are drawn again.
            for (var i = 0; i < rows.Count; i++)
            {
                var before = (Row)Items[i]!;
                if (before != rows[i])
                {
                    SetQuietly(i, rows[i]);
                }

                Invalidate(GetItemRectangle(i));
            }

            return;
        }

        var top = TopIndex;
        BeginUpdate();
        _measuredWidth = Width;
        Items.Clear();
        Items.AddRange([.. rows]);
        if (rows.Count > 0)
        {
            TopIndex = Math.Min(top, rows.Count - 1);
        }

        EndUpdate();
        Invalidate();
        Measured?.Invoke();
    }

    /// <summary>Each line's height again, for another scale or width.</summary>
    public void Remeasure()
    {
        var rows = Rows.ToArray();
        BeginUpdate();
        _measuredWidth = Width;
        Items.Clear();
        Items.AddRange(rows);
        EndUpdate();
        Measured?.Invoke();
    }

    /// <summary>
    /// A file or folder that could not be synced, as a line of the list: one
    /// that failed, with what went wrong. Numbered below zero, apart from the
    /// files on their way.
    /// </summary>
    internal static Transfer AsTransfer(NotSyncedItem item, int index) =>
        new(-1 - index, TransferKind.Upload, item.Path, 0, TransferState.Failed, item.Time, Problem: item.Problem, RetryAt: item.RetryAt);

    /// <summary>A conflict, as a line of the list: a problem as one that failed is, with what to do about it.</summary>
    internal static Transfer AsTransfer(ConflictItem item, int index) =>
        new(-1 - index, TransferKind.Upload, item.Path, 0, TransferState.Failed, default, Problem: WhatToDo);

    /// <summary>What a conflict's line says: what settles it.</summary>
    internal const string WhatToDo = "Both versions were kept. Delete this copy, or rename it to keep it.";

    /// <summary>What stands above the files not synced.</summary>
    internal static string HeadingOf(IReadOnlyList<NotSyncedItem> items) =>
        items.Count >= NotSyncedItem.Most ? $"Not synced: the latest {items.Count}" : "Not synced";

    /// <summary>What stands above the conflicts.</summary>
    internal static string HeadingOf(IReadOnlyList<ConflictItem> items) =>
        items.Count >= ConflictItem.Most ? $"Conflicts: the first {items.Count}" : "Conflicts";

    /// <summary>"Uploaded to Photos, 1 min ago", "Uploading 46.0 MB of 92.0 MB, 3.1 MB/s", or why it failed.</summary>
    internal static string Describe(Transfer transfer, DateTimeOffset now)
    {
        var up = transfer.Kind == TransferKind.Upload;
        switch (transfer.State)
        {
            case TransferState.Active:
                var soFar = transfer.Bytes is { } bytes ? $"{MainForm.FormatBytes(bytes)} of " : "";
                var speed = transfer is { Bytes: not null, Speed: > 0 } ? $", {MainForm.FormatBytes((long)transfer.Speed)}/s" : "";
                return $"{(up ? "Uploading" : "Downloading")} {soFar}{MainForm.FormatBytes(transfer.Size)}{speed}";
            case TransferState.Waiting:
                return "Open in another program; it's sent once closed";
            case TransferState.Failed:
                return transfer.Problem is { Length: > 0 } problem ? problem : up ? "Couldn't be uploaded" : "Couldn't be downloaded";
            default:
                var where = transfer.Folder is { Length: > 0 } folder ? $" {(up ? "to" : "from")} {folder[(folder.LastIndexOf('/') + 1)..]}" : "";
                return $"{(up ? "Uploaded" : "Downloaded")}{where}, {When(transfer.Time, now)}";
        }
    }

    /// <summary>
    /// The line under what became of it, or null for none: when one that
    /// failed is tried again, and for a problem listed as one, its folder:
    /// "In Documents\Work · Trying again in 10 min".
    /// </summary>
    internal static string? NoteOf(Row row, DateTimeOffset now)
    {
        var retry = DescribeRetry(row.Transfer, now);
        if (!row.IsProblem || row.Transfer.Folder is not { Length: > 0 } folder)
        {
            return retry;
        }

        var where = $"In {folder.Replace('/', '\\')}";
        return retry is null ? where : $"{where} · {retry}";
    }

    /// <summary>"Trying again in 10 min", or null when it is not.</summary>
    internal static string? DescribeRetry(Transfer transfer, DateTimeOffset now) =>
        transfer.State == TransferState.Failed ? DescribeRetry(transfer.RetryAt, now) : null;

    /// <summary>"Trying again in 10 min" for a try at <paramref name="at"/>, or null for none.</summary>
    internal static string? DescribeRetry(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is null)
        {
            return null;
        }

        var left = at.Value - now;
        return left.TotalSeconds < 60 ? "Trying again soon"
            : left.TotalMinutes < 60 ? $"Trying again in {Math.Ceiling(left.TotalMinutes):0} min"
            : Math.Round(left.TotalHours) <= 1 ? "Trying again in 1 hour" : $"Trying again in {Math.Round(left.TotalHours):0} hours";
    }

    internal static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var ago = now - time;
        return ago.TotalMinutes < 1 ? "just now"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago"
            : ago.TotalDays < 1 ? (int)ago.TotalHours == 1 ? "1 hour ago" : $"{(int)ago.TotalHours} hours ago"
            : time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
    }

    private int HeadingHeight => Font.Height * 2;

    /// <summary>A problem takes up to this many lines; a longer one ends in "...". Four files still fit.</summary>
    private const int MostProblemLines = 2;

    private const TextFormatFlags ProblemFlags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis |
                                                 TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private int Gap => Font.Height * 3 / 4;

    private int IconSize => LogicalToDeviceUnits(20);

    /// <summary>How wide the words of a line are: beside the icon, to the edge less a gap.</summary>
    private int TextWidth => ClientSize.Width - (Gap * 3) - IconSize;

    /// <summary>
    /// The lines what became of the file takes: one, but what went wrong
    /// with one that failed is said whole, on up to <see cref="MostProblemLines"/>.
    /// </summary>
    internal int DescriptionLines(Transfer transfer)
    {
        if (transfer.State != TransferState.Failed || TextWidth <= 0)
        {
            return 1;
        }

        // In lines as Windows draws them, which may be a pixel higher than the font.
        var area = new Size(TextWidth, int.MaxValue);
        var needs = TextRenderer.MeasureText(Describe(transfer, DateTimeOffset.Now), Font, area, ProblemFlags).Height;
        var line = Math.Max(1, TextRenderer.MeasureText("X", Font, area, ProblemFlags).Height);
        return Math.Clamp((needs + (line / 2)) / line, 1, MostProblemLines);
    }

    /// <summary>How much higher than a plain file's a line is: a heading, a problem on more lines, a note under it.</summary>
    internal int ExtraHeight(Row row) =>
        (row.Heading is null ? 0 : HeadingHeight) +
        ((DescriptionLines(row.Transfer) - 1 + (NoteOf(row, DateTimeOffset.Now) is null ? 0 : 1)) * (Font.Height + 1));

    private int HeightOf(Row row) => (Font.Height * 7 / 2) + ExtraHeight(row);

    /// <summary>
    /// How high the first <paramref name="count"/> lines are, at the width the
    /// list has. With more lines than that, there is room for both headings of
    /// the files: the page would jump each time the last one on its way ends.
    /// </summary>
    internal int HeightOfLines(int count)
    {
        var first = Rows.Take(count).ToList();
        var headings = first.Count(row => row.Heading is not null);
        return first.Sum(HeightOf) + (headings == 1 && Items.Count > count ? HeadingHeight : 0);
    }

    /// <summary>Wider or narrower, a problem may take another number of lines.</summary>
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Items.Count > 0 && Width != _measuredWidth && IsHandleCreated)
        {
            Remeasure();
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (Items.Count > 0 && IsHandleCreated)
        {
            Remeasure();
        }
    }

    /// <summary>Windows measures the lines as it gets them: at the width the list has now.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _measuredWidth = Width;
        Measured?.Invoke();
    }

    protected override void OnMeasureItem(MeasureItemEventArgs e)
    {
        if (e.Index >= 0 && e.Index < Items.Count && Items[e.Index] is Row row)
        {
            e.ItemHeight = HeightOf(row);
        }

        base.OnMeasureItem(e);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count || Items[e.Index] is not Row row || e.Bounds.Width <= 0 || e.Bounds.Height <= 0)
        {
            return;
        }

        using var buffer = BufferedGraphicsManager.Current.Allocate(e.Graphics, e.Bounds);
        Draw(buffer.Graphics, e.Bounds, row, (e.State & DrawItemState.Selected) != 0 && Focused || e.Index == _hot);
        buffer.Render(e.Graphics);
    }

    private void Draw(Graphics g, Rectangle bounds, Row row, bool highlighted)
    {
        using (var back = new SolidBrush(BackColor))
        {
            g.FillRectangle(back, bounds);
        }

        // Drawn in memory, where the line starts at the top: the text must keep to that.
        var gap = Gap;
        const TextFormatFlags Flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
                                      TextFormatFlags.PreserveGraphicsTranslateTransform | TextFormatFlags.PreserveGraphicsClipping;
        if (row.Heading is { } heading)
        {
            TextRenderer.DrawText(g, heading, Font, new Rectangle(bounds.Left + gap, bounds.Top, bounds.Width - gap, HeadingHeight), Theme.Subtle, Flags);
            bounds = Rectangle.FromLTRB(bounds.Left, bounds.Top + HeadingHeight, bounds.Right, bounds.Bottom);
        }

        var contrast = SystemInformation.HighContrast;
        if (highlighted)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var highlight = new SolidBrush(contrast ? SystemColors.Highlight : Theme.Shade(BackColor, 0.12f));
            var inset = LogicalToDeviceUnits(4);
            using var path = Card.RoundRectangle(new RectangleF(bounds.Left + inset, bounds.Top + 0.5f, bounds.Width - (inset * 2), bounds.Height - 1.5f), inset);
            g.FillPath(highlight, path);
            g.SmoothingMode = SmoothingMode.Default;
        }

        var transfer = row.Transfer;
        var icon = _icons.For(transfer.Name, IconSize);
        g.DrawImage(icon, new Rectangle(bounds.Left + gap, bounds.Top + ((bounds.Height - icon.Height) / 2), icon.Width, icon.Height));

        var left = bounds.Left + (gap * 2) + icon.Width;
        var width = bounds.Right - left - gap;
        var line = Font.Height + 1;
        var bar = transfer is { State: TransferState.Active, Bytes: not null, Size: > 0 };
        var retry = NoteOf(row, DateTimeOffset.Now);
        var lines = DescriptionLines(transfer);
        var top = bounds.Top + ((bounds.Height - (line * (1 + lines + (retry is null ? 0 : 1))) - (bar ? LogicalToDeviceUnits(6) : 0)) / 2);
        var ink = highlighted && contrast ? SystemColors.HighlightText : SystemColors.ControlText;
        var second = highlighted && contrast ? SystemColors.HighlightText : transfer.State == TransferState.Failed ? Theme.Problem : Theme.Subtle;
        TextRenderer.DrawText(g, transfer.Name, Font, new Rectangle(left, top, width, line), ink, Flags);
        var described = new Rectangle(left, top + line, width, line * lines);
        TextRenderer.DrawText(
            g, Describe(transfer, DateTimeOffset.Now), Font, described, second,
            lines > 1 ? ProblemFlags | TextFormatFlags.PreserveGraphicsTranslateTransform | TextFormatFlags.PreserveGraphicsClipping : Flags);
        if (retry is not null)
        {
            TextRenderer.DrawText(g, retry, Font, new Rectangle(left, described.Bottom, width, line), highlighted && contrast ? SystemColors.HighlightText : Theme.Subtle, Flags);
        }

        if (bar)
        {
            var track = new Rectangle(left, top + (line * 2) + LogicalToDeviceUnits(3), width, LogicalToDeviceUnits(3));
            using var empty = new SolidBrush(Theme.CardBorder);
            using var full = new SolidBrush(Theme.Accent);
            g.FillRectangle(empty, track);
            g.FillRectangle(full, track.Left, track.Top, (int)(track.Width * Math.Clamp((double)transfer.Bytes!.Value / transfer.Size, 0, 1)), track.Height);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        SetHot(IndexAt(e.Location));
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetHot(-1);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && IndexAt(e.Location) is >= 0 and var index && Items[index] is Row row)
        {
            Chosen?.Invoke(row.Transfer);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Enter && SelectedItem is Row row)
        {
            e.Handled = true;
            Chosen?.Invoke(row.Transfer);
        }
    }

    /// <summary>The line at a point; below the last there is none (a list box takes it for the last).</summary>
    private int IndexAt(Point point) =>
        IndexFromPoint(point) is >= 0 and var index && index < Items.Count && GetItemRectangle(index).Contains(point) ? index : -1;

    private void SetHot(int index)
    {
        if (index == _hot)
        {
            return;
        }

        foreach (var changed in new[] { _hot, index })
        {
            if (changed >= 0 && changed < Items.Count)
            {
                Invalidate(GetItemRectangle(changed));
            }
        }

        _hot = index;
        Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
    }

    private void SetQuietly(int index, Row row)
    {
        var selected = SelectedIndex;
        var top = TopIndex;
        Items[index] = row;
        if (SelectedIndex != selected)
        {
            SelectedIndex = selected;
        }

        TopIndex = top;
    }

    protected override void WndProc(ref Message m)
    {
        const int WmEraseBackground = 0x14;
        if (m.Msg == WmEraseBackground)
        {
            // Only what no line covers: the lines draw all of theirs.
            var bottom = Items.Count == 0 ? 0 : GetItemRectangle(Items.Count - 1).Bottom;
            if (bottom < ClientSize.Height)
            {
                using var g = Graphics.FromHdc(m.WParam);
                using var back = new SolidBrush(BackColor);
                g.FillRectangle(back, 0, Math.Max(0, bottom), ClientSize.Width, ClientSize.Height - Math.Max(0, bottom));
            }

            m.Result = 1;
            return;
        }

        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icons.Dispose();
        }

        base.Dispose(disposing);
    }
}
