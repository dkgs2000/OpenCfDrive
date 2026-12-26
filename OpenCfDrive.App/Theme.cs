using System.Reflection;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.Configuration;

namespace OpenCfDrive.App;

/// <summary>
/// The window's look, after Windows 11's Settings and OneDrive's settings
/// window: a navigation pane and pages on the window colour, sections of
/// white cards with a thin border, a semibold type ramp. Colours come from
/// the system's where they can, so high contrast still works; every size
/// is in 96 DPI units, scaled by the window, or follows the font. Light or
/// dark as Windows' app mode is, or as chosen in Settings (see <see cref="UseColorMode"/>).
/// </summary>
internal static class Theme
{
    /// <summary>
    /// True while the app draws dark: Windows' app mode is dark, on Windows 11,
    /// without high contrast. WinForms then gives the system colours (and so
    /// <see cref="Page"/>, <see cref="Card"/> and the text) their dark values.
    /// </summary>
    public static bool Dark { get; private set; }

    /// <summary>
    /// The mode the app draws in, as chosen in Settings: Windows' app mode
    /// (<see cref="SystemColorMode.System"/>), always light
    /// (<see cref="SystemColorMode.Classic"/>) or always dark.
    /// </summary>
    public static SystemColorMode Mode { get; private set; } = SystemColorMode.System;

    /// <summary>The mode for a choice in Settings; none made is Windows' app mode.</summary>
    public static SystemColorMode ModeFor(AppTheme? theme) => theme switch
    {
        AppTheme.Light => SystemColorMode.Classic,
        AppTheme.Dark => SystemColorMode.Dark,
        _ => SystemColorMode.System,
    };

    /// <summary>
    /// Draws in <paramref name="mode"/>, from now on (<see cref="Mode"/>);
    /// <see cref="SystemColorMode.System"/> follows Windows' app mode, read
    /// again on each call. True when that turns the app light or dark:
    /// windows already made follow with <see cref="FollowColorMode"/>.
    /// </summary>
    public static bool UseColorMode(SystemColorMode mode)
    {
        // Again with the same mode, it still sets the system colours to
        // what Windows' app mode is now.
        Mode = mode;
        Application.SetColorMode(mode);
        var before = Dark;
        Dark = Application.IsDarkModeEnabled;
        return Dark != before;
    }

    // Windows' own colours for success, caution and critical, on light
    // backgrounds and on dark ones.
    private static readonly Color LightGood = Color.FromArgb(0x0F, 0x7B, 0x0F);
    private static readonly Color LightBusy = Color.FromArgb(0x9D, 0x5D, 0x00);
    private static readonly Color LightProblem = Color.FromArgb(0xC4, 0x2B, 0x1C);
    private static readonly Color DarkGood = Color.FromArgb(0x6C, 0xCB, 0x5F);
    private static readonly Color DarkBusy = Color.FromArgb(0xFC, 0xE1, 0x00);
    private static readonly Color DarkProblem = Color.FromArgb(0xFF, 0x99, 0xA4);

    // On a dark card, and on a line under the pointer, the system's grey
    // text is too faint to read easily.
    private static readonly Color DarkSubtle = Color.FromArgb(0xB0, 0xB0, 0xB0);

    // Links on a dark background as Windows 11 draws them with its default
    // accent: the accent's lightest shade, the next one while pressed
    // (WinUI's AccentTextFillColorPrimary and Tertiary). WinForms draws
    // links blue, and red while pressed, in either mode.
    private static readonly Color DarkLink = Color.FromArgb(0x99, 0xEB, 0xFF);
    private static readonly Color DarkLinkPressed = Color.FromArgb(0x4C, 0xC2, 0xFF);

    public static Color Good => Dark ? DarkGood : LightGood;

    public static Color Busy => Dark ? DarkBusy : LightBusy;

    public static Color Problem => Dark ? DarkProblem : LightProblem;

    public static Color Page => SystemColors.Control;

    public static Color Card => SystemColors.Window;

    /// <summary>A card's edge: a shade darker in light mode; in dark mode the page's darkness around it.</summary>
    public static Color CardBorder =>
        SystemInformation.HighContrast ? SystemColors.WindowText : Dark ? Blend(Card, Color.Black, 0.3f) : Blend(Card, SystemColors.ControlDark, 0.3f);

    public static Color Subtle => Dark ? DarkSubtle : SystemColors.GrayText;

    public static Color Hover => Shade(Page, 0.12f);

    public static Color Selected => SystemInformation.HighContrast ? SystemColors.Highlight : Shade(Page, 0.2f);

    public static Color Accent => SystemColors.Highlight;

    /// <summary>
    /// <paramref name="back"/> marked by <paramref name="amount"/>, for what
    /// is under the pointer or chosen: darker on a light background, lighter
    /// on a dark one, as Windows 11 marks them.
    /// </summary>
    public static Color Shade(Color back, float amount) =>
        Dark ? Blend(back, Color.White, amount / 2) : Blend(back, SystemColors.ControlDark, amount);

    /// <summary>
    /// The colour <paramref name="color"/> has in the mode the app draws in
    /// now, when it is one of the theme's own for the other mode.
    /// </summary>
    public static Color Recolor(Color color) =>
        color == LightGood || color == DarkGood ? Good
        : color == LightBusy || color == DarkBusy ? Busy
        : color == LightProblem || color == DarkProblem ? Problem
        : color == DarkSubtle || color == SystemColors.GrayText ? Subtle
        : color;

    /// <summary>
    /// The links in <paramref name="root"/> in the mode the app draws in now:
    /// Windows' dark link colours, or WinForms' own (empty) in light mode and
    /// in high contrast.
    /// </summary>
    public static void ColorLinks(Control root)
    {
        foreach (var link in Descendants(root).OfType<LinkLabel>())
        {
            link.LinkColor = Dark ? DarkLink : Color.Empty;
            link.ActiveLinkColor = Dark ? DarkLinkPressed : Color.Empty;
        }
    }

    /// <summary>
    /// <paramref name="window"/>, made before the app turned light or dark
    /// (see <see cref="UseColorMode"/>), in the new mode as it is: same page,
    /// same scroll position, same text typed. The system colours follow by
    /// themselves, but each control keeps a brush in its old background
    /// colour until told its colour changed: each is told. The theme's own
    /// colours on the controls are swapped, and every control's native
    /// window is made again, as WinForms gives each its dark look (or not)
    /// only when making it. The window itself is kept, so a dialog it owns
    /// stays open; its title bar is told.
    /// </summary>
    public static void FollowColorMode(Form window)
    {
        using (OneLayout(window))
        {
            // Made anew, or moved to a parent made anew, a combo box shows its
            // chosen item again, not what was typed over it.
            var controls = Descendants(window).ToList();
            var typed = controls.OfType<ComboBox>().Where(c => c.DropDownStyle != ComboBoxStyle.DropDownList).Select(c => (Box: c, c.Text)).ToList();

            // In dark mode WinForms gives a text box this background as it makes
            // it, and leaves it set: made anew in light mode, it must not have it.
            foreach (var box in controls.OfType<TextBoxBase>().Where(b => b.BackColor == SystemColors.ControlLight))
            {
                box.ResetBackColor();
            }

            foreach (var control in controls.Prepend(window))
            {
                Call(OnBackColorChangedMethod, control, EventArgs.Empty);
            }

            foreach (var control in controls)
            {
                if (Recolor(control.ForeColor) is var fore && fore != control.ForeColor)
                {
                    control.ForeColor = fore;
                }

                if (control is ListView list)
                {
                    foreach (ListViewItem item in list.Items)
                    {
                        item.ForeColor = Recolor(item.ForeColor);
                    }
                }

                if (control.IsHandleCreated)
                {
                    Call(RecreateHandleMethod, control);
                }
            }

            ColorLinks(window);

            foreach (var (box, text) in typed.Where(t => t.Box.Text != t.Text))
            {
                box.Text = text;
            }

            // Made anew, a control gets WinForms' dark theme for all controls;
            // a combo box made the first time gets its own, for its text field.
            foreach (var box in controls.OfType<ComboBox>().Where(c => c.IsHandleCreated && Dark))
            {
                _ = SetWindowTheme(box.Handle, "DarkMode_CFD", null);
            }
        }

        if (window.IsHandleCreated)
        {
            DarkTitleBar(window.Handle, Dark);
        }

        window.Invalidate(invalidateChildren: true);
    }

    // Protected, so called as WinForms calls them itself: RecreateHandle when
    // a control's look changes so much that its native window must be made
    // anew, OnBackColorChanged when its background colour changed (it drops
    // the cached brush, and a button checks again whether Windows draws it).
    private static readonly MethodInfo RecreateHandleMethod = ControlMethod("RecreateHandle");
    private static readonly MethodInfo OnBackColorChangedMethod = ControlMethod("OnBackColorChanged", typeof(EventArgs));

    private static MethodInfo ControlMethod(string name, params Type[] parameters) =>
        typeof(Control).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic, parameters)
        ?? throw new MissingMethodException(nameof(Control), name);

    private static void Call(MethodInfo method, Control control, params object[] arguments) => method.Invoke(control, arguments);

    /// <summary>A dark title bar, or a light one; WinForms sets it only as a window shows.</summary>
    public static void DarkTitleBar(IntPtr window, bool dark)
    {
        const int DwmwaUseImmersiveDarkMode = 20;
        var value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(window, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    internal static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr window, string? subAppName, string? subIdList);

    /// <summary>The space between sections, between a heading and its card, and inside a card.</summary>
    public static readonly Padding PagePadding = new(24, 16, 24, 16);
    public static readonly Padding CardPadding = new(16, 12, 16, 12);
    public static readonly Padding HeadingMargin = new(2, 14, 0, 6);
    public static readonly Padding CardMargin = new(0, 0, 0, 4);

    public static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)Math.Round(from.R + ((to.R - from.R) * amount)),
        (int)Math.Round(from.G + ((to.G - from.G) * amount)),
        (int)Math.Round(from.B + ((to.B - from.B) * amount)));

    private static readonly string? SemiboldFamily = Installed("Segoe UI Semibold");

    /// <summary>Segoe Fluent Icons on Windows 11, its predecessor on Windows 10; both have the same code points.</summary>
    private static readonly string? IconFamily = Installed("Segoe Fluent Icons") ?? Installed("Segoe MDL2 Assets");

    private static string? Installed(string family) =>
        FontFamily.Families.Any(f => f.Name.Equals(family, StringComparison.OrdinalIgnoreCase)) ? family : null;

    /// <summary>A page's or a card's title: 15 pt over the usual 9.</summary>
    public static Font Title(Font body) => Semibold(body, 5f / 3);

    /// <summary>A section's heading: 10.5 pt over the usual 9.</summary>
    public static Font Heading(Font body) => Semibold(body, 7f / 6);

    private static Font Semibold(Font body, float scale) => SemiboldFamily is { } family
        ? new Font(family, body.SizeInPoints * scale, FontStyle.Regular, GraphicsUnit.Point)
        : new Font(body.FontFamily, body.SizeInPoints * scale, FontStyle.Bold, GraphicsUnit.Point);

    /// <summary>The icon font at <paramref name="scale"/> times the body size, or null without one.</summary>
    public static Font? Icons(Font body, float scale = 4f / 3) =>
        IconFamily is { } family ? new Font(family, body.SizeInPoints * scale, FontStyle.Regular, GraphicsUnit.Point) : null;

    // Glyphs of the icon font.
    public const string SyncGlyph = "";
    public const string SettingsGlyph = "";
    public const string InfoGlyph = "";
    public const string RepairGlyph = "";

    public const string GeneralGlyph = "\uE771";
    public const string AddGlyph = "\uE710";
    public const string FolderGlyph = "\uE838";
    public const string PlayGlyph = "\uE768";
    public const string StopGlyph = "\uE71A";
    public const string RestartGlyph = "\uE72C";
    public const string DocumentGlyph = "\uE8A5";
    public const string DownloadGlyph = "\uE896";
    public const string CloseGlyph = "\uE711";
    public const string WarningGlyph = "\uE7BA";

    public static Label Heading(string text, Font font) => new()
    {
        Text = text,
        AutoSize = true,
        Font = font,
        Margin = HeadingMargin,
        UseMnemonic = false,
    };

    /// <summary>A label that wraps within its table column.</summary>
    public static Label Text(string text = "", Color? color = null) => new()
    {
        Text = text,
        AutoSize = true,
        Dock = DockStyle.Fill,
        ForeColor = color ?? SystemColors.ControlText,
        Margin = new Padding(0, 3, 0, 3),
        UseMnemonic = false,
    };

    /// <summary>Grey text under a field that says what it is for.</summary>
    public static Label Hint(string text = "") => new()
    {
        Text = text,
        AutoSize = true,
        Dock = DockStyle.Fill,
        ForeColor = Subtle,
        Margin = new Padding(0, 2, 0, 8),
        UseMnemonic = false,
    };

    /// <summary>A note with nothing to say takes no room.</summary>
    public static void ShowOnlyWithText(Label label)
    {
        label.Visible = label.Text.Length > 0;
        label.TextChanged += (_, _) => label.Visible = label.Text.Length > 0;
    }

    /// <summary>A field to type in, as wide as its column.</summary>
    public static TextBox Input(string name, string? placeholder = null) => new()
    {
        Anchor = AnchorStyles.Left | AnchorStyles.Right,
        AccessibleName = name,
        PlaceholderText = placeholder ?? "",
        Margin = new Padding(0, 4, 8, 4),
    };

    /// <summary>A field's caption, in the first column of a card.</summary>
    public static Label Caption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left | AnchorStyles.Top,
        ForeColor = Subtle,
        Margin = new Padding(0, 3, 16, 3),
        UseMnemonic = false,
        Tag = CaptionTag,
    };

    /// <summary>The caption of a field with an input box: lined up with the box's text.</summary>
    public static Label FieldCaption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 4, 16, 4),
        UseMnemonic = false,
        Tag = CaptionTag,
    };

    /// <summary>Marks the captions, so a page can line up the columns of its cards.</summary>
    public static readonly object CaptionTag = new();

    /// <summary>
    /// The captions of all the cards on <paramref name="page"/> as wide as the
    /// widest, so the values and inputs of every card start at the same place.
    /// </summary>
    public static void LineUpCaptions(Control page)
    {
        var captions = Descendants(page).OfType<Label>().Where(l => l.Tag == CaptionTag).ToList();
        var widest = captions.Count == 0
            ? 0
            : captions.Max(c => TextRenderer.MeasureText(c.Text, c.Font, Size.Empty, TextFormatFlags.NoPrefix).Width + c.Padding.Horizontal);
        foreach (var caption in captions)
        {
            if (caption.MinimumSize.Width != widest)
            {
                caption.MinimumSize = new Size(widest, 0);
            }
        }
    }

    /// <summary>
    /// Holds off laying out <paramref name="root"/> and everything in it
    /// until disposed, then lays each out once, inside first: many changes
    /// at once (a new screen scale) cost one layout, not one each.
    /// </summary>
    public static IDisposable OneLayout(Control root)
    {
        var containers = Descendants(root).Prepend(root).Where(c => c.HasChildren).ToList();
        foreach (var container in containers)
        {
            container.SuspendLayout();
        }

        return new Resumer(root, containers);
    }

    /// <summary>
    /// Containers made while layout is held off (see <see cref="OneLayout"/>)
    /// hold off theirs too, until the same resume.
    /// </summary>
    [ThreadStatic]
    private static Resumer? _building;

    public static void HoldWhileBuilding(Control container)
    {
        if (_building is { } building)
        {
            container.SuspendLayout();
            building.Add(container);
        }
    }

    private sealed class Resumer : IDisposable
    {
        private readonly List<Control> _containers;
        private readonly Resumer? _outer;
        private bool _done;

        public Resumer(Control root, List<Control> containers)
        {
            _containers = containers;
            if (!root.IsHandleCreated)
            {
                _outer = _building;
                _building = this;
            }
            else
            {
                _outer = _building;
            }
        }

        public void Add(Control container) => _containers.Add(container);

        public void Dispose()
        {
            if (_done)
            {
                return;
            }

            _done = true;
            if (_building == this)
            {
                _building = _outer;
            }

            // Made later, held inside: last in the list, resumed first.
            for (var i = _containers.Count - 1; i >= 0; i--)
            {
                _containers[i].ResumeLayout(performLayout: true);
            }
        }
    }

    private static IEnumerable<Control> Descendants(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => Descendants(c).Prepend(c));

    public static Button Button(string text) => new()
    {
        Text = text,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(88, 0),
        Padding = new Padding(10, 3, 10, 3),
        Margin = new Padding(0, 4, 8, 4),
        UseVisualStyleBackColor = true,
    };

    /// <summary>A row of buttons that wraps onto a second line when the window is narrow.</summary>
    public static WrapRow ButtonRow(params Control[] buttons)
    {
        var row = new WrapRow { Margin = new Padding(0, 4, 0, 0) };
        row.Controls.AddRange(buttons);
        return row;
    }
}
