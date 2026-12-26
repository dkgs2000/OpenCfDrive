namespace OpenCfDrive.App;

/// <summary>A page in the window's navigation pane: an icon and a name (see <see cref="ChoiceItem"/>).</summary>
internal sealed class NavItem : ChoiceItem
{
    private readonly string _glyph;

    public NavItem(string text, string glyph)
    {
        _glyph = glyph;
        Text = text;
        AccessibleName = text;
        AccessibleRole = AccessibleRole.PageTab;
        AutoSize = true;
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 0, 2);
    }

    /// <summary>The font of the icons, set by the window (it follows the window's DPI).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Font? GlyphFont { get; set; }

    /// <summary>One line of text, with room around it to point at.</summary>
    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font);
        var icon = Font.Height * 4 / 3;
        return new Size((Font.Height * 2) + icon + text.Width, Font.Height * 5 / 2);
    }

    protected override void DrawContent(Graphics g)
    {
        var color = Ink(SystemColors.ControlText);
        var icon = new Rectangle(Font.Height * 3 / 4, 0, Font.Height * 4 / 3, Height);
        if (GlyphFont is { } glyphs)
        {
            TextRenderer.DrawText(g, _glyph, glyphs, icon, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var text = new Rectangle(icon.Right + (Font.Height * 3 / 4), 0, Math.Max(0, Width - icon.Right - Font.Height), Height);
        TextRenderer.DrawText(g, Text, Font, text, color, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
