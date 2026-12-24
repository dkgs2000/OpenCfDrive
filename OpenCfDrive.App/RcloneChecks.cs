namespace OpenCfDrive.App;

/// <summary>
/// The last check of the rclone all drives use (<see cref="RcloneProbe"/>),
/// asked once for all of them: a drive that wants to know while another one's
/// check is under way gets the same answer.
/// </summary>
internal sealed class RcloneChecks
{
    /// <summary>
    /// Asking the rclone program means running it a few times, and the
    /// service reports its own rclone's state live anyway.
    /// </summary>
    private static readonly TimeSpan ProgramCheckInterval = TimeSpan.FromSeconds(30);

    private (string Key, DateTime AskedAt, Task<RcloneProbeResult> Check)? _last;

    /// <param name="maxAge">How old the last answer may be before rclone is asked again.</param>
    public Task<RcloneProbeResult> GetAsync(RcloneAccess access, TimeSpan maxAge)
    {
        if (access.Managed && maxAge < ProgramCheckInterval)
        {
            maxAge = ProgramCheckInterval;
        }

        if (_last is { } last && last.Key == access.Key && !last.Check.IsFaulted &&
            (!last.Check.IsCompleted || DateTime.UtcNow - last.AskedAt < maxAge))
        {
            return last.Check;
        }

        var check = RcloneProbe.CheckAsync(access);
        _last = (access.Key, DateTime.UtcNow, check);
        return check;
    }

    /// <summary>Something may have changed, or the user wants to see it as it is now: the next one to ask gets a new answer.</summary>
    public void Forget() => _last = null;
}
