using System.Drawing.Drawing2D;
using System.Globalization;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>
/// What a click on the notification area icon opens, as OneDrive's and
/// Nextcloud's do: how the drive is doing, the files on their way and those
/// lately sent or downloaded, and the things done most. It stands at the
/// taskbar and goes when something else is clicked.
/// </summary>
internal sealed class TrayFlyout : Form
{
    private readonly IDriveApp _app;
    private readonly GlyphButton _settings = new("Settings", Theme.SettingsGlyph, showText: false);
    private readonly GlyphButton _folder = new("Open folder", Theme.FolderGlyph);
    private readonly GlyphButton _sync = new(TrayApp.SyncNowText, Theme.SyncGlyph);
    private readonly GlyphButton _status = new("Status", Theme.InfoGlyph);
    private readonly TransferListBox _list = new();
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
    private DriveIndicator _indicator = DriveIndicator.NotSetUp;
    private Bitmap? _picture;
    private Point _near;

    public TrayFlyout(IDriveApp app)
    {
        _app = app;
        Text = "OpenCfDrive";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Card;
        DoubleBuffered = true;
        _settings.Click += (_, _) => Go(() => _app.ShowWindow(settings: true));
        _folder.Click += (_, _) => Go(_app.OpenFolder);
        _status.Click += (_, _) => Go(() => _app.ShowWindow());
        _sync.Click += async (_, _) => await _app.SyncNowAsync();
        _list.Chosen += transfer => Go(() => _app.ShowItem(transfer.Path));
        _list.TabIndex = 0;
        Controls.AddRange([_list, _nothing, _folder, _sync, _status, _settings]);
        ShowTransfers(null);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    /// <summary>When it went away, in <see cref="Environment.TickCount64"/>: the click that closes it must not open it again.</summary>
    public long HiddenAt { get; private set; }

    internal TransferListBox List => _list;

    public void ShowSnapshot(DriveSnapshot snapshot)
    {
        var (health, headline, detail) = snapshot.Summary;
        (_headline, _color) = (headline, SystemInformation.HighContrast ? SystemColors.WindowText : MainForm.ColorOf(health));

        // What it does now says more than that it is connected.
        _detail = snapshot.Status?.Activity?.Describe() is { Length: > 0 } doing ? doing : health == Health.Good ? snapshot.Remote : detail;
        if (_app.Checking)
        {
            _detail = TrayApp.CheckingText;
        }

        if (snapshot.Indicator != _indicator)
        {
            _indicator = snapshot.Indicator;
            _picture?.Dispose();
            _picture = null;
        }

        _folder.Enabled = Directory.Exists(snapshot.Settings.SyncRoot.Value);
        _sync.Enabled = !_app.Busy && !_app.Checking && snapshot.CanSyncNow;
        AccessibleName = $"OpenCfDrive: {_headline}. {_detail}";
        Invalidate();
    }

    /// <summary>The files; null when the service does not say.</summary>
    public void ShowTransfers(TransferList? transfers)
    {
        _list.ShowTransfers(transfers);
        _nothing.Text = transfers is null ? "The files you add or open show here while the sync service runs." : "The files you add or open show here.";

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
        var size = new Size(Math.Min(line * 24, area.Width * 9 / 10), Math.Min(line * 32, area.Height * 9 / 10));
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

    private int HeaderHeight => IconSize + (Gap * 2);

    private int FooterHeight => Font.Height * 3;

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var button = Font.Height * 2;
        _settings.Bounds = new Rectangle(ClientSize.Width - Gap - button, (HeaderHeight - button) / 2, button, button);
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

        using var pen = new Pen(Theme.CardBorder);
        g.DrawLine(pen, 0, HeaderHeight, ClientSize.Width, HeaderHeight);
        g.DrawLine(pen, 0, ClientSize.Height - FooterHeight - 1, ClientSize.Width, ClientSize.Height - FooterHeight - 1);
        g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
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
    private readonly string _glyph;
    private readonly bool _showText;
    private Font? _glyphs;
    private bool _hover;

    public GlyphButton(string text, string glyph, bool showText = true)
    {
        (_glyph, _showText) = (glyph, showText);
        Text = text;
        AccessibleName = text;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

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
        g.Clear(Parent?.BackColor ?? Theme.Card);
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
            TextRenderer.DrawText(g, _glyph, glyphs, icon, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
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
/// The files on their way and lately sent or downloaded. A list box
/// underneath, so the arrow keys, the wheel and screen readers work as in any
/// list; each line is drawn in memory first, so one that changes every second
/// does not flicker.
/// </summary>
internal sealed class TransferListBox : ListBox
{
    private readonly FileIcons _icons = new();
    private int _hot = -1;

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

    /// <summary>A line of the list, and the heading above the first of each part.</summary>
    internal sealed record Row(Transfer Transfer, string? Heading)
    {
        // What a screen reader says.
        public override string ToString() =>
            $"{Transfer.Name}, {Describe(Transfer, DateTimeOffset.Now)}{(DescribeRetry(Transfer, DateTimeOffset.Now) is { } retry ? $" {retry}." : "")}";
    }

    internal IEnumerable<Row> Rows => Items.Cast<Row>();

    public void ShowTransfers(TransferList? transfers)
    {
        var rows = new List<Row>();
        if (transfers is not null)
        {
            rows.AddRange(transfers.Active.Select((t, i) => new Row(t, i == 0 ? "In progress" : null)));
            rows.AddRange(transfers.Recent.Select((t, i) => new Row(t, i == 0 ? "Recent" : null)));
        }

        if (rows.Count == Items.Count && rows.Zip(Rows).All(p => p.First.Transfer.Id == p.Second.Transfer.Id && p.First.Heading == p.Second.Heading &&
                                                                  p.First.Transfer.State == p.Second.Transfer.State &&
                                                                  p.First.Transfer.RetryAt is null == p.Second.Transfer.RetryAt is null))
        {
            // The same lines: only those that say something else are drawn again.
            for (var i = 0; i < rows.Count; i++)
            {
                var before = (Row)Items[i]!;
                if (before.Transfer != rows[i].Transfer)
                {
                    SetQuietly(i, rows[i]);
                }

                Invalidate(GetItemRectangle(i));
            }

            return;
        }

        var top = TopIndex;
        BeginUpdate();
        Items.Clear();
        Items.AddRange([.. rows]);
        if (rows.Count > 0)
        {
            TopIndex = Math.Min(top, rows.Count - 1);
        }

        EndUpdate();
        Invalidate();
    }

    /// <summary>Each line's height again, for another scale.</summary>
    public void Remeasure()
    {
        var rows = Rows.ToArray();
        BeginUpdate();
        Items.Clear();
        Items.AddRange(rows);
        EndUpdate();
    }

    /// <summary>"Uploaded to Photos, 1 min ago", "46.0 MB of 92.0 MB, 3.1 MB/s", or why it failed.</summary>
    internal static string Describe(Transfer transfer, DateTimeOffset now)
    {
        var up = transfer.Kind == TransferKind.Upload;
        switch (transfer.State)
        {
            case TransferState.Active when transfer.Bytes is { } bytes:
                var sent = $"{MainForm.FormatBytes(bytes)} of {MainForm.FormatBytes(transfer.Size)}";
                return transfer.Speed is { } speed and > 0 ? $"{sent}, {MainForm.FormatBytes((long)speed)}/s" : sent;
            case TransferState.Active:
                return $"{(up ? "Uploading" : "Downloading")} {MainForm.FormatBytes(transfer.Size)}";
            case TransferState.Waiting:
                return "Open in another program; it's sent once closed";
            case TransferState.Failed:
                return transfer.Problem is { Length: > 0 } problem ? problem : up ? "Couldn't be uploaded" : "Couldn't be downloaded";
            default:
                var where = transfer.Folder is { Length: > 0 } folder ? $" {(up ? "to" : "from")} {folder[(folder.LastIndexOf('/') + 1)..]}" : "";
                return $"{(up ? "Uploaded" : "Downloaded")}{where}, {When(transfer.Time, now)}";
        }
    }

    /// <summary>"Trying again in 10 min", or null when it is not.</summary>
    internal static string? DescribeRetry(Transfer transfer, DateTimeOffset now)
    {
        if (transfer is not { State: TransferState.Failed, RetryAt: { } at })
        {
            return null;
        }

        var left = at - now;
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

    protected override void OnMeasureItem(MeasureItemEventArgs e)
    {
        if (e.Index >= 0 && e.Index < Items.Count && Items[e.Index] is Row row)
        {
            e.ItemHeight = (Font.Height * 7 / 2) + (row.Heading is null ? 0 : HeadingHeight) +
                           (DescribeRetry(row.Transfer, DateTimeOffset.Now) is null ? 0 : Font.Height + 1);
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
        var gap = Font.Height * 3 / 4;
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
            using var highlight = new SolidBrush(contrast ? SystemColors.Highlight : Theme.Blend(BackColor, SystemColors.ControlDark, 0.12f));
            var inset = LogicalToDeviceUnits(4);
            using var path = Card.RoundRectangle(new RectangleF(bounds.Left + inset, bounds.Top + 0.5f, bounds.Width - (inset * 2), bounds.Height - 1.5f), inset);
            g.FillPath(highlight, path);
            g.SmoothingMode = SmoothingMode.Default;
        }

        var transfer = row.Transfer;
        var icon = _icons.For(transfer.Name, LogicalToDeviceUnits(20));
        g.DrawImage(icon, new Rectangle(bounds.Left + gap, bounds.Top + ((bounds.Height - icon.Height) / 2), icon.Width, icon.Height));

        var left = bounds.Left + (gap * 2) + icon.Width;
        var width = bounds.Right - left - gap;
        var line = Font.Height + 1;
        var bar = transfer is { State: TransferState.Active, Bytes: not null, Size: > 0 };
        var retry = DescribeRetry(transfer, DateTimeOffset.Now);
        var top = bounds.Top + ((bounds.Height - (line * (retry is null ? 2 : 3)) - (bar ? LogicalToDeviceUnits(6) : 0)) / 2);
        var ink = highlighted && contrast ? SystemColors.HighlightText : SystemColors.ControlText;
        var second = highlighted && contrast ? SystemColors.HighlightText : transfer.State == TransferState.Failed ? Theme.Problem : Theme.Subtle;
        TextRenderer.DrawText(g, transfer.Name, Font, new Rectangle(left, top, width, line), ink, Flags);
        TextRenderer.DrawText(g, Describe(transfer, DateTimeOffset.Now), Font, new Rectangle(left, top + line, width, line), second, Flags);
        if (retry is not null)
        {
            TextRenderer.DrawText(g, retry, Font, new Rectangle(left, top + (line * 2), width, line), highlighted && contrast ? SystemColors.HighlightText : Theme.Subtle, Flags);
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
