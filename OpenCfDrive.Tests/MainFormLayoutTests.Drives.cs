using System.Reflection;
using OpenCfDrive.App;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Tests.TestSupport;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;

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
        Assert.Equal("Photos", Field<TextBox>(form, "Drive name").Text);
        form.ActiveControl = rows[1];
        Press(form, Keys.Up);
        Assert.Same(work, form.Drive);
        Assert.Equal("Work", Field<TextBox>(form, "Drive name").Text);
        Assert.Equal("box:Work", Field<ComboBox>(form, "rclone remote").Text);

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
        var name = Field<TextBox>(form, "Drive name");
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
        var name = Field<TextBox>(form, "Drive name");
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

        // Both: what is being saved is in the fields again, and only what was typed since is an edit.
        var folder = Field<TextBox>(form, "Drive folder");
        void LeaveAndComeBack(string saving)
        {
            Rows(form)[1].PerformClick();
            Application.DoEvents();
            Rows(form)[0].PerformClick();
            Application.DoEvents();
            Assert.Equal((work, saving), (form.Drive, name.Text));
        }

        Save("Loft", refuses: null, written: true, meanwhile: () =>
        {
            LeaveAndComeBack("Loft");
            folder.Text = @"C:\elsewhere";
        });
        Assert.Equal(("Loft", @"C:\elsewhere", true), (name.Text, folder.Text, form.Edited));
        folder.Text = work.Settings.SyncRoot.Value;
        Assert.False(form.Edited);

        // Not saved: it is the user's edit still.
        Save("Shed", refuses: "The disk is full.", written: false, meanwhile: () => LeaveAndComeBack("Shed"));
        Assert.Equal(("Shed", true), (name.Text, form.Edited));

        // Nor does a try to save another drive meanwhile, which is refused, change that.
        Save("Hut", refuses: null, written: true, meanwhile: () =>
        {
            var saves = app.SavedDrives.Count;
            Rows(form)[1].PerformClick();
            Application.DoEvents();
            name.Text = "Pictures";
            ShownButton(form, "Save").PerformClick();
            Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == App.Drive.BusyWithSomethingElse);
            Assert.Equal(saves, app.SavedDrives.Count);
            ShownButton(form, "Discard changes").PerformClick();
            Rows(form)[0].PerformClick();
            Application.DoEvents();
            Assert.Equal("Hut", name.Text);
        });
        Assert.Equal(("Hut", false), (name.Text, form.Edited));
    });

    /// <summary>The remotes follow rclone's config, also while one is typed: that stays, and so does the place in it.</summary>
    [Fact]
    public void TheRemotes_FollowRclone_WhileOneIsTyped() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        form.ShowSettingsPage();
        var remote = Field<ComboBox>(form, "rclone remote");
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
        var name = Field<TextBox>(form, "Drive name");
        var remote = Field<ComboBox>(form, "rclone remote");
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

    /// <summary>
    /// "Add a drive" asks for a remote, and suggests a folder and a name that
    /// no other drive has, as long as the user typed none. The drive is only
    /// added with the button; then the window shows it.
    /// </summary>
    [Fact]
    public void AddADrive_SuggestsAFolderAndAName_AndShowsTheNewOne() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var form = Opened(app);
        app.Window = form;
        Page(form, "Add a drive").Checked = true;
        var remote = Field<ComboBox>(form, "rclone remote");
        var folder = Field<TextBox>(form, "Drive folder");
        var name = Field<TextBox>(form, "Drive name");
        var add = ShownButton(form, "Add drive");
        Assert.Equal(("", "", "", false), (remote.Text, folder.Text, name.Text, add.Enabled));
        Assert.Equal(["box:", "a-remote-with-a-long-name:"], remote.Items.Cast<string>());

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        remote.Text = "nas:holiday pictures of 2026";
        Assert.Equal((Path.Combine(home, "holiday pictures of 2026"), "holiday pictures of 2026", true), (folder.Text, name.Text, add.Enabled));
        name.Text = "Holidays";
        remote.Text = "nas:holiday pictures of 2027";
        Assert.Equal((Path.Combine(home, "holiday pictures of 2027"), "Holidays"), (folder.Text, name.Text));

        // What is filled in stays while the user looks at a drive.
        Rows(form)[1].PerformClick();
        Application.DoEvents();
        Assert.True(Shown(ShownButton(form, "Sync now")));
        Page(form, "Add a drive").Checked = true;
        Assert.Equal("Holidays", name.Text);
        Assert.Empty(app.Added);

        // Refused: the page says why, and what is filled in stays.
        app.Refuses = "'photos' is not empty.";
        add.PerformClick();
        Application.DoEvents();
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == app.Refuses);
        Assert.Equal((true, "Holidays", 2), (add.Enabled, name.Text, app.Drives.Count));

        // So does a message, when the user has gone on to something else.
        (app.Told, app.SavingDrive) = ([], new TaskCompletionSource());
        add.PerformClick();
        ClickWithMouse(Rows(form)[1]);
        app.SavingDrive.SetResult();
        Application.DoEvents();
        Assert.Equal([$"The drive was not added: {app.Refuses}"], app.Told);
        Page(form, "Add a drive").Checked = true;

        app.Refuses = null;
        app.SavingDrive = new TaskCompletionSource();
        add.PerformClick();
        Assert.False(add.Enabled); // once is enough
        app.SavingDrive.SetResult();
        Application.DoEvents();
        Assert.Equal(new SavedDrive(Path.Combine(home, "holiday pictures of 2027"), "Holidays", "nas:holiday pictures of 2027"), app.Added[^1]);
        Assert.Equal(["Work", "Photos", "Holidays"], Rows(form).Select(r => r.Text));
        Assert.Same(app.Drives[2], form.Drive);
        Assert.True(Shown(ShownButton(form, "Sync now")));
        Page(form, "Add a drive").Checked = true;
        Assert.Equal(("", "", ""), (remote.Text, folder.Text, name.Text)); // for the next one

        // The next one, typed while one is added, is not lost.
        remote.Text = "nas:songs of 2026";
        (var sent, app.SavingDrive) = (folder.Text, new TaskCompletionSource());
        add.PerformClick();
        name.Text = "Concerts";
        remote.Text = "nas:concerts of 2026";
        app.SavingDrive.SetResult();
        Application.DoEvents();
        Assert.Equal((sent, 4), (app.Added[^1].SyncRoot, app.Drives.Count));
        Assert.Equal(("nas:concerts of 2026", Path.Combine(home, "concerts of 2026"), "Concerts", true), (remote.Text, folder.Text, name.Text, add.Enabled));
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == "'songs of 2026' was added.");

        ShownButton(form, "Cancel").PerformClick();
        Assert.Equal(("", "", 4), (remote.Text, folder.Text, app.Drives.Count));
        Assert.True(Shown(ShownButton(form, "Sync now")));
    });

    /// <summary>
    /// Only another remote brings another suggestion: by the time the name is
    /// typed, the folder suggested may be there, made by the user.
    /// </summary>
    [Fact]
    public void AddADrive_KeepsTheFolder_WhileTheRemoteIsTheSame() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        Page(form, "Add a drive").Checked = true;
        Field<ComboBox>(form, "rclone remote").Text = "nas:plans";
        var folder = Field<TextBox>(form, "Drive folder");
        var suggested = folder.Text;

        // Taken since, as a folder that is there is.
        app.Fakes.Add(Samples.Drive("up to date", new SavedDrive(suggested, "plans", "box:plans")));
        Field<TextBox>(form, "Drive name").Text = "Plans of the house";
        Assert.Equal(suggested, folder.Text);
        Field<ComboBox>(form, "rclone remote").Text = "nas:plans/";
        Assert.Equal(suggested + " 2", folder.Text);
    });

    /// <summary>What can't be a drive is not asked for: the page says what is missing.</summary>
    [Fact]
    public void AddADrive_SaysWhatIsMissing() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        Page(form, "Add a drive").Checked = true;
        void Refused(string remote, string folder, string name, string why)
        {
            Field<ComboBox>(form, "rclone remote").Text = remote;
            Field<TextBox>(form, "Drive folder").Text = folder;
            Field<TextBox>(form, "Drive name").Text = name;
            ShownButton(form, "Add drive").PerformClick();
            Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text.Contains(why, StringComparison.Ordinal));
        }

        Refused("", @"C:\new", "New", "Choose an rclone remote");
        Refused(":memory:", @"C:\new", "New", "Choose an rclone remote");
        Refused("nas:", "new", "New", "must be a full path");
        Refused("nas:", @"C:\new", "@New", "can't start with @");
        app.SettingsProblem = "The file is not valid.";
        Refused("nas:", @"C:\new", "New", "The file is not valid.");
        Assert.Empty(app.Added);
    });

    /// <summary>
    /// Removing a drive asks first, and says what becomes of its folder and
    /// of what is not sent yet. Then the window shows the status of another
    /// one: not its settings, which look the same.
    /// </summary>
    [Fact]
    public void RemovingADrive_IsAskedAboutFirst() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        var (work, photos) = (app.Fakes[0], app.Fakes[1]);
        using var there = new FolderOf(photos);
        using var form = Opened(app);
        app.Window = form;
        var (asked, answer) = (new List<string>(), false);
        app.Answer = question =>
        {
            asked.Add(question);
            return answer;
        };
        form.Go(photos, WindowPage.Settings);
        ShownButton(form, "Remove drive...").PerformClick();
        var question = Assert.Single(asked);
        Assert.StartsWith("Photos is removed from OpenCfDrive. Nothing is deleted on the server.", question, StringComparison.Ordinal);
        Assert.Contains($"{photos.Settings.SyncRoot.Value} stops being a drive", question, StringComparison.Ordinal);
        Assert.Contains("3 changes there are not synced yet.", question, StringComparison.Ordinal);
        Assert.Empty(app.Removed);

        // It could not be: it stays, and the page says why.
        (answer, app.Refuses) = (true, "The service did not stop.");
        ShownButton(form, "Remove drive...").PerformClick();
        Application.DoEvents();
        Assert.Contains(Descendants(form).OfType<Label>(), l => Shown(l) && l.Text == app.Refuses);
        Assert.Same(photos, form.Drive);

        // In a message too, when the user has closed the window meanwhile.
        (app.Told, app.SavingDrive) = ([], new TaskCompletionSource());
        ShownButton(form, "Remove drive...").PerformClick();
        form.Visible = false;
        app.SavingDrive.SetResult();
        Application.DoEvents();
        Assert.Equal([$"Photos: {app.Refuses}"], app.Told);
        form.Visible = true;

        app.Refuses = null;
        ShownButton(form, "Remove drive...").PerformClick();
        Application.DoEvents();
        Assert.Equal([photos, photos, photos], app.Removed);
        Assert.Same(work, form.Drive);
        Assert.True(Shown(ShownButton(form, "Sync now")));

        // The last one too: then there is one to set up, nothing to remove, and none to add beside it.
        Assert.True(Page(form, "Add a drive").Visible);
        form.ShowSettingsPage();
        ShownButton(form, "Remove drive...").PerformClick();
        Application.DoEvents();
        Assert.EndsWith($"The folder {work.Settings.SyncRoot.Value} is not there, so nothing stays in it.", asked[^1], StringComparison.Ordinal);
        Assert.Equal("Not set up", Assert.Single(Rows(form)).Line);
        Assert.False(Page(form, "Add a drive").Visible);
        form.ShowSettingsPage();
        Assert.DoesNotContain(Descendants(form).OfType<Button>(), b => Shown(b) && b.Text == "Remove drive...");
    });

    /// <summary>
    /// Whoever gives up a disk that is not there is told what may be on it
    /// only: changes that are not sent, or that the app can't tell.
    /// </summary>
    [Fact]
    public void RemovingADriveOnAMissingDisk_SaysWhatIsNotSent() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        var photos = app.Fakes[1];
        photos.Latest = In(photos.Latest!, Path.Combine(Disks.Missing, "Photos"));
        using var form = Opened(app);
        var asked = "";
        app.Answer = question =>
        {
            asked = question;
            return false;
        };
        form.Go(photos, WindowPage.Settings);
        ShownButton(form, "Remove drive...").PerformClick();
        Assert.Contains("is not there now. If it is on a disk you can plug in, do that first", asked, StringComparison.Ordinal);
        Assert.Contains("3 changes there are not synced yet.", asked, StringComparison.Ordinal);

        photos.Latest = photos.Latest with { Running = false, Status = null };
        ShownButton(form, "Remove drive...").PerformClick();
        Assert.Contains("can't tell whether changes made there are still to be sent", asked, StringComparison.Ordinal);
    });

    /// <summary>
    /// The folder and name suggested are the remote's own name, or that of the
    /// folder in it, as Windows takes them, and neither is another drive's or
    /// there already.
    /// </summary>
    [Theory]
    [InlineData("photos:", "photos")]
    [InlineData("photos", "photos")]
    [InlineData("nas:work/plans/", "plans")]
    [InlineData("nas,vfs_cache=off:", "nas")]
    [InlineData("nas:a?b. ", "a b")]
    [InlineData("nas:@home", "home")]
    [InlineData("Work:", "Work 3")] // named like the one drive, and in the other's folder
    [InlineData("nas:there", "there 2")]
    [InlineData("", null)]
    [InlineData(":memory:", null)]
    public void AFolderAndANameAreSuggested(string remote, string? name)
    {
        var below = Directory.CreateTempSubdirectory("opencfdrive-suggest").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(below, "there"));
            IDrive[] drives =
            [
                Samples.Drive("up to date", new SavedDrive(@"C:\elsewhere", "work", "box:")),
                Samples.Drive("up to date", new SavedDrive(Path.Combine(below, "Work 2"), "Plans of the house", "box:")),
            ];
            Assert.Equal(name is null ? null : (Path.Combine(below, name), name), DriveSuggestion.For(remote, drives, below));
        }
        finally
        {
            Directory.Delete(below, recursive: true);
        }
    }

    /// <summary>One drive is shown, not chosen: no highlight and no stop for the Tab key.</summary>
    [Fact]
    public void ALoneDrive_IsNoChoice() => Sta.Run(() =>
    {
        var app = Samples.App("up to date");
        using var form = Opened(app);
        var row = Assert.Single(Rows(form));
        Assert.Equal(("OpenCfDrive", "box:", false), (row.Text, row.Line, row.TabStop));
        Assert.Equal(form.BackColor, row.Back);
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
        var remote = Field<ComboBox>(form, "rclone remote");
        var folder = Field<TextBox>(form, "Drive folder");
        Assert.Equal((false, "box:"), (remote.Enabled, remote.Text));
        Assert.Equal((false, entry.Folder), (folder.Enabled, folder.Text));
        Assert.Contains(Descendants(form).OfType<Label>(), l =>
            Shown(l) && l.Text.Contains("OPENCFDRIVE_ROOT, OPENCFDRIVE_REMOTE", StringComparison.Ordinal));
        Assert.False(Page(form, "Add a drive").Visible);
        Assert.DoesNotContain(Descendants(form).OfType<Button>(), b => Shown(b) && b.Text == "Remove drive...");

        Field<TextBox>(form, "Drive name").Text = "Named";
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.Equal(new SavedDrive(entry.Folder.ToUpperInvariant(), "Named", "box:/"), Assert.Single(app.SavedDrives).Saved);
    });

    /// <summary>Moving a drive says what becomes of its old folder first, and No leaves it where it is.</summary>
    [Fact]
    public void AMove_IsAskedAboutFirst() => Sta.Run(() =>
    {
        var app = Samples.App("two drives");
        using var there = new FolderOf(app.Fakes[1]);
        using var form = Opened(app);
        form.Go(app.Drives[1], WindowPage.Settings);
        var (asked, answer) = (new List<string>(), false);
        app.Answer = question =>
        {
            asked.Add(question);
            return answer;
        };
        var folder = Field<TextBox>(form, "Drive folder");
        var (from, to) = (folder.Text, folder.Text + " moved");
        folder.Text = to;
        ShownButton(form, "Save").PerformClick();
        Application.DoEvents();
        Assert.StartsWith($"The drive moves to {to}.\n\n{from} stops being a drive:", Assert.Single(asked), StringComparison.Ordinal);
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
        Assert.Equal("Photos: Starting (43%)\nWork: Up to date", DriveTexts.Tooltip(Samples.App("one of two starting").Drives));
        Assert.Equal("OpenCfDrive: Starting (43%)\nLooking for changes made while it was stopped.", DriveTexts.Tooltip(Samples.App("starting").Drives));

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

    /// <summary>
    /// A drive's state is worth a notification only when it stays that way
    /// until the user does something. The rest the icon shows, and it goes by
    /// itself.
    /// </summary>
    [Theory]
    [InlineData("up to date", false)]
    [InlineData("offline", false)]
    [InlineData("rclone stopped", false)]
    [InlineData("files not synced", false)]
    [InlineData("conflicts", false)]
    [InlineData("rclone not found", true)]
    public void ADriveStuckUntilTheUserActs_IsToldOf_AndNoOther(string state, bool told) =>
        Assert.Equal(told, Samples.App(state).Latest!.NeedsTheUser);

    [Theory]
    [InlineData(ServiceState.Failed, true)]
    [InlineData(ServiceState.Unavailable, true)]
    [InlineData(ServiceState.Starting, false)]
    public void AServiceThatCouldNotStartTheDrive_IsToldOf(ServiceState state, bool told)
    {
        var running = Samples.App("up to date").Latest!;
        Assert.Equal(told, (running with { Status = running.Status! with { State = state } }).NeedsTheUser);
    }

    /// <summary>
    /// The program is gone (an antivirus removed it, for example), and each
    /// request that fails for it makes the drive say that it is offline.
    /// </summary>
    [Theory]
    [InlineData(ServiceState.Syncing)]
    [InlineData(ServiceState.Offline)]
    public void AnRcloneThatCannotBeStarted_IsToldOf(ServiceState state)
    {
        var running = Samples.App("rclone stopped").Latest!;
        var rclone = running.Status!.Rclone! with { State = nameof(RcloneDaemonState.NotStarting), Detail = "rclone could not be started: no such file. Starting it again in 60 s." };
        var snapshot = running with { Status = running.Status with { State = state, Rclone = rclone } };

        Assert.True(snapshot.NeedsTheUser);
        Assert.True(snapshot.LacksRclone); // one that is downloaded then starts it
        Assert.False(running.LacksRclone);
        Assert.Equal(DriveIndicator.Problem, snapshot.Indicator);
        Assert.Equal(("rclone can't be started", rclone.Detail), (snapshot.Summary.Headline, snapshot.Summary.Detail));
    }

    /// <summary>What could not be brought here is no change of the user's that is not sent.</summary>
    [Fact]
    public void WhatCouldNotBeReceived_ShowsAsNotSynced_ButNotAsUnsent()
    {
        var running = Samples.App("up to date").Latest!;
        var snapshot = running with { Status = running.Status! with { Activity = new SyncActivity(NotReceived: 2) } };

        Assert.Equal(DriveIndicator.Warning, snapshot.Indicator);
        Assert.Contains("2 files", snapshot.Summary.Headline + snapshot.Summary.Detail, StringComparison.Ordinal);
        Assert.Equal("", snapshot.UnsentChanges);
    }

    /// <summary>A folder of this PC for the drive, which the app looks for before it says what becomes of it.</summary>
    private sealed class FolderOf : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("opencfdrive-window").FullName;

        public FolderOf(FakeDrive drive) => drive.Latest = In(drive.Latest!, _folder);

        public void Dispose() => Directory.Delete(_folder);
    }

    private static DriveSnapshot In(DriveSnapshot latest, string folder) => latest with
    {
        Entry = latest.Entry with
        {
            Saved = latest.Entry.Saved with { SyncRoot = folder },
            Settings = latest.Settings with { SyncRoot = latest.Settings.SyncRoot with { Value = folder } },
        },
    };

    private static MainForm Opened(FakeApp app)
    {
        var form = new MainForm(app) { Opacity = 0 };
        form.PlaceOn(Screen.PrimaryScreen!);
        form.Show();
        Application.DoEvents();
        return form;
    }

    private static NavItem Page(Form form, string name) => Descendants(form).OfType<NavItem>().Single(item => item.Text == name);

    /// <summary>A field of the page that is shown: two have the fields of a drive.</summary>
    private static T Field<T>(Form form, string name)
        where T : Control => Descendants(form).OfType<T>().Single(c => c.AccessibleName == name && Shown(c));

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
