using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using OpenCfDrive.App;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.Tests;

/// <summary>
/// The app's window lays itself out whatever the drive's state, at the size
/// it opens at and at its smallest, and with larger text: every text shows
/// whole, every button fits its words, nothing overlaps or sticks out of
/// what holds it, inputs keep room to type, and the activity list keeps some
/// lines. It does on each screen scale the PC has (the windows are created
/// as the app's are, aware of each screen's scale). With
/// OPENCFDRIVE_UI_PICTURES set to a folder, it also saves a picture of each
/// page, for a person to look at.
/// </summary>
public sealed class MainFormLayoutTests
{
    private static readonly string? Pictures = Environment.GetEnvironmentVariable("OPENCFDRIVE_UI_PICTURES");

    public static TheoryData<string> States => new(Samples.Names);

    [Theory]
    [MemberData(nameof(States))]
    public void EveryPage_ShowsAllOfIt_AtEverySize(string state) => Sta.Run(() =>
    {
        var problems = new List<string>();
        foreach (var (screen, largeText) in Scales().SelectMany(s => new[] { (s, false), (s, true) }))
        {
            var app = Samples.App(state);
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            if (largeText)
            {
                form.Font = new Font(form.Font.FontFamily, form.Font.SizeInPoints * 4 / 3);
            }

            form.ShowSnapshot(app.Latest!);
            form.ShowUpdate(app.UpdateStatus);
            form.Show();
            Application.DoEvents();

            var area = Screen.FromControl(form).WorkingArea;
            Assert.True(area.Contains(form.Bounds), $"{state}: the window ({form.Bounds}) is not within the screen ({area})");
            Assert.True(form.Width >= form.MinimumSize.Width && form.Height >= form.MinimumSize.Height, $"{state}: smaller than its minimum");

            foreach (var (size, name) in new[] { (form.Size, "opened"), (form.MinimumSize, "smallest") })
            {
                form.Size = size;
                foreach (var page in Descendants(form).OfType<NavItem>().ToList())
                {
                    page.Checked = true;
                    Application.DoEvents();
                    var where = $"{state}{(largeText ? ", large text" : "")}, {page.Text} page, {name} " +
                                $"({form.ClientSize.Width}x{form.ClientSize.Height} at {form.DeviceDpi} DPI)";
                    problems.AddRange(LayoutProblems(form).Select(p => $"{where}: {p}"));
                    if (page.Text == "Status")
                    {
                        var list = Descendants(form).OfType<ListView>().Single();
                        if (list.Height < form.Font.Height * 6)
                        {
                            problems.Add($"{where}: the activity list is {list.Height} px high, under 6 lines");
                        }
                    }

                    if (Pictures is { Length: > 0 } && !largeText)
                    {
                        Save(form, Path.Combine(Pictures, $"{state}-{page.Text}-{name}-{form.DeviceDpi}.png".Replace(' ', '-')));
                    }
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    [Theory]
    [InlineData(1240, 37, "1,240 folders kept current; 37 to check in the next minute")]
    [InlineData(1, 1, "1 folder kept current; 1 to check in the next minute")]
    [InlineData(0, 0, "-")] // it has not looked at the server yet
    public void TheStatusPage_SaysHowManyFoldersTheServerIsAskedAbout(int kept, int soon, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            var status = new ServiceStatus(1, DateTimeOffset.Now, "1.0", @"C:\drive", "box:", "", ServiceState.Syncing, "", true, true, 0, 0, "", [],
                FoldersKeptCurrent: kept, FoldersDueSoon: soon);

            Assert.Equal(expected, MainForm.ServerChecksText(status));
            Assert.Equal("-", MainForm.ServerChecksText(null));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void TheWindow_FitsTheScreen_AndIsBiggerThanItsSmallest() => Sta.Run(() =>
    {
        foreach (var screen in Scales())
        {
            var app = Samples.App("up to date");
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();

            var area = screen.WorkingArea;
            Assert.Equal(area, Screen.FromControl(form).WorkingArea);
            Assert.True(form.Width <= area.Width * 9 / 10 + 1 && form.Height <= area.Height * 9 / 10 + 1);
            Assert.True(form.Width > form.MinimumSize.Width || form.Width >= area.Width * 9 / 10);
            Assert.True(form.Height > form.MinimumSize.Height || form.Height >= area.Height * 9 / 10);

            // Centred.
            Assert.InRange(form.Left - area.Left - (area.Right - form.Right), -2, 2);
            Assert.InRange(form.Top - area.Top - (area.Bottom - form.Bottom), -2, 2);
        }
    });

    /// <summary>
    /// The spacing, given at 96 DPI, comes out at the screen's scale: on the
    /// main screen, and on one with another scale (where the window is
    /// created at the main screen's scale, then moved). Setting the window
    /// to scale before adding what it holds left it all at 96 DPI sizes.
    /// </summary>
    [Fact]
    public void TheSpacing_FollowsTheScreensScale() => Sta.Run(() =>
    {
        foreach (var screen in Scales())
        {
            var app = Samples.App("up to date");
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();

            var scale = form.DeviceDpi / 96f;
            var caption = Descendants(form).OfType<Label>().First(l => l.Text == "Folder");
            var card = (Card)caption.Parent!;
            Assert.InRange(card.Padding.Left, (int)(16 * scale) - 1, (int)(16 * scale) + 1);
            Assert.InRange(caption.Margin.Right, (int)(16 * scale) - 1, (int)(16 * scale) + 1);
            Assert.InRange(form.Font.Height, (int)(15 * scale), (int)(17 * scale) + 1);
        }
    });

    /// <summary>
    /// "Sync now" shows for a running drive. It can be pressed once the drive
    /// is connected, offline too (asking then tries the server again), and
    /// says that the server is being checked while it is.
    /// </summary>
    [Fact]
    public void SyncNow_IsOfferedForAConnectedDrive_AndSaysWhileItChecks() => Sta.Run(() =>
    {
        static (bool Shown, bool Enabled, string Text) SyncNow(FakeApp app)
        {
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(Screen.PrimaryScreen!);
            form.ShowSnapshot(app.Latest!);
            form.Show();
            Application.DoEvents();
            var button = Descendants(form).OfType<Button>().Single(b => b.Text is "Sync now" or "Checking the server...");
            return (button.Visible, button.Enabled, button.Text);
        }

        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("up to date")));
        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("offline")));
        Assert.Equal((true, false, "Checking the server..."), SyncNow(Samples.App("checking the server")));
        Assert.False(SyncNow(Samples.App("not set up")).Shown);
        Assert.False(SyncNow(Samples.App("rclone not found")).Shown);

        // Still starting: it looks at the server by itself as soon as it has.
        var running = Samples.App("up to date");
        var starting = running.Latest! with { Status = running.Latest!.Status! with { State = ServiceState.Starting } };
        Assert.Equal((true, false, "Sync now"), SyncNow(new FakeApp(starting, running.UpdateStatus)));
    });

    /// <summary>
    /// A running drive with a problem (its rclone stopped) offers what a
    /// running drive has, "Sync now" among it, and "Troubleshoot" after it.
    /// </summary>
    [Fact]
    public void ARunningDriveWithAProblem_OffersSyncNowAndTroubleshoot() => Sta.Run(() =>
    {
        var app = Samples.App("rclone stopped");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowSnapshot(app.Latest!);
        form.Show();
        Application.DoEvents();

        var row = Descendants(form).OfType<Button>().Single(b => b.Text == "Sync now").Parent!;
        var offered = row.Controls.Cast<Control>().Where(c => c.Visible).Select(c => c.Text);
        Assert.Equal(["Open folder", "Sync now", "Stop syncing", "Restart", "Troubleshoot"], offered);
    });

    /// <summary>
    /// The notification area icon's menu, in each of the drive's states and
    /// on each screen scale: every line shows its whole text, below the one
    /// before it, beside its glyph; a long remote is cut, not the menu made
    /// as wide as it.
    /// </summary>
    [Theory]
    [MemberData(nameof(States))]
    public void TheTrayMenu_ShowsAllOfIt(string state) => Sta.Run(() =>
    {
        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu { Opacity = 0, AutoClose = false };
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            menu.Show(new Point(screen.WorkingArea.Left + 50, screen.WorkingArea.Top + 50));
            Application.DoEvents();

            var where = $"{state} at {menu.DeviceDpi} DPI";
            var bottom = 0;
            foreach (var item in menu.Items.Cast<ToolStripItem>().Where(i => i.Visible))
            {
                if (item.Bounds.Top < bottom)
                {
                    problems.Add($"{where}: \"{item.Text}\" starts at {item.Bounds.Top}, above the end of the line before it ({bottom})");
                }

                bottom = item.Bounds.Bottom;
                if (!menu.ClientRectangle.Contains(item.Bounds))
                {
                    problems.Add($"{where}: \"{item.Text}\" at {item.Bounds} sticks out of the menu ({menu.ClientSize})");
                }

                if (item is ToolStripMenuItem)
                {
                    var needs = TextRenderer.MeasureText(item.Text, item.Font, Size.Empty, TextFormatFlags.NoPrefix);
                    if (needs.Height > item.Height || needs.Width > item.ContentRectangle.Width)
                    {
                        problems.Add($"{where}: \"{item.Text}\" needs {needs} and has {item.ContentRectangle.Size}");
                    }
                }
            }

            Assert.True(menu.Width < screen.WorkingArea.Width / 2, $"{where}: the menu is {menu.Width} wide");
            if (Pictures is { Length: > 0 })
            {
                Directory.CreateDirectory(Pictures);
                using var picture = new Bitmap(menu.Width, menu.Height);
                menu.DrawToBitmap(picture, new Rectangle(Point.Empty, menu.Size));
                picture.Save(Path.Combine(Pictures, $"{state}-menu-{menu.DeviceDpi}.png".Replace(' ', '-')), ImageFormat.Png);
            }

            menu.Close();
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    /// <summary>
    /// The window a click on the icon opens, in each of the drive's states and
    /// on each screen scale: whole on its screen, its buttons with all their
    /// words, nothing over anything else, and room for at least four files.
    /// </summary>
    [Theory]
    [MemberData(nameof(States))]
    public void TheFlyout_ShowsAllOfIt(string state) => Sta.Run(() =>
    {
        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var flyout = new TrayFlyout(app) { Opacity = 0 };
            flyout.ShowSnapshot(app.Latest!);
            flyout.ShowTransfers(state == "not set up" ? null : state == "offline" ? TransferList.Empty : Samples.Transfers());
            flyout.PlaceNear(new Point(screen.WorkingArea.Right - 100, screen.WorkingArea.Top + 5));
            flyout.Show();
            Application.DoEvents();

            var where = $"{state} at {flyout.DeviceDpi} DPI";
            if (!screen.WorkingArea.Contains(flyout.Bounds))
            {
                problems.Add($"{where}: {flyout.Bounds} is not within {screen.WorkingArea}");
            }

            // Each line has its words: ink beside its icon, at the height of both its texts.
            using (var drawn = new Bitmap(flyout.Width, flyout.Height))
            {
                flyout.DrawToBitmap(drawn, new Rectangle(Point.Empty, flyout.Size));
                bool Ink(Rectangle area)
                {
                    for (var y = area.Top; y < area.Bottom; y++)
                    {
                        for (var x = area.Left; x < area.Right; x++)
                        {
                            if (drawn.GetPixel(x, y).GetBrightness() < 0.75f)
                            {
                                return true;
                            }
                        }
                    }

                    return false;
                }

                var line = flyout.Font.Height;
                for (var i = 0; flyout.List.Visible && i < flyout.List.Items.Count; i++)
                {
                    var item = flyout.List.GetItemRectangle(i);
                    if (item.Bottom > flyout.List.ClientSize.Height)
                    {
                        break;
                    }

                    var row = flyout.List.Rows.ElementAt(i);
                    var retry = TransferListBox.DescribeRetry(row.Transfer, DateTimeOffset.Now) is null ? 0 : line + 1;
                    var text = new Rectangle(flyout.List.Left + (line * 3), flyout.List.Top + item.Bottom - (line * 7 / 2) - retry, line * 4, line * 3);
                    if (retry > 0 && !Ink(new Rectangle(text.Left, flyout.List.Top + item.Bottom - (line * 5 / 2), line * 4, line * 2)))
                    {
                        problems.Add($"{where}: line {i} does not say when it is tried again");
                    }

                    foreach (var half in new[] { text with { Height = (line * 3) / 2 }, text with { Y = text.Y + (line * 3 / 2), Height = line * 3 / 2 } })
                    {
                        if (!Ink(half))
                        {
                            problems.Add($"{where}: line {i} has nothing drawn in {half}");
                        }
                    }
                }

                if (!flyout.List.Visible && !Ink(Rectangle.Inflate(flyout.List.Bounds, -line * 2, -line * 2)))
                {
                    problems.Add($"{where}: an empty list says nothing");
                }
            }

            var controls = flyout.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            foreach (var control in controls)
            {
                if (!flyout.ClientRectangle.Contains(control.Bounds))
                {
                    problems.Add($"{where}: {Describe(control)} at {control.Bounds} sticks out of {flyout.ClientSize}");
                }

                if (control is Button && control.Width < control.GetPreferredSize(Size.Empty).Width)
                {
                    problems.Add($"{where}: {Describe(control)} is {control.Width} wide, needs {control.GetPreferredSize(Size.Empty).Width}");
                }

                problems.AddRange(controls.Where(o => o != control && o.Bounds.IntersectsWith(control.Bounds)).Select(o => $"{where}: {Describe(control)} overlaps {Describe(o)}"));
            }

            if (flyout.List.Items.Count >= 4 && flyout.List.GetItemRectangle(3).Bottom > flyout.List.ClientSize.Height)
            {
                problems.Add($"{where}: under four files fit");
            }

            if (Pictures is { Length: > 0 })
            {
                Directory.CreateDirectory(Pictures);
                using var picture = new Bitmap(flyout.Width, flyout.Height);
                flyout.DrawToBitmap(picture, new Rectangle(Point.Empty, flyout.Size));
                picture.Save(Path.Combine(Pictures, $"{state}-flyout-{flyout.DeviceDpi}.png".Replace(' ', '-')), ImageFormat.Png);
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
    });

    /// <summary>A list that only says something else keeps its place and what is chosen.</summary>
    [Fact]
    public void TheFlyoutsList_KeepsItsPlace_WhileAFileMovesOn() => Sta.Run(() =>
    {
        var app = Samples.App("syncing");
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        var transfers = Samples.Transfers();
        flyout.ShowTransfers(transfers);
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();
        flyout.List.TopIndex = 3;
        flyout.List.SelectedIndex = 4;
        var top = flyout.List.TopIndex;

        var moved = transfers with { Active = [transfers.Active[0] with { Bytes = 80_000_000 }, .. transfers.Active.Skip(1)] };
        flyout.ShowTransfers(moved);
        Assert.Equal((top, 4), (flyout.List.TopIndex, flyout.List.SelectedIndex));
        Assert.Equal(80_000_000, flyout.List.Rows.First().Transfer.Bytes);

        // One that ended moves to the other part.
        var ended = new TransferList(moved.Active.Skip(1).ToList(), [moved.Active[0] with { State = TransferState.Done }, .. moved.Recent]);
        flyout.ShowTransfers(ended);
        Assert.Equal(["In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(ended.Active.Count + ended.Recent.Count, flyout.List.Items.Count);
    });

    [Theory]
    [InlineData(1800, 10, 1488, 12)] // a taskbar on top: under it, at the right
    [InlineData(1800, 1070, 1488, 576)] // at the bottom: over it
    [InlineData(10, 1070, 12, 576)] // at the left
    [InlineData(960, 1070, 780, 576)] // the middle of a centred taskbar
    public void TheFlyout_StandsAtTheEdgeTheClickIsNearer(int x, int y, int left, int top) =>
        Assert.Equal(new Point(left, top), TrayFlyout.PlaceFor(new Rectangle(0, 0, 1860, 1068), new Size(360, 480), new Point(x, y), 12));

    [Theory]
    [InlineData(TransferKind.Upload, TransferState.Done, "Photos/2026/a.jpg", null, "Uploaded to 2026, 5 min ago")]
    [InlineData(TransferKind.Upload, TransferState.Done, "a.jpg", null, "Uploaded, 5 min ago")]
    [InlineData(TransferKind.Download, TransferState.Done, "Photos/a.jpg", null, "Downloaded from Photos, 5 min ago")]
    [InlineData(TransferKind.Upload, TransferState.Active, "a.jpg", null, "Uploading 2.0 MB")]
    [InlineData(TransferKind.Upload, TransferState.Active, "a.jpg", 1048576L, "1.0 MB of 2.0 MB, 512.0 KB/s")]
    [InlineData(TransferKind.Upload, TransferState.Failed, "a.jpg", null, "The server answered 413 Payload Too Large.")]
    public void AFilesLine_SaysWhatBecomesOfIt(TransferKind kind, TransferState state, string path, long? bytes, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            var now = DateTimeOffset.Now;
            var transfer = new Transfer(
                1, kind, path, 2 << 20, state, now.AddMinutes(-5.5), bytes, bytes is null ? null : 512 << 10,
                state == TransferState.Failed ? "The server answered 413 Payload Too Large." : null);

            Assert.Equal(expected, TransferListBox.Describe(transfer, now));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Theory]
    [InlineData(10, "Trying again soon")]
    [InlineData(-10, "Trying again soon")]
    [InlineData(125, "Trying again in 3 min")]
    [InlineData(3600, "Trying again in 1 hour")]
    [InlineData(86400, "Trying again in 24 hours")]
    public void AFailedFile_SaysWhenItIsTriedAgain(int seconds, string expected)
    {
        var now = DateTimeOffset.Now;
        var failed = new Transfer(1, TransferKind.Upload, "a.txt", 1, TransferState.Failed, now, Problem: "no", RetryAt: now.AddSeconds(seconds));

        Assert.Equal(expected, TransferListBox.DescribeRetry(failed, now));
        Assert.Null(TransferListBox.DescribeRetry(failed with { RetryAt = null }, now));
        Assert.Null(TransferListBox.DescribeRetry(failed with { State = TransferState.Done }, now));
        Assert.Equal("Open in another program; it's sent once closed", TransferListBox.Describe(failed with { State = TransferState.Waiting }, now));
    }

    /// <summary>The menu offers what the drive's state allows, and says it on top.</summary>
    [Fact]
    public void TheTrayMenu_OffersWhatCanBeDone() => Sta.Run(() =>
    {
        static (string Header, string Enabled) Menu(string state)
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu();
            menu.Show(app.Latest, app.UpdateStatus, app.Busy, app.Checking);
            var offered = new[] { menu.SyncNow, menu.Start, menu.Stop, menu.Restart, menu.InstallUpdate }
                .Where(i => i.Enabled && i.Available).Select(i => i.Text);
            return (menu.Items[0].Text!, string.Join(", ", offered));
        }

        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing"), Menu("up to date"));
        Assert.Equal(("Offline, box:", "Sync now, Stop syncing, Restart syncing"), Menu("offline"));
        Assert.Equal(("Up to date, box:", "Stop syncing, Restart syncing"), Menu("checking the server"));
        Assert.Equal(("Not set up, OpenCfDrive", ""), Menu("not set up"));
        Assert.Equal(("rclone not found, box:", "Start syncing"), Menu("rclone not found"));
        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing, Restart and update to 1.4.0"), Menu("update ready"));
    });

    /// <summary>A screen of each scale the PC has.</summary>
    private static IEnumerable<Screen> Scales() => Screen.AllScreens.DistinctBy(Dpi);

    private static uint Dpi(Screen screen)
    {
        var monitor = MonitorFromPoint(new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1), 2);
        return GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi : 96;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    /// <summary>What a person would see cut off, squeezed or on top of something else.</summary>
    private static IEnumerable<string> LayoutProblems(Control root)
    {
        foreach (var control in Descendants(root).Where(Shown))
        {
            var parent = control.Parent!;
            var name = Describe(control);

            // Within what holds it (a page that scrolls holds more than it shows).
            if (parent is not ScrollableControl { AutoScroll: true } && parent is not Form)
            {
                var room = parent.ClientRectangle;
                room.Inflate(1, 1);
                if (!room.Contains(control.Bounds))
                {
                    yield return $"{name} at {control.Bounds} sticks out of its {Describe(parent)} ({parent.ClientSize.Width}x{parent.ClientSize.Height})";
                }
            }

            // All of its text.
            if (control is Label or ButtonBase && control.Text.Length > 0)
            {
                var needs = control.GetPreferredSize(new Size(control.Width, 0));
                if (needs.Height > control.Height + 1 || (control is ButtonBase && needs.Width > control.Width + 1))
                {
                    yield return $"{name} is {control.Width}x{control.Height} but its text needs {needs.Width}x{needs.Height}";
                }
            }

            if (control is TextBoxBase or ComboBox && control.Width < control.Font.Height * 8)
            {
                yield return $"{name} is {control.Width} px wide: too narrow to type in";
            }

            // No empty space: each row of a card as high as what is in it needs.
            if (control is Card card)
            {
                var heights = card.GetRowHeights();
                for (var row = 0; row < heights.Length; row++)
                {
                    var cells = card.Controls.Cast<Control>()
                        .Where(c => c.Visible && card.GetRow(c) == row && card.GetRowSpan(c) == 1)
                        .ToList();
                    var needs = cells.Count == 0 ? 0 : cells.Max(c => c.GetPreferredSize(new Size(c.Width, 0)).Height + c.Margin.Vertical);
                    if (heights[row] > needs + 2)
                    {
                        yield return $"row {row} of a card is {heights[row]} px high, but what is in it needs {needs} " +
                                     $"({string.Join(", ", cells.Select(Describe))})";
                    }
                }

                if (card.Height > heights.Sum() + card.Padding.Vertical + 2)
                {
                    yield return $"a card is {card.Height} px high, but its rows need {heights.Sum() + card.Padding.Vertical}";
                }
            }
        }

        foreach (var parent in Descendants(root).Prepend(root).Where(c => c == root || Shown(c)))
        {
            var children = parent.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            for (var i = 0; i < children.Count; i++)
            {
                for (var j = i + 1; j < children.Count; j++)
                {
                    if (children[i].Bounds.IntersectsWith(children[j].Bounds))
                    {
                        yield return $"{Describe(children[i])} {children[i].Bounds} overlaps {Describe(children[j])} {children[j].Bounds}";
                    }
                }
            }
        }
    }

    /// <summary>Shown on screen: it and everything holding it are visible.</summary>
    private static bool Shown(Control control)
    {
        for (var c = control; c is not null; c = c.Parent)
        {
            if (!c.Visible)
            {
                return false;
            }
        }

        return true;
    }

    private static string Describe(Control control) =>
        $"{control.GetType().Name}{(control.Text is { Length: > 0 } text ? $" \"{(text.Length > 40 ? text[..40] + "..." : text)}\"" : "")}";

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    /// <summary>The window as it shows, and each page whole, scrolled part included.</summary>
    private static void Save(Form form, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var window = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(window, new Rectangle(Point.Empty, form.Size));
            window.Save(path, ImageFormat.Png);
        }
    }

    /// <summary>The drive in each state the window shows differently.</summary>
    private static class Samples
    {
        public static readonly string[] Names =
        [
            "not set up", "up to date", "syncing", "offline", "rclone not found", "own rclone", "update ready", "long names",
            "checking the server", "rclone stopped",
        ];

        private const string Root = @"C:\Users\someone\OpenCfDrive";

        public static FakeApp App(string state)
        {
            var remote = state == "long names" ? "a-remote-with-a-long-name:photos/2026/holidays/the-summer-trip/edited" : "box:";
            var root = state == "long names" ? @"C:\Users\someone.with.a.long.name\Documents\Cloud drives\OpenCfDrive for the photos" : Root;
            var own = state == "own rclone";
            var saved = state == "not set up"
                ? new DriveSettings()
                : new DriveSettings { Remote = remote, SyncRoot = root, ManageRclone = !own, RcUser = own ? "opencfdrive" : null };
            var settings = new EffectiveSettings(
                new EffectiveSetting(root, SettingSource.SettingsFile, DriveSettingsFile.SyncRootVariable),
                state == "not set up"
                    ? new EffectiveSetting("", SettingSource.Default, DriveSettingsFile.RemoteVariable)
                    : new EffectiveSetting(remote, SettingSource.SettingsFile, DriveSettingsFile.RemoteVariable),
                new EffectiveSetting(DriveSettingsFile.DefaultRcUrl, SettingSource.Default, DriveSettingsFile.RcUrlVariable),
                ManageRclone: !own,
                RcUser: own ? "opencfdrive" : null,
                RcPassword: own ? "secret" : null);

            var running = state is not ("not set up" or "rclone not found");
            var rclone = state == "rclone not found"
                ? new RcloneProbeResult("run||", false, false, null,
                    "rclone was not found: it is not on PATH, and OpenCfDrive has not downloaded it.", null)
                : new RcloneProbeResult(own ? "url" : "run||", true, true, "v1.75.2", null, ["box", "a-remote-with-a-long-name"],
                    own ? null : new RcloneProgram(@"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe", RcloneSource.Downloaded),
                    own ? null : @"C:\Users\someone\AppData\Roaming\rclone\rclone.conf");
            // What rclone said about the remote (the window asks for it otherwise).
            var info = state == "not set up"
                ? null
                : running
                    ? new RemoteInfo(SyncStatePaths.NormalizeRemote(remote), "webdav (nextcloud) at https://cloud.example.com/remote.php/dav/files/someone",
                        new RemoteSpace(10L << 30, 3L << 30, 7L << 30), null, null)
                    : new RemoteInfo(SyncStatePaths.NormalizeRemote(remote), null, null, null, "rclone was not found.");

            var activity = state switch
            {
                "syncing" => new SyncActivity(Sending: 3, Downloading: 1),
                "offline" => new SyncActivity(Waiting: 2),
                "up to date" or "update ready" or "long names" or "checking the server" => SyncActivity.None,
                _ => new SyncActivity(Failing: 1),
            };
            var status = running
                ? new ServiceStatus(
                    ProcessId: 4242,
                    StartedAt: DateTimeOffset.Now.AddHours(-3),
                    Version: "1.3.0",
                    SyncRoot: root,
                    Remote: remote,
                    RcUrl: "http://127.0.0.1:24858",
                    State: state == "offline" ? ServiceState.Offline : ServiceState.Syncing,
                    Detail: state == "offline"
                        ? "The server can't be reached (no such host is known). Files you downloaded still open; your changes wait for it."
                        : "The drive is registered with Explorer and connected.",
                    Registered: true,
                    Connected: true,
                    ItemsTracked: 1234,
                    BytesDownloaded: 52_000_000,
                    LogPath: @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\OpenCfDrive.log",
                    RecentActivity: Activity(state == "long names" ? 0 : 40),
                    Rclone: own
                        ? new RcloneStatus(false, DriveSettingsFile.DefaultRcUrl, null, null, "v1.75.2", null, "Running", "rclone v1.75.2 answers.", null)
                        : state == "rclone stopped" // the service runs, its rclone does not: a running drive with a problem
                            ? new RcloneStatus(true, "http://127.0.0.1:24858", @"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe",
                                nameof(RcloneSource.Downloaded), "v1.75.2", null, "Restarting", "rclone stopped (exit code 1). Starting it again in 30 s.",
                                @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\rclone.log")
                            : new RcloneStatus(true, "http://127.0.0.1:24858", @"C:\Users\someone\AppData\Local\OpenCfDrive\rclone\rclone.exe",
                                nameof(RcloneSource.Downloaded), "v1.75.2", 5151, "Running", "rclone v1.75.2 runs (process 5151).",
                                @"C:\Users\someone\AppData\Local\OpenCfDrive\logs\rclone.log"),
                    Activity: activity,
                    Revision: 3,
                    FoldersKeptCurrent: 1240,
                    FoldersDueSoon: 37)
                : null;

            var update = state == "update ready"
                ? new UpdateStatus(UpdateStage.Ready, "OpenCfDrive 1.4.0 is downloaded and ready to install.", new Version(1, 4, 0),
                    "https://github.com/owner/name/releases/tag/v1.4.0", DateTimeOffset.Now)
                : new UpdateStatus(UpdateStage.UpToDate, "You have the latest version.", CheckedAt: DateTimeOffset.Now);

            return new FakeApp(new DriveSnapshot(saved, null, settings, running, status, rclone, info), update)
            {
                Checking = state == "checking the server", // a "Sync now" under way
            };
        }

        public static TransferList Transfers()
        {
            var now = DateTimeOffset.Now;
            return new TransferList(
                [
                    new Transfer(101, TransferKind.Upload, "Videos/holiday-2026.mp4", 96_000_000, TransferState.Active, now, 48_000_000, 3_200_000),
                    new Transfer(102, TransferKind.Upload, "Budget draft.xlsx", 2_000_000, TransferState.Active, now),
                    new Transfer(103, TransferKind.Download, "Documents/report.pdf", 8_000_000, TransferState.Active, now, 6_500_000, 1_500_000),
                ],
                [
                    new Transfer(100, TransferKind.Upload, "Photos/IMG_2041.jpg", 4_000_000, TransferState.Done, now.AddMinutes(-1), 4_000_000),
                    new Transfer(99, TransferKind.Download, "contract.pdf", 300_000, TransferState.Done, now.AddMinutes(-9), 300_000),
                    new Transfer(98, TransferKind.Upload, "Backups/backup.zip", 300_000_000, TransferState.Failed, now.AddHours(-2), null, null,
                        "The server answered 413 Payload Too Large.", now.AddHours(22)),
                    new Transfer(120, TransferKind.Upload, "Documents/letter.docx", 40_000, TransferState.Waiting, now.AddHours(-2)),
                    .. Enumerable.Range(0, 20).Select(i => new Transfer(
                        97 - i, TransferKind.Upload, $"Documents/A folder with a long name/a file whose name is rather long as well {i}.docx",
                        20_000, TransferState.Done, now.AddHours(-3 - i), 20_000)),
                ]);
        }

        private static List<ActivityEntry> Activity(int count) => Enumerable.Range(0, count)
            .Select(i => new ActivityEntry(
                DateTimeOffset.Now.AddMinutes(i - count),
                i % 7 == 3 ? "Warning" : i % 11 == 5 ? "Error" : "Information",
                i % 3 == 0
                    ? $"Uploaded 'Documents/Projects/A folder with a long name/report-{i}.docx' (1.2 MB) after the server answered slowly"
                    : $"Downloaded 'photo-{i}.jpg'"))
            .ToList();
    }

    private sealed class FakeApp(DriveSnapshot latest, UpdateStatus update) : IDriveApp
    {
        public DriveSnapshot? Latest { get; } = latest;

        public bool Busy => false;

        public bool Checking { get; init; }

        public Version CurrentVersion { get; } = new(1, 3, 0);

        public UpdateStatus UpdateStatus { get; } = update;

        public Task CheckForUpdatesAsync() => Task.CompletedTask;

        public Task InstallUpdateAsync(bool ask = false) => Task.CompletedTask;

        public Task StartAsync() => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public Task RestartAsync() => Task.CompletedTask;

        public Task SyncNowAsync() => Task.CompletedTask;

        public Task<string?> ApplySettingsAsync(DriveSettings settings, DriveChange change) => Task.FromResult<string?>(null);

        public Task<string?> DownloadRcloneAsync(IProgress<string> progress) => Task.FromResult<string?>(null);

        public void OpenFolder()
        {
        }

        public void ShowItem(string path)
        {
        }

        public void ShowWindow(bool settings = false)
        {
        }

        public void OpenLog()
        {
        }

        public void OpenRcloneLog()
        {
        }

        public void Open(string target)
        {
        }
    }

    /// <summary>
    /// Windows Forms needs a single-threaded apartment; and the app is aware
    /// of each screen's scale (PerMonitorV2), so the window is too.
    /// </summary>
    private static class Sta
    {
        public static void Run(Action action)
        {
            ExceptionDispatchInfo? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    // As ApplicationConfiguration.Initialize does in the app; once a
                    // process has chosen, the thread is made aware all the same.
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                    SetThreadDpiAwarenessContext(-4); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
                    action();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            Application.EnableVisualStyles(); // as the app does: themed buttons, the sizes they really have
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }
}
