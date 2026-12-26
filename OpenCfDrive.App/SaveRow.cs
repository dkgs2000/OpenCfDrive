namespace OpenCfDrive.App;

/// <summary>What stays in view below a page's fields: a button that saves them, one that gives them up, and how the last save went.</summary>
internal sealed class SaveRow : TableLayoutPanel
{
    private readonly Label _result = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 16, 6), UseMnemonic = false };
    private bool _unreadable;

    public SaveRow(string save = "Save", string discard = "Discard changes")
    {
        (Save, Discard) = (Theme.Button(save), Theme.Button(discard));
        Dock = DockStyle.Bottom;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 3;
        Padding = new Padding(24, 12, 16, 12);
        BackColor = Theme.Page;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        Controls.Add(_result, 0, 0);
        Controls.Add(Save, 1, 0);
        Controls.Add(Discard, 2, 0);
        Save.Anchor = Discard.Anchor = AnchorStyles.Top | AnchorStyles.Right;
    }

    public Button Save { get; }

    public Button Discard { get; }

    /// <summary>How it went; what is wrong stays until something else is said.</summary>
    public void Tell(string text, Color color)
    {
        _unreadable = false;
        _result.Text = text;
        _result.ForeColor = color;
    }

    /// <summary>Takes away what was said.</summary>
    public void Clear() => Tell("", SystemColors.ControlText);

    /// <summary>The settings can't be read, so nothing is saved over them.</summary>
    public void TellUnreadable(string problem)
    {
        Tell(problem, Theme.Problem);
        _unreadable = true;
    }

    /// <summary>They can be read again: no more about that.</summary>
    public void Readable()
    {
        if (_unreadable)
        {
            Clear();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var line = new Pen(Theme.CardBorder);
        e.Graphics.DrawLine(line, 0, 0, Width, 0);
    }
}
