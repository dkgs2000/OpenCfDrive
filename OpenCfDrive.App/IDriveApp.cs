using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Updates;

namespace OpenCfDrive.App;

/// <summary>One drive (<see cref="Drive"/>), as the window, the menu and the window at the icon show it, and what their buttons do with it.</summary>
internal interface IDrive
{
    /// <summary>Its name in Explorer.</summary>
    string Name { get; }

    /// <summary>What the settings say of it, and those it shares with the others.</summary>
    EffectiveSettings Settings { get; }

    /// <summary>What the app read last, or null before its first read.</summary>
    DriveSnapshot? Latest { get; }

    /// <summary>A start, stop or save is under way.</summary>
    bool Busy { get; }

    /// <summary>What that is called ("Stopping"), until the app has looked at the drive again after it; null when there is none.</summary>
    string? Doing { get; }

    /// <summary>A "Sync now" is under way: the service is looking at the server.</summary>
    bool Checking { get; }

    /// <summary>How far that is, in percent; null when none is under way, or how far is not known.</summary>
    int? Checked => Checking && Doing is null ? Latest?.Checked : null;

    /// <summary>How far its start or a "Sync now" is, for a bar; null when neither is under way.</summary>
    int? Progress => Latest?.Started ?? Checked;

    /// <summary>Nothing is under way, so something can be started.</summary>
    bool Idle => !Busy && Doing is null;

    Task StartAsync();

    Task StopAsync();

    Task RestartAsync();

    /// <summary>Has the service look at the server now; tells the user if it could not.</summary>
    Task SyncNowAsync();

    /// <summary>Ends that, if it is under way.</summary>
    void CancelSyncNow();

    void OpenFolder();

    /// <summary>Shows a file of the drive in Explorer (its path in the drive, with forward slashes).</summary>
    void ShowItem(string path);

    void OpenLog();

    void OpenRcloneLog();
}

/// <summary>What the window asks of the app (<see cref="TrayApp"/>): its drives, its state, and the things its buttons do.</summary>
internal interface IDriveApp
{
    /// <summary>At least one: without settings, a drive that is not set up.</summary>
    IReadOnlyList<IDrive> Drives { get; }

    /// <summary>What the settings file says.</summary>
    DriveSettings Saved { get; }

    /// <summary>Why the settings file can't be read, for the user; null when it can.</summary>
    string? SettingsProblem { get; }

    Version CurrentVersion { get; }

    UpdateStatus UpdateStatus { get; }

    Task CheckForUpdatesAsync();

    Task InstallUpdateAsync(bool ask = false);

    /// <summary>Saves and carries out one drive's settings; returns why it could not, or null.</summary>
    Task<string?> SaveDriveAsync(IDrive drive, SavedDrive saved);

    /// <summary>Adds a drive and starts it, whatever that comes to; returns it, or why it could not be added.</summary>
    Task<(IDrive? Added, string? Problem)> AddDriveAsync(SavedDrive saved);

    /// <summary>Stops a drive and takes it out of the settings; its folder stays. Returns what went wrong, or null.</summary>
    Task<string?> RemoveDriveAsync(IDrive drive);

    /// <summary>Saves how rclone runs, for every drive; returns why it could not, or null.</summary>
    Task<string?> SaveRcloneAsync(Func<DriveSettings, DriveSettings> change);

    /// <summary>Saves what is the app's own (theme, updates); returns why it could not, or null.</summary>
    string? SaveGeneral(Func<DriveSettings, DriveSettings> change);

    /// <summary>Whether the app starts when the user signs in to Windows; returns why it could not be saved, or null.</summary>
    string? SetSignInStart(bool start);

    /// <summary>Asks rclone again, however lately it answered: the drives then say what remotes it has, or why it can't be used.</summary>
    Task CheckRcloneAsync();

    /// <summary>Downloads rclone from rclone.org; returns why it could not, or null.</summary>
    Task<string?> DownloadRcloneAsync(IProgress<string> progress);

    /// <summary>Asks the user whether to go on.</summary>
    bool Ask(string title, string question);

    /// <summary>Tells the user why something did not work.</summary>
    /// <param name="title">Which drive it is about, when it is about one.</param>
    void Tell(string problem, string title = "OpenCfDrive");

    /// <summary>Opens the app's window, on a drive and a page when given; else where it was.</summary>
    void ShowWindow(IDrive? drive = null, WindowPage? page = null);

    /// <summary>Opens a web page, or a file or folder, as Explorer would.</summary>
    void Open(string target);
}

/// <summary>A page of the app's window that others lead to.</summary>
internal enum WindowPage
{
    Status,
    Settings,
}
