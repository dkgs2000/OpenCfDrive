namespace OpenCfDrive.App;

/// <summary>How far a drive's start or its "Sync now" is (<see cref="IDrive.Progress"/>): a thin bar, filled from the left.</summary>
internal sealed class DriveBar : Control
{
    private int? _percent;

    public DriveBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        AutoSize = true;
        AccessibleRole = AccessibleRole.ProgressBar;
        Visible = false;
    }

    /// <summary>Null hides it.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int? Percent
    {
        get => _percent;
        set
        {
            if (_percent != value)
            {
                _percent = value;
                AccessibleName = value is null ? null : $"{value}%";
                Visible = value is not null;
                Invalidate();
            }
        }
    }

    /// <summary>How high it is, at 96 DPI: as the bar of a transfer.</summary>
    public const int Thickness = 3;

    /// <param name="ink">The colour of what is done; the rest is a shade of <paramref name="back"/>.</param>
    public static void Draw(Graphics g, Rectangle area, int percent, Color ink, Color back)
    {
        using var rest = new SolidBrush(SystemInformation.HighContrast ? back : Theme.Shade(back, 0.35f));
        using var done = new SolidBrush(ink);
        g.FillRectangle(rest, area);
        g.FillRectangle(done, area with { Width = area.Width * Math.Clamp(percent, 0, 100) / 100 });
        if (SystemInformation.HighContrast)
        {
            using var edge = new Pen(ink);
            g.DrawRectangle(edge, area with { Width = area.Width - 1, Height = area.Height - 1 });
        }
    }

    public override Size GetPreferredSize(Size proposedSize) => new(LogicalToDeviceUnits(100), LogicalToDeviceUnits(Thickness));

    protected override void OnPaint(PaintEventArgs e) =>
        Draw(e.Graphics, ClientRectangle, _percent ?? 0, Theme.Accent, Parent?.BackColor ?? Theme.Card);
}
