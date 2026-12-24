using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>
/// The Settings page of the chosen drive: its remote, folder and name.
/// Changes wait for Save, which checks them and carries them out; what rclone
/// has to say about a remote shows before.
/// </summary>
internal sealed partial class MainForm
{
    private readonly ComboBox _remoteBox = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDown, AccessibleName = "rclone remote", Margin = new Padding(0, 4, 8, 4) };
    private readonly Label _remoteDetails = Theme.Hint();
    private readonly TextBox _folderBox = Input("Drive folder");
    private readonly TextBox _nameBox = Input("Drive name", SyncRootRegistrar.ProviderName);
    private readonly Button _browseFolder = Theme.Button("Browse...");
    private readonly Card _rcloneBar = new(2, stretch: 0) { Visible = false };
    private readonly Label _rcloneProblem = Theme.Text();
    private readonly Label _overrides = Theme.Text(color: Theme.Busy);
    private readonly SaveRow _driveSave = new();
    private readonly System.Windows.Forms.Timer _describeSoon = new() { Interval = 600 };
    private TableLayoutPanel _settingsColumn = null!;

    private DriveFields? _loaded;
    private bool _loading;

    /// <summary>The drive whose fields are being saved: they are neither edited nor loaded again until that is over.</summary>
    private IDrive? _saving;

    /// <summary>
    /// The fields were filled while the settings could not be read, with none
    /// of them: once they can be, they are filled again, edited or not.
    /// </summary>
    private bool _loadedUnread;

    private static TextBox Input(string name, string? placeholder = null) => new()
    {
        Anchor = AnchorStyles.Left | AnchorStyles.Right,
        AccessibleName = name,
        PlaceholderText = placeholder ?? "",
        Margin = new Padding(0, 4, 8, 4),
    };

    private Panel BuildSettingsPage()
    {
        _browseFolder.Click += (_, _) => BrowseForFolder();
        var refresh = Theme.Button("Refresh list");
        refresh.Click += async (_, _) => await _app.CheckRcloneAsync();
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

        // Without rclone there is no remote to choose.
        var openGeneral = Theme.Button("Open General");
        openGeneral.Click += (_, _) => ShowGeneralPage();
        openGeneral.Anchor = AnchorStyles.Right;
        openGeneral.Margin = new Padding(12, 0, 0, 0);
        _rcloneProblem.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _rcloneProblem.Dock = DockStyle.None;
        _rcloneBar.AddRow(_rcloneProblem, openGeneral);

        // The drive: what it shows, and where.
        var drive = new Card(3);
        drive.AddRow(Theme.FieldCaption("Remote"), _remoteBox, refresh);
        drive.AddIndented(_remoteDetails);
        drive.AddIndented(Theme.Hint(
            "A remote in rclone's config, optionally with a path inside it: myremote: or myremote:backup. " +
            "Create remotes with rclone config."));
        drive.AddRow(Theme.FieldCaption("Folder"), _folderBox, _browseFolder);
        drive.SameWidthButtons();
        drive.AddIndented(Theme.Hint(
            "Where the drive appears in Explorer: a normal folder on this PC, not one inside OneDrive or another synced folder. " +
            "Moving it, or choosing another remote, needs a new or empty folder; " +
            "the old one stays as an ordinary folder with the files already downloaded."));
        drive.AddRow(Theme.FieldCaption("Name"), _nameBox, null);
        drive.AddIndented(Theme.Hint("The drive's name in Explorer's navigation pane. Leave it empty for the default shown in the box."));
        ShowOnlyWithText(_remoteDetails);
        ShowOnlyWithText(_overrides);

        (_settingsPage, _settingsColumn) = PageWithSave(_driveSave);
        Add(_settingsColumn, Heading("Drive"), _rcloneBar, drive, _overrides);
        WatchDriveFields();
        return _settingsPage;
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

    /// <summary>How tall the taller of the pages with fields is at <paramref name="width"/>, with its Save row.</summary>
    private int SettingsHeight(int width) => Math.Max(
        HeightAt(width, _settingsColumn, _driveSave),
        HeightAt(width, _generalColumn, _rcloneSave));

    private static int HeightAt(int width, params Control[] parts) =>
        parts.Sum(part => part.GetPreferredSize(new Size(width, 0)).Height);

    private void WatchDriveFields()
    {
        foreach (var input in new Control[] { _folderBox, _nameBox, _remoteBox })
        {
            input.TextChanged += (_, _) => DriveFieldsChanged();
        }

        // The default name depends on the folder.
        _folderBox.TextChanged += (_, _) => _nameBox.PlaceholderText = DefaultName(_folderBox.Text);

        // The chosen remote's details, once typing pauses.
        _remoteBox.TextChanged += (_, _) => DescribeSoon();
        _remoteBox.SelectedIndexChanged += (_, _) => DescribeSoon();
        _describeSoon.Tick += async (_, _) =>
        {
            _describeSoon.Stop();
            await DescribeTypedRemoteAsync();
        };
    }

    /// <summary>The page's part of what is known of the drive: the fields, unless the user is editing them.</summary>
    private void ShowSettingsState(DriveSnapshot snapshot)
    {
        if (snapshot.SettingsProblem is null)
        {
            _driveSave.Readable();
        }

        if (_loaded is null || (_saving != Drive && (!Edited || (_loadedUnread && snapshot.SettingsProblem is null))))
        {
            LoadDrive(snapshot);
        }

        if (snapshot.Rclone?.Remotes is { } remotes)
        {
            FillRemotes(remotes);
        }

        _rcloneProblem.Text = snapshot.Rclone is { Usable: false } rclone ? $"The drives need rclone. {rclone.Problem}" : "";
        _rcloneBar.Visible = _rcloneProblem.Text.Length > 0;

        // A folder or remote in the environment is for scripts and tests: one
        // drive, as they set it.
        var fixedBy = new[] { snapshot.Settings.SyncRoot, snapshot.Settings.Remote }
            .Where(s => s.Source == SettingSource.Environment)
            .Select(s => s.EnvironmentVariable)
            .ToList();
        _folderBox.Enabled = _browseFolder.Enabled = fixedBy.Count == 0;
        _remoteBox.Enabled = fixedBy.Count == 0 || !snapshot.Settings.HasRemote;
        _overrides.Text = fixedBy.Count == 0
            ? ""
            : $"Set in your environment: {string.Join(", ", fixedBy)}. So there is only this drive, and its folder and remote can't be changed here.";
        ShowDriveButtons();
    }

    private void ShowDriveButtons()
    {
        _driveSave.Save.Enabled = Drive.Idle && (Edited || !Drive.Settings.HasRemote);
        _driveSave.Discard.Enabled = Drive.Idle && Edited;
    }

    private void DriveFieldsChanged()
    {
        if (!_loading)
        {
            _driveSave.Clear();
            ShowDriveButtons();
        }
    }

    private void DescribeSoon()
    {
        if (!_loading)
        {
            _describeSoon.Stop();
            _describeSoon.Start();
        }
    }

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Describes the remote typed, so it can be checked before saving.</summary>
    private async Task DescribeTypedRemoteAsync()
    {
        var remote = _remoteBox.Text.Trim();
        if (remote.Length == 0)
        {
            _remoteDetails.Text = "";
            return;
        }

        var normalized = SyncStatePaths.NormalizeRemote(remote);
        if (Drive.Latest?.RemoteInfo is { } known && known.Remote == normalized)
        {
            ShowRemoteDetails(known);
            return;
        }

        _remoteDetails.Text = "Asking rclone about it...";
        _remoteDetails.ForeColor = Theme.Subtle;
        var info = await RcloneProbe.DescribeAsync(RcloneAccess.From(Drive.Settings), normalized);
        if (_remoteBox.Text.Trim() == remote)
        {
            ShowRemoteDetails(info);
        }
    }

    private void ShowRemoteDetails(RemoteInfo info)
    {
        _remoteDetails.Text = info.Problem ?? $"{info.Kind ?? info.Remote}. Space: {SpaceText(info)}";
        _remoteDetails.ForeColor = info.Problem is null ? SystemColors.ControlText : Theme.Problem;
    }

    private void LoadDrive(DriveSnapshot snapshot)
    {
        _loading = true;
        _loadedUnread = snapshot.SettingsProblem is not null;
        try
        {
            // What the environment sets can't be changed: as it is.
            var (saved, settings) = (snapshot.Entry.Saved, snapshot.Settings);
            _folderBox.Text = settings.SyncRoot.Value;
            _nameBox.Text = saved.DriveName ?? "";
            _nameBox.PlaceholderText = DefaultName(_folderBox.Text);
            _remoteBox.Text = settings.Remote.Source == SettingSource.Environment ? settings.Remote.Value : saved.Remote ?? "";
            _remoteBox.Select(_remoteBox.Text.Length, 0); // not all of it selected, as setting it leaves it
            _loaded = DriveValues;

            // What the app already knows about this remote, or ask once.
            var remote = _remoteBox.Text.Trim();
            if (remote.Length == 0)
            {
                _remoteDetails.Text = "";
            }
            else if (snapshot.RemoteInfo is { } info && info.Remote == SyncStatePaths.NormalizeRemote(remote))
            {
                ShowRemoteDetails(info);
            }
            else if (_remoteDetails.Text.Length == 0)
            {
                _describeSoon.Start();
            }
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>What the page's fields hold, to tell whether the user changed any.</summary>
    private sealed record DriveFields(string Folder, string Name, string Remote);

    private DriveFields DriveValues => new(_folderBox.Text, _nameBox.Text, _remoteBox.Text);

    /// <summary>The drive's name in Explorer when none is chosen, for the folder typed.</summary>
    private static string DefaultName(string folder) =>
        Path.IsPathFullyQualified(folder.Trim())
            ? SyncRootRegistrar.DefaultDisplayName(folder.Trim())
            : SyncRootRegistrar.ProviderName;

    /// <summary>The fields differ from what was loaded into them: the user is editing the drive.</summary>
    internal bool Edited => _saving != Drive && _loaded is { } loaded && loaded != DriveValues;

    private void FillRemotes(IReadOnlyList<string> remotes)
    {
        // Not under the user's pointer: at the next look, then.
        var items = remotes.Select(r => r + ":").ToArray();
        if (_remoteBox.DroppedDown || _remoteBox.Items.Cast<string>().SequenceEqual(items))
        {
            return;
        }

        // What is typed stays, and so does the place to type at.
        var (text, at, selected, loading) = (_remoteBox.Text, _remoteBox.SelectionStart, _remoteBox.SelectionLength, _loading);
        _loading = true;
        _remoteBox.Items.Clear();
        _remoteBox.Items.AddRange(items);
        _remoteBox.Text = text;
        _remoteBox.Select(at, selected);
        _loading = loading;
    }

    private void BrowseForFolder()
    {
        var drive = Drive;
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the drive folder: a new or empty one, or the current drive",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(_folderBox.Text) ? _folderBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };

        // The icon's windows may lead to another drive while it is open.
        if (dialog.ShowDialog(this) == DialogResult.OK && Drive == drive)
        {
            _folderBox.Text = dialog.SelectedPath;
        }
    }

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

        var saved = new SavedDrive(
            _folderBox.Enabled ? _folderBox.Text.Trim() : snapshot.Entry.Saved.SyncRoot,
            Blank(_nameBox.Text),
            _remoteBox.Enabled ? _remoteBox.Text.Trim() : snapshot.Entry.Saved.Remote);
        var invalid =
            _folderBox.Enabled && !Path.IsPathFullyQualified(saved.SyncRoot!)
                ? "The drive folder must be a full path, like C:\\Users\\you\\OpenCfDrive."
            : saved.DriveName is not null ? SyncRootRegistrar.NameProblem(saved.DriveName)
            : null;
        if (invalid is null && _remoteBox.Enabled && (saved.Remote!.Length == 0 || saved.Remote.StartsWith(':')))
        {
            invalid = "Choose an rclone remote, like myremote:.";
        }

        if (invalid is not null)
        {
            _driveSave.Tell(invalid, Theme.Problem);
            return;
        }

        var change = DriveList.Check(drive, _app.Drives, saved);
        if (!change.Allowed)
        {
            _driveSave.Tell(change.Problem!, Theme.Problem);
            return;
        }

        if (change.OldSyncRootToUnregister is { } oldRoot &&
            !_app.Ask(
                "Move the drive",
                $"The drive moves to {change.NewSyncRoot}.\n\n" +
                (Directory.Exists(oldRoot)
                    ? $"{oldRoot} stops being a drive: it is removed from Explorer's navigation pane and stays as an ordinary folder with the files already downloaded."
                    : DriveChange.IsDiskThere(oldRoot)
                        ? $"{oldRoot} stops being a drive. The folder is no longer there."
                        : $"{oldRoot} is not there now. If it is on a disk you can plug in, do that first: files in it that are only online can't be opened or deleted later.") +
                (snapshot.UnsentChanges is { Length: > 0 } unsent ? $"\n\n{unsent}" : "")))
        {
            return;
        }

        var sent = DriveValues;
        _saving = drive;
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
            if (DriveValues != sent && DriveValues != _loaded)
            {
                _loaded = sent;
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
            _driveSave.Tell(problem, Theme.Problem);
        }

        ShowDriveButtons();
    }
}
