using OpenCfDrive.Core.Configuration;

namespace OpenCfDrive.App;

/// <summary>
/// The Settings page of the chosen drive: its remote, folder and name, and
/// its removal. Changes wait for Save, which checks them and carries them out.
/// </summary>
internal sealed partial class MainForm
{
    private readonly Label _overrides = Theme.Text(color: Theme.Busy);
    private readonly SaveRow _driveSave = new();
    private readonly Card _removeCard = new(2, stretch: 0);
    private readonly Button _remove = Theme.Button("Remove drive...");
    private readonly List<(Card Bar, Label Problem)> _rcloneBars = [];
    private DriveFields _fields = null!;
    private TableLayoutPanel _settingsColumn = null!;

    /// <summary>The drive whose fields are being saved: they are neither edited nor loaded again until that is over.</summary>
    private IDrive? _saving;
    private DriveFields.Values _sent = NothingFilled;

    /// <summary>
    /// The fields were filled while the settings could not be read, with none
    /// of them: once they can be, they are filled again, edited or not.
    /// </summary>
    private bool _loadedUnread;

    private const string RemoteHint =
        "A remote in rclone's config, optionally with a path inside it: myremote: or myremote:backup. " +
        "Create remotes with rclone config.";

    private Panel BuildSettingsPage()
    {
        _driveSave.Save.Click += async (_, _) => await SaveDriveAsync();
        _driveSave.Discard.Click += (_, _) =>
        {
            if (Drive.Latest is { } latest)
            {
                LoadDrive(latest);
                _driveSave.Clear();
                ShowDriveButtons();
            }
        };
        _fields = new DriveFields(
            () => RcloneAccess.From(Drive.Settings),
            _app.CheckRcloneAsync,
            RemoteHint,
            "Where the drive appears in Explorer: a normal folder on this PC, not one inside OneDrive or another synced folder. " +
            "Moving it, or choosing another remote, needs a new or empty folder; " +
            "the old one stays as an ordinary folder with the files already downloaded.",
            "The drive's name in Explorer's navigation pane. Leave it empty for the default shown in the box.");
        _fields.Changed += () =>
        {
            _driveSave.Clear();
            ShowDriveButtons();
        };

        _remove.Click += async (_, _) => await RemoveDriveAsync();
        _removeCard.AddRow(
            Beside(Theme.Text("Removing the drive deletes nothing on the server. Its folder stays, with the files already downloaded.")),
            AtTheRight(_remove));

        Theme.ShowOnlyWithText(_overrides);
        (_settingsPage, _settingsColumn) = PageWithSave(_driveSave);
        Add(_settingsColumn, Heading("Drive"), RcloneBar(), _fields.Card, _overrides, _removeCard);
        return _settingsPage;
    }

    /// <summary>Above a drive's fields: why rclone can't be used, and where that is put right. Without it there is no remote to choose.</summary>
    private Card RcloneBar()
    {
        var bar = new Card(2, stretch: 0) { Visible = false };
        var openGeneral = Theme.Button("Open General");
        openGeneral.Click += (_, _) => ShowGeneralPage();
        var problem = Theme.Text();
        bar.AddRow(Beside(problem), AtTheRight(openGeneral));
        _rcloneBars.Add((bar, problem));
        return bar;
    }

    /// <summary>What a card's button is about, in the middle beside it.</summary>
    private static Label Beside(Label text)
    {
        text.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        text.Dock = DockStyle.None;
        return text;
    }

    private static Button AtTheRight(Button button)
    {
        button.Anchor = AnchorStyles.Right;
        button.Margin = new Padding(12, 0, 0, 0);
        return button;
    }

    /// <summary>A page whose fields wait for Save, which stays in view below them.</summary>
    private static (Panel Page, TableLayoutPanel Column) PageWithSave(SaveRow save)
    {
        var (page, column) = Page();
        var wrapper = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Page, Visible = false };
        page.Visible = true;
        wrapper.Controls.Add(page);
        wrapper.Controls.Add(save);
        return (wrapper, column);
    }

    /// <summary>How tall the tallest of the pages with fields is at <paramref name="width"/>, with its Save row.</summary>
    private int SettingsHeight(int width) => new[]
    {
        HeightAt(width, _settingsColumn, _driveSave),
        HeightAt(width, _addColumn, _addSave),
        HeightAt(width, _generalColumn, _rcloneSave),
    }.Max();

    private static int HeightAt(int width, params Control[] parts) =>
        parts.Sum(part => part.GetPreferredSize(new Size(width, 0)).Height);

    /// <summary>The page's part of what is known of the drive: the fields, unless the user is editing them.</summary>
    private void ShowSettingsState(DriveSnapshot snapshot)
    {
        if (snapshot.SettingsProblem is null)
        {
            _driveSave.Readable();
            _addSave.Readable();
        }

        if (!_fields.Loaded || (_saving != Drive && (!Edited || (_loadedUnread && snapshot.SettingsProblem is null))))
        {
            LoadDrive(snapshot);
            if (_saving == Drive)
            {
                _fields.Restore(_sent); // back from another drive: the settings have the old ones until it is saved
            }
        }

        if (snapshot.Rclone?.Remotes is { } remotes)
        {
            _fields.List(remotes);
            _newDrive.List(remotes);
        }

        foreach (var (bar, problem) in _rcloneBars)
        {
            problem.Text = snapshot.Rclone is { Usable: false } rclone ? $"The drives need rclone. {rclone.Problem}" : "";
            bar.Visible = problem.Text.Length > 0;
        }

        // A folder or remote in the environment is for scripts and tests: one
        // drive, as they set it.
        var fixedBy = snapshot.Settings.FromEnvironment;
        _fields.Folder.Enabled = _fields.Browse.Enabled = fixedBy.Count == 0;
        _fields.Remote.Enabled = fixedBy.Count == 0 || !snapshot.Settings.HasRemote;
        _overrides.Text = fixedBy.Count == 0
            ? ""
            : $"Set in your environment: {string.Join(", ", fixedBy)}. So there is only this drive: its folder {(_fields.Remote.Enabled ? "" : "and remote ")}" +
              "can't be changed here, it can't be removed, and no other can be added.";
        _removeCard.Visible = fixedBy.Count == 0 && !OnlyOneToSetUp;
        ShowDriveButtons();
    }

    /// <summary>There is no drive yet: the only one is still to be set up.</summary>
    private bool OnlyOneToSetUp => _app.Drives is [{ Settings.HasRemote: false }];

    private void ShowDriveButtons()
    {
        _driveSave.Save.Enabled = Drive.Idle && (Edited || !Drive.Settings.HasRemote);
        _driveSave.Discard.Enabled = Drive.Idle && Edited;
        _remove.Enabled = Drive.Idle;
    }

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private void LoadDrive(DriveSnapshot snapshot)
    {
        _loadedUnread = snapshot.SettingsProblem is not null;

        // What the environment sets can't be changed: as it is.
        var (saved, settings) = (snapshot.Entry.Saved, snapshot.Settings);
        _fields.Load(
            new DriveFields.Values(
                settings.Remote.Source == SettingSource.Environment ? settings.Remote.Value : saved.Remote ?? "",
                settings.SyncRoot.Value,
                saved.DriveName ?? ""),
            snapshot.RemoteInfo);
    }

    /// <summary>The user changed the drive's fields, and that is not saved.</summary>
    internal bool Edited => _saving != Drive && _fields.Edited;

    private async Task SaveDriveAsync()
    {
        var drive = Drive;
        if (drive.Latest is not { } snapshot)
        {
            return;
        }

        // The fields do not show what is in the file, so they never go over it.
        if (_app.SettingsProblem is { } unreadable)
        {
            _driveSave.TellUnreadable(unreadable);
            return;
        }

        if (_fields.Problem is { } invalid)
        {
            _driveSave.Tell(invalid, Theme.Problem);
            return;
        }

        var saved = _fields.ToSave(snapshot.Entry.Saved);
        var change = DriveList.Check(drive, _app.Drives, saved);
        if (!change.Allowed)
        {
            _driveSave.Tell(change.Problem!, Theme.Problem);
            return;
        }

        if (change.OldSyncRootToUnregister is { } oldRoot &&
            !_app.Ask(
                "Move the drive",
                $"The drive moves to {change.NewSyncRoot}.\n\n{WhatBecomesOf(oldRoot, snapshot)}"))
        {
            return;
        }

        if (_saving is not null)
        {
            // Another drive's, still: one change at a time (DriveList).
            _driveSave.Tell(App.Drive.BusyWithSomethingElse, Theme.Problem);
            return;
        }

        var sent = _fields.Filled;
        (_saving, _sent) = (drive, sent);
        string? problem;
        try
        {
            problem = await _app.SaveDriveAsync(drive, saved);
        }
        finally
        {
            _saving = null;
        }

        if (drive != Drive)
        {
            // Another one is shown by now; what went wrong is told all the same.
            if (problem is not null)
            {
                _app.Tell(problem, drive.Name);
            }

            return;
        }

        // Also one that is saved, but did not start. What was typed meanwhile stays, not saved.
        if (drive.Latest is { } latest && (problem is null || latest.Entry.Saved == saved))
        {
            if (_fields.Edited && _fields.Filled != sent)
            {
                _fields.KeepSince(sent);
            }
            else
            {
                LoadDrive(latest);
            }
        }

        if (problem is null)
        {
            _driveSave.Tell(drive.Latest?.Running == true ? "Saved; the drive is syncing." : "Saved.", Theme.Good);
        }
        else
        {
            TellFailure(_driveSave, _settingsNav, problem, drive.Name);
        }

        ShowDriveButtons();
    }

    /// <summary>
    /// Why something that took a while failed: below its page, and in a
    /// message too if the user has gone on to another page, or closed the
    /// window, by then.
    /// </summary>
    private void TellFailure(SaveRow row, NavItem page, string problem, string title = "OpenCfDrive")
    {
        row.Tell(problem, Theme.Problem);
        if (!Visible || !page.Checked)
        {
            _app.Tell(problem, title);
        }
    }

    /// <summary>What becomes of a folder that stops being the drive, and of the changes there that are not sent yet, for the user.</summary>
    private static string WhatBecomesOf(string folder, DriveSnapshot snapshot)
    {
        var isThere = Directory.Exists(folder);
        return !isThere && DriveChange.IsDiskThere(folder)
            ? $"The folder {folder} is not there, so nothing stays in it." // deleted, or never made: the drive did not start yet
            : (isThere
                ? $"{folder} stops being a drive: it is removed from Explorer's navigation pane and stays as an ordinary folder with the files already downloaded."
                : $"{folder} is not there now. If it is on a disk you can plug in, do that first: files in it that are only online can't be opened or deleted later.") +
              (snapshot.UnsentChanges is { Length: > 0 } unsent ? $"\n\n{unsent}" : "");
    }

    private async Task RemoveDriveAsync()
    {
        var drive = Drive;
        if (drive.Latest is not { } snapshot)
        {
            return;
        }

        if (_app.SettingsProblem is { } unreadable)
        {
            _driveSave.TellUnreadable(unreadable);
            return;
        }

        // One without a remote, or in another drive's folder, has none that is its own.
        if (!_app.Ask(
                "Remove the drive",
                $"{drive.Name} is removed from OpenCfDrive. Nothing is deleted on the server." +
                (snapshot.DriveFolder is { } folder ? $"\n\n{WhatBecomesOf(folder, snapshot)}" : "")))
        {
            return;
        }

        _driveSave.Clear();
        var name = drive.Name;
        var problem = await _app.RemoveDriveAsync(drive);
        if (drive != Drive || !_app.Drives.Contains(drive))
        {
            // Another one is shown by now; what went wrong is told all the same.
            if (problem is not null)
            {
                _app.Tell(problem, name);
            }

            return;
        }

        if (problem is not null)
        {
            TellFailure(_driveSave, _settingsNav, problem, name);
        }
        else if (drive.Latest is { } latest)
        {
            // It was the only one, in the folder a first drive gets: that one is to be set up again.
            LoadDrive(latest);
            if (_settingsNav.Checked)
            {
                ShowStatusPage();
            }
        }

        ShowDriveButtons();
    }
}
