using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.App;

internal enum Health
{
    Idle,
    Busy,
    Good,
    Problem,
}

/// <summary>Everything the app shows of a drive, read at one moment.</summary>
internal sealed record DriveSnapshot(
    DriveEntry Entry,
    bool Running,
    ServiceStatus? Status,
    RcloneProbeResult? Rclone,
    RemoteInfo? RemoteInfo)
{
    public string? SettingsProblem => Entry.SettingsProblem;

    public EffectiveSettings Settings => Entry.Settings;

    /// <summary>No remote is chosen yet. (Settings that can't be read say nothing about that.)</summary>
    public bool NotSetUp => SettingsProblem is null && !Settings.HasRemote;

    /// <summary>
    /// The folder that is the drive now, or null: no remote is chosen, and no
    /// drive runs, or it is another drive's. One may still run after its
    /// settings were lost.
    /// </summary>
    public string? DriveFolder =>
        Entry.FolderTaken ? null : Settings.HasRemote || (Running && Status is not { State: ServiceState.Failed }) ? Settings.SyncRoot.Value : null;

    /// <summary>
    /// What stays unsent when the folder stops being a drive now, in a
    /// sentence or two for the user; "" when everything is on the server.
    /// </summary>
    public string UnsentChanges
    {
        get
        {
            const string WhatHappens = "Files edited or added there stay in the folder; deletes and renames not sent yet are dropped.";
            if (Status is not { State: ServiceState.Syncing or ServiceState.Offline, Activity: { Looking: false } activity })
            {
                var why = !Running ? "The drive is stopped"
                    : Status is null ? "The sync service does not answer"
                    : Status is { State: ServiceState.Starting or ServiceState.Syncing or ServiceState.Offline, Activity: { Looking: true } }
                        ? "The drive has just started and is still looked through"
                    : "The drive is not syncing";
                return $"{why}, so OpenCfDrive can't tell whether changes made there are still to be sent. {WhatHappens}";
            }

            return (activity.Sending + activity.Waiting + activity.Failing + activity.HeldOpen) switch
            {
                0 when activity.Unsent => $"What was just deleted or renamed there is not synced yet. {WhatHappens}",
                0 => "",
                1 => $"1 change there is not synced yet. {WhatHappens}",
                var changes => $"{changes:N0} changes there are not synced yet. {WhatHappens}",
            };
        }
    }

    /// <summary>The service's log file: where the running service writes, or where it would.</summary>
    public string LogPath => Status?.LogPath is { Length: > 0 } log ? log : SyncStatePaths.LogPath(Settings.SyncRoot.Value);

    /// <summary>The log of the rclone the service runs, in the same way.</summary>
    public string RcloneLogPath => Status?.Rclone?.LogPath is { Length: > 0 } log ? log : SyncStatePaths.RcloneLogPath(Settings.SyncRoot.Value);

    /// <summary>The remote the service syncs with, or would once started.</summary>
    public string Remote => Status?.Remote ?? Settings.Remote.Value;

    /// <summary>One word for the tray and the window's header, and a sentence on it.</summary>
    public (Health Health, string Headline, string Detail) Summary
    {
        get
        {
            if (SettingsProblem is not null)
            {
                return (Health.Problem, "Settings problem", SettingsProblem);
            }

            if (Entry.Overlap is not null)
            {
                return (Health.Problem, "Settings problem", Entry.Overlap);
            }

            if (!Running)
            {
                if (!Settings.HasRemote)
                {
                    return (Health.Idle, "Not set up", "Choose your rclone remote in Settings to start.");
                }

                return Settings.ManageRclone && Rclone is { Answers: false }
                    ? (Health.Problem, "rclone not found", $"{Rclone.Problem} Choose rclone.exe or download it on the General page.")
                    : (Health.Idle, "Stopped", "The sync service is not running.");
            }

            if (Status is null)
            {
                return (Health.Busy, "Running", "The sync service runs, but has not reported its status.");
            }

            // The rclone the service runs itself reports through the service.
            var ownRclone = Status.Rclone is { Managed: true } own ? own : null;
            var (health, headline, detail) = Status.State switch
            {
                ServiceState.Starting => (Health.Busy, "Starting", Status.Detail),
                // Before "Offline", which only comes of it: the server is asked through rclone.
                _ when ownRclone?.State == nameof(RcloneDaemonState.NotStarting) => (Health.Problem, "rclone can't be started", ownRclone.Detail),
                ServiceState.Offline => (Health.Busy, "Offline", $"{Status.Detail} {Status.Activity?.Describe()}".TrimEnd()),
                ServiceState.Unavailable => (Health.Problem, "Cloud Files unavailable", Status.Detail),
                ServiceState.Failed when ownRclone?.State == "NotFound" => (Health.Problem, "rclone not found", Status.Detail),
                ServiceState.Failed => (Health.Problem, "Problem", Status.Detail),
                _ when ownRclone is { State: not "Running" } => (Health.Problem, "rclone stopped", ownRclone.Detail),
                _ when ownRclone is null && Rclone is { Usable: false } => (Health.Problem, "rclone unreachable", Rclone.Problem ?? ""),
                _ => Connected(Status),
            };

            return RunsWithOtherSettings
                ? (health, headline, $"{detail} Restart it to use the saved settings.")
                : (health, headline, detail);
        }
    }

    /// <summary>How far the start is, in percent; null for a drive that is not starting.</summary>
    public int? Started => Indicator != DriveIndicator.Syncing ? null : Status switch
    {
        { State: ServiceState.Starting } => 0,
        { Activity: { Starting: true } activity } => activity.Looked,
        _ => null,
    };

    /// <summary>
    /// How far a "Sync now" is with its look at the server, in percent; null
    /// when none is under way, or the service does not say. Offline there is
    /// nothing to look at: the service only tries the server again.
    /// </summary>
    public int? Checked => Status is { State: ServiceState.Syncing, Activity: { } activity } ? activity.Checked : null;

    /// <summary>
    /// Nothing syncs, and that stays so until the user does something: only
    /// then is the drive's state worth a notification. A server that can't be
    /// reached answers again some time, and an rclone that stopped is started
    /// again, or is the user's own: the icon shows those. One that can't be
    /// started, as its program is gone, waits for the user.
    /// </summary>
    public bool NeedsTheUser => Summary.Health == Health.Problem &&
                                (SettingsProblem is not null || Entry.Overlap is not null || !Running ||
                                 Status is { State: ServiceState.Unavailable or ServiceState.Failed } or
                                     { Rclone: { Managed: true, State: nameof(RcloneDaemonState.NotStarting) } });

    /// <summary>It has no rclone that can be started: with a new one it is to be started again.</summary>
    public bool LacksRclone => Running && Status?.Rclone is { Managed: true, State: "NotFound" or nameof(RcloneDaemonState.NotStarting) };

    /// <summary>What the notification area icon shows.</summary>
    public DriveIndicator Indicator =>
        DriveIndicators.Of(Summary.Health == Health.Problem, Running, Settings.HasRemote, Status);

    /// <summary>
    /// "Sync now" has a drive to ask: the service runs and connected it.
    /// Offline too, where asking has it try the server again at once. Not
    /// while it starts (it looks at the server as soon as it has), nor when
    /// it could not start the drive.
    /// </summary>
    public bool CanSyncNow => Running && Status is { State: ServiceState.Syncing or ServiceState.Offline } && Started is null;

    /// <summary>A connected drive: syncing, up to date, or with files that could not be synced or are in conflict.</summary>
    private static (Health Health, string Headline, string Detail) Connected(ServiceStatus status)
    {
        if (status.Activity is not { } activity)
        {
            return (Health.Good, "Running", status.Detail); // a service from before activity was reported
        }

        if (activity.Starting)
        {
            return (Health.Busy, $"Starting ({activity.Looked}%)", $"{activity.Describe()} Until then the drive shows what is on this PC.");
        }

        if (activity.Busy)
        {
            return (Health.Good, "Syncing", activity.Describe());
        }

        var problems = new List<string>();
        if (activity.NotSynced > 0)
        {
            problems.Add(activity.NotSynced == 1 ? "1 file not synced" : $"{activity.NotSynced:N0} files not synced");
        }

        if (activity.Conflicts > 0)
        {
            problems.Add(activity.Conflicts == 1 ? "1 conflict" : $"{activity.Conflicts:N0} conflicts");
        }

        if (problems.Count == 0)
        {
            return (Health.Good, "Up to date", status.Detail);
        }

        // The Status page lists them (a service from before that does not say which).
        var what = status.Conflicts is { Count: > 0 } ? "what to do" : "what went wrong";
        var listed = status.NotSynced is { Count: > 0 } || status.Conflicts is { Count: > 0 }
            ? activity.NotSynced + activity.Conflicts == 1 ? $" See below {what}." : $" See below which, and {what}."
            : "";
        return (Health.Busy, string.Join(", ", problems), activity.Describe() + listed);
    }

    /// <summary>The service started before the settings in effect now were saved.</summary>
    public bool RunsWithOtherSettings =>
        Status is not null &&
        (!string.Equals(Status.SyncRoot, Settings.SyncRoot.Value, StringComparison.OrdinalIgnoreCase) ||
         !string.Equals(Status.Remote, Settings.Remote.Value, StringComparison.Ordinal) ||
         (Status.Rclone is { } rclone && rclone.Managed != Settings.ManageRclone) ||
         (!Settings.ManageRclone && !string.Equals(Status.RcUrl, Settings.RcUrl.Value, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Reads one drive's service's status and rclone's, whenever asked, and takes
/// in what a watched service says between those reads.
/// </summary>
internal sealed class DriveMonitor(DriveEntry entry, RcloneChecks checks)
{
    private ServicePulse? _pulse;
    private bool _refreshing;
    private (TimeSpan Rclone, TimeSpan Remote)? _again;
    private bool _describing;
    private DateTime _remoteDescribedAt;

    /// <summary>What the settings say of the drive; <see cref="Latest"/> has it from the next read on.</summary>
    public DriveEntry Entry { get; set; } = entry;

    public DriveSnapshot? Latest { get; private set; }

    /// <summary>Raised on the thread that refreshed (the UI thread).</summary>
    public event Action<DriveSnapshot>? Updated;

    /// <summary>
    /// Raised by <see cref="Apply"/> when a pulse changed <see cref="Latest"/>:
    /// only its state and activity, so it may come often.
    /// </summary>
    public event Action<DriveSnapshot>? Pulsed;

    /// <summary>
    /// What the watched service said since the last read: kept in
    /// <see cref="Latest"/> unless a newer read already has it.
    /// </summary>
    public void Apply(ServicePulse pulse)
    {
        _pulse = pulse;
        if (Latest is { Status: { } status } latest && status.With(pulse) is var merged && !ReferenceEquals(merged, status))
        {
            Latest = latest with { Status = merged };
            Pulsed?.Invoke(Latest);
        }
    }

    /// <param name="rcloneMaxAge">How old rclone's last answer may be before it is asked again.</param>
    /// <param name="remoteMaxAge">How old the remote's description (and space) may be.</param>
    public async Task RefreshAsync(TimeSpan rcloneMaxAge, TimeSpan remoteMaxAge)
    {
        if (_refreshing)
        {
            // Asked again meanwhile: once more when this one is done.
            _again = (rcloneMaxAge, remoteMaxAge);
            return;
        }

        _refreshing = true;
        try
        {
            var entry = Entry;
            var settings = entry.Settings;
            var running = !entry.FolderTaken && ServiceControl.IsRunning(settings.SyncRoot.Value);
            var status = running
                ? (await ServiceControl.GetStatusAsync(settings.SyncRoot.Value, TimeSpan.FromSeconds(2)))?.With(_pulse)
                : null;

            var access = RcloneAccess.From(settings);
            var rclone = await checks.GetAsync(access, rcloneMaxAge);
            var snapshot = new DriveSnapshot(entry, running, status, rclone, null);
            var described = Latest?.RemoteInfo;
            var known = (settings.HasRemote || running) && rclone.Usable;
            Latest = snapshot with { RemoteInfo = known && described?.Remote == snapshot.Remote ? described : null };
            Updated?.Invoke(Latest);

            if (known && (Latest.RemoteInfo is null || DateTime.UtcNow - _remoteDescribedAt >= remoteMaxAge))
            {
                _ = DescribeRemoteAsync(access, snapshot.Remote);
            }
        }
        finally
        {
            _refreshing = false;
        }

        if (_again is { } again)
        {
            _again = null;
            await RefreshAsync(again.Rclone, again.Remote);
        }
    }

    /// <summary>Asks rclone about the remote off to the side: the server may take a while to say its space.</summary>
    private async Task DescribeRemoteAsync(RcloneAccess access, string remote)
    {
        if (_describing)
        {
            return;
        }

        _describing = true;
        try
        {
            var info = await RcloneProbe.DescribeAsync(access, remote);
            _remoteDescribedAt = DateTime.UtcNow;
            if (Latest is { } latest && latest.Remote == remote)
            {
                Latest = latest with { RemoteInfo = info };
                Updated?.Invoke(Latest);
            }
        }
        finally
        {
            _describing = false;
        }
    }
}
