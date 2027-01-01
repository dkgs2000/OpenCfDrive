using System.Globalization;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>
/// The Status page: how the drive is doing, in the notification area icon's
/// picture and words, with what can be done about it; the files that could
/// not be synced, and why; the conflicts to settle; the files on their way
/// and those lately sent or downloaded; what the drive is and holds; and what
/// it did lately, in a list that takes the rest of the window.
/// </summary>
internal sealed partial class MainForm
{
    private readonly PictureBox _heroIcon = new() { SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 2, 16, 0) };
    private readonly Label _headline = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 2), UseMnemonic = false };
    private readonly Label _headlineDetail = Theme.Text();
    private readonly DriveBar _progress = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 8) };
    private readonly Button _openFolder = Theme.Button("Open folder");
    private readonly Button _syncNow = Theme.Button(TrayApp.SyncNowText);
    private readonly Button _cancelSync = Theme.Button("Cancel");
    private readonly Button _start = Theme.Button("Start syncing");
    private readonly Button _stop = Theme.Button("Stop syncing");
    private readonly Button _restart = Theme.Button("Restart");
    private readonly Button _setUp = Theme.Button("Choose a remote");
    private readonly Button _troubleshoot = Theme.Button("Troubleshoot");
    private readonly Card _updateBar = new(2, stretch: 0);
    private readonly Label _updateText = Theme.Text();
    private readonly Button _updateNow = Theme.Button("Restart and update");
    private readonly LinkLabel _folder = new() { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 3, 0, 3), UseMnemonic = false };
    private readonly Label _remote = Theme.Text();
    private readonly Label _storage = Theme.Text();
    private readonly Label _space = Theme.Text();
    private readonly Label _items = Theme.Text();
    private readonly Label _serverChecks = Theme.Text();
    private readonly FileList _notSynced = new("Files not synced", shown: 3);
    private readonly FileList _conflicts = new("Conflicts", shown: 3);
    private readonly FileList _files = new("Files", shown: 5);

    private readonly Card _activityCard = new() { Padding = new Padding(1, 4, 1, 4) };
    private readonly ListView _activity = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        HeaderStyle = ColumnHeaderStyle.Nonclickable,
        ShowItemToolTips = true,
        BorderStyle = BorderStyle.None,
        Margin = Padding.Empty,
        AccessibleName = "Recent activity",
    };

    private TableLayoutPanel _statusColumn = null!;
    private TransferList? _transfers;
    private (int Count, DateTimeOffset Last) _shownActivity = (-1, default);
    private bool _fittingActivity;

    /// <summary>The update's card: the card's colour with a touch of the accent, more of it on a dark card.</summary>
    private static Color UpdateBarColor => Theme.Blend(Theme.Card, Theme.Accent, Theme.Dark ? 0.16f : 0.08f);

    private Panel BuildStatusPage()
    {
        var (page, column) = Page();
        _statusColumn = column;

        _folder.LinkClicked += (_, _) => Drive.OpenFolder();
        _openFolder.Click += (_, _) => Drive.OpenFolder();
        _syncNow.Click += async (_, _) => await Drive.SyncNowAsync();
        _cancelSync.Click += (_, _) => Drive.CancelSyncNow();
        _cancelSync.AccessibleName = TrayApp.CancelCheckText;
        _start.Click += async (_, _) => await Drive.StartAsync();
        _stop.Click += async (_, _) => await Drive.StopAsync();
        _restart.Click += async (_, _) => await Drive.RestartAsync();
        _setUp.Click += (_, _) => (_setUp.Text == OpenGeneral ? _generalNav : _settingsNav).Checked = true;
        _troubleshoot.Click += (_, _) => ShowTroubleshootingPage();
        _updateNow.Click += async (_, _) => await _app.InstallUpdateAsync();

        // An update waiting to be installed, above everything else.
        _updateBar.BackColor = UpdateBarColor;
        _updateBar.AddRow(_updateText, _updateNow);
        _updateNow.Anchor = AnchorStyles.Right;
        _updateNow.Margin = new Padding(12, 0, 0, 0);
        _updateText.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _updateText.Dock = DockStyle.None;
        _updateBar.Margin = new Padding(0, 0, 0, 12);
        _updateBar.Visible = false;

        // How the drive is doing, and what can be done about it.
        _headline.Font = _titleFont;
        var hero = new Card(2) { Padding = new Padding(20, 16, 20, 14) };
        hero.AddRow(_heroIcon, _headline);
        hero.SetRowSpan(_heroIcon, 4);
        hero.AddRow(null, _headlineDetail);
        hero.AddRow(null, _progress);
        hero.AddRow(null, Theme.ButtonRow(_setUp, _openFolder, _syncNow, _cancelSync, _start, _stop, _restart, _troubleshoot));
        _headlineDetail.Margin = new Padding(0, 0, 0, 6);

        var drive = new Card(2);
        drive.AddRow(Theme.Caption("Folder"), _folder);
        drive.AddRow(Theme.Caption("Remote"), _remote);
        drive.AddRow(Theme.Caption("Storage"), _storage);
        drive.AddRow(Theme.Caption("Space"), _space);
        drive.AddRow(Theme.Caption("Items"), _items);
        drive.AddRow(Theme.Caption("Server checks"), _serverChecks);

        // The files that could not be synced, while there are: which, what
        // went wrong, where, and when it is tried again; as the window at the
        // icon lists them. Then the conflicts the same way, each with what
        // settles it. Then the files on their way and the last that ended. A
        // click shows one in Explorer.
        foreach (var files in new[] { _notSynced, _conflicts, _files })
        {
            files.List.Chosen += transfer => Drive.ShowItem(transfer.Path);
            files.Heading = Heading("");
            files.Heading.Visible = false;
        }

        _activity.Columns.Add("Time");
        _activity.Columns.Add("What happened");
        _activity.SizeChanged += (_, _) => FitActivityColumns();
        UseExplorerLook(_activity);
        _activityCard.AddRow(_activity);

        Add(column, _updateBar, hero, _notSynced.Heading, _notSynced.Card, _conflicts.Heading, _conflicts.Card, _files.Heading, _files.Card,
            Heading("Drive"), drive, Heading("Recent activity"), _activityCard);

        // The list takes the height the rest leaves, but keeps a few lines:
        // below that, the page scrolls.
        page.Resize += (_, _) => FitActivity();
        column.Layout += (_, _) => FitActivity();
        _statusPage = page;
        return page;
    }

    private void FitActivity()
    {
        if (_fittingActivity || !_statusPage.Visible)
        {
            return;
        }

        _fittingActivity = true;
        try
        {
            var rest = _statusColumn.Padding.Vertical + _activityCard.Margin.Vertical + _activityCard.Padding.Vertical;
            foreach (Control row in _statusColumn.Controls)
            {
                if (row != _activityCard && row.Visible)
                {
                    rest += row.Height + row.Margin.Vertical;
                }
            }

            var line = Font.Height + LogicalToDeviceUnits(4);
            var height = Math.Max(line * 7, _statusPage.ClientSize.Height - rest);
            if (Math.Abs(_activity.Height - height) > 1)
            {
                _activity.Height = height;
            }
        }
        finally
        {
            _fittingActivity = false;
        }
    }

    /// <summary>Where rclone is chosen, when it is what keeps the drive from starting.</summary>
    private const string OpenGeneral = "Open General";

    private void ShowStatus(DriveSnapshot snapshot)
    {
        var (health, headline, detail) = snapshot.Summary;
        if (Drive.Doing is { } doing)
        {
            (health, headline, detail) = (Health.Busy, doing + "...", "One moment.");
        }

        _headline.Text = headline;
        _headline.ForeColor = ColorOf(health);
        _headlineDetail.Text = detail;

        var idle = Drive.Idle;
        var setUp = snapshot.Settings.HasRemote;

        // What can be done: choose a remote, fix what keeps it from starting
        // (without rclone its service runs, but does nothing), or start, stop and restart it.
        var stuck = snapshot.Running ? snapshot.LacksRclone : setUp && health == Health.Problem;
        _setUp.Visible = stuck || (snapshot.NotSetUp && !snapshot.Running);
        _setUp.Text = snapshot.NotSetUp ? "Choose a remote" : snapshot.Entry.MayRun ? OpenGeneral : "Open Settings";
        _openFolder.Visible = setUp || snapshot.Running;
        _openFolder.Enabled = Directory.Exists(snapshot.Settings.SyncRoot.Value);

        // Sync now, for a running drive; while the server is checked, it says so, and that can be cancelled.
        _syncNow.Visible = snapshot.Running;
        _cancelSync.Visible = snapshot.Running && idle && Drive.Checking;
        ShowProgress();
        _syncNow.Enabled = idle && !Drive.Checking && snapshot.CanSyncNow;
        _start.Visible = setUp && !snapshot.Running;
        _start.Enabled = idle && snapshot.Entry.MayRun;
        _stop.Visible = _restart.Visible = snapshot.Running;
        _stop.Enabled = idle;
        _restart.Enabled = idle && snapshot.Entry.MayRun;
        _troubleshoot.Visible = !snapshot.NotSetUp && health == Health.Problem;

        var root = snapshot.Status?.SyncRoot ?? snapshot.Settings.SyncRoot.Value;
        _folder.Text = root;
        _folder.LinkArea = Directory.Exists(root) ? new LinkArea(0, root.Length) : new LinkArea(0, 0);
        _remote.Text = setUp || snapshot.Status is not null ? snapshot.Remote : snapshot.NotSetUp ? "None chosen yet" : "-";
        (_storage.Text, _space.Text) = snapshot.RemoteInfo is { } info
            ? (info.Kind ?? info.Problem ?? "-", info.Problem is null ? SpaceText(info) : "-")
            : snapshot.Rclone is { Usable: true } && (setUp || snapshot.Status is not null)
                ? ("Asking rclone...", "Asking the server...")
                : ("-", "-");
        _storage.ForeColor = snapshot.RemoteInfo?.Problem is null ? SystemColors.ControlText : Theme.Problem;
        _items.Text = ItemsText(snapshot.Status);
        _serverChecks.Text = ServerChecksText(snapshot.Status);

        var notSynced = snapshot.Status?.NotSynced ?? [];
        var conflicts = snapshot.Status?.Conflicts ?? [];
        _notSynced.Show(notSynced.Count, TransferListBox.HeadingOf(notSynced), list => list.ShowTransfers(null, notSynced, headings: false));
        _conflicts.Show(conflicts.Count, TransferListBox.HeadingOf(conflicts), list => list.ShowTransfers(null, conflicts: conflicts, headings: false));
        ShowFiles();
        ShowActivity(snapshot.Status?.RecentActivity ?? []);
    }

    /// <summary>How far the start or a "Sync now" is, and what the button says meanwhile.</summary>
    private void ShowProgress()
    {
        _progress.Percent = Drive.Doing is null ? Drive.Progress : null;
        _syncNow.Text = Drive.Checking ? DriveTexts.Checking(Drive) : TrayApp.SyncNowText;
    }

    /// <summary>Whether the page that lists the drive's files is on screen: only then are they asked for.</summary>
    public bool ShowsFiles => Visible && WindowState != FormWindowState.Minimized && _statusPage.Visible;

    /// <summary>The files on their way and the last that ended; null when the service does not say.</summary>
    public void ShowTransfers(TransferList? transfers)
    {
        _transfers = transfers;
        ShowFiles();
    }

    private void ShowFiles()
    {
        // One that could not be synced is listed above, not twice.
        var files = _transfers?.Without(Drive.Latest?.Status?.NotSynced ?? []) ?? TransferList.Empty;
        _files.Show(files.Active.Count + files.Recent.Count, "Files", list => list.ShowTransfers(files));
    }

    /// <summary>
    /// Files on the page, as the window at the icon lists them: a heading,
    /// and a card with the files, each with its name and what became of it.
    /// Hidden while there are none.
    /// </summary>
    private sealed class FileList
    {
        /// <summary>Most files it shows before it scrolls.</summary>
        private readonly int _shown;

        public FileList(string name, int shown)
        {
            _shown = shown;
            List = new TransferListBox { Dock = DockStyle.Fill, Margin = Padding.Empty, AccessibleName = name };
            List.Measured += Fit;
            Card.AddRow(List);
        }

        public Label Heading { get; set; } = null!;

        public Card Card { get; } = new() { Padding = new Padding(1, 4, 1, 4), Visible = false };

        public TransferListBox List { get; }

        public void Show(int count, string heading, Action<TransferListBox> fill)
        {
            Heading.Visible = Card.Visible = count > 0;
            Heading.Text = heading;
            fill(List);
            Fit();
        }

        /// <summary>
        /// As high as the first <see cref="_shown"/> files; more scroll. Fitted
        /// again whenever the list measures its lines anew: narrower, a
        /// problem may take more lines (never fewer, so a page that gets a
        /// scroll bar for it keeps it, and this ends).
        /// </summary>
        private void Fit()
        {
            var height = Math.Max(1, List.HeightOfLines(_shown));
            if (Math.Abs(List.Height - height) > 1)
            {
                List.Height = height;
            }
        }
    }

    /// <summary>"1,234 items tracked; 49.6 MB downloaded since it started", or "-" while the service isn't running.</summary>
    private static string ItemsText(ServiceStatus? status) => status is null
        ? "-"
        : string.Format(
            CultureInfo.CurrentCulture,
            "{0:N0} {1} tracked; {2} downloaded since it started",
            status.ItemsTracked,
            status.ItemsTracked == 1 ? "item" : "items",
            FormatBytes(status.BytesDownloaded));

    /// <summary>
    /// "1,240 folders kept current; 37 to check in the next minute", or "-"
    /// while the service isn't running or has not looked at the server yet.
    /// The folders are those opened on this PC before; one that does not
    /// change on the server is checked less and less often.
    /// </summary>
    internal static string ServerChecksText(ServiceStatus? status) => status is not { FoldersKeptCurrent: > 0 }
        ? "-"
        : string.Format(
            CultureInfo.CurrentCulture,
            "{0:N0} {1} kept current; {2:N0} to check in the next minute",
            status.FoldersKeptCurrent,
            status.FoldersKeptCurrent == 1 ? "folder" : "folders",
            status.FoldersDueSoon);

    /// <summary>An update ready to install, offered at the top of the Status page.</summary>
    private void ShowUpdateBar(UpdateStatus status)
    {
        var ready = status.Stage == UpdateStage.Ready && status.Available is not null;
        _updateBar.Visible = ready;
        if (ready)
        {
            _updateText.Text = $"OpenCfDrive {GitHubReleases.Format(status.Available!)} is ready to install. " +
                               "Installing it restarts OpenCfDrive; syncing stops for the moment it takes.";
            _updateNow.Text = "Restart and update";
            _updateNow.Enabled = AllIdle;
        }
    }

    private void ShowActivity(IReadOnlyList<ActivityEntry> entries)
    {
        var shown = (entries.Count, entries.Count > 0 ? entries[^1].Time : default);
        if (shown == _shownActivity)
        {
            return;
        }

        _shownActivity = shown;
        _activity.BeginUpdate();
        _activity.Items.Clear();
        foreach (var entry in entries.Reverse())
        {
            var item = new ListViewItem([entry.Time.LocalDateTime.ToString("T", CultureInfo.CurrentCulture), entry.Message])
            {
                ToolTipText = entry.Message,
            };
            if (entry.Level is "Warning")
            {
                item.ForeColor = Theme.Busy;
            }
            else if (entry.Level is "Error" or "Critical")
            {
                item.ForeColor = Theme.Problem;
            }

            _activity.Items.Add(item);
        }

        if (entries.Count == 0)
        {
            _activity.Items.Add(new ListViewItem(["", "Nothing yet: uploads, downloads, deletes and problems show here."]) { ForeColor = Theme.Subtle });
        }

        _activity.EndUpdate();
        FitActivityColumns();
    }

    private void FitActivityColumns()
    {
        // The time as wide as a time is, and the rest of the visible width
        // for what happened: long lines end in "..." (their tooltip has all
        // of it) instead of adding a horizontal scroll bar.
        if (_activity.Columns.Count == 2)
        {
            var time = TextRenderer.MeasureText(DateTime.Now.ToString("T", CultureInfo.CurrentCulture), _activity.Font).Width + (Font.Height * 3 / 2);
            _activity.Columns[0].Width = time;
            var scrollBar = SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi);
            _activity.Columns[1].Width = Math.Max(Font.Height * 6, _activity.Width - time - scrollBar);
        }
    }
}
