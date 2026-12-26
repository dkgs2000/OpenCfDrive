using System.Text.RegularExpressions;
using OpenCfDrive.Core.Control;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// When a file or folder whose upload failed is sent again, as Nextcloud's
/// desktop client does it (owncloudpropagator.cpp, createBlacklistEntry):
/// after 25 s, and five times as long each time it fails again (2 min, 10 min,
/// about 1 h and 5 h), up to a day. What the server refuses (403) at most an
/// hour later, since it is often a firewall; what it will not take (413, 415)
/// a day later. A change of the file is sent at once, as any change is. A file
/// that another program holds open is asked of the disk at every run
/// (Nextcloud's LockWatcher asks every 20 s).
///
/// In memory only: the service looks for everything not sent when it starts.
/// </summary>
public sealed partial class UploadRetries(TimeProvider? time = null)
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan Longest = TimeSpan.FromDays(1);
    public static readonly TimeSpan LongestForbidden = TimeSpan.FromHours(1);

    /// <summary>One that waits this long has failed three times in a row: not just for a moment.</summary>
    private static readonly TimeSpan Lasting = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Retry> _retries = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="At">When it is sent again.</param>
    /// <param name="Reason">Why it failed, in one line.</param>
    /// <param name="InUse">Another program holds it open: due at every run, once it opens.</param>
    /// <param name="GivenUp">The user was told that this reason keeps it from being sent.</param>
    public sealed record Retry(string LocalPath, TimeSpan Wait, DateTimeOffset At, string Reason, bool InUse, bool GivenUp = false);

    /// <summary>
    /// Its upload failed. New when it did not fail before, or for another
    /// reason. As good as given up when its next try is a day away (what the
    /// server will not take), or when it goes on failing a day after
    /// <paramref name="changed"/>. The user is notified then, once for each reason.
    /// </summary>
    /// <param name="changed">
    /// When the file was last changed here, if known: how long it waits, also
    /// where the PC is off every night, or it is asked again every hour (403).
    /// </param>
    public (Retry Retry, bool New, bool GivenUp) Failed(string localPath, string message, DateTimeOffset? changed = null)
    {
        var reason = ProblemText.Reason(message);
        lock (_gate)
        {
            var before = _retries.GetValueOrDefault(localPath);
            var wait = before is { InUse: false } ? before.Wait * 5 : First;
            if (TooMuch().IsMatch(message))
            {
                wait = Longest;
            }
            else if (Forbidden().IsMatch(message) && wait > LongestForbidden)
            {
                wait = LongestForbidden;
            }

            wait = wait < First ? First : wait > Longest ? Longest : wait;
            var isNew = before is null || before.InUse || before.Reason != reason;
            var told = !isNew && before!.GivenUp;
            var now = _time.GetUtcNow();
            var givenUp = told || wait == Longest || (wait >= Lasting && now - changed >= Longest);
            var retry = new Retry(localPath, wait, now + wait, reason, InUse: false, givenUp);
            _retries[localPath] = retry;
            return (retry, isNew, retry.GivenUp && !told);
        }
    }

    /// <summary>Another program holds it open; true when that is new.</summary>
    public bool InUse(string localPath)
    {
        lock (_gate)
        {
            var before = _retries.GetValueOrDefault(localPath);
            _retries[localPath] = new Retry(localPath, TimeSpan.Zero, _time.GetUtcNow(), "", InUse: true);
            return before is not { InUse: true };
        }
    }

    /// <summary>How many files wait for another program to close them.</summary>
    public int HeldOpen
    {
        get
        {
            lock (_gate)
            {
                return _retries.Values.Count(r => r.InUse);
            }
        }
    }

    /// <summary>When a file whose upload failed is sent again; null when it is not to be (or it waits for a program).</summary>
    public DateTimeOffset? NextTry(string localPath)
    {
        lock (_gate)
        {
            return _retries.GetValueOrDefault(localPath) is { InUse: false } retry ? retry.At : null;
        }
    }

    /// <summary>Whether it failed, or waits for a program.</summary>
    public bool Has(string localPath)
    {
        lock (_gate)
        {
            return _retries.ContainsKey(localPath);
        }
    }

    /// <summary>It was sent, or there is nothing to send any more.</summary>
    public void Forget(string localPath)
    {
        lock (_gate)
        {
            _retries.Remove(localPath);
        }
    }

    /// <summary>The file was deleted here, or the folder it was in.</summary>
    public void ForgetUnder(string localPath)
    {
        lock (_gate)
        {
            foreach (var path in _retries.Keys.Where(p => LocalChanges.IsAtOrUnder(p, localPath)).ToList())
            {
                _retries.Remove(path);
            }
        }
    }

    /// <summary>Those to be sent again now.</summary>
    public IReadOnlyList<Retry> Due()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            return _retries.Values.Where(r => r.At <= now).ToList();
        }
    }

    /// <summary>Sync now: every one is due, and waits as after its first failure if it fails again.</summary>
    public void MakeAllDue()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var retry in _retries.Values.ToList())
            {
                _retries[retry.LocalPath] = retry with { Wait = TimeSpan.Zero, At = now };
            }
        }
    }

    // The status with its words, as servers and rclone give it: a number alone
    // could be part of a file's name or a port.
    [GeneratedRegex(@"\b413 (Payload|Request Entity|Content) Too Large|\b415 Unsupported Media Type", RegexOptions.IgnoreCase)]
    private static partial Regex TooMuch();

    /// <summary>The server does not allow it, in the words of WebDAV, S3 or SFTP and FTP: asking again will not change that.</summary>
    public static bool IsForbidden(string message) => Forbidden().IsMatch(message);

    [GeneratedRegex(@"\b403 Forbidden|\bAccessDenied\b|\bpermission denied\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();
}
