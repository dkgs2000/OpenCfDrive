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
/// as the app's are, aware of each screen's scale), light and dark. With
/// OPENCFDRIVE_UI_PICTURES set to a folder, it also saves a picture of each
/// page, for a person to look at.
/// </summary>
public sealed partial class MainFormLayoutTests
{
    private static readonly string? Pictures = Environment.GetEnvironmentVariable("OPENCFDRIVE_UI_PICTURES");

    public static TheoryData<string> States => new(Samples.Names);

    /// <summary>Each state, light and dark.</summary>
    public static TheoryData<string, bool> StatesLightAndDark
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var state in Samples.Names)
            {
                data.Add(state, false);
                data.Add(state, true);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StatesLightAndDark))]
    public void EveryPage_ShowsAllOfIt_AtEverySize(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();

        // Dark draws the same text in the same fonts: larger text once is enough.
        foreach (var (screen, largeText) in Scales().SelectMany(s => dark ? [(s, false)] : new[] { (s, false), (s, true) }))
        {
            var app = Samples.App(state);
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(screen);
            if (largeText)
            {
                form.Font = new Font(form.Font.FontFamily, form.Font.SizeInPoints * 4 / 3);
            }

            form.ShowDrive(app.Drives[0]);
            form.ShowUpdate(app.UpdateStatus);
            form.ShowTransfers(state is "not set up" or "rclone not found" ? null : state == "offline" ? TransferList.Empty : Samples.Transfers());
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
                    var where = $"{state}{(dark ? ", dark" : "")}{(largeText ? ", large text" : "")}, {page.Text} page, {name} " +
                                $"({form.ClientSize.Width}x{form.ClientSize.Height} at {form.DeviceDpi} DPI)";
                    problems.AddRange(LayoutProblems(form).Select(p => $"{where}: {p}"));
                    if (page.Text == "Status")
                    {
                        var list = Descendants(form).OfType<ListView>().Single(l => l.AccessibleName == "Recent activity");
                        if (list.Height < form.Font.Height * 6)
                        {
                            problems.Add($"{where}: the activity list is {list.Height} px high, under 6 lines");
                        }
                    }

                    if (Pictures is { Length: > 0 } && !largeText)
                    {
                        Save(form, Path.Combine(Pictures, $"{state}-{page.Text}-{name}-{form.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')));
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
            form.ShowDrive(app.Drives[0]);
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
            form.ShowDrive(app.Drives[0]);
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
    /// says that the server is being checked while it is. Only then there is a
    /// "Cancel" beside it.
    /// </summary>
    [Fact]
    public void SyncNow_IsOfferedForAConnectedDrive_AndSaysWhileItChecks() => Sta.Run(() =>
    {
        static (bool Shown, bool Enabled, string Text) SyncNow(FakeApp app)
        {
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(Screen.PrimaryScreen!);
            form.ShowDrive(app.Drives[0]);
            form.Show();
            Application.DoEvents();
            var button = Descendants(form).OfType<Button>().Single(b => b.Text is "Sync now" || b.Text.StartsWith("Checking the server", StringComparison.Ordinal));
            var cancel = Descendants(form).OfType<Button>().Single(b => b.AccessibleName == TrayApp.CancelCheckText);
            Assert.Equal(app.Fakes[0].Checking, Shown(cancel));
            if (Shown(cancel))
            {
                cancel.PerformClick();
                Assert.Equal(["cancel sync now"], app.Fakes[0].Asked);
            }

            return (button.Visible, button.Enabled, button.Text);
        }

        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("up to date")));
        Assert.Equal((true, true, "Sync now"), SyncNow(Samples.App("offline")));
        Assert.Equal((true, false, "Checking the server (43%)"), SyncNow(Samples.App("checking the server")));
        Assert.False(SyncNow(Samples.App("not set up")).Shown);
        Assert.False(SyncNow(Samples.App("rclone not found")).Shown);

        // Still starting: it looks at the server by itself as soon as it has.
        var running = Samples.App("up to date");
        var starting = running.Latest! with { Status = running.Latest!.Status! with { State = ServiceState.Starting } };
        Assert.Equal((true, false, "Sync now"), SyncNow(new FakeApp(starting)));
        Assert.Equal((true, false, "Sync now"), SyncNow(Samples.App("starting")));
    });

    /// <summary>The Status page has a bar for how far the start is, and none once the drive is up.</summary>
    [Fact]
    public void TheStatusPage_ShowsHowFarTheStartIs() => Sta.Run(() =>
    {
        var app = Samples.App("starting");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(app.Drives[0]);
        form.Show();
        Application.DoEvents();

        var bar = Descendants(form).OfType<DriveBar>().Single();
        Assert.True(Shown(bar));
        Assert.Equal((43, bar.LogicalToDeviceUnits(DriveBar.Thickness)), (bar.Percent, bar.Height));
        Assert.Contains(Descendants(form).OfType<Label>(), label => Shown(label) && label.Text == "Starting (43%)");

        app.Fakes[0].Latest = Samples.App("up to date").Latest;
        form.ShowDrive(app.Drives[0]);
        Application.DoEvents();
        Assert.False(bar.Visible);
    });

    /// <summary>
    /// A "Sync now" has the same bar, with the percentage, on the Status page,
    /// in the list of drives and in the window at the icon. They follow what
    /// the service says at once.
    /// </summary>
    [Fact]
    public void ASyncNow_ShowsHowFarItIs() => Sta.Run(() =>
    {
        var app = Samples.App("checking the server");
        var (drive, running) = (app.Fakes[0], app.Latest!);
        DriveSnapshot Now(ServiceState state, int? percent) =>
            running with { Status = running.Status! with { State = state, Activity = new SyncActivity(Checked: percent) } };

        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(drive);
        form.Show();
        using var flyout = new TrayFlyout(app);
        Application.DoEvents();

        var bar = Descendants(form).OfType<DriveBar>().Single();
        var button = Descendants(form).OfType<Button>().Single(b => b.Text == "Checking the server (43%)");
        var row = Descendants(form).OfType<DriveRow>().Single();
        (int? Bar, string Button, string Row) Shows() => (Shown(bar) ? bar.Percent : null, button.Text, row.Line);
        Assert.Equal((43, "Checking the server (43%)", "Checking (43%)"), Shows());

        app.Now(Now(ServiceState.Syncing, 60), changed =>
        {
            form.ShowCheck(changed);
            flyout.ShowDrive(changed);
        });
        Assert.Equal((60, "Checking the server (60%)", "Checking (60%)"), Shows());
        Assert.EndsWith("Checking the server (60%)", flyout.AccessibleName, StringComparison.Ordinal);
        Assert.Equal("Checking the server (60%)", DriveTexts.State(drive));

        // Offline it only tries the server again; a service from before does not say how far it is.
        foreach (var unknown in new[] { Now(ServiceState.Offline, 0), Now(ServiceState.Syncing, null) })
        {
            app.Now(unknown, form.ShowDrive);
            Assert.Equal((null, "Checking the server...", "box:"), Shows());
        }

        // Stopped meanwhile: the window says that.
        app.Now(Now(ServiceState.Syncing, 60), form.ShowDrive);
        drive.Doing = "Stopping";
        form.ShowDrive(drive);
        Assert.Equal((null, "box:"), (Shows().Bar, Shows().Row));

        // Over, or one that a script asked for: not the user's.
        (drive.Doing, drive.Checking) = (null, false);
        form.ShowDrive(drive);
        Assert.Equal((null, "Sync now", "box:"), Shows());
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
        form.ShowDrive(app.Drives[0]);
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
    [MemberData(nameof(StatesLightAndDark))]
    public void TheTrayMenu_ShowsAllOfIt(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu(app) { Opacity = 0, AutoClose = false };
            menu.Follow();
            menu.Show(new Point(screen.WorkingArea.Left + 50, screen.WorkingArea.Top + 50));
            Application.DoEvents();

            var where = $"{state}{(dark ? ", dark," : "")} at {menu.DeviceDpi} DPI";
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
                picture.Save(Path.Combine(Pictures, $"{state}-menu-{menu.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')), ImageFormat.Png);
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
    [MemberData(nameof(StatesLightAndDark))]
    public void TheFlyout_ShowsAllOfIt(string state, bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        var problems = new List<string>();
        foreach (var screen in Scales())
        {
            var app = Samples.App(state);
            using var flyout = new TrayFlyout(app) { Opacity = 0 };
            flyout.ShowDrive(app.Drives[0]);
            flyout.ShowTransfers(state == "not set up" ? null : state == "offline" ? TransferList.Empty : Samples.Transfers());
            flyout.PlaceNear(new Point(screen.WorkingArea.Right - 100, screen.WorkingArea.Top + 5));
            flyout.Show();
            Application.DoEvents();

            var where = $"{state}{(dark ? ", dark," : "")} at {flyout.DeviceDpi} DPI";
            if (!screen.WorkingArea.Contains(flyout.Bounds))
            {
                problems.Add($"{where}: {flyout.Bounds} is not within {screen.WorkingArea}");
            }

            // Each line has its words: ink beside its icon, at the height of both
            // its texts. Ink is what stands out from the card, dark or light.
            using (var drawn = new Bitmap(flyout.Width, flyout.Height))
            {
                flyout.DrawToBitmap(drawn, new Rectangle(Point.Empty, flyout.Size));
                var paper = Theme.Card.GetBrightness();
                bool Ink(Rectangle area)
                {
                    for (var y = area.Top; y < area.Bottom; y++)
                    {
                        for (var x = area.Left; x < area.Right; x++)
                        {
                            if (Math.Abs(drawn.GetPixel(x, y).GetBrightness() - paper) > 0.25f)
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
                    var retry = TransferListBox.NoteOf(row, DateTimeOffset.Now) is null ? 0 : line + 1;
                    var below = flyout.List.ExtraHeight(row with { Heading = null }); // a problem on more lines, when it is tried again
                    var text = new Rectangle(flyout.List.Left + (line * 3), flyout.List.Top + item.Bottom - (line * 7 / 2) - below, line * 4, line * 3);
                    if (retry > 0 && !Ink(new Rectangle(text.Left, flyout.List.Top + item.Bottom - (line * 5 / 2), line * 4, line * 2)))
                    {
                        problems.Add($"{where}: line {i} does not say where it is or when it is tried again");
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
                picture.Save(Path.Combine(Pictures, $"{state}-flyout-{flyout.DeviceDpi}{mode.Suffix}.png".Replace(' ', '-')), ImageFormat.Png);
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

    /// <summary>
    /// Files that could not be synced come first in the window at the icon,
    /// each with what went wrong; one that is also a failed upload is not
    /// listed again among the recent files. The header says to look below.
    /// </summary>
    [Fact]
    public void TheFlyout_ListsTheFilesNotSynced_First_WithWhatWentWrong() => Sta.Run(() =>
    {
        var app = Samples.App("files not synced");
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        flyout.ShowDrive(app.Drives[0]);
        flyout.ShowTransfers(Samples.Transfers());
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();

        var notSynced = app.Latest!.Status!.NotSynced!;
        Assert.Equal("OpenCfDrive: 7 files not synced. " + TrayFlyout.SeeBelow, flyout.AccessibleName);
        Assert.Equal(["Not synced", "In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(
            notSynced.Select(i => (i.Path, TransferState.Failed, (string?)i.Problem, i.RetryAt)),
            flyout.List.Rows.Take(notSynced.Count).Select(r => (r.Transfer.Path, r.Transfer.State, r.Transfer.Problem, r.Transfer.RetryAt)));
        Assert.Single(flyout.List.Rows, r => r.Transfer.Path == "Backups/backup.zip");
        Assert.Equal(notSynced.Count + Samples.Transfers().Active.Count + Samples.Transfers().Recent.Count - 1, flyout.List.Items.Count);

        // Under each, its folder and when it is tried again.
        var now = DateTimeOffset.Now;
        Assert.Equal(
            ["In Documents\\Work · Trying again in 10 min", null, "In Backups · Trying again in 22 hours"],
            flyout.List.Rows.Take(3).Select(r => TransferListBox.NoteOf(r, now)));

        // A long problem is said on two lines, not cut at the first.
        var row = flyout.List.Rows.Single(r => r.Transfer.Path.EndsWith("Quarterly report with a long name.xlsx", StringComparison.Ordinal));
        Assert.Equal(2, flyout.List.DescriptionLines(row.Transfer));

        // A service from before does not say which: the header does not send below.
        app.Now(app.Latest! with { Status = app.Latest!.Status! with { NotSynced = null } }, flyout.ShowDrive);
        Assert.DoesNotContain(TrayFlyout.SeeBelow, flyout.AccessibleName, StringComparison.Ordinal);
        Assert.DoesNotContain(flyout.List.Rows, r => r.Heading == "Not synced");

        // Once they sync, they are no longer listed.
        var synced = app.Latest! with { Status = app.Latest!.Status! with { Activity = SyncActivity.None, NotSynced = [] } };
        app.Now(synced, flyout.ShowDrive);
        Assert.Equal(["In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
    });

    /// <summary>
    /// The Status page lists the files that could not be synced as the window
    /// at the icon does, with what went wrong, their folder and when each is
    /// tried again; its own heading, none in the list; as high as the first
    /// three. It has no such list while there are none.
    /// </summary>
    [Fact]
    public void TheStatusPage_ListsTheFilesNotSynced() => Sta.Run(() =>
    {
        static (bool Shown, string Heading, (string Path, string? Problem, string? Note, string? Heading)[] Lines, bool Fits) NotSynced(string state)
        {
            var app = Samples.App(state);
            using var form = new MainForm(app) { Opacity = 0 };
            form.PlaceOn(Screen.PrimaryScreen!);
            form.ShowDrive(app.Drives[0]);
            form.Show();
            Application.DoEvents();
            var list = Descendants(form).OfType<TransferListBox>().Single(l => l.AccessibleName == "Files not synced");
            var heading = Descendants(form).OfType<Label>().Single(l => l.Text.StartsWith("Not synced", StringComparison.Ordinal));
            var now = DateTimeOffset.Now;
            return (Shown(list) && Shown(heading), heading.Text,
                list.Rows.Select(r => (r.Transfer.Path, r.Transfer.Problem, TransferListBox.NoteOf(r, now), r.Heading)).ToArray(),
                list.Height == list.HeightOfLines(3));
        }

        var (shown, heading, lines, fits) = NotSynced("files not synced");
        Assert.True(shown);
        Assert.True(fits);
        Assert.Equal("Not synced", heading);
        Assert.Equal(7, lines.Length);
        Assert.Equal(("Documents/Work/report.docx", "Upload failed. The server answered 507 Insufficient Storage.", "In Documents\\Work · Trying again in 10 min", null), lines[0]);
        Assert.Equal(("Old name", "Renaming it on the server failed. The server answered 423 Locked.", null, null), lines[1]);
        Assert.False(NotSynced("up to date").Shown);
    });

    /// <summary>
    /// The Status page lists the files on their way and the last that ended,
    /// as the window at the icon does; one that is listed as not synced only
    /// there. It has no such list while there are none, or while the service
    /// does not say. The window tells whether the page is on screen.
    /// </summary>
    [Fact]
    public void TheStatusPage_ListsTheFilesOnTheirWay() => Sta.Run(() =>
    {
        var app = Samples.App("syncing");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(app.Drives[0]);
        Assert.False(form.ShowsFiles);
        form.Show();
        Application.DoEvents();
        var list = Descendants(form).OfType<TransferListBox>().Single(l => l.AccessibleName == "Files");
        Assert.True(form.ShowsFiles);
        Assert.False(Shown(list));

        var transfers = Samples.Transfers();
        form.ShowTransfers(transfers);
        Application.DoEvents();
        Assert.True(Shown(list) && Shown(Descendants(form).OfType<Label>().Single(l => l.Text == "Files")));
        Assert.Equal(list.HeightOfLines(5), list.Height);
        Assert.Equal(["In progress", "Recent"], list.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Contains(list.Rows, r => r.Transfer.Path == "Backups/backup.zip");
        var before = list.Rows.Count();

        // The next look: the first file is further, and the list stays as it is.
        form.ShowTransfers(transfers with { Active = [transfers.Active[0] with { Bytes = 60_000_000 }, .. transfers.Active.Skip(1)] });
        Assert.Equal(60_000_000, list.Rows.First().Transfer.Bytes);
        Assert.Equal(before, list.Rows.Count());

        // The last one on its way ends: one heading less, and the page stays as it is.
        var height = list.Height;
        form.ShowTransfers(new TransferList([], [.. transfers.Active.Select(t => t with { State = TransferState.Done }), .. transfers.Recent]));
        Assert.Equal(["Recent"], list.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(height, list.Height);
        form.ShowTransfers(transfers);

        app.Now(Samples.App("files not synced").Latest!, form.ShowDrive);
        Assert.DoesNotContain(list.Rows, r => r.Transfer.Path == "Backups/backup.zip");
        Assert.Equal(before - 1, list.Rows.Count());

        form.ShowSettingsPage();
        Assert.False(form.ShowsFiles);
        form.ShowStatusPage();
        Assert.True(form.ShowsFiles);
        foreach (var none in new[] { TransferList.Empty, null })
        {
            form.ShowTransfers(transfers);
            Assert.True(Shown(list));
            form.ShowTransfers(none);
            Assert.False(Shown(list));
        }
    });

    /// <summary>
    /// Conflicts show as problems, as files not synced do: in the headline,
    /// in the window at the icon and on the Status page, each with what
    /// settles it and its folder, after the files not synced.
    /// </summary>
    [Fact]
    public void Conflicts_AreListedAsProblems() => Sta.Run(() =>
    {
        const string where = "In Documents\\Work";
        var app = Samples.App("conflicts");
        var conflicts = app.Latest!.Status!.Conflicts!;
        Assert.Equal((Health.Busy, "2 conflicts", "2 conflicts to settle. See below which, and what to do."), app.Latest.Summary);
        Assert.Equal(DriveIndicator.Warning, app.Latest.Indicator);
        var one = app.Latest with { Status = app.Latest.Status with { Activity = new SyncActivity(Conflicts: 1), Conflicts = [conflicts[0]] } };
        Assert.Equal((Health.Busy, "1 conflict", "1 conflict to settle. See below what to do."), one.Summary);

        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        var latest = app.Latest;
        flyout.ShowDrive(app.Drives[0]);
        flyout.ShowTransfers(Samples.Transfers());
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();
        var now = DateTimeOffset.Now;
        Assert.Equal("OpenCfDrive: 2 conflicts. " + TrayFlyout.SeeBelowWhatToDo, flyout.AccessibleName);
        Assert.Equal(["Conflicts", "In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        Assert.Equal(
            [(conflicts[0].Path, TransferState.Failed, TransferListBox.WhatToDo, where), (conflicts[1].Path, TransferState.Failed, TransferListBox.WhatToDo, null)],
            flyout.List.Rows.Take(2).Select(r => (r.Transfer.Path, r.Transfer.State, r.Transfer.Problem, TransferListBox.NoteOf(r, now))));

        // With files not synced, after those; settled, no more.
        var both = Samples.App("files not synced and conflicts").Latest!;
        Assert.Equal("7 files not synced, 4 conflicts", both.Summary.Headline);
        app.Now(both, flyout.ShowDrive);
        Assert.Equal(["Not synced", "Conflicts", "In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());
        app.Now(latest with { Status = latest.Status! with { Activity = SyncActivity.None, Conflicts = [] } }, flyout.ShowDrive);
        Assert.Equal(["In progress", "Recent"], flyout.List.Rows.Select(r => r.Heading).OfType<string>());

        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        app.Now(both, form.ShowDrive);
        form.Show();
        Application.DoEvents();
        TransferListBox List(string name) => Descendants(form).OfType<TransferListBox>().Single(l => l.AccessibleName == name);
        var heading = Descendants(form).OfType<Label>().Single(l => l.Text == "Conflicts");
        Assert.True(Shown(List("Conflicts")) && Shown(heading) && Shown(List("Files not synced")));
        Assert.Equal(both.Status!.Conflicts!.Select(c => c.Path), List("Conflicts").Rows.Select(r => r.Transfer.Path));
        Assert.All(List("Conflicts").Rows, r => Assert.Null(r.Heading));
        Assert.Equal(List("Conflicts").HeightOfLines(3), List("Conflicts").Height);

        app.Now(latest, form.ShowDrive);
        Application.DoEvents();
        Assert.True(Shown(List("Conflicts")));
        Assert.False(Shown(List("Files not synced")));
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
    [InlineData(TransferKind.Upload, TransferState.Active, "a.jpg", 1048576L, "Uploading 1.0 MB of 2.0 MB, 512.0 KB/s")]
    [InlineData(TransferKind.Download, TransferState.Active, "a.jpg", 1048576L, "Downloading 1.0 MB of 2.0 MB, 512.0 KB/s")]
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
            using var menu = new TrayMenu(app);
            menu.Follow();
            string[] about = [TrayApp.SyncNowText, TrayApp.CancelCheckText, "Start syncing", "Stop syncing", "Restart syncing"];
            var offered = menu.Items.Cast<ToolStripItem>().Where(i => i == menu.InstallUpdate || about.Contains(i.Text))
                .Where(i => i.Enabled && i.Available).Select(i => i.Text);
            return (menu.Items[0].Text!, string.Join(", ", offered));
        }

        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing"), Menu("up to date"));
        Assert.Equal(("Offline, box:", "Sync now, Stop syncing, Restart syncing"), Menu("offline"));
        Assert.Equal(("Up to date, box:", "Cancel checking the server, Stop syncing, Restart syncing"), Menu("checking the server"));
        Assert.Equal(("Not set up, OpenCfDrive", ""), Menu("not set up"));
        Assert.Equal(("rclone not found, box:", "Start syncing"), Menu("rclone not found"));
        Assert.Equal(("Up to date, box:", "Sync now, Stop syncing, Restart syncing, Restart and update to 1.4.0"), Menu("update ready"));
    });

    /// <summary>
    /// What starts a "Sync now" in the menu and in the window at the icon ends
    /// it while it is under way; a double click only starts it.
    /// </summary>
    [Fact]
    public void WhereASyncNowIsStarted_ItCanBeCancelled() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        var drive = app.Fakes[0];
        using var menu = new TrayMenu(app);
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        var button = Descendants(flyout).OfType<GlyphButton>().Single(b => b.Text == "Sync now");
        var width = button.Width;
        void Now(bool checking)
        {
            drive.Checking = checking;
            menu.Follow();
            flyout.ShowDrive(drive);
            Application.DoEvents();
        }

        Now(checking: false);
        button.PerformClick();
        Now(checking: true);
        button.PerformClick(); // the second half of a double click
        Assert.Equal(["sync now"], drive.Asked);
        Assert.Equal(("Cancel", TrayApp.CancelCheckText, true), (button.Text, button.AccessibleName, button.Enabled));
        Assert.NotEqual(width, button.Width);
        menu.Items.Cast<ToolStripItem>().Single(i => i.Text == TrayApp.CancelCheckText).PerformClick();
        Assert.Equal(["sync now", "cancel sync now"], drive.Asked);

        Now(checking: false);
        Assert.Equal(("Sync now", "Sync now", width), (button.Text, button.AccessibleName, button.Width));
        menu.Items.Cast<ToolStripItem>().Single(i => i.Text == "Sync now").PerformClick();
        Assert.Equal(["sync now", "cancel sync now", "sync now"], drive.Asked);

        // One started elsewhere is ended with the first click.
        using var another = new TrayFlyout(app) { Opacity = 0 };
        drive.Checking = true;
        another.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        another.Show();
        another.ShowDrive(drive);
        Application.DoEvents();
        Descendants(another).OfType<GlyphButton>().Single(b => b.Text == "Cancel").PerformClick();
        Assert.Equal("cancel sync now", drive.Asked[^1]);
    });

    /// <summary>While there are conflicts, the menu says so, and leads to them, beside the files not synced.</summary>
    [Fact]
    public void TheTrayMenu_LeadsToTheConflicts() => Sta.Run(() =>
    {
        static (string Header, string[] Problems) Menu(DriveSnapshot snapshot)
        {
            using var menu = new TrayMenu(new FakeApp(snapshot));
            menu.Follow();
            return (menu.Items[0].Text!, LeadsTo(menu.Items));
        }

        var two = Samples.App("conflicts").Latest!;
        Assert.Equal("2 conflicts, box:", Menu(two).Header);
        Assert.Equal(["See the 2 conflicts, and what to do"], Menu(two).Problems);
        var one = two with { Status = two.Status! with { Activity = new SyncActivity(Conflicts: 1), Conflicts = [two.Status.Conflicts![0]] } };
        Assert.Equal(["See the conflict, and what to do"], Menu(one).Problems);
        var both = Menu(Samples.App("files not synced and conflicts").Latest!);
        Assert.Equal("7 files not synced, 4 conflicts, box:", both.Header);
        Assert.Equal(["See the 7 files not synced, and why", "See the 4 conflicts, and what to do"], both.Problems);
        Assert.Empty(Menu(Samples.App("up to date").Latest!).Problems);
    });

    /// <summary>While files could not be synced, the menu says so, and leads to them.</summary>
    [Fact]
    public void TheTrayMenu_LeadsToTheFilesNotSynced() => Sta.Run(() =>
    {
        static (string Header, string? NotSynced) Menu(string state)
        {
            var app = Samples.App(state);
            using var menu = new TrayMenu(app);
            menu.Follow();
            return (menu.Items[0].Text!, LeadsTo(menu.Items).SingleOrDefault());
        }

        Assert.Equal(("7 files not synced, box:", "See the 7 files not synced, and why"), Menu("files not synced"));
        Assert.Equal(("1 file not synced, box:", "See the file not synced, and why"), Menu("own rclone"));
        Assert.Equal(("Up to date, box:", null), Menu("up to date"));

        // A service from before does not say which: nothing to lead to.
        var older = Samples.App("files not synced").Latest!;
        using var menu = new TrayMenu(new FakeApp(older with { Status = older.Status! with { NotSynced = null } }));
        menu.Follow();
        Assert.Empty(LeadsTo(menu.Items));
    });

    /// <summary>The lines of a menu that lead to what is wrong.</summary>
    private static string[] LeadsTo(ToolStripItemCollection items) =>
        items.Cast<ToolStripItem>().Where(i => i.Available && i.Text!.StartsWith("See the ", StringComparison.Ordinal)).Select(i => i.Text!).ToArray();

    /// <summary>
    /// The text reads on the pages and the cards, light and dark: at least
    /// 4.5 to 1, as WCAG asks of text, also on a line under the pointer and
    /// on the chosen page's name, and the window's links on what is behind
    /// them. The cards stand apart from the page, and
    /// what is under the pointer or chosen from what is not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheColours_Read_LightAndDark(bool dark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(dark);
        if (mode.Unavailable)
        {
            return;
        }

        Assert.Equal(dark, Theme.Page.GetBrightness() < 0.5f);
        var problems = new List<string>();
        var texts = new[] { ("text", SystemColors.ControlText), ("subtle", Theme.Subtle), ("good", Theme.Good), ("busy", Theme.Busy), ("problem", Theme.Problem) };
        var backs = new[] { ("page", Theme.Page), ("card", Theme.Card), ("a line under the pointer", Theme.Shade(Theme.Card, 0.12f)) };
        foreach (var ((text, ink), (back, paper)) in texts.SelectMany(t => backs.Select(b => (t, b))))
        {
            if (Contrast(ink, paper) < 4.5)
            {
                problems.Add($"{text} ({ink}) on the {back} ({paper}): {Contrast(ink, paper):0.00} to 1");
            }
        }

        foreach (var (back, paper) in new[] { ("hover", Theme.Hover), ("selected", Theme.Selected), ("menu highlight", Theme.Shade(Theme.Card, 0.18f)) })
        {
            if (Contrast(SystemColors.ControlText, paper) < 4.5)
            {
                problems.Add($"text on the {back} ({paper}): {Contrast(SystemColors.ControlText, paper):0.00} to 1");
            }
        }

        using (var form = new MainForm(Samples.App("update ready")))
        {
            problems.AddRange(LinkProblems(form));
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(Contrast(Theme.Card, Theme.Page) > 1.1, "the cards do not stand apart from the page");
        Assert.True(Contrast(Theme.Hover, Theme.Page) > 1.05, "what is under the pointer does not stand apart");
        Assert.True(Contrast(Theme.Selected, Theme.Page) > Contrast(Theme.Hover, Theme.Page), "the chosen page is no plainer than the one under the pointer");
    });

    /// <summary>
    /// Windows turns dark while the window is open, then light again (or the
    /// other way round): the window follows as it is, on the same page, with
    /// what was typed and not saved, the theme's colours swapped, every
    /// control's native window made anew (WinForms gives it its look then),
    /// its input fields drawn in the new mode, its links readable, and laid
    /// out as before.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOpenWindow_FollowsWindowsIntoTheOtherModeAndBack_KeepingWhatIsTyped(bool startDark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(startDark);
        if (mode.Unavailable)
        {
            return;
        }

        var app = Samples.App("syncing");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(app.Drives[0]);
        form.Show();
        form.ShowSettingsPage();
        Application.DoEvents();

        var folder = Field<TextBox>(form, "Drive folder");
        var remote = Field<ComboBox>(form, "rclone remote");
        var save = ShownButton(form, "Save");
        folder.Text = @"D:\Elsewhere";
        remote.Text = "other:backup";
        Application.DoEvents();
        Assert.True(save.Enabled);

        // Controls in the theme's colours, which the system's do not change by
        // themselves; each stays in its colour.
        Func<Color>[] colours = [() => Theme.Good, () => Theme.Busy, () => Theme.Problem, () => Theme.Subtle];
        Func<Color>? ColourOf(Color color) => colours.FirstOrDefault(c => c() == color);
        var controls = Descendants(form).Select(c => (Control: c, Colour: ColourOf(c.ForeColor))).Where(c => c.Colour is not null).ToList();
        var activity = Descendants(form).OfType<ListView>().Single(l => l.AccessibleName == "Recent activity");
        var items = activity.Items.Cast<ListViewItem>().Select(i => (Item: i, Colour: ColourOf(i.ForeColor))).Where(i => i.Colour is not null).ToList();
        Assert.Contains(controls, c => c.Colour!() == Theme.Subtle);
        Assert.Contains(controls, c => c.Colour!() != Theme.Subtle);
        Assert.Contains(items, i => i.Colour!() == Theme.Busy);
        Assert.Contains(items, i => i.Colour!() == Theme.Problem);
        var bounds = form.Bounds;

        foreach (var dark in new[] { !startDark, startDark })
        {
            var handles = Descendants(form).Where(c => c.IsHandleCreated).ToDictionary(c => c, c => c.Handle);
            Theme.UseColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic);
            if (Theme.Dark != dark)
            {
                return; // no dark mode here: before Windows 11, or high contrast
            }

            form.FollowColorMode();
            Application.DoEvents();

            var where = $"{(startDark ? "dark" : "light")} to {(dark ? "dark" : "light")}{(dark == startDark ? " again" : "")}";
            Assert.True(Shown(folder), $"{where}: not on the Settings page any more");
            Assert.Equal(@"D:\Elsewhere", folder.Text);
            Assert.Equal("other:backup", remote.Text);
            Assert.True(save.Enabled, $"{where}: the change is no longer there to save");
            Assert.Equal(bounds, form.Bounds);
            if (DwmGetWindowAttribute(form.Handle, 20, out var darkTitle, sizeof(int)) >= 0) // DWMWA_USE_IMMERSIVE_DARK_MODE
            {
                Assert.True(darkTitle != 0 == dark, $"{where}: the title bar is {(darkTitle != 0 ? "dark" : "light")}");
            }
            Assert.All(controls, c => Assert.Equal(c.Colour!(), c.Control.ForeColor));
            Assert.All(items, i => Assert.Equal(i.Colour!(), i.Item.ForeColor));
            Assert.All(handles, h => Assert.NotEqual(h.Value, h.Key.Handle));
            var layout = LayoutProblems(form).ToList();
            Assert.True(layout.Count == 0, $"{where}: " + string.Join(Environment.NewLine, layout));

            // Its fields and buttons as a window made in this mode draws them.
            using (var fresh = new MainForm(app) { Opacity = 0 })
            {
                fresh.PlaceOn(Screen.PrimaryScreen!);
                fresh.ShowDrive(app.Drives[0]);
                fresh.Show();
                fresh.ShowSettingsPage();
                fresh.Bounds = form.Bounds;
                Field<TextBox>(fresh, "Drive folder").Text = folder.Text;
                Field<ComboBox>(fresh, "rclone remote").Text = remote.Text;
                Application.DoEvents();

                // Each page, the Settings page last, where the window was.
                foreach (var page in Descendants(form).OfType<NavItem>().OrderBy(n => n.Text == "Settings").ToList())
                {
                    page.Checked = true;
                    Descendants(fresh).OfType<NavItem>().Single(n => n.Text == page.Text).Checked = true;
                    Application.DoEvents();
                    if (Pictures is { Length: > 0 })
                    {
                        Save(form, Path.Combine(Pictures, $"followed-{where}-{page.Text}.png".Replace(' ', '-')));
                    }

                    var made = DrawnControls(fresh);
                    var followed = DrawnControls(form);
                    var (madeDraws, followedDraws) = (DrawnInBoth(made, followed), DrawnInBoth(followed, made));
                    Assert.True(
                        madeDraws == followedDraws,
                        $"{where}, {page.Text} page: drawn as {followedDraws}, a window made {(dark ? "dark" : "light")} draws {madeDraws}");
                }

                Assert.Equal(LinkColours(fresh), LinkColours(form));
            }

            var links = LinkProblems(form).ToList();
            Assert.True(links.Count == 0, $"{where}: " + string.Join(Environment.NewLine, links));
        }
    });

    /// <summary>
    /// The icon's menu is made once: made light and shown again after
    /// Windows turned dark (or the other way round), it is drawn as a menu
    /// made in that mode.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTrayMenu_FollowsWindowsIntoTheOtherMode(bool startDark) => Sta.Run(() =>
    {
        using var mode = ColorMode.Use(startDark);
        if (mode.Unavailable)
        {
            return;
        }

        var app = Samples.App("files not synced");
        Bitmap Drawn(TrayMenu menu)
        {
            menu.Follow();
            menu.Show(new Point(50, 50));
            Application.DoEvents();
            var picture = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(picture, new Rectangle(Point.Empty, menu.Size));
            menu.Close();
            return picture;
        }

        using var kept = new TrayMenu(app) { Opacity = 0, AutoClose = false };
        Drawn(kept).Dispose();
        Theme.UseColorMode(startDark ? SystemColorMode.Classic : SystemColorMode.Dark);
        Assert.Equal(!startDark, Theme.Dark);

        using var made = new TrayMenu(app) { Opacity = 0, AutoClose = false };
        using var expected = Drawn(made);
        using var followed = Drawn(kept);
        Assert.Equal(expected.Size, followed.Size);
        var differ = Enumerable.Range(0, expected.Width * expected.Height)
            .Count(i => expected.GetPixel(i % expected.Width, i / expected.Width) != followed.GetPixel(i % expected.Width, i / expected.Width));
        Assert.True(differ == 0, $"{differ} of its pixels differ from a menu made {(startDark ? "light" : "dark")}");
    });

    /// <summary>
    /// The app's own choices, on the General page, are shown as saved and
    /// apply at once. One that can't be saved goes back, and the page says why.
    /// </summary>
    [Fact]
    public void TheAppsOwnChoices_ApplyAtOnce() => Sta.Run(() =>
    {
        var app = Samples.App("syncing");
        app.Saved = app.Saved with { Theme = AppTheme.Dark };
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.Show();
        form.ShowGeneralPage();
        Application.DoEvents();

        var choices = Descendants(form).OfType<RadioButton>().Where(r => r.Text is "System" or "Light" or "Dark").ToDictionary(r => r.Text);
        var updates = Descendants(form).OfType<CheckBox>().Single(c => c.Text == "Check for new versions and download them");
        IEnumerable<string> Chosen() => choices.Values.Where(c => c.Checked).Select(c => c.Text);
        Assert.Equal(3, choices.Count);
        Assert.True(choices.Values.All(Shown) && Shown(updates));
        Assert.Equal(["Dark"], Chosen());
        Assert.True(updates.Checked);

        choices["Light"].PerformClick();
        Assert.Equal(["Light"], Chosen());
        choices["System"].PerformClick();
        updates.Checked = false;
        Application.DoEvents();
        Assert.Equal([(AppTheme.Light, null), (AppTheme.System, null), (AppTheme.System, false)], app.Applied.Select(a => (a.Theme!.Value, a.CheckForUpdates)));
        Assert.False(ShownButton(form, "Save").Enabled); // that is for rclone's fields

        app.Refuses = "The settings could not be saved: the disk is full.";
        choices["Dark"].PerformClick();
        Application.DoEvents();
        Assert.Equal(["System"], Chosen());
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == app.Refuses);
        form.ShowDrive(app.Drives[0]); // the next look at the drive takes nothing back
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == app.Refuses);
        app.Refuses = null;
        choices["Dark"].PerformClick();
        Assert.Equal(["Dark"], Chosen());
        Assert.DoesNotContain(Descendants(form).OfType<Label>(), l => l.Text.StartsWith("The settings could not", StringComparison.Ordinal));
    });

    /// <summary>
    /// How rclone runs is the same for every drive: on the General page, with
    /// a Save of its own. It waits while any drive is busy, and what was typed
    /// stays when another drive is chosen.
    /// </summary>
    [Fact]
    public void RclonesSettings_AreSavedForEveryDrive() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.Show();
        form.ShowGeneralPage();
        Application.DoEvents();
        var save = ShownButton(form, "Save");
        var discard = ShownButton(form, "Discard changes");
        TextBox Field(string name) => Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == name);
        Assert.False(Shown(Field("rclone remote control user")));

        Descendants(form).OfType<RadioButton>().Single(r => r.Text == "I run rclone rcd myself").PerformClick();
        Field("rclone remote control").Text = "http://127.0.0.1:5599";
        Field("rclone remote control user").Text = "someone";
        Application.DoEvents();
        Assert.True(Shown(Field("rclone remote control user")));
        Assert.True(save.Enabled && discard.Enabled);

        form.Go(app.Drives[1], null);
        Assert.Equal((app.Drives[1], "someone"), (form.Drive, Field("rclone remote control user").Text));

        app.Fakes[0].Doing = "Stopping";
        form.ShowDrive(app.Drives[0]);
        Assert.False(save.Enabled);
        app.Fakes[0].Doing = null;
        form.ShowDrive(app.Drives[0]);
        Assert.True(save.Enabled);

        save.PerformClick();
        Application.DoEvents();
        Assert.Empty(app.Applied);
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text.StartsWith("Enter the user and password", StringComparison.Ordinal));

        Field("rclone remote control password").Text = "secret";
        save.PerformClick();
        Application.DoEvents();
        var saved = Assert.Single(app.Applied);
        Assert.Equal((false, "http://127.0.0.1:5599", "someone"), (saved.ManageRclone, saved.RcUrl, saved.RcUser));
        Assert.Equal("secret", UserSecret.Unprotect(saved.RcPasswordProtected));
        Assert.Empty(app.SavedDrives);
        Assert.False(save.Enabled);

        Field("rclone remote control user").Text = "another";
        discard.PerformClick();
        Assert.Equal("someone", Field("rclone remote control user").Text);
        Assert.False(save.Enabled);
    });

    /// <summary>
    /// Settings that can't be read: the page shows none of what the file
    /// holds, so Save says what is wrong and leaves the file alone.
    /// </summary>
    [Fact]
    public void Save_NeverGoesOverSettingsThatCantBeRead() => Sta.Run(() =>
    {
        const string problem = "'settings.json' is not a valid settings file.";
        var app = Samples.App("not set up");
        var sample = app.Latest!;
        void Read(string? wrong, DriveSettings? saved = null)
        {
            app.SettingsProblem = wrong;
            app.Saved = saved ?? app.Saved;
            app.Latest = sample with { Entry = sample.Entry with { Saved = app.Saved.Drives[0], SettingsProblem = wrong } };
        }

        Read(problem);
        Assert.False(app.Latest!.NotSetUp);
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(app.Drives[0]);
        form.Show();
        form.ShowSettingsPage();
        Field<ComboBox>(form, "rclone remote").Text = "box:";
        Application.DoEvents();

        var save = ShownButton(form, "Save");
        Assert.True(save.Enabled);
        save.PerformClick();
        Application.DoEvents();

        Assert.Empty(app.SavedDrives);
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == problem);

        // Corrected meanwhile: the page shows what is in the file, not what
        // was typed over nothing.
        Read(null, new DriveSettings { Remote = "nas:", DriveName = "Nas", RcloneConfig = @"C:\my.conf" });
        form.ShowDrive(app.Drives[0]);
        Application.DoEvents();
        Assert.Equal("nas:", Field<ComboBox>(form, "rclone remote").Text);
        Assert.Contains(Descendants(form).OfType<TextBox>(), t => t.Text == @"C:\my.conf");
        Assert.DoesNotContain(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == problem);
        Assert.False(ShownButton(form, "Discard changes").Enabled);

        // Broken while the page was edited: what was typed stays, not what
        // Save said meanwhile.
        var name = Field<TextBox>(form, "Drive name");
        name.Text = "Photos";
        Read(problem);
        form.ShowDrive(app.Drives[0]);
        save.PerformClick();
        Application.DoEvents();
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == problem);

        // Nor do the choices of the General page go over it.
        form.ShowGeneralPage();
        Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "rclone config file").Text = "";
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.Empty(app.Applied);
        form.ShowSettingsPage();

        Read(null);
        form.ShowDrive(app.Drives[0]);
        Assert.DoesNotContain(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == problem);
        Assert.Equal("Photos", name.Text);
        Assert.Empty(app.SavedDrives);
    });

    /// <summary>
    /// What moving the drive says of the changes that are not synced: how many
    /// there are, nothing when there are none, and that it can't tell while the
    /// drive is stopped.
    /// </summary>
    [Fact]
    public void AMove_SaysWhatIsNotSyncedYet()
    {
        Assert.Equal("", Samples.App("up to date").Latest!.UnsentChanges);
        Assert.Equal("", Samples.App("conflicts").Latest!.UnsentChanges); // both versions are on the server or on their way
        Assert.StartsWith("2 changes there are not synced yet.", Samples.App("offline").Latest!.UnsentChanges);
        Assert.StartsWith("7 changes there are not synced yet.", Samples.App("files not synced").Latest!.UnsentChanges);
        Assert.StartsWith("The drive is stopped, so OpenCfDrive can't tell", Samples.App("rclone not found").Latest!.UnsentChanges);

        var running = Samples.App("up to date").Latest!;
        Assert.StartsWith("The sync service does not answer, so OpenCfDrive can't tell", (running with { Status = null }).UnsentChanges);

        // Saved by a program that still has it open.
        Assert.StartsWith("1 change there is not synced yet.", (running with { Status = running.Status! with { Activity = new SyncActivity(HeldOpen: 1) } }).UnsentChanges);

        // Made while a run lists folders: the next one sends it.
        Assert.StartsWith(
            "What was just deleted or renamed there is not synced yet.",
            (running with { Status = running.Status! with { Activity = new SyncActivity(Unsent: true) } }).UnsentChanges);
        Assert.StartsWith("2 changes there", (running with { Status = running.Status! with { Activity = new SyncActivity(Sending: 2, Unsent: true) } }).UnsentChanges);

        // Just started: what the last session left unsent is not counted yet.
        Assert.StartsWith(
            "The drive has just started and is still looked through, so OpenCfDrive can't tell",
            (running with { Status = running.Status! with { Activity = new SyncActivity(Looking: true) } }).UnsentChanges);

        // It runs, to say what is wrong, and does not know the drive's changes.
        Assert.StartsWith(
            "The drive is not syncing, so OpenCfDrive can't tell",
            (running with { Status = running.Status! with { State = ServiceState.Failed, Activity = SyncActivity.None } }).UnsentChanges);
        Assert.StartsWith(
            "The drive is not syncing, so OpenCfDrive can't tell",
            (running with { Status = running.Status! with { State = ServiceState.Failed, Activity = new SyncActivity(Looking: true) } }).UnsentChanges);
    }

    /// <summary>
    /// A drive whose remote was changed by hand in the settings file goes on
    /// with the one before until it is restarted: no other gets that one.
    /// </summary>
    [Fact]
    public void ARemoteADriveStillRunsWith_IsNotFree()
    {
        var app = Samples.App("up to date");
        var latest = app.Latest!;
        var added = new SavedDrive(Path.Combine(Path.GetTempPath(), "opencfdrive-not-there"), "Another", latest.Status!.Remote);
        app.Latest = latest with
        {
            Entry = latest.Entry with { Settings = latest.Settings with { Remote = new EffectiveSetting("elsewhere:", SettingSource.SettingsFile, "") } },
        };

        Assert.Contains("is the remote of the drive", DriveList.Check(app.Drives, added).Problem);
        Assert.Contains("is the remote of the drive", DriveList.Check(app.Drives, added with { Remote = "elsewhere:" }).Problem);

        // One that failed is no drive: its service runs only to say why.
        app.Latest = app.Latest with { Status = latest.Status with { State = ServiceState.Failed } };
        Assert.Null(DriveList.Check(app.Drives, added).Problem);
        app.Latest = app.Latest with { Status = null, Running = false };
        Assert.Null(DriveList.Check(app.Drives, added).Problem);
    }

    /// <summary>
    /// A drive that still runs after its settings were lost is one to move away
    /// from, and to ask about; without a remote and a running drive there is none.
    /// </summary>
    [Fact]
    public void ADriveThatStillRuns_IsTheDrive_WithoutSettingsToo()
    {
        var running = Samples.App("up to date").Latest!;
        var folder = running.Settings.SyncRoot.Value;
        var lost = running with { Entry = Samples.App("not set up").Latest!.Entry };
        Assert.Equal(folder, running.DriveFolder);
        Assert.Equal(folder, (running with { Running = false, Status = null }).DriveFolder);
        Assert.Equal(folder, lost.DriveFolder);
        Assert.Null((lost with { Running = false, Status = null }).DriveFolder);
        Assert.Null((lost with { Status = lost.Status! with { State = ServiceState.Failed } }).DriveFolder);
    }

    /// <summary>
    /// The drive's name in Settings: empty shows the default for the folder
    /// typed, a name Windows refuses is not saved, and Save keeps the name
    /// chosen, or none when the box is emptied.
    /// </summary>
    [Fact]
    public void TheDriveName_IsOptional_AndSavedAsChosen() => Sta.Run(() =>
    {
        var app = Samples.App("syncing");
        var root = app.Latest!.Settings.SyncRoot.Value;
        app.Latest = app.Latest with { Entry = app.Latest.Entry with { Saved = app.Latest.Entry.Saved with { DriveName = "Work" } } };
        using var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.ShowDrive(app.Drives[0]);
        form.Show();
        form.ShowSettingsPage();
        Application.DoEvents();

        var name = Field<TextBox>(form, "Drive name");
        var folder = Field<TextBox>(form, "Drive folder");
        var save = ShownButton(form, "Save");
        Assert.True(Shown(name));
        Assert.Equal("Work", name.Text);
        Assert.Equal("OpenCfDrive", name.PlaceholderText);
        Assert.False(save.Enabled);

        folder.Text = @"D:\Photos";
        Assert.Equal("OpenCfDrive - Photos", name.PlaceholderText);
        folder.Text = root;

        name.Text = "@work";
        Application.DoEvents();
        Assert.True(save.Enabled);
        save.PerformClick();
        Application.DoEvents();
        Assert.Empty(app.SavedDrives);
        Assert.Contains(Descendants(form).OfType<Label>(), l => l.Text.Contains("can't start with @", StringComparison.Ordinal));

        name.Text = "  Photos and work  ";
        save.PerformClick();
        Application.DoEvents();
        Assert.Equal((app.Drives[0], "Photos and work"), (Assert.Single(app.SavedDrives).Drive, app.SavedDrives[0].Saved.DriveName));

        name.Text = " ";
        save.PerformClick();
        Application.DoEvents();
        Assert.Null(app.SavedDrives[^1].Saved.DriveName);
    });

    /// <summary>
    /// A theme chosen as always light or always dark stays so when Windows'
    /// app mode is read again, as the app does when Windows changes it;
    /// System is Windows' mode.
    /// </summary>
    [Fact]
    public void AChosenTheme_StaysWhenWindowsIsReadAgain() => Sta.Run(() =>
    {
        try
        {
            foreach (var (theme, dark) in new[] { (AppTheme.Light, false), (AppTheme.Dark, true), (AppTheme.Light, false) })
            {
                Theme.UseColorMode(Theme.ModeFor(theme));
                if (Theme.Dark != dark)
                {
                    return; // no dark mode here: before Windows 11, or high contrast
                }

                Assert.False(Theme.UseColorMode(Theme.Mode));
                Assert.Equal(dark, Theme.Dark);
            }

            Theme.UseColorMode(Theme.ModeFor(null));
            Assert.Equal(SystemColorMode.System, Theme.Mode);
            Assert.Equal(Application.SystemColorMode == SystemColorMode.Dark, Theme.Dark);
            Assert.Equal(SystemColorMode.System, Theme.ModeFor(AppTheme.System));
        }
        finally
        {
            Theme.UseColorMode(SystemColorMode.Classic);
        }
    });

    /// <summary>
    /// On the page shown, at a place in each field, button, box and list
    /// wholly in view: the control, and the colour drawn there.
    /// </summary>
    private static List<(string Control, string Colour)> DrawnControls(Form form)
    {
        using var drawn = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(drawn, new Rectangle(Point.Empty, form.Size));
        var origin = form.PointToScreen(Point.Empty) - (Size)form.Location;
        var controls = Descendants(form).Where(c => Shown(c) && c is (TextBoxBase or ComboBox or ButtonBase or ListView) && InView(c)).ToList();
        Assert.Contains(controls, c => c is Button);
        return controls.Select(c =>
        {
            var inside = c switch
            {
                ButtonBase => new Point(4, c.Height / 2), // a button's face, a box's or a circle's edge, the page's highlight
                ListView => new Point(c.Width / 2, c.Height - 4),
                _ => new Point(c.Width * 3 / 4, c.Height / 2),
            };
            var point = form.PointToClient(c.PointToScreen(inside));
            return (Describe(c), $"{drawn.GetPixel(point.X + origin.X, point.Y + origin.Y).ToArgb():X8}");
        }).ToList();
    }

    /// <summary>
    /// The controls of <paramref name="drawn"/> that <paramref name="other"/>
    /// shows whole too, with their colours. Two windows on the same page need
    /// not be laid out alike to the pixel: the one that followed Windows keeps
    /// its layout, and a remote typed into it is described after a moment (a
    /// line of text more or fewer). A control under the page's edge in one of
    /// them says nothing of how it is drawn.
    /// </summary>
    private static string DrawnInBoth(List<(string Control, string Colour)> drawn, List<(string Control, string Colour)> other) =>
        string.Join(", ", drawn.Where(c => other.Any(o => o.Control == c.Control)).Select(c => $"{c.Control} {c.Colour}"));

    /// <summary>Whole within what holds it, all the way up: not scrolled out of a page, not under the window's edge.</summary>
    private static bool InView(Control control)
    {
        var bounds = control.RectangleToScreen(control.ClientRectangle);
        for (var parent = control.Parent; parent is not null; parent = parent.Parent)
        {
            if (!parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Each link whose text does not read on what is behind it: under 4.5 to 1.</summary>
    private static IEnumerable<string> LinkProblems(Control root) =>
        Descendants(root).OfType<LinkLabel>()
            .Where(l => Contrast(l.LinkColor, l.BackColor) < 4.5)
            .Select(l => $"{Describe(l)} ({l.LinkColor}) on {l.BackColor}: {Contrast(l.LinkColor, l.BackColor):0.00} to 1");

    /// <summary>Each link's colours, at rest and pressed.</summary>
    private static List<string> LinkColours(Control root) =>
        Descendants(root).OfType<LinkLabel>().Select(l => $"{Describe(l)} {l.LinkColor} {l.ActiveLinkColor}").ToList();

    /// <summary>WCAG's contrast ratio of two colours, 1 to 21.</summary>
    private static double Contrast(Color a, Color b)
    {
        static double Luminance(Color c)
        {
            static double Channel(int value) => value / 255.0 is var v && v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        }

        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>
    /// The app drawn light or dark for a test, light again after. Tests of
    /// the window run one at a time, so no other sees the change.
    /// </summary>
    private sealed class ColorMode : IDisposable
    {
        private ColorMode(bool dark)
        {
            Theme.UseColorMode(dark ? SystemColorMode.Dark : SystemColorMode.Classic);
            Unavailable = dark && !Theme.Dark;
            Suffix = dark ? "-dark" : "";
        }

        /// <summary>Dark was asked for and Windows has none: before Windows 11, or high contrast.</summary>
        public bool Unavailable { get; }

        /// <summary>For the pictures' names.</summary>
        public string Suffix { get; }

        public static ColorMode Use(bool dark) => new(dark);

        public void Dispose() => Theme.UseColorMode(SystemColorMode.Classic);
    }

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

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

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
                if (control is ButtonBase)
                {
                    needs = control.GetPreferredSize(new Size(short.MaxValue, short.MaxValue)); // on one line
                }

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

    /// <summary>The one of the page shown: each page that has fields has its own.</summary>
    private static Button ShownButton(Control root, string text) => Descendants(root).OfType<Button>().Single(b => b.Text == text && Shown(b));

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
            "checking the server", "rclone stopped", "files not synced", "conflicts", "files not synced and conflicts",
            "two drives", "five drives", "starting", "one of two starting", "one of two checking the server",
        ];

        private const string Root = @"C:\Users\someone\OpenCfDrive";

        public static FakeApp App(string state) => state switch
        {
            "two drives" => Several(("up to date", "Work"), ("syncing", "Photos")),
            "one of two starting" => Several(("up to date", "Work"), ("starting", "Photos")),
            "one of two checking the server" => Several(("up to date", "Work"), ("checking the server", "Photos")),
            "five drives" => Several(
                ("up to date", "Work"), ("syncing", "Photos"), ("offline", "Backup of the old computer in the attic, from before the move"),
                ("rclone stopped", "Music"), ("files not synced", "Archive")),
            _ => One(state),
        };

        /// <summary>One drive in each of these states, with these names.</summary>
        public static FakeApp Several(params (string State, string Name)[] drives)
        {
            var root = Path.GetDirectoryName(Root)!;
            var fakes = drives.Select(drive => Drive(
                drive.State,
                new SavedDrive(Path.Combine(root, drive.Name.Split(' ')[0]), drive.Name, drive.State == "not set up" ? null : $"box:{drive.Name}")));
            return new FakeApp([.. fakes]);
        }

        /// <summary>One with these settings, in this state.</summary>
        public static FakeDrive Drive(string state, SavedDrive saved)
        {
            var latest = One(state).Latest!;
            var (folder, remote) = (saved.SyncRoot!, saved.Remote);
            return new FakeDrive(latest with
            {
                Entry = latest.Entry with
                {
                    Saved = saved,
                    Settings = latest.Settings with
                    {
                        SyncRoot = latest.Settings.SyncRoot with { Value = folder },
                        Remote = remote is null ? latest.Settings.Remote : latest.Settings.Remote with { Value = remote },
                        DriveName = saved.DriveName,
                    },
                },
                Status = latest.Status is { } status ? status with { SyncRoot = folder, Remote = remote! } : null,
                RemoteInfo = latest.RemoteInfo is { } info ? info with { Remote = SyncStatePaths.NormalizeRemote(remote!) } : null,
            })
            {
                Checking = IsChecked(state),
            };
        }

        private static FakeApp One(string state)
        {
            var remote = state == "long names" ? "a-remote-with-a-long-name:photos/2026/holidays/the-summer-trip/edited" : "box:";
            var root = state == "long names" ? @"C:\Users\someone.with.a.long.name\Documents\Cloud drives\OpenCfDrive for the photos" : Root;
            var own = state == "own rclone";
            var saved = state == "not set up"
                ? new DriveSettings()
                : new DriveSettings
                {
                    Remote = remote,
                    SyncRoot = root,
                    DriveName = state == "long names" ? "The photos from the summer trip, edited for the family album" : null,
                    ManageRclone = !own,
                    RcUser = own ? "opencfdrive" : null,
                };
            var settings = new EffectiveSettings(
                new EffectiveSetting(root, SettingSource.SettingsFile, DriveSettingsFile.SyncRootVariable),
                state == "not set up"
                    ? new EffectiveSetting("", SettingSource.Default, DriveSettingsFile.RemoteVariable)
                    : new EffectiveSetting(remote, SettingSource.SettingsFile, DriveSettingsFile.RemoteVariable),
                new EffectiveSetting(DriveSettingsFile.DefaultRcUrl, SettingSource.Default, DriveSettingsFile.RcUrlVariable),
                ManageRclone: !own,
                RcUser: own ? "opencfdrive" : null,
                RcPassword: own ? "secret" : null,
                DriveName: saved.DriveName);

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
                "starting" => new SyncActivity(Looking: true, Looked: 43),
                "checking the server" => new SyncActivity(Checked: 43),
                "up to date" or "update ready" or "long names" => SyncActivity.None,
                "files not synced" => new SyncActivity(Failing: 7),
                "conflicts" => new SyncActivity(Conflicts: 2),
                "files not synced and conflicts" => new SyncActivity(Failing: 7, Conflicts: 4),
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
                    FoldersDueSoon: 37,
                    NotSynced: NotSynced().Take(activity.Failing).ToList(),
                    Conflicts: Conflicts().Take(activity.Conflicts).ToList())
                : null;

            var update = state == "update ready"
                ? new UpdateStatus(UpdateStage.Ready, "OpenCfDrive 1.4.0 is downloaded and ready to install.", new Version(1, 4, 0),
                    "https://github.com/owner/name/releases/tag/v1.4.0", DateTimeOffset.Now)
                : new UpdateStatus(UpdateStage.UpToDate, "You have the latest version.", CheckedAt: DateTimeOffset.Now);

            var app = new FakeApp(new DriveSnapshot(new DriveEntry(saved.Drives[0], settings), running, status, rclone, info))
            {
                Saved = saved,
                UpdateStatus = update,
            };
            app.Fakes[0].Checking = IsChecked(state);
            return app;
        }

        /// <summary>A "Sync now" is under way.</summary>
        private static bool IsChecked(string state) => state == "checking the server";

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

        /// <summary>Files that could not be synced, newest first: a failed upload among them.</summary>
        private static IEnumerable<NotSyncedItem> NotSynced()
        {
            var now = DateTimeOffset.Now;
            yield return new NotSyncedItem("Documents/Work/report.docx", "Upload failed. The server answered 507 Insufficient Storage.",
                now.AddMinutes(-2), now.AddMinutes(9.5));
            yield return new NotSyncedItem("Old name", "Renaming it on the server failed. The server answered 423 Locked.", now.AddMinutes(-5));
            yield return new NotSyncedItem("Backups/backup.zip", "Upload failed. The server answered 413 Payload Too Large.", now.AddHours(-2), now.AddHours(22));
            yield return new NotSyncedItem(
                "Documents/A folder with a long name/Quarterly report with a long name.xlsx",
                "Upload failed. Access to the path 'Quarterly report with a long name.xlsx' is denied, as another program or a setting keeps it from being read.",
                now.AddHours(-3), now.AddMinutes(1));
            yield return new NotSyncedItem("Photos/New album", "Creating the folder on the server failed. The server answered 403 Forbidden.", now.AddHours(-4));
            yield return new NotSyncedItem("notes.txt", "Upload failed. The server answered 500 Internal Server Error.", now.AddHours(-5), now.AddHours(1));
            yield return new NotSyncedItem("Photos/IMG_2042.jpg", "Upload failed. The server answered 413 Payload Too Large.", now.AddHours(-6), now.AddHours(20));
        }

        private static IEnumerable<ConflictItem> Conflicts()
        {
            yield return new ConflictItem("Documents/Work/plan (conflicted copy 2026-12-22 101500).docx");
            yield return new ConflictItem("notes (conflicted copy 2026-12-21 083000).txt");
            yield return new ConflictItem("Photos/Album (conflicted copy 2026-12-20 190512)");
            yield return new ConflictItem("Documents/A folder with a long name/Quarterly report with a long name (conflicted copy 2026-12-19 120000).xlsx");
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

    private sealed class FakeDrive(DriveSnapshot latest) : IDrive
    {
        public string Name => Settings.DisplayName;

        public EffectiveSettings Settings => Latest!.Settings;

        public DriveSnapshot? Latest { get; set; } = latest;

        public bool Busy { get; set; }

        public string? Doing { get; set; }

        public bool Checking { get; set; }

        /// <summary>What was asked of it, in order.</summary>
        public List<string> Asked { get; } = [];

        public Task StartAsync() => Ask("start");

        public Task StopAsync() => Ask("stop");

        public Task RestartAsync() => Ask("restart");

        public Task SyncNowAsync() => Ask("sync now");

        public void CancelSyncNow() => Asked.Add("cancel sync now");

        public void OpenFolder() => Asked.Add("open folder");

        public void ShowItem(string path) => Asked.Add($"show {path}");

        public void OpenLog() => Asked.Add("open log");

        public void OpenRcloneLog() => Asked.Add("open rclone log");

        private Task Ask(string what)
        {
            Asked.Add(what);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeApp(params List<FakeDrive> drives) : IDriveApp
    {
        public FakeApp(DriveSnapshot latest)
            : this(new FakeDrive(latest))
        {
        }

        public List<FakeDrive> Fakes { get; } = drives;

        public IReadOnlyList<IDrive> Drives => Fakes;

        /// <summary>What is known of the first drive, the only one in most tests.</summary>
        public DriveSnapshot? Latest
        {
            get => Fakes[0].Latest;
            set => Fakes[0].Latest = value;
        }

        /// <summary>The first drive is so from now on, and a window hears of it.</summary>
        public void Now(DriveSnapshot latest, Action<IDrive> show)
        {
            Latest = latest;
            show(Fakes[0]);
        }

        public DriveSettings Saved { get; set; } = new();

        public string? SettingsProblem { get; set; }

        public Version CurrentVersion { get; } = new(1, 3, 0);

        public UpdateStatus UpdateStatus { get; init; } = new(UpdateStage.UpToDate, "");

        public Task CheckForUpdatesAsync() => Task.CompletedTask;

        public Task InstallUpdateAsync(bool ask = false) => Task.CompletedTask;

        /// <summary>The settings all drives share, as saved, in order.</summary>
        public List<DriveSettings> Applied { get; } = [];

        /// <summary>The drives saved, in order.</summary>
        public List<(IDrive Drive, SavedDrive Saved)> SavedDrives { get; } = [];

        /// <summary>Why nothing can be saved, if so.</summary>
        public string? Refuses { get; set; }

        /// <summary>Until it is done, a save of a drive is under way, when set.</summary>
        public TaskCompletionSource? SavingDrive { get; set; }

        public async Task<string?> SaveDriveAsync(IDrive drive, SavedDrive saved)
        {
            SavedDrives.Add((drive, saved));
            await (SavingDrive?.Task ?? Task.CompletedTask);
            return Refuses;
        }

        /// <summary>The drives to add, in order.</summary>
        public List<SavedDrive> Added { get; } = [];

        /// <summary>Adds it, up to date, unless that is refused; and tells the window, if there is one, as the app does.</summary>
        public async Task<(IDrive? Added, string? Problem)> AddDriveAsync(SavedDrive saved)
        {
            Added.Add(saved);
            await (SavingDrive?.Task ?? Task.CompletedTask);
            if (Refuses is not null)
            {
                return (null, Refuses);
            }

            Fakes.Add(Samples.Drive("up to date", saved));
            Window?.ShowDrives();
            return (Fakes[^1], null);
        }

        /// <summary>The drives to remove, in order.</summary>
        public List<IDrive> Removed { get; } = [];

        /// <summary>Takes it away unless that is refused; the last one leaves a drive to set up.</summary>
        public async Task<string?> RemoveDriveAsync(IDrive drive)
        {
            Removed.Add(drive);
            await (SavingDrive?.Task ?? Task.CompletedTask);
            if (Refuses is null)
            {
                Fakes.Remove((FakeDrive)drive);
                if (Fakes.Count == 0)
                {
                    Fakes.Add(Samples.App("not set up").Fakes[0]);
                }

                Window?.ShowDrives();
            }

            return Refuses;
        }

        /// <summary>The window to tell when there are other drives.</summary>
        public MainForm? Window { get; set; }

        /// <summary>How often rclone was to be asked again.</summary>
        public int RcloneChecks { get; private set; }

        public Task CheckRcloneAsync()
        {
            RcloneChecks++;
            return Task.CompletedTask;
        }

        public Task<string?> SaveRcloneAsync(Func<DriveSettings, DriveSettings> change) => Task.FromResult(SaveGeneral(change));

        public string? SaveGeneral(Func<DriveSettings, DriveSettings> change)
        {
            if (Refuses is null)
            {
                Saved = change(Saved);
                Applied.Add(Saved);
            }

            return Refuses;
        }

        public string? SetSignInStart(bool start) => Refuses;

        public Task<string?> DownloadRcloneAsync(IProgress<string> progress) => Task.FromResult<string?>(null);

        /// <summary>The user's answer to a question. A test that expects none fails on one, and no dialog waits on the screen.</summary>
        public Func<string, bool> Answer { get; set; } = question => throw new InvalidOperationException($"Not expected to ask: {question}");

        public bool Ask(string title, string question) => Answer(question);

        /// <summary>What was told in a message; null where none is expected.</summary>
        public List<string>? Told { get; set; }

        public void Tell(string problem, string title = "OpenCfDrive") =>
            (Told ?? throw new InvalidOperationException($"Not expected to tell: {problem}")).Add($"{title}: {problem}");

        /// <summary>The windows asked for, in order.</summary>
        public List<(IDrive? Drive, WindowPage? Page)> Windows { get; } = [];

        public void ShowWindow(IDrive? drive = null, WindowPage? page = null) => Windows.Add((drive, page));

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

                    // What a window's code throws fails the test, instead of
                    // a dialog on the screen that waits for someone.
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException, threadScope: true);

                    // What a window waits for goes on on its thread, as in the
                    // app, also between two calls of DoEvents, which else leave
                    // the thread without a context.
                    SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                    WindowsFormsSynchronizationContext.AutoInstall = false;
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
