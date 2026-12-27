using OpenCfDrive.Core.Control;

namespace OpenCfDrive.App;

/// <summary>
/// The drives, to choose one from: at the top of the window's navigation pane
/// and of the window at the icon. Beyond <see cref="Most"/> it scrolls. A
/// drive that is alone is only shown.
/// </summary>
internal sealed class DriveRows : Panel
{
    /// <summary>How many show before it scrolls: the files and pages below keep their room.</summary>
    public const int Most = 3;

    private readonly Func<IDrive, string> _line;
    private readonly Action<IDrive>? _settings;
    private ToolTip _tips = new();

    /// <param name="line">What stands below a drive's name.</param>
    /// <param name="settings">What a button on the chosen drive does; without it there is none.</param>
    public DriveRows(Func<IDrive, string> line, Action<IDrive>? settings = null)
    {
        _line = line;
        _settings = settings;
        AutoScroll = true;
        Margin = Padding.Empty;
        AccessibleName = "Drives";
        AccessibleRole = AccessibleRole.Grouping;
    }

    /// <summary>What a tooltip has in the place of the line, where that leaves something out.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<IDrive, string>? Whole { get; init; }

    /// <summary>
    /// The user chose a drive, also by clicking the one chosen before. Another
    /// one is only marked once <see cref="Chosen"/> is set to it.
    /// </summary>
    public event Action<IDrive>? Picked;

    /// <summary>In the order they are shown.</summary>
    internal IEnumerable<DriveRow> Rows => Controls.OfType<DriveRow>().OrderBy(row => row.Index);

    /// <summary>The drive marked as the chosen one.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IDrive? Chosen
    {
        get => Rows.FirstOrDefault(row => row.Checked)?.Drive;
        set
        {
            foreach (var row in Rows)
            {
                row.Checked = row.Drive == value;
                row.TabStop = row.Checked && Controls.Count > 1;
            }

            ShowChosen();
        }
    }

    /// <summary>Scrolls to the chosen one: there is nothing to scroll before the list is on screen.</summary>
    private void ShowChosen()
    {
        if (Visible && Rows.FirstOrDefault(row => row.Checked) is { } row)
        {
            ScrollControlIntoView(row);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        ShowChosen();
    }

    /// <summary>Lists these drives, as they are now.</summary>
    public void Show(IReadOnlyList<IDrive> drives)
    {
        if (!Rows.Select(row => row.Drive).SequenceEqual(drives))
        {
            var chosen = Chosen;
            SuspendLayout();
            foreach (var row in Rows.ToList())
            {
                row.Dispose();
            }

            // Docked at the top, the last one added comes first.
            for (var i = drives.Count - 1; i >= 0; i--)
            {
                var row = new DriveRow(drives[i], i, alone: drives.Count == 1, _settings) { TabIndex = i }; // the arrow keys go by it
                row.Click += (_, _) => Pick(row, again: false);
                row.MouseClick += (_, _) => Pick(row, again: true);
                Controls.Add(row);
            }

            Fit();
            ResumeLayout(performLayout: true);
            Chosen = chosen;
        }

        foreach (var row in Rows)
        {
            Show(row.Drive);
        }
    }

    /// <summary>Shows a drive as it is now.</summary>
    public void Show(IDrive drive)
    {
        if (Rows.FirstOrDefault(row => row.Drive == drive) is { } row)
        {
            row.Show(_line(drive));
            Explain(row);
        }
    }

    /// <summary>The height for as many as are shown at once; again after the font or the scale changed.</summary>
    public void Fit()
    {
        foreach (var row in Rows)
        {
            row.Height = row.GetPreferredSize(Size.Empty).Height;
        }

        Height = Rows.Take(Most).Sum(row => row.Height);
    }

    /// <summary>The focus goes back to the chosen one, if another has it.</summary>
    public void FocusChosen()
    {
        if (ContainsFocus)
        {
            Rows.FirstOrDefault(row => row.Checked)?.Focus();
        }
    }

    /// <param name="again">A click with the mouse on the chosen one; getting the focus is a click too, but chooses nothing.</param>
    private void Pick(DriveRow row, bool again)
    {
        if (row.Checked == again && Controls.Count > 1)
        {
            Picked?.Invoke(row.Drive);
        }
    }

    /// <summary>A tooltip with what a row has no room for.</summary>
    private void Explain(DriveRow row)
    {
        var whole = Whole?.Invoke(row.Drive) ?? row.Line;
        var text = row.IsCut || whole != row.Line ? $"{row.Drive.Name}\n{whole}" : "";
        if (_tips.GetToolTip(row) != text)
        {
            _tips.SetToolTip(row, text);
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        foreach (var row in Rows)
        {
            Explain(row);
        }
    }

    protected override void OnBackColorChanged(EventArgs e)
    {
        base.OnBackColorChanged(e);

        // Light or dark now: a tooltip's window takes its look when made.
        _tips.Dispose();
        _tips = new ToolTip();
        foreach (var row in Rows)
        {
            Explain(row);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tips.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>One drive in the list: its state as the icon's picture, its name, and a line on it.</summary>
internal sealed class DriveRow : ChoiceItem
{
    private readonly bool _alone;
    private readonly GlyphButton? _settings;
    private DriveIndicator _indicator = DriveIndicator.NotSetUp;
    private int? _started;
    private Bitmap? _picture;
    private Font? _bold;

    public DriveRow(IDrive drive, int index, bool alone, Action<IDrive>? settings)
    {
        Drive = drive;
        Index = index;
        _alone = alone;
        AutoCheck = false; // the owner marks it: another may keep the choice
        Dock = DockStyle.Top;
        TabStop = false;
        if (alone)
        {
            Cursor = Cursors.Default;
        }

        if (settings is not null)
        {
            _settings = new GlyphButton("Settings", Theme.SettingsGlyph, showText: false) { Visible = false };
            _settings.Click += (_, _) => settings(drive);
            Controls.Add(_settings);
        }
    }

    public IDrive Drive { get; }

    public int Index { get; }

    /// <summary>What stands below the name.</summary>
    public string Line { get; private set; } = "";

    protected override bool IsChoice => !_alone;

    /// <summary>The name or the line has no room for all of it.</summary>
    public bool IsCut
    {
        get
        {
            var width = TextArea.Width;
            return TextRenderer.MeasureText(Text, Bold, Size.Empty, Flags).Width > width ||
                   TextRenderer.MeasureText(Line, Font, Size.Empty, Flags).Width > width;
        }
    }

    public void Show(string line)
    {
        var spoken = $"{Drive.Name}, {DriveTexts.State(Drive)}";
        if (AccessibleName != spoken)
        {
            AccessibleName = spoken;
        }

        var indicator = DriveTexts.IndicatorOf(Drive);
        var started = Drive.Latest?.Started;
        if ((Text, Line, _indicator, _started) == (Drive.Name, line, indicator, started))
        {
            return;
        }

        if (indicator != _indicator)
        {
            _indicator = indicator;
            _picture?.Dispose();
            _picture = null;
        }

        (Text, Line, _started) = (Drive.Name, line, started);
        Invalidate();
    }

    /// <summary>High enough for the name and the line below it. Its words are cut where it is narrow, and in a tooltip.</summary>
    public override Size GetPreferredSize(Size proposedSize) => new(Font.Height * 8, Font.Height * 3);

    private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

    private Font Bold => _bold ??= Theme.Heading(Font);

    private int Gap => Font.Height * (_alone ? 1 : 2) / 3;

    private int Picture => Font.Height * 2;

    private Rectangle TextArea
    {
        get
        {
            var left = Gap + Picture + (Font.Height * 2 / 3);
            var right = _settings is not null && Checked ? _settings.Left : Width - (Font.Height / 3);
            return new Rectangle(left, 0, Math.Max(0, right - left), Height);
        }
    }

    protected override void DrawContent(Graphics g)
    {
        if (_picture is null || _picture.Width != Picture)
        {
            _picture?.Dispose();
            _picture = TrayIcons.Draw(_indicator, new Size(Picture, Picture));
        }

        g.DrawImageUnscaled(_picture, Gap, (Height - Picture) / 2);
        var area = TextArea;
        var name = TextRenderer.MeasureText("X", Bold).Height;
        var line = Font.Height + 1;
        var top = (Height - name - line) / 2;
        const TextFormatFlags Drawn = Flags | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
        TextRenderer.DrawText(g, Text, Bold, new Rectangle(area.Left, top, area.Width, name), Ink(SystemColors.ControlText), Drawn);
        TextRenderer.DrawText(g, Line, Font, new Rectangle(area.Left, top + name, area.Width, line), Ink(Theme.Subtle), Drawn);
        if (_started is { } percent)
        {
            var bar = LogicalToDeviceUnits(StartBar.Thickness);
            StartBar.Draw(g, new Rectangle(area.Left, Height - bar - LogicalToDeviceUnits(2), area.Width, bar), percent, Ink(Theme.Accent), Back);
        }
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        if (_settings is not null)
        {
            _settings.Visible = Checked;
        }

        base.OnCheckedChanged(e);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_settings is not null)
        {
            var size = Font.Height * 2;
            _settings.Bounds = new Rectangle(Width - size - (Font.Height / 2), (Height - size) / 2, size, size);
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        _bold?.Dispose();
        _bold = null;
        base.OnFontChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _picture?.Dispose();
            _bold?.Dispose();
        }

        base.Dispose(disposing);
    }
}
