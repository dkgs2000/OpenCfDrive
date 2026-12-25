using OpenCfDrive.Core.Configuration;

namespace OpenCfDrive.App;

/// <summary>
/// The page that adds a drive: its remote, and a folder and a name, which are
/// suggested. Nothing is saved or started before the button is pressed, and
/// the drives there are go on as they are. What is filled in stays when the
/// user looks at another page.
/// </summary>
internal sealed partial class MainForm
{
    private static readonly DriveFields.Values NothingFilled = new("", "", "");

    private readonly SaveRow _addSave = new("Add drive", "Cancel");
    private DriveFields _newDrive = null!;
    private TableLayoutPanel _addColumn = null!;
    private (string Folder, string Name) _suggested = ("", "");
    private string _suggestedFor = "";
    private bool _adding;

    private Panel BuildAddPage()
    {
        _newDrive = new DriveFields(
            () => RcloneAccess.From(Drive.Settings),
            _app.CheckRcloneAsync,
            RemoteHint + " Not the files of a drive you have, also not under another name: what you move between two drives " +
            "on the same files could be deleted.",
            "Where the drive appears in Explorer: a new or empty folder on this PC, or the one a drive of this remote has still, after " +
            "the settings were lost. Not one inside OneDrive or another synced folder.",
            "The drive's name in Explorer's navigation pane.");
        _newDrive.Load(NothingFilled);
        _newDrive.Changed += () =>
        {
            Suggest();
            _addSave.Clear();
            ShowAddButtons();
        };
        _newDrive.FolderChosen += () => _suggested.Folder = ""; // it is the user's own now, also if it is the one suggested
        _addSave.Save.Click += async (_, _) => await AddDriveAsync();
        _addSave.Discard.Click += (_, _) =>
        {
            ClearNewDrive();
            ShowStatusPage();
        };

        (_addPage, _addColumn) = PageWithSave(_addSave);
        Add(_addColumn, Heading("Add a drive"), RcloneBar(), _newDrive.Card);
        ShowAddButtons();
        return _addPage;
    }

    /// <summary>A folder and a name for the remote typed, in the place of the last suggestion; what the user typed stays.</summary>
    private void Suggest()
    {
        // For another remote only: the folder suggested may be made by now, and would count as taken.
        if (_newDrive.Remote.Text == _suggestedFor)
        {
            return;
        }

        var before = _suggested;
        _suggestedFor = _newDrive.Remote.Text;
        _suggested = DriveSuggestion.For(_newDrive.Remote.Text, _app.Drives, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? ("", "");
        _newDrive.Fill(() =>
        {
            if (_newDrive.Folder.Text == before.Folder)
            {
                _newDrive.Folder.Text = _suggested.Folder;
            }

            if (_newDrive.DriveName.Text == before.Name)
            {
                _newDrive.DriveName.Text = _suggested.Name;
            }
        });
    }

    private void ShowAddButtons()
    {
        _addSave.Save.Enabled = !_adding && _newDrive.Edited;
        _addSave.Discard.Enabled = !_adding;
    }

    private void ClearNewDrive()
    {
        (_suggested, _suggestedFor) = (("", ""), "");
        _newDrive.Load(NothingFilled);
        _addSave.Clear();
        ShowAddButtons();
    }

    private async Task AddDriveAsync()
    {
        if (_app.SettingsProblem is { } unreadable)
        {
            _addSave.TellUnreadable(unreadable);
            return;
        }

        if (_newDrive.Problem is { } invalid)
        {
            _addSave.Tell(invalid, Theme.Problem);
            return;
        }

        _addSave.Tell("Adding the drive...", Theme.Subtle);
        var sent = _newDrive.Filled;
        IDrive? added;
        string? problem;
        _adding = true;
        ShowAddButtons();
        try
        {
            (added, problem) = await _app.AddDriveAsync(_newDrive.ToSave(new SavedDrive(null, null, null)));
        }
        finally
        {
            _adding = false;
            ShowAddButtons();
        }

        if (added is null)
        {
            TellFailure(_addSave, _addNav, problem!, "The drive was not added");
        }
        else if (_newDrive.Filled != sent)
        {
            // What was typed meanwhile may be the next one.
            _addSave.Tell($"'{added.Name}' was added.", Theme.Good);
        }
        else
        {
            // To the new drive, unless the user went on to something else.
            ClearNewDrive();
            if (_addNav.Checked)
            {
                Go(added, WindowPage.Status);
            }
        }
    }
}
