using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.App;

/// <summary>
/// The General page: what belongs to the app and not to a drive. Its own
/// choices apply at once, as in Windows' Settings. How rclone runs waits for
/// Save: it is the same for every drive, and they all restart with it.
/// </summary>
internal sealed partial class MainForm
{
    private readonly CheckBox _signIn = new() { Text = "Start OpenCfDrive when I sign in to Windows", AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
    private readonly CheckBox _autoUpdate = new() { Text = "Check for new versions and download them", AutoSize = true, Margin = new Padding(0, 2, 0, 0) };
    private readonly Label _autoUpdateHint = Theme.Hint("Every 10 hours, from the project's releases on GitHub. You choose when to install.");
    private readonly RadioButton _themeSystem = ThemeChoice("System");
    private readonly RadioButton _themeLight = ThemeChoice("Light");
    private readonly RadioButton _themeDark = ThemeChoice("Dark");
    private readonly Label _themeHint = Theme.Hint(
        "System is light or dark as Windows' app mode is (Settings, Personalization, Colors). " +
        "Dark needs Windows 11; a high contrast theme keeps its own colors.");
    private readonly Label _generalProblem = Theme.Text(color: Theme.Problem);
    private readonly RadioButton _manageRclone = new() { Text = "OpenCfDrive runs rclone", AutoSize = true, Checked = true, Margin = new Padding(0, 2, 24, 6) };
    private readonly RadioButton _ownRclone = new() { Text = "I run rclone rcd myself", AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
    private readonly TextBox _programBox = Input("rclone program", "On PATH, else the copy downloaded from rclone.org");
    private readonly TextBox _configBox = Input("rclone config file", "rclone's own default");
    private readonly Label _programNote = Theme.Hint();
    private readonly Label _configNote = Theme.Hint();
    private readonly Button _download = Theme.Button("Download rclone from rclone.org");
    private readonly Label _downloadProgress = Theme.Hint();
    private readonly TextBox _rcUrlBox = Input("rclone remote control");
    private readonly TextBox _rcUserBox = Input("rclone remote control user");
    private readonly TextBox _rcPasswordBox = Input("rclone remote control password");
    private readonly Button _test = Theme.Button("Test");
    private readonly Label _rcTest = Theme.Hint();
    private readonly Label _rcdHint = Theme.Hint(
        "Start your rclone rcd with --rc-serve and a login, for example as below. Never --rc-no-auth: it lets any program " +
        "on this PC use your remotes.");
    private readonly TextBox _rcdCommand = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, ReadOnly = true, Margin = new Padding(0, 0, 8, 4), AccessibleName = "rclone rcd command" };
    private readonly Button _copyCommand = Theme.Button("Copy");
    private readonly Label _rcloneOverrides = Theme.Text(color: Theme.Busy);
    private readonly SaveRow _rcloneSave = new();
    private readonly System.Windows.Forms.Timer _checkSoon = new() { Interval = 800 };
    private readonly List<Control> _managedRows = [];
    private readonly List<Control> _ownRows = [];
    private TableLayoutPanel _generalColumn = null!;
    private RcloneFields? _loadedRclone;
    private bool _loadingGeneral;
    private bool _rcloneLoadedUnread;
    private bool _generalUnreadable;
    private bool _downloading;

    private static RadioButton ThemeChoice(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 2, 24, 6) };

    private Panel BuildGeneralPage()
    {
        var browseProgram = Theme.Button("Browse...");
        browseProgram.Click += (_, _) => BrowseForFile(_programBox, "Choose rclone.exe", "rclone|rclone.exe|Programs|*.exe");
        var browseConfig = Theme.Button("Browse...");
        browseConfig.Click += (_, _) => BrowseForFile(_configBox, "Choose rclone's config file", "rclone config|*.conf|All files|*.*");
        _download.Click += async (_, _) => await DownloadRcloneAsync();
        _test.Click += async (_, _) => await TestRcloneAsync();
        _copyCommand.Click += (_, _) => Clipboard.SetText(_rcdCommand.Text);
        _rcPasswordBox.UseSystemPasswordChar = true;
        _rcdCommand.Font = new Font(FontFamily.GenericMonospace, Font.SizeInPoints);
        _rcdCommand.BackColor = Theme.Card;
        _rcloneSave.Save.Click += async (_, _) => await SaveRcloneAsync();
        _rcloneSave.Discard.Click += (_, _) =>
        {
            LoadRclone();
            _rcloneSave.Clear();
            ShowRcloneButtons();
        };

        // The app.
        var app = new Card();
        app.AddRow(_signIn);
        app.AddRow(_autoUpdate);
        app.AddRow(_autoUpdateHint);
        _autoUpdateHint.Margin = new Padding(20, 0, 0, 2); // under the box's text
        var theme = new WrapRow();
        theme.Controls.AddRange([Theme.FieldCaption("Theme"), _themeSystem, _themeLight, _themeDark]);
        app.AddRow(theme);
        app.AddRow(_themeHint);
        app.AddRow(_generalProblem);
        ShowOnlyWithText(_generalProblem);

        // rclone: the program OpenCfDrive runs, or the rclone rcd the user runs.
        var rclone = new Card(3);
        var mode = new WrapRow();
        mode.Controls.AddRange([_manageRclone, _ownRclone]);
        rclone.AddRow(mode);
        Managed(rclone, Theme.FieldCaption("Program"), _programBox, browseProgram);
        Managed(rclone, null, _programNote);
        Managed(rclone, null, Theme.ButtonRow(_download));
        Managed(rclone, null, _downloadProgress);
        Managed(rclone, Theme.FieldCaption("Config file"), _configBox, browseConfig);
        Managed(rclone, null, _configNote);
        Own(rclone, Theme.FieldCaption("Address"), _rcUrlBox, _test);
        Own(rclone, Theme.FieldCaption("User"), _rcUserBox, null);
        Own(rclone, Theme.FieldCaption("Password"), _rcPasswordBox, null);
        Own(rclone, null, _rcTest);
        Own(rclone, null, _rcdHint);
        Own(rclone, null, _rcdCommand, _copyCommand);
        rclone.SameWidthButtons();
        ShowOnlyWithText(_rcloneOverrides);

        (_generalPage, _generalColumn) = PageWithSave(_rcloneSave);
        Add(_generalColumn, Heading("OpenCfDrive"), app, Heading("rclone"), rclone, _rcloneOverrides);
        WatchGeneral();
        ShowRcloneMode();
        return _generalPage;
    }

    // A null last cell keeps an input to its column, so it ends where the
    // inputs with a button beside them end.
    private void Managed(Card card, Control? caption, params Control?[] cells) => Rows(_managedRows, card, caption, cells);

    private void Own(Card card, Control? caption, params Control?[] cells) => Rows(_ownRows, card, caption, cells);

    private static void Rows(List<Control> rows, Card card, Control? caption, Control?[] cells)
    {
        card.AddRow([caption, .. cells]);
        rows.AddRange(new[] { caption }.Concat(cells).OfType<Control>());
    }

    private void WatchGeneral()
    {
        // The app's own choices: at once.
        _signIn.CheckedChanged += (_, _) => Apply(() => _app.SetSignInStart(_signIn.Checked));
        _autoUpdate.CheckedChanged += (_, _) =>
        {
            var check = _autoUpdate.Checked;
            Apply(() => _app.SaveGeneral(saved => saved with { CheckForUpdates = check }));
        };
        foreach (var choice in new[] { _themeSystem, _themeLight, _themeDark })
        {
            choice.CheckedChanged += (_, _) =>
            {
                if (choice.Checked)
                {
                    var theme = ChosenTheme;
                    Apply(() => _app.SaveGeneral(saved => saved with { Theme = theme }));
                }
            };
        }

        _rcUrlBox.TextChanged += (_, _) => ShowRcdCommand();
        _rcUserBox.TextChanged += (_, _) => ShowRcdCommand();
        _manageRclone.CheckedChanged += (_, _) =>
        {
            RcloneFieldsChanged();
            ShowRcloneMode();
        };
        foreach (var input in new Control[] { _rcUrlBox, _rcUserBox, _rcPasswordBox, _programBox, _configBox })
        {
            input.TextChanged += (_, _) => RcloneFieldsChanged();
        }

        // The rclone chosen, once typing pauses.
        _checkSoon.Tick += async (_, _) =>
        {
            _checkSoon.Stop();
            await TestRcloneAsync();
        };
    }

    /// <summary>Saves one of the app's own choices; one that can't be saved is shown as it was.</summary>
    private void Apply(Func<string?> save)
    {
        if (_loadingGeneral)
        {
            return;
        }

        var problem = save();
        ShowGeneral();
        _generalProblem.Text = problem ?? "";
        _generalUnreadable = _app.SettingsProblem is not null;
    }

    private void RcloneFieldsChanged()
    {
        if (!_loadingGeneral)
        {
            _rcloneSave.Clear();
            ShowRcloneButtons();
            _checkSoon.Stop();
            _checkSoon.Start();
        }
    }

    /// <summary>The theme chosen on the page.</summary>
    private AppTheme ChosenTheme => _themeDark.Checked ? AppTheme.Dark : _themeLight.Checked ? AppTheme.Light : AppTheme.System;

    /// <summary>The page as the settings are now: rclone's fields only while the user is not editing them.</summary>
    private void ShowGeneral()
    {
        _loadingGeneral = true;
        try
        {
            var saved = _app.Saved;
            _signIn.Checked = SignInStartup.IsEnabled;
            _autoUpdate.Checked = saved.CheckForUpdates != false;
            _themeLight.Checked = saved.Theme == AppTheme.Light;
            _themeDark.Checked = saved.Theme == AppTheme.Dark;
            _themeSystem.Checked = saved.Theme is null or AppTheme.System;
        }
        finally
        {
            _loadingGeneral = false;
        }

        var readable = _app.SettingsProblem is null;
        if (readable)
        {
            _rcloneSave.Readable();
            if (_generalUnreadable)
            {
                (_generalUnreadable, _generalProblem.Text) = (false, "");
            }
        }

        if (!RcloneEdited || (_rcloneLoadedUnread && readable))
        {
            LoadRclone();
        }

        var overridden = new List<string>();
        if (Drive.Settings.RcUrl.Source == SettingSource.Environment)
        {
            overridden.Add(DriveSettingsFile.RcUrlVariable);
        }

        if (InEnvironment(DriveSettingsFile.RcUserVariable))
        {
            overridden.Add($"{DriveSettingsFile.RcUserVariable} and {DriveSettingsFile.RcPasswordVariable}");
        }

        if (InEnvironment(DriveSettingsFile.RclonePathVariable))
        {
            overridden.Add(DriveSettingsFile.RclonePathVariable);
        }

        _rcloneOverrides.Text = overridden.Count == 0
            ? ""
            : $"Set in your environment, so the service uses those values instead of these: {string.Join(", ", overridden)}.";
        ShowRcloneButtons();
    }

    private static bool InEnvironment(string variable) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable));

    private void ShowRcloneButtons()
    {
        // Saving restarts every drive, so none may be busy.
        var idle = AllIdle;
        _rcloneSave.Save.Enabled = idle && RcloneEdited;
        _rcloneSave.Discard.Enabled = idle && RcloneEdited;
        _download.Enabled = !_downloading && _manageRclone.Checked;
    }

    /// <summary>What rclone's fields hold, to tell whether the user changed any.</summary>
    private sealed record RcloneFields(bool Manage, string Program, string Config, string RcUrl, string RcUser, string RcPassword)
    {
        /// <summary>Never the password.</summary>
        public override string ToString() => $"{nameof(RcloneFields)} {{ RcUrl = {RcUrl}, RcUser = {RcUser} }}";
    }

    private RcloneFields RcloneValues => new(
        _manageRclone.Checked, _programBox.Text, _configBox.Text, _rcUrlBox.Text, _rcUserBox.Text, _rcPasswordBox.Text);

    private bool RcloneEdited => _loadedRclone is { } loaded && loaded != RcloneValues;

    private void LoadRclone()
    {
        _loadingGeneral = true;
        try
        {
            var saved = _app.Saved;
            _rcloneLoadedUnread = _app.SettingsProblem is not null;
            _rcUrlBox.Text = saved.RcUrl ?? DriveSettingsFile.DefaultRcUrl;
            _rcUserBox.Text = saved.RcUser ?? "";
            _rcPasswordBox.Text = UserSecret.Unprotect(saved.RcPasswordProtected) ?? "";
            _manageRclone.Checked = saved.ManageRclone != false;
            _ownRclone.Checked = saved.ManageRclone == false;
            _programBox.Text = saved.RclonePath ?? "";
            _configBox.Text = saved.RcloneConfig ?? "";
            ShowRcdCommand();
            if (Drive.Latest?.Rclone is { } probe && probe.Key == FormAccess().Key)
            {
                ShowRcloneCheck(probe);
            }

            ShowRcloneMode();
            _loadedRclone = RcloneValues;
        }
        finally
        {
            _loadingGeneral = false;
        }
    }

    /// <summary>Only the fields for the chosen way of running rclone.</summary>
    private void ShowRcloneMode()
    {
        var managed = _manageRclone.Checked;
        _generalColumn.SuspendLayout();
        foreach (var control in _managedRows)
        {
            control.Visible = managed && Says(control);
        }

        foreach (var control in _ownRows)
        {
            control.Visible = !managed && Says(control);
        }

        _generalColumn.ResumeLayout(performLayout: true);
        _download.Enabled = managed && !_downloading;
    }

    /// <summary>A note with nothing to say takes no room.</summary>
    private static bool Says(Control control) => control is not Label label || label.Text.Length > 0;

    private static void ShowOnlyWithText(Label label)
    {
        label.Visible = label.Text.Length > 0;
        label.TextChanged += (_, _) => label.Visible = label.Text.Length > 0;
    }

    /// <summary>The rclone the fields describe, before they are saved.</summary>
    private RcloneAccess FormAccess() => new(
        _manageRclone.Checked,
        Blank(_programBox.Text),
        Blank(_configBox.Text),
        _rcUrlBox.Text.Trim(),
        Blank(_rcUserBox.Text),
        Blank(_rcUserBox.Text) is null ? null : _rcPasswordBox.Text);

    private void ShowRcdCommand()
    {
        var address = Uri.TryCreate(_rcUrlBox.Text.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Host}:{uri.Port}"
            : "127.0.0.1:5572";
        var user = Blank(_rcUserBox.Text) ?? "opencfdrive";
        _rcdCommand.Text = $"rclone rcd --rc-serve --rc-addr {address} --rc-user {user} --rc-pass <your password>";
    }

    private void BrowseForFile(TextBox box, string title, string filter)
    {
        using var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        if (File.Exists(box.Text.Trim()))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(box.Text.Trim());
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            box.Text = dialog.FileName;
        }
    }

    /// <summary>Checks the rclone the fields describe.</summary>
    private async Task TestRcloneAsync()
    {
        var access = FormAccess();
        var note = access.Managed ? _programNote : _rcTest;
        note.Text = access.Managed ? "Looking for rclone..." : "Asking rclone...";
        note.ForeColor = Theme.Subtle;
        ShowRcloneMode();
        var result = await RcloneProbe.CheckAsync(access);

        // When the fields changed meanwhile, their own check follows.
        if (FormAccess() == access)
        {
            ShowRcloneCheck(result);
        }
    }

    private void ShowRcloneCheck(RcloneProbeResult result)
    {
        if (_manageRclone.Checked)
        {
            _programNote.Text = result.Program is { } program
                ? result.Usable
                    ? $"Runs {program.Path} ({SourceText(program.Source.ToString())}, {result.Version}), with " +
                      $"{Remotes(result.Remotes!.Count)} in its config."
                    : result.Problem
                : $"{result.Problem} Install rclone, choose rclone.exe, or download it here.";
            _programNote.ForeColor = result.Usable ? Theme.Good : Theme.Problem;
            _configNote.Text = result.ConfigFile is { } file ? $"rclone reads {file}" : "";
        }
        else
        {
            _rcTest.Text = result.Usable
                ? $"rclone {result.Version} answers, with {Remotes(result.Remotes!.Count)} in its config."
                : result.Problem;
            _rcTest.ForeColor = result.Usable ? Theme.Good : Theme.Problem;
        }

        ShowRcloneMode();
    }

    private static string Remotes(int count) => count == 1 ? "1 remote" : $"{count} remotes";

    private async Task DownloadRcloneAsync()
    {
        _downloading = true;
        _downloadProgress.ForeColor = Theme.Subtle;
        _downloadProgress.Text = "Downloading...";
        ShowRcloneMode();
        var progress = new Progress<string>(line =>
        {
            if (_downloading)
            {
                _downloadProgress.Text = line;
            }
        });
        var problem = await _app.DownloadRcloneAsync(progress);
        _downloading = false;
        _downloadProgress.Text = problem ?? $"Downloaded into {RcloneLocator.DownloadFolder}.";
        _downloadProgress.ForeColor = problem is null ? Theme.Good : Theme.Problem;
        await TestRcloneAsync();
    }

    private async Task SaveRcloneAsync()
    {
        // The fields do not show what is in the file, so they never go over it.
        if (_app.SettingsProblem is { } unreadable)
        {
            _rcloneSave.TellUnreadable(unreadable);
            return;
        }

        var rcUrl = _rcUrlBox.Text.Trim();
        var rcUser = Blank(_rcUserBox.Text);
        var rcPassword = _rcPasswordBox.Text;
        var managed = _manageRclone.Checked;
        var program = Blank(_programBox.Text);
        var config = Blank(_configBox.Text);
        var invalid =
            managed && program is not null && !File.Exists(program) ? $"There is no rclone program at {program}."
            : managed && config is not null && !File.Exists(config) ? $"There is no rclone config file at {config}."
            : !managed && (!Uri.TryCreate(rcUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                ? "The remote control address must be an http:// address, like http://127.0.0.1:5572."
            : !managed && (rcUser is null || rcPassword.Length == 0)
                ? "Enter the user and password your rclone rcd was started with (--rc-user and --rc-pass)."
            : null;
        if (invalid is not null)
        {
            _rcloneSave.Tell(invalid, Theme.Problem);
            return;
        }

        var password = rcUser is null || rcPassword.Length == 0 ? null : UserSecret.Protect(rcPassword);
        var problem = await _app.SaveRcloneAsync(saved => saved with
        {
            RcUrl = rcUrl,
            RcUser = rcUser,
            RcPasswordProtected = password,
            ManageRclone = managed,
            RclonePath = program,
            RcloneConfig = config,
        });
        if (problem is null)
        {
            LoadRclone();
            _rcloneSave.Tell("Saved.", Theme.Good);
        }
        else
        {
            _rcloneSave.Tell(problem, Theme.Problem);
        }

        ShowRcloneButtons();
    }
}
