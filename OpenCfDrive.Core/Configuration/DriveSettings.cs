using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.Configuration;

/// <summary>
/// What the user chose in the OpenCfDrive app, kept in
/// %LOCALAPPDATA%\OpenCfDrive\settings.json. A null value was never set and
/// falls back to its default. The service reads this at startup; environment
/// variables still win over it (scripts and tests rely on that).
/// </summary>
public sealed record DriveSettings
{
    /// <summary>The drive folder.</summary>
    public string? SyncRoot { get; init; }

    /// <summary>
    /// The drive's name in Explorer; null is the default (see
    /// <see cref="CloudFiles.SyncRootRegistrar.DisplayName"/>).
    /// </summary>
    public string? DriveName { get; init; }

    /// <summary>The rclone remote spec, e.g. "myremote:" or "myremote:backup".</summary>
    public string? Remote { get; init; }

    /// <summary>
    /// Whether OpenCfDrive runs rclone's remote control itself (the default),
    /// or uses one the user runs at <see cref="RcUrl"/>.
    /// </summary>
    public bool? ManageRclone { get; init; }

    /// <summary>The rclone program OpenCfDrive runs; null finds one (see RcloneLocator).</summary>
    public string? RclonePath { get; init; }

    /// <summary>The rclone config file it runs with; null is rclone's own default.</summary>
    public string? RcloneConfig { get; init; }

    /// <summary>The base URL of an rclone remote control the user runs (rclone rcd).</summary>
    public string? RcUrl { get; init; }

    /// <summary>The login that remote control was started with (--rc-user).</summary>
    public string? RcUser { get; init; }

    /// <summary>Its password (--rc-pass), encrypted for this Windows user (see <see cref="UserSecret"/>).</summary>
    public string? RcPasswordProtected { get; init; }

    /// <summary>Whether the app starts when the user signs in to Windows.</summary>
    public bool? StartAtSignIn { get; init; }

    /// <summary>Whether the app checks for new versions on its own (the default) and downloads them.</summary>
    public bool? CheckForUpdates { get; init; }

    /// <summary>The app's colours: as Windows' app mode (the default), or always light or dark.</summary>
    public AppTheme? Theme { get; init; }

    /// <summary>The drives after the first, which is the one above; null when there are none (see <see cref="Drives"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SavedDrive>? MoreDrives { get; init; }

    /// <summary>
    /// Every drive; all other settings count for all of them. The first is kept
    /// where the only one was before there could be more, so a file from then
    /// is read as it is.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<SavedDrive> Drives
    {
        get => [new SavedDrive(SyncRoot, DriveName, Remote), .. (MoreDrives ?? []).Where(drive => drive is not null)];
        init
        {
            (SyncRoot, DriveName, Remote) = value.Count > 0 ? value[0] : new SavedDrive(null, null, null);
            MoreDrives = value.Count > 1 ? value.Skip(1).ToList() : null;
        }
    }
}

/// <summary>What the settings hold of one drive; null values as in <see cref="DriveSettings"/>.</summary>
public sealed record SavedDrive(string? SyncRoot, string? DriveName, string? Remote);

/// <summary>How the app's windows are drawn; kept in the settings file by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AppTheme>))]
public enum AppTheme
{
    /// <summary>Light or dark as Windows' app mode is, and again when it changes.</summary>
    System,
    Light,
    Dark,
}

public enum SettingSource
{
    Default,
    SettingsFile,
    Environment,
}

/// <summary>A setting's value in effect, and where it came from.</summary>
public sealed record EffectiveSetting(string Value, SettingSource Source, string EnvironmentVariable);

/// <summary>The settings the service runs with.</summary>
/// <param name="ManageRclone">OpenCfDrive runs rclone itself; otherwise it uses the one at <paramref name="RcUrl"/>.</param>
/// <param name="RclonePath">The rclone program chosen (environment or settings), or null to find one.</param>
/// <param name="RcloneConfig">The rclone config file chosen, or null for rclone's default.</param>
/// <param name="RcUser">The login for the remote control at <paramref name="RcUrl"/>, or null for none.</param>
/// <param name="RcPassword">Its password, in plain text: never logged or shown.</param>
/// <param name="DriveName">The drive's name in Explorer the user chose, or null for the default.</param>
public sealed record EffectiveSettings(
    EffectiveSetting SyncRoot,
    EffectiveSetting Remote,
    EffectiveSetting RcUrl,
    bool ManageRclone = true,
    string? RclonePath = null,
    string? RcloneConfig = null,
    string? RcUser = null,
    string? RcPassword = null,
    string? DriveName = null)
{
    /// <summary>A remote was chosen; without one the service has nothing to sync.</summary>
    public bool HasRemote => Remote.Source != SettingSource.Default;

    /// <summary>The remote control at <see cref="RcUrl"/>, with its login.</summary>
    public Services.RcloneEndpoint RcEndpoint => new(RcUrl.Value, RcUser, RcUser is null ? null : RcPassword ?? "");

    /// <summary>The name Explorer shows for the drive: the one chosen, or the default.</summary>
    public string DisplayName => CloudFiles.SyncRootRegistrar.DisplayName(SyncRoot.Value, DriveName);

    /// <summary>Never the password.</summary>
    public override string ToString() =>
        $"{nameof(EffectiveSettings)} {{ SyncRoot = {SyncRoot}, DriveName = {DriveName}, Remote = {Remote}, RcUrl = {RcUrl}, " +
        $"ManageRclone = {ManageRclone}, RclonePath = {RclonePath}, RcloneConfig = {RcloneConfig}, RcUser = {RcUser} }}";
}

public static class DriveSettingsFile
{
    // None of these is RCLONE_...: rclone itself reads every RCLONE_<NAME>
    // variable as its --<name> flag, and the rclone the service runs inherits them.
    public const string SyncRootVariable = "OPENCFDRIVE_ROOT";
    public const string RemoteVariable = "OPENCFDRIVE_REMOTE";
    public const string RcUrlVariable = "OPENCFDRIVE_RC_URL";

    /// <summary>The login for the remote control at <see cref="RcUrlVariable"/> (scripts, tests).</summary>
    public const string RcUserVariable = "OPENCFDRIVE_RC_USER";
    public const string RcPasswordVariable = "OPENCFDRIVE_RC_PASS";

    /// <summary>Points the service and the app at another settings file (tests, side-by-side runs).</summary>
    public const string PathVariable = "OPENCFDRIVE_SETTINGS";

    /// <summary>The rclone program to run, ahead of the settings file.</summary>
    public const string RclonePathVariable = "OPENCFDRIVE_RCLONE";

    /// <summary>Used when no remote is configured (the name the tests give their remote).</summary>
    public const string DefaultRemote = "e2e:";

    public const string DefaultRcUrl = "http://127.0.0.1:5572";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>%LOCALAPPDATA%\OpenCfDrive\settings.json, unless OPENCFDRIVE_SETTINGS says otherwise.</summary>
    public static string Path
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable(PathVariable);
            return string.IsNullOrWhiteSpace(overridden)
                ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(SyncStatePaths.StateRoot)!, "settings.json")
                : overridden;
        }
    }

    /// <summary>The saved settings; empty when there is no file yet.</summary>
    /// <exception cref="InvalidDataException">The file is not valid settings JSON. The message is for the user.</exception>
    public static DriveSettings Load(string? path = null)
    {
        path ??= Path;
        if (!File.Exists(path))
        {
            return new DriveSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<DriveSettings>(File.ReadAllText(path), Json) ?? new DriveSettings();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"'{path}' is not a valid settings file. Correct it and choose Start syncing, or delete it and choose the same remote " +
                $"and drive folder again in Settings: the drive then goes on where it was. ({ex.Message})", ex);
        }
    }

    /// <summary>Writes the settings in one step, so the service never reads half a file.</summary>
    public static void Save(DriveSettings settings, string? path = null)
    {
        path ??= Path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Every drive, with the settings it runs with. A folder or remote in the
    /// environment (scripts, tests) means one drive: the first, with those.
    /// </summary>
    public static IReadOnlyList<EffectiveSettings> ResolveDrives(DriveSettings saved, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var one = Blank(environment(SyncRootVariable)) is not null || Blank(environment(RemoteVariable)) is not null;
        return saved.Drives
            .Take(one ? 1 : int.MaxValue)
            .Select(drive => Resolve(saved with { Drives = [drive] }, environment))
            .ToList();
    }

    /// <summary>The drive on this folder, or, when none is named, the only one there is.</summary>
    /// <exception cref="InvalidDataException">There is no such drive, or there are several and none was named. The message is for the user.</exception>
    public static EffectiveSettings FindDrive(IReadOnlyList<EffectiveSettings> drives, string? folder)
    {
        var found = folder is null
            ? drives.Count == 1 ? drives[0] : null
            : drives.FirstOrDefault(drive => !string.IsNullOrWhiteSpace(folder) && SyncStatePaths.NameOf(drive.SyncRoot.Value) == SyncStatePaths.NameOf(folder));
        return found ?? throw new InvalidDataException(
            (folder is null ? $"There are {drives.Count} drives. Say which one with --drive <folder>: " : $"'{folder}' is not the folder of a drive in the settings. They have: ") +
            string.Join(", ", drives.Select(drive => $"'{drive.SyncRoot.Value}'")) + ".");
    }

    /// <summary>Each setting from the environment, else the settings file, else its default; of the drives, the first.</summary>
    public static EffectiveSettings Resolve(DriveSettings saved, Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;

        EffectiveSetting Pick(string variable, string? fromFile, string fallback)
        {
            var fromEnvironment = environment(variable);
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return new EffectiveSetting(fromEnvironment.Trim(), SettingSource.Environment, variable);
            }

            return string.IsNullOrWhiteSpace(fromFile)
                ? new EffectiveSetting(fallback, SettingSource.Default, variable)
                : new EffectiveSetting(fromFile.Trim(), SettingSource.SettingsFile, variable);
        }

        var remote = Pick(RemoteVariable, saved.Remote, DefaultRemote);
        var rcUrl = Pick(RcUrlVariable, saved.RcUrl, DefaultRcUrl);
        var rclonePath = environment(RclonePathVariable);

        // A login set in the environment comes whole from there: never one
        // part from the environment and the other from the file.
        var (rcUser, rcPassword) = Blank(environment(RcUserVariable)) is { } envUser
            ? (envUser, environment(RcPasswordVariable))
            : (Blank(saved.RcUser), UserSecret.Unprotect(saved.RcPasswordProtected));
        return new EffectiveSettings(
            Pick(SyncRootVariable, saved.SyncRoot, SyncStatePaths.DefaultSyncRoot),
            remote with { Value = SyncStatePaths.NormalizeRemote(remote.Value) },
            rcUrl,
            // A remote control address in the environment (scripts, tests)
            // means that rclone, not one of OpenCfDrive's own.
            ManageRclone: rcUrl.Source != SettingSource.Environment && saved.ManageRclone != false,
            RclonePath: string.IsNullOrWhiteSpace(rclonePath) ? Blank(saved.RclonePath) : rclonePath.Trim(),
            RcloneConfig: Blank(saved.RcloneConfig),
            RcUser: rcUser,
            RcPassword: rcUser is null ? null : rcPassword,
            DriveName: Blank(saved.DriveName));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// The drives right now; a broken file counts as empty. Only for
    /// unregistering, which then does the default folder.
    /// </summary>
    public static IReadOnlyList<EffectiveSettings> CurrentDrives()
    {
        try
        {
            return ResolveDrives(Load());
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ResolveDrives(new DriveSettings());
        }
    }
}
