using System.Reflection;
using OpenCfDrive.App;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Tests;

/// <summary>Several drives, in the window, the icon's menu and the window at the icon.</summary>
public sealed partial class MainFormLayoutTests
{
    /// <summary>
    /// The window lists the drives, each with its remote, and its Status,
    /// Settings and Troubleshooting pages are about the one chosen, with the
    /// mouse or the arrow keys. From a page that is about none, choosing one
    /// leads to its status.
    /// </summary>
    [Fact]
    public void TheWindow_IsAboutTheDriveChosen() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        var (work, photos) = (app.Fakes[0], app.Fakes[1]);
        using var form = Opened(app);
        var chosen = 0;
        form.DriveChosen += () => chosen++;
        var rows = Rows(form);
        Assert.Equal([("Work", "box:Work", true, true), ("Photos", "box:Photos", false, false)], rows.Select(r => (r.Text, r.Line, r.Checked, r.TabStop)));
        Assert.Equal(["Work, Up to date", "Photos, Syncing: sending 3 changes and downloading 1 file"], rows.Select(r => r.AccessibleName));
        Assert.Same(work, form.Drive);

        ShownButton(form, "Sync now").PerformClick();
        rows[1].PerformClick();
        Application.DoEvents();
        Assert.Same(photos, form.Drive);
        Assert.Equal((1, false, true), (chosen, rows[0].Checked, rows[1].Checked));
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == "Syncing");
        ShownButton(form, "Sync now").PerformClick();
        Assert.Equal("sync now", Assert.Single(work.Asked));
        Assert.Equal("sync now", Assert.Single(photos.Asked));

        // What becomes of the other one is told in its line only.
        app.Fakes[0].Latest = work.Latest! with { Running = false, Status = null };
        form.ShowDrive(work);
        Assert.Equal("Work, Stopped", rows[0].AccessibleName);
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == "Syncing");

        form.ShowSettingsPage();
        Assert.Equal("Photos", Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name").Text);
        form.ActiveControl = rows[1];
        Press(form, Keys.Up);
        Assert.Same(work, form.Drive);
        Assert.Equal("Work", Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name").Text);
        Assert.Equal("box:Work", Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote").Text);

        form.ShowGeneralPage();
        rows[1].PerformClick();
        Application.DoEvents();
        Assert.True(Shown(ShownButton(form, "Sync now")));
        Assert.Same(photos, form.Drive);

        // From there a click also leads back to the one that is chosen already.
        form.ShowGeneralPage();
        ClickWithMouse(rows[1]);
        Assert.True(Shown(ShownButton(form, "Sync now")));
        Assert.Same(photos, form.Drive);

        // Another state behind the same picture: a screen reader reads that one.
        photos.Latest = Samples.App("files not synced").Latest;
        form.ShowDrive(photos);
        photos.Latest = Samples.App("conflicts").Latest;
        form.ShowDrive(photos);
        Assert.EndsWith(", 2 conflicts", rows[1].AccessibleName, StringComparison.Ordinal);

        // Gone from the settings: the window shows one that is there.
        app.Fakes.RemoveAt(1);
        form.ShowDrives();
        Assert.Same(work, form.Drive);
        Assert.Equal("Work", Assert.Single(Rows(form)).Text);
    });

    /// <summary>
    /// Settings that were changed and not saved are asked about before another
    /// drive's are shown: No keeps them, and the drive.
    /// </summary>
    [Fact]
    public void ChoosingAnotherDrive_AsksAboutUnsavedChanges() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var form = Opened(app);
        var (asked, answer) = (new List<string>(), false);
        app.Answer = question =>
        {
            asked.Add(question);
            return answer;
        };
        form.ShowSettingsPage();
        var name = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name");
        name.Text = "Office";

        Rows(form)[1].PerformClick();
        Application.DoEvents();
        Assert.Same(app.Drives[0], form.Drive);
        Assert.Equal([true, false], Rows(form).Select(r => r.Checked));
        Assert.Equal("Office", name.Text);
        Assert.Contains("Work", Assert.Single(asked), StringComparison.Ordinal);

        // The same when the menu or a notification leads there.
        form.Go(app.Drives[1], WindowPage.Status);
        Assert.Equal((2, app.Drives[0]), (asked.Count, form.Drive));
        Assert.True(Shown(name));

        answer = true;
        form.Go(app.Drives[1], WindowPage.Settings);
        Assert.Equal((3, app.Drives[1], "Photos"), (asked.Count, form.Drive, name.Text));
        Assert.False(ShownButton(form, "Save").Enabled);

        // Nothing to ask with nothing changed, nor for the drive shown.
        form.Go(app.Drives[0], WindowPage.Settings);
        name.Text = "Office";
        form.Go(app.Drives[0], null);
        Assert.Equal((3, "Office"), (asked.Count, name.Text));
    });

    /// <summary>
    /// What is being saved is no unsaved change: another drive is shown
    /// without a question. What was saved is none either, though the drive
    /// did not start then; what could not be saved, or was typed meanwhile, is.
    /// </summary>
    [Fact]
    public void WhatIsSaved_IsNoUnsavedChange() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        var work = app.Fakes[0];
        using var form = Opened(app);
        form.ShowSettingsPage();
        var name = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name");
        void Save(string to, string? refuses, bool written, Action? meanwhile = null)
        {
            name.Text = to;
            app.Refuses = refuses;
            app.SavingDrive = new TaskCompletionSource();
            ShownButton(form, "Save").PerformClick();
            Assert.False(form.Edited);
            form.ShowDrive(work); // as it was, still: what is being saved stays in the fields
            Assert.Equal(to, name.Text);
            meanwhile?.Invoke();
            if (written)
            {
                var entry = work.Latest!.Entry;
                work.Latest = work.Latest with { Entry = entry with { Saved = app.SavedDrives[^1].Saved, Settings = entry.Settings with { DriveName = to } } };
            }

            app.SavingDrive.SetResult();
            Application.DoEvents();
        }

        Save("Office", refuses: null, written: true, meanwhile: () =>
        {
            Rows(form)[1].PerformClick();
            Application.DoEvents();
            Assert.Equal((app.Drives[1], "Photos"), (form.Drive, name.Text));
            Rows(form)[0].PerformClick();
            Application.DoEvents();
        });
        Assert.Equal(("Office", false), (name.Text, form.Edited));

        Save("Desk", refuses: "The service did not start.", written: true);
        Assert.Equal(("Desk", false), (name.Text, form.Edited));
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == "The service did not start.");

        Save("Shed", refuses: "The disk is full.", written: false);
        Assert.Equal(("Shed", true), (name.Text, form.Edited));

        Save("Barn", refuses: null, written: true, meanwhile: () => name.Text = "Attic");
        Assert.Equal(("Attic", true), (name.Text, form.Edited));
    });

    /// <summary>The remotes follow rclone's config, also while one is typed: that stays, and so does the place in it.</summary>
    [Fact]
    public void TheRemotes_FollowRclone_WhileOneIsTyped() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        form.ShowSettingsPage();
        var remote = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote");
        remote.Focus();
        remote.Text = "nas:pictures";
        remote.Select(4, 3);

        ShownButton(form, "Refresh list").PerformClick();
        Assert.Equal(1, app.RcloneChecks);
        var latest = app.Latest!;
        app.Now(latest with { Rclone = latest.Rclone! with { Remotes = ["box", "nas"] } }, form.ShowDrive);
        Assert.Equal(["box:", "nas:"], remote.Items.Cast<string>());
        Assert.Equal(("nas:pictures", 4, 3), (remote.Text, remote.SelectionStart, remote.SelectionLength));

        // It can't say: the page says why.
        app.Now(latest with { Rclone = latest.Rclone! with { Usable = false, Remotes = null, Problem = "The config can't be read." } }, form.ShowDrive);
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text.Contains("The config can't be read.", StringComparison.Ordinal));
        Assert.Equal("nas:pictures", remote.Text);
    });

    /// <summary>A service that runs without an rclone does nothing: the Status page leads to where one is chosen.</summary>
    [Fact]
    public void WithoutRclone_TheStatusPageLeadsToGeneral() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        var status = app.Latest!.Status!;
        app.Latest = app.Latest with
        {
            Status = status with { State = ServiceState.Failed, Rclone = status.Rclone! with { State = "NotFound" } },
        };
        using var form = Opened(app);
        ShownButton(form, "Open General").PerformClick();
        Assert.Contains(Descendants(form).OfType<Button>(), b => Shown(b) && b.Text == "Download rclone from rclone.org");
    });

    /// <summary>Saving saves the drive shown; a name or files that are another's are refused on the page.</summary>
    [Fact]
    public void Save_IsForTheDriveShown_AndKeepsItApartFromTheOthers() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var form = Opened(app);
        form.Go(app.Drives[1], WindowPage.Settings);
        Application.DoEvents();
        var name = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name");
        var remote = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote");
        var save = ShownButton(form, "Save");
        bool Says(string text) => Descendants(form).OfType<Label>().Any(l => Shown(l) && l.Text.Contains(text, StringComparison.Ordinal));

        name.Text = "work";
        save.PerformClick();
        Application.DoEvents();
        Assert.True(Says("There is a drive named 'work' already."));
        name.Text = "Pictures";
        remote.Text = "box:Work/2026";
        save.PerformClick();
        Application.DoEvents();
        Assert.True(Says("Work"));
        Assert.Empty(app.SavedDrives);

        remote.Text = "box:Photos";
        save.PerformClick();
        Application.DoEvents();
        var (drive, saved) = Assert.Single(app.SavedDrives);
        Assert.Equal((app.Drives[1], app.Fakes[1].Latest!.Entry.Saved with { DriveName = "Pictures" }), (drive, saved));
    });

    /// <summary>One drive is shown, not chosen: no highlight, no stop for the Tab key, no line below it.</summary>
    [Fact]
    public void ALoneDrive_IsNoChoice() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        var row = Assert.Single(Rows(form));
        Assert.Equal(("OpenCfDrive", "box:", false), (row.Text, row.Line, row.TabStop));
        Assert.Equal(form.BackColor, row.Back);
        Assert.Single(Lines(form));

        using var two = Opened(Samples.App("two drives"));
        Assert.Equal(2, Lines(two).Count());

        static IEnumerable<Control> Lines(Form form) => Descendants(form).Where(c => c.GetType().Name == "NavLine" && Shown(c));
    });

    /// <summary>The arrow keys go down and up the list as it is shown.</summary>
    [Fact]
    public void TheArrowKeys_FollowTheList() => Sta.Run(() =>
    {
        var app = Samples.App("five drives");
        using var form = Opened(app);
        form.ActiveControl = Rows(form)[0];
        foreach (var (key, to) in new[] { (Keys.Down, 1), (Keys.Down, 2), (Keys.Down, 3), (Keys.Up, 2), (Keys.Up, 1) })
        {
            Press(form, key);
            Assert.Same(app.Drives[to], form.Drive);
        }
    });

    /// <summary>
    /// Three drives show whole, more scroll, in both windows; the chosen one
    /// is in view, and the names in the samples that fit are not cut.
    /// </summary>
    [Fact]
    public void MoreThanThreeDrives_Scroll() => Sta.Run(() =>
    {
        foreach (var screen in Scales())
        {
            foreach (var count in new[] { 1, 2, 3, 5 })
            {
                var app = Samples.App("five drives");
                app.Fakes.RemoveRange(count, 5 - count);
                using var form = new MainForm(app) { Opacity = 0 };
                form.PlaceOn(screen);
                form.Show();
                form.Go(app.Drives[^1], WindowPage.Status);
                using var flyout = new TrayFlyout(app) { Opacity = 0 };
                flyout.PlaceNear(screen.WorkingArea.Location);
                flyout.Show();
                Application.DoEvents();

                foreach (var list in new Control[] { form, flyout }.SelectMany(Descendants).OfType<DriveRows>())
                {
                    var rows = list.Rows.ToList();
                    Assert.Equal(app.Drives, rows.Select(r => r.Drive));
                    Assert.Equal(rows[0].Height * Math.Min(count, 3), list.Height);
                    Assert.Equal(count > 3, list.VerticalScroll.Visible);
                    Assert.False(list.HorizontalScroll.Visible);
                    Assert.All(rows.Where(r => r.Text is "Work" or "Photos" or "Music" or "Archive"), r => Assert.False(
                        TextRenderer.MeasureText(r.Text, r.Font).Width > r.Width - (r.Font.Height * 4), $"{r.Text} is cut at {screen.WorkingArea}"));
                    Assert.True(InView(rows.Single(r => r.Drive == list.Chosen)));
                }

                Assert.Equal(app.Drives[^1], Descendants(form).OfType<DriveRows>().Single().Chosen);
            }
        }
    });

    /// <summary>
    /// A folder or remote in the environment can't be changed in the window.
    /// What the file has of it, here the same in other letters, is saved as it was.
    /// </summary>
    [Fact]
    public void WhatTheEnvironmentSets_CantBeChanged() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        var entry = app.Latest!.Entry;
        app.Latest = app.Latest with
        {
            Entry = entry with
            {
                Saved = new SavedDrive(entry.Folder.ToUpperInvariant(), null, "box:/"),
                Settings = entry.Settings with
                {
                    SyncRoot = entry.Settings.SyncRoot with { Source = SettingSource.Environment },
                    Remote = entry.Settings.Remote with { Source = SettingSource.Environment },
                },
            },
        };
        using var form = Opened(app);
        form.ShowSettingsPage();
        var remote = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "rclone remote");
        var folder = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive folder");
        Assert.Equal((false, "box:"), (remote.Enabled, remote.Text));
        Assert.Equal((false, entry.Folder), (folder.Enabled, folder.Text));
        Assert.Contains(Descendants(form).OfType<Label>(), l =>
            Shown(l) && l.Text.Contains("OPENCFDRIVE_ROOT, OPENCFDRIVE_REMOTE", StringComparison.Ordinal));

        Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive name").Text = "Named";
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.Equal(new SavedDrive(entry.Folder.ToUpperInvariant(), "Named", "box:/"), Assert.Single(app.SavedDrives).Saved);
    });

    /// <summary>Moving a drive says what becomes of its old folder first, and No leaves it where it is.</summary>
    [Fact]
    public void AMove_IsAskedAboutFirst() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var form = Opened(app);
        form.Go(app.Drives[1], WindowPage.Settings);
        var (asked, answer) = (new List<string>(), false);
        app.Answer = question =>
        {
            asked.Add(question);
            return answer;
        };
        var folder = Descendants(form).OfType<TextBox>().Single(t => t.AccessibleName == "Drive folder");
        var (from, to) = (folder.Text, folder.Text + " moved");
        folder.Text = to;
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.StartsWith($"The drive moves to {to}.\n\n{from} stops being a drive.", Assert.Single(asked), StringComparison.Ordinal);
        Assert.Empty(app.SavedDrives);
        Assert.Equal(to, folder.Text);

        answer = true;
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.Equal((app.Drives[1], to), (Assert.Single(app.SavedDrives).Drive, app.SavedDrives[0].Saved.SyncRoot));
    });

    /// <summary>
    /// With several drives the menu has a line for each, with what can be done
    /// with it in a submenu; what is about all of them stays in the menu.
    /// </summary>
    [Fact]
    public void TheTrayMenu_HasALineForEachDrive() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        app.Fakes[1].Latest = app.Fakes[1].Latest! with { Running = false, Status = null };
        using var menu = new TrayMenu(app);
        menu.Follow();
        string[] Lines(ToolStripItemCollection items) => items.Cast<ToolStripItem>().Where(i => i.Available && i is ToolStripMenuItem).Select(i => i.Text!).ToArray();
        Assert.Equal(["Work", "Photos", "Status and settings", "Exit (syncing continues)"], Lines(menu.Items));
        var lines = menu.Items.OfType<TrayMenu.DriveLine>().ToList();
        Assert.Equal(["Work, Up to date", "Photos, Stopped"], lines.Select(l => l.AccessibleName));
        Assert.Equal(["Open the folder", "Sync now", "Stop syncing", "Restart syncing", "View the log"], Lines(lines[0].DropDownItems));
        Assert.Equal(["Open the folder", "Sync now", "Start syncing", "View the log"], Lines(lines[1].DropDownItems));

        void Choose(int line, string text) => lines[line].DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == text).PerformClick();
        Choose(0, "Stop syncing");
        Choose(1, "Start syncing");
        Choose(1, "View the log");
        Assert.Equal(["stop"], app.Fakes[0].Asked);
        Assert.Equal(["start", "open log"], app.Fakes[1].Asked);

        app.Fakes[1].Latest = Samples.App("files not synced").Latest;
        menu.Follow();
        Assert.Same(lines[1], menu.Items.OfType<TrayMenu.DriveLine>().Last());
        Choose(1, Assert.Single(LeadsTo(lines[1].DropDownItems)));
        menu.OpenWindow.PerformClick();
        Assert.Equal([(app.Drives[1], WindowPage.Status), (null, null)], app.Windows);

        // One left: the menu as it is for one.
        app.Fakes.RemoveAt(0);
        menu.Follow();
        Assert.Empty(menu.Items.OfType<TrayMenu.DriveLine>());
        Assert.Contains("Open the OpenCfDrive folder", Lines(menu.Items));
    });

    /// <summary>
    /// The window at the icon opens on the drive that needs the user, if one
    /// does, and its files and buttons are those of the one chosen.
    /// </summary>
    [Fact]
    public void TheFlyout_IsAboutTheDriveChosen() => Sta.Run(() =>
    {
        Assert.Equal("Work", Flyout(Samples.App("two drives")).Name);
        Assert.Equal("Music", Flyout(Samples.App("five drives")).Name); // a problem comes before files not synced
        static IDrive Flyout(FakeApp app)
        {
            using var flyout = new TrayFlyout(app);
            return flyout.Drive;
        }

        var app = Samples.Several(("up to date", "Work"), ("files not synced", "Archive"));
        using var flyout = new TrayFlyout(app) { Opacity = 0 };
        var chosen = 0;
        flyout.DriveChosen += () => chosen++;
        flyout.PlaceNear(Screen.PrimaryScreen!.WorkingArea.Location);
        flyout.Show();
        Application.DoEvents();
        var rows = Rows(flyout);
        Assert.Equal([("Work", "Up to date", false), ("Archive", "7 files not synced", true)], rows.Select(r => (r.Text, r.Line, r.Checked)));
        Assert.StartsWith("Archive: 7 files not synced.", flyout.AccessibleName, StringComparison.Ordinal);
        Assert.Contains(flyout.List.Rows, r => r.Heading == "Not synced");
        flyout.ShowTransfers(Samples.Transfers());

        rows[0].PerformClick();
        Application.DoEvents();
        Assert.Equal((app.Drives[0], 1), (flyout.Drive, chosen));
        Assert.Empty(flyout.List.Rows); // the other one's files are gone at once
        Assert.StartsWith("Work: Up to date.", flyout.AccessibleName, StringComparison.Ordinal);
        flyout.ShowDrive(app.Drives[1]);
        Assert.Empty(flyout.List.Rows);
        ShownButton(flyout, "Sync now").PerformClick();
        Assert.Equal(["sync now"], app.Fakes[0].Asked);
        Assert.Empty(app.Fakes[1].Asked);

        Descendants(rows[0]).OfType<Button>().Single(Shown).PerformClick(); // the gear
        Assert.Equal([(app.Drives[0], WindowPage.Settings)], app.Windows);
        Assert.False(flyout.Visible);
    });

    /// <summary>
    /// The icon's tooltip has a line for each drive, the worst first, and
    /// says how many Windows has no room for; its picture is the worst one's.
    /// </summary>
    [Fact]
    public void TheTooltip_NamesTheDrives_TheWorstFirst()
    {
        var two = Samples.App("two drives");
        Assert.Equal("Photos: Syncing\nWork: Up to date", DriveTexts.Tooltip(two.Drives));
        Assert.Equal("OpenCfDrive: Up to date", DriveTexts.Tooltip(Samples.App("up to date").Drives));

        var five = DriveTexts.Tooltip(Samples.App("five drives").Drives);
        Assert.True(five.Length <= DriveTexts.TooltipLength);
        Assert.Equal(["Music: rclone stopped", "Archive: 7 files not synced"], five.Split('\n')[..2]);
        Assert.EndsWith(" more", five, StringComparison.Ordinal);

        Assert.Equal(
            [DriveIndicator.Problem, DriveIndicator.Warning, DriveIndicator.Offline, DriveIndicator.Syncing, DriveIndicator.UpToDate],
            DriveTexts.WorstFirst(Samples.App("five drives").Drives).Select(DriveTexts.IndicatorOf));

        // In a list: the problem in a few words, once.
        Assert.StartsWith("rclone stopped (exit code 1).", DriveTexts.State(Samples.App("rclone stopped").Drives[0]), StringComparison.Ordinal);
        Assert.StartsWith("rclone not found: ", DriveTexts.State(Samples.App("rclone not found").Drives[0]), StringComparison.Ordinal);

        // A drive that is stopped comes before those that are up to date, one not set up last.
        var stopped = Samples.Several(("up to date", "Work"), ("not set up", "New"), ("up to date", "Stopped"));
        stopped.Fakes[2].Latest = stopped.Fakes[2].Latest! with { Running = false, Status = null };
        Assert.Equal(["Stopped", "Work", "New"], DriveTexts.WorstFirst(stopped.Drives).Select(drive => drive.Name));
    }

    /// <summary>One notification for the drives that are offline: the one that just went, and those that were.</summary>
    [Fact]
    public void ANetworkLost_IsToldOnce_WithEveryDriveItTook()
    {
        var app = Samples.Several(("offline", "Work"), ("up to date", "Photos"), ("offline", "Archive"));
        Assert.Equal(
            ("2 drives are offline", "Archive, Work\nArchive: No such host."), // the names first: Windows cuts the end off
            DriveTexts.Offline(app.Drives[2], "Archive", "No such host.", app.Drives));
        app.Fakes.RemoveAt(2);
        Assert.Equal(("Work: Offline", "No such host."), DriveTexts.Offline(app.Drives[0], "Work", "No such host.", app.Drives));
    }

    private static MainForm Opened(FakeApp app)
    {
        var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.Show();
        Application.DoEvents();
        return form;
    }

    private static void ClickWithMouse(DriveRow row)
    {
        typeof(Control).GetMethod("OnMouseClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(row, [new MouseEventArgs(MouseButtons.Left, 1, 5, 5, 0)]);
        Application.DoEvents();
    }

    private static List<DriveRow> Rows(Control window) => Descendants(window).OfType<DriveRows>().Single().Rows.ToList();

    /// <summary>A key that moves between controls, as Windows Forms gets it from the one with the focus.</summary>
    private static void Press(Form form, Keys key)
    {
        typeof(Control).GetMethod("ProcessDialogKey", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form.ActiveControl!.Parent, [key]);
        Application.DoEvents();
    }
}
