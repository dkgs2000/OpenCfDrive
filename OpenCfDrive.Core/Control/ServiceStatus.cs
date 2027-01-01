namespace OpenCfDrive.Core.Control;

/// <summary>The running service's own account of itself, as the app shows it.</summary>
public sealed record ServiceStatus(
    int ProcessId,
    DateTimeOffset StartedAt,
    string Version,
    string SyncRoot,
    string Remote,
    string RcUrl,
    ServiceState State,
    string Detail,
    bool Registered,
    bool Connected,
    int ItemsTracked,
    long BytesDownloaded,
    string LogPath,
    IReadOnlyList<ActivityEntry> RecentActivity,
    RcloneStatus? Rclone = null,
    // How many sync problems nothing here gets over by itself the service has
    // had since it started, and the latest of them: the app notifies the user
    // of each new one. Those that are tried again are in NotSynced.
    int ProblemsReported = 0,
    IReadOnlyList<ActivityEntry>? RecentProblems = null,
    // What the drive is doing now, and the number of the change it was last
    // told (see ServicePulse).
    SyncActivity? Activity = null,
    long Revision = 0,
    // How many folders the background sync keeps current (those opened on
    // this PC before), and how many of them it lists within the next minute:
    // one whose listing does not change is listed less and less often.
    int FoldersKeptCurrent = 0,
    int FoldersDueSoon = 0,
    // The files and folders that could not be synced (those Activity.NotSynced
    // counts), newest first, and why: no more than NotSyncedItem.Most.
    IReadOnlyList<NotSyncedItem>? NotSynced = null,
    // The conflict copies still to be settled (those Activity.Conflicts
    // counts): no more than ConflictItem.Most.
    IReadOnlyList<ConflictItem>? Conflicts = null)
{
    /// <summary>
    /// This status with what <paramref name="pulse"/> says, if the pulse is
    /// from the same service and no older: the app keeps whichever is newer.
    /// The problems are not taken from it; the app reads those with the
    /// full status.
    /// </summary>
    public ServiceStatus With(ServicePulse? pulse) =>
        pulse is not null && pulse.ProcessId == ProcessId && pulse.Revision >= Revision
            ? this with { State = pulse.State, Detail = pulse.Detail, Activity = pulse.Activity, Revision = pulse.Revision }
            : this;
}

/// <summary>
/// What the drive is doing at one moment, which the notification area icon
/// shows.
/// </summary>
/// <param name="Sending">Local changes (uploads, renames, deletes, new folders) the current sync run is sending.</param>
/// <param name="Downloading">Files being downloaded.</param>
/// <param name="Waiting">Local changes kept while the server cannot be reached.</param>
/// <param name="Failing">Files whose last sync failed, and that have not synced since (Explorer marks them).</param>
/// <param name="NotReceived">
/// What could not be brought here from the server, and is tried again: a
/// folder that could not be listed, a change that could not be put in place, a
/// download. Nothing made here is unsent for it.
/// </param>
/// <param name="Conflicts">Conflict copies neither renamed nor deleted yet (Explorer marks them too).</param>
/// <param name="HeldOpen">Changed files that wait for another program to close them.</param>
/// <param name="Looking">
/// It has just started: what was changed while it was stopped, or not sent
/// before, is still looked for, so the numbers don't have it yet.
/// </param>
/// <param name="Looked">How far it is with that, in percent; 0 when it is not <paramref name="Looking"/>.</param>
/// <param name="Unsent">
/// Deletes or renames made here wait to be sent; the numbers don't have those
/// made since the current run began.
/// </param>
/// <param name="Checked">How far a "sync now" is with its look at the server, in percent; null when none is under way.</param>
public sealed record SyncActivity(
    int Sending = 0, int Downloading = 0, int Waiting = 0, int Failing = 0, int Conflicts = 0, int HeldOpen = 0, bool Looking = false,
    bool Unsent = false, int NotReceived = 0, int Looked = 0, int? Checked = null)
{
    public static SyncActivity None { get; } = new();

    /// <summary>Sending or downloading.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Busy => Sending > 0 || Downloading > 0;

    /// <summary>Everything that is not synced as it should be: those the app lists as not synced.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int NotSynced => Failing + NotReceived;

    /// <summary>
    /// Not up yet: it is <see cref="Looking"/>. Not when that waits for the
    /// user: that is something not synced, and it is not <see cref="Looked"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Starting => Looking && (NotSynced == 0 || Looked > 0);

    /// <summary>One sentence on it, or "" when there is nothing to say.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Sending > 0)
        {
            parts.Add($"sending {Count(Sending, "change")}");
        }

        if (Downloading > 0)
        {
            parts.Add($"downloading {Count(Downloading, "file")}");
        }

        var sentences = new List<string>();
        if (Starting)
        {
            sentences.Add("Looking for changes made while it was stopped.");
        }

        if (parts.Count > 0)
        {
            var doing = string.Join(" and ", parts);
            sentences.Add(char.ToUpperInvariant(doing[0]) + doing[1..] + ".");
        }

        if (Waiting > 0)
        {
            sentences.Add($"{Count(Waiting, "change")} {(Waiting == 1 ? "waits" : "wait")} for the server.");
        }

        if (NotSynced > 0)
        {
            sentences.Add($"{Count(NotSynced, "file")} could not be synced.");
        }

        if (Conflicts > 0)
        {
            sentences.Add($"{Count(Conflicts, "conflict")} to settle.");
        }

        return string.Join(" ", sentences);
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count:N0} {noun}s";
}

/// <summary>
/// A file or folder whose last sync failed, and that has not synced since:
/// the app lists it with what went wrong, and Explorer marks one that could
/// not be sent.
/// </summary>
/// <param name="Path">In the drive, with forward slashes; "" for the drive as a whole.</param>
/// <param name="Problem">What went wrong, in a sentence or two: "Upload failed. The server answered 507 Insufficient Storage."</param>
/// <param name="Time">When it failed.</param>
/// <param name="RetryAt">When it is tried again by itself; null when it is not.</param>
public sealed record NotSyncedItem(string Path, string Problem, DateTimeOffset Time, DateTimeOffset? RetryAt = null)
{
    /// <summary>How many the service lists; the count says how many there are.</summary>
    public const int Most = 100;
}

/// <summary>
/// A file or folder that changed here and on the server: both versions were
/// kept, this one under a conflict copy's name. It is one until the user
/// settles it, by renaming or deleting it; Explorer marks it, and the app
/// lists it as a problem.
/// </summary>
/// <param name="Path">The conflict copy, in the drive, with forward slashes.</param>
public sealed record ConflictItem(string Path)
{
    /// <summary>How many the service lists; the count says how many there are.</summary>
    public const int Most = 100;
}

/// <summary>
/// What the service sends an app that watches it, at once and whenever it
/// changes: the little the notification area icon shows. Numbered, so the
/// app keeps whichever of a pulse and a full status is newer.
/// </summary>
public sealed record ServicePulse(
    int ProcessId,
    long Revision,
    ServiceState State,
    string Detail,
    SyncActivity Activity,
    int ProblemsReported);

/// <summary>The rclone the service talks to.</summary>
/// <param name="Managed">The service runs it itself; otherwise the user runs it at <paramref name="Url"/>.</param>
/// <param name="Program">The rclone program it runs, and <paramref name="Source"/> says how it was found.</param>
/// <param name="State">Running, Starting, Restarting, NotFound or Failed; for one the user runs, External.</param>
public sealed record RcloneStatus(
    bool Managed,
    string Url,
    string? Program,
    string? Source,
    string? Version,
    int? ProcessId,
    string State,
    string Detail,
    string? LogPath);

public enum ServiceState
{
    /// <summary>Registering and connecting the drive.</summary>
    Starting,

    /// <summary>The drive is registered and connected.</summary>
    Syncing,

    /// <summary>The server cannot be reached: folders show what is on this PC, and changes wait.</summary>
    Offline,

    /// <summary>The Cloud Files API is missing; nothing syncs.</summary>
    Unavailable,

    /// <summary>Startup failed; Detail says why.</summary>
    Failed,
}

/// <summary>One line of what the service did recently.</summary>
public sealed record ActivityEntry(DateTimeOffset Time, string Level, string Message);
