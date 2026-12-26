using System.Drawing.Drawing2D;

namespace OpenCfDrive.App;

/// <summary>
/// A line to choose from others, drawn as Windows 11's Settings draws its
/// own: a soft highlight under the pointer and on the chosen one, and an
/// accent bar beside the chosen one. It is a radio button underneath, so the
/// arrow keys move between them and screen readers say which is chosen.
/// </summary>
internal abstract class ChoiceItem : RadioButton
{
    private bool _hover;

    protected ChoiceItem()
    {
        Cursor = Cursors.Hand;
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor,
            true);
    }

    /// <summary>There are others to choose; with none, it is only shown.</summary>
    protected virtual bool IsChoice => true;

    /// <summary>What it is drawn on now.</summary>
    internal Color Back => Checked && IsChoice ? Theme.Selected : Parent?.BackColor ?? Theme.Page;

    /// <summary>The colour of its words on <see cref="Back"/>.</summary>
    protected Color Ink(Color color) => SystemInformation.HighContrast && Checked && IsChoice ? SystemColors.HighlightText : color;

    protected override void OnMouseEnter(EventArgs eventargs)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(eventargs);
    }

    protected override void OnMouseLeave(EventArgs eventargs)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(eventargs);
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        Invalidate();
        base.OnCheckedChanged(e);
    }

    /// <summary>What it says, over the highlight.</summary>
    protected abstract void DrawContent(Graphics g);

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var g = pevent.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Page);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var radius = LogicalToDeviceUnits(4);
        if (IsChoice && (Checked || _hover))
        {
            using var highlight = new SolidBrush(Checked ? Theme.Selected : Theme.Hover);
            using var path = Card.RoundRectangle(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), radius);
            g.FillPath(highlight, path);
        }

        if (IsChoice && Checked)
        {
            var bar = new RectangleF(0, Height * 0.3f, LogicalToDeviceUnits(3), Height * 0.4f);
            using var accent = new SolidBrush(SystemInformation.HighContrast ? SystemColors.HighlightText : Theme.Accent);
            using var pill = Card.RoundRectangle(bar, bar.Width / 2);
            g.FillPath(accent, pill);
        }

        DrawContent(g);

        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(SystemColors.ControlText, LogicalToDeviceUnits(2)) { Alignment = PenAlignment.Inset };
            using var outline = Card.RoundRectangle(new RectangleF(1, 1, Width - 2, Height - 2), radius);
            g.DrawPath(focus, outline);
        }
    }
}
