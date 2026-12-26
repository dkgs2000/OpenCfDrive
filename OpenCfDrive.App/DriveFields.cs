using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

/// <summary>
/// The card a drive is filled in on: its remote, folder and name, and what
/// rclone has to say about a remote before anything is saved. The Settings
/// page has one, for the chosen drive, and the page that adds a drive another.
/// </summary>
internal sealed class DriveFields
{
    private readonly Func<RcloneAccess> _rclone;
    private readonly Label _remoteDetails = Theme.Hint();
    private readonly System.Windows.Forms.Timer _describeSoon = new() { Interval = 600 };
    private Values? _loaded;
    private RemoteInfo? _known;
    private bool _loading;
    private int _forgotten;

    /// <param name="rclone">The rclone to ask, as it is set up now.</param>
    /// <param name="listAgain">Has rclone asked for its remotes again; <see cref="List"/> then gets them.</param>
    /// <param name="remoteHint">What to know about the remote.</param>
    /// <param name="folderHint">What to know about the folder.</param>
    /// <param name="nameHint">What to know about the name.</param>
    public DriveFields(Func<RcloneAccess> rclone, Func<Task> listAgain, string remoteHint, string folderHint, string nameHint)
    {
        _rclone = rclone;
        Browse.Click += (_, _) => BrowseForFolder();
        var refresh = Theme.Button("Refresh list");
        refresh.Click += async (_, _) =>
        {
            await listAgain();
            DescribeSoon(); // a remote made since may be the one typed
        };

        Card.AddRow(Theme.FieldCaption("Remote"), Remote, refresh);
        Card.AddIndented(_remoteDetails);
        Card.AddIndented(Theme.Hint(remoteHint));
        Card.AddRow(Theme.FieldCaption("Folder"), Folder, Browse);
        Card.SameWidthButtons();
        Card.AddIndented(Theme.Hint(folderHint));
        Card.AddRow(Theme.FieldCaption("Name"), DriveName, null);
        Card.AddIndented(Theme.Hint(nameHint));
        Theme.ShowOnlyWithText(_remoteDetails);

        foreach (var input in new Control[] { Remote, Folder, DriveName })
        {
            input.TextChanged += (_, _) =>
            {
                if (!_loading)
                {
                    Changed?.Invoke();
                }
            };
        }

        // The default name depends on the folder.
        Folder.TextChanged += (_, _) => DriveName.PlaceholderText = DefaultName(Folder.Text);

        // The chosen remote's details, once typing pauses.
        Remote.TextChanged += (_, _) => DescribeSoon();
        Remote.SelectedIndexChanged += (_, _) => DescribeSoon();
        _describeSoon.Tick += async (_, _) =>
        {
            _describeSoon.Stop();
            await DescribeRemoteAsync();
        };
    }

    /// <summary>What is filled in.</summary>
    public sealed record Values(string Remote, string Folder, string Name);

    public Card Card { get; } = new(3);

    public ComboBox Remote { get; } = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, DropDownStyle = ComboBoxStyle.DropDown, AccessibleName = "rclone remote", Margin = new Padding(0, 4, 8, 4) };

    public TextBox Folder { get; } = Theme.Input("Drive folder");

    public Button Browse { get; } = Theme.Button("Browse...");

    public TextBox DriveName { get; } = Theme.Input("Drive name", SyncRootRegistrar.ProviderName);

    /// <summary>The user changed one of them.</summary>
    public event Action? Changed;

    /// <summary>The user chose a folder in the dialog, also the one that was there.</summary>
    public event Action? FolderChosen;

    public Values Filled => new(Remote.Text, Folder.Text, DriveName.Text);

    /// <summary>There is something loaded into them (<see cref="Load"/>), or was when the user began to edit.</summary>
    public bool Loaded => _loaded is not null;

    /// <summary>They differ from what was loaded into them: the user is editing.</summary>
    public bool Edited => _loaded is { } loaded && loaded != Filled;

    /// <summary>Fills them in, so that they are not <see cref="Edited"/>.</summary>
    /// <param name="known">What the app knows about a remote already; it need not be this one.</param>
    public void Load(Values values, RemoteInfo? known = null)
    {
        Fill(() =>
        {
            (Folder.Text, DriveName.Text, Remote.Text) = (values.Folder, values.Name, values.Remote);
            Remote.Select(Remote.Text.Length, 0); // not all of it selected, as setting it leaves it
        });
        _loaded = Filled;
        _known = known;

        // What the app already knows about this remote, or ask once.
        var remote = Remote.Text.Trim();
        if (remote.Length == 0)
        {
            _describeSoon.Stop();
            _remoteDetails.Text = "";
        }
        else if (IsKnown(remote))
        {
            ShowDetails(known!);
        }
        else if (_remoteDetails.Text.Length == 0)
        {
            _describeSoon.Start();
        }
    }

    /// <summary>Fills in what the user had typed: an edit of what is loaded, still.</summary>
    public void Restore(Values typed)
    {
        Fill(() => (Folder.Text, DriveName.Text, Remote.Text) = (typed.Folder, typed.Name, typed.Remote));
        DescribeSoon();
    }

    /// <summary>These were saved. What the user typed since then stays, and is what they are editing.</summary>
    public void KeepSince(Values saved) => _loaded = saved;

    /// <summary>Nothing of what was loaded stays: they are about another drive now.</summary>
    public void Forget()
    {
        _forgotten++;
        _loaded = null;
        _describeSoon.Stop();
        _remoteDetails.Text = "";
    }

    /// <summary>Fills in some of them for the user: that is no change of theirs.</summary>
    public void Fill(Action fill)
    {
        var loading = _loading;
        _loading = true;
        try
        {
            fill();
        }
        finally
        {
            _loading = loading;
        }
    }

    /// <summary>The remotes to choose from, as rclone lists them now.</summary>
    public void List(IReadOnlyList<string> remotes)
    {
        // Not under the user's pointer: at the next look, then.
        var items = remotes.Select(r => r + ":").ToArray();
        if (Remote.DroppedDown || Remote.Items.Cast<string>().SequenceEqual(items))
        {
            return;
        }

        // What is typed stays, and so does the place to type at.
        Fill(() =>
        {
            var (text, at, selected) = (Remote.Text, Remote.SelectionStart, Remote.SelectionLength);
            Remote.Items.Clear();
            Remote.Items.AddRange(items);
            Remote.Text = text;
            Remote.Select(at, selected);
        });
    }

    /// <summary>What is wrong with what is filled in, for the user; null when nothing is that can be told here.</summary>
    public string? Problem =>
        Folder.Enabled && !Path.IsPathFullyQualified(Folder.Text.Trim())
            ? "The drive folder must be a full path, like C:\\Users\\you\\OpenCfDrive."
        : Blank(DriveName.Text) is { } name && SyncRootRegistrar.NameProblem(name) is { } refused ? refused
        : Remote.Enabled && (Remote.Text.Trim() is "" || Remote.Text.Trim().StartsWith(':'))
            ? "Choose an rclone remote, like myremote:."
        : null;

    /// <summary>What to save. What can't be changed here stays as it was.</summary>
    public SavedDrive ToSave(SavedDrive before) => new(
        Folder.Enabled ? Folder.Text.Trim() : before.SyncRoot,
        Blank(DriveName.Text),
        Remote.Enabled ? Remote.Text.Trim() : before.Remote);

    private static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>The drive's name in Explorer when none is chosen, for the folder typed.</summary>
    private static string DefaultName(string folder) =>
        Path.IsPathFullyQualified(folder.Trim())
            ? SyncRootRegistrar.DefaultDisplayName(folder.Trim())
            : SyncRootRegistrar.ProviderName;

    private void DescribeSoon()
    {
        if (!_loading)
        {
            _describeSoon.Stop();
            _describeSoon.Start();
        }
    }

    private bool IsKnown(string remote) => _known?.Remote == SyncStatePaths.NormalizeRemote(remote);

    /// <summary>Describes the remote typed, so it can be checked before saving.</summary>
    private async Task DescribeRemoteAsync()
    {
        var remote = Remote.Text.Trim();
        if (remote.Length == 0)
        {
            _remoteDetails.Text = "";
            return;
        }

        if (IsKnown(remote))
        {
            ShowDetails(_known!);
            return;
        }

        // Asked anew each time: what was wrong with it may be put right since.
        _remoteDetails.Text = "Asking rclone about it...";
        _remoteDetails.ForeColor = Theme.Subtle;
        var info = await RcloneProbe.DescribeAsync(_rclone(), SyncStatePaths.NormalizeRemote(remote));
        if (Remote.Text.Trim() == remote)
        {
            ShowDetails(info);
        }
    }

    private void ShowDetails(RemoteInfo info)
    {
        _remoteDetails.Text = info.Problem ?? $"{info.Kind ?? info.Remote}. Space: {MainForm.SpaceText(info)}";
        _remoteDetails.ForeColor = info.Problem is null ? SystemColors.ControlText : Theme.Problem;
    }

    private void BrowseForFolder()
    {
        var forgotten = _forgotten;
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the drive folder: a new or empty one",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = Directory.Exists(Folder.Text) ? Folder.Text : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };

        // The icon's windows may lead to another drive while it is open.
        if (dialog.ShowDialog(Folder.FindForm()) == DialogResult.OK && forgotten == _forgotten)
        {
            Folder.Text = dialog.SelectedPath;
            FolderChosen?.Invoke();
        }
    }
}
