using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Core.CloudFiles;

/// <summary>
/// What one path on the server holds, as a change expects it before or
/// after it is made: nothing, a folder, a file, one version of a file, or
/// what a test of the item found says (for an upload: this PC's content).
/// </summary>
public sealed class Expect
{
    private readonly Func<CloudItem?, CancellationToken, ValueTask<bool>> _test;

    private Expect(string text, Func<CloudItem?, CancellationToken, ValueTask<bool>> test)
    {
        Text = text;
        _test = test;
    }

    /// <summary>What it expects, for the log.</summary>
    public string Text { get; }

    public static Expect Nothing { get; } = Of("nothing", found => found is null);

    /// <summary>Whatever is there: the path is not looked up for it.</summary>
    public static Expect Anything { get; } = Of("anything", _ => true);

    public static Expect AnyFile { get; } = Of("a file", found => found is { IsDirectory: false });

    public static Expect Folder { get; } = Of("a folder", found => found is { IsDirectory: true });

    /// <summary>Nothing, or a folder: what a folder can be made over.</summary>
    public static Expect NoFile { get; } = Of("no file", found => found is not { IsDirectory: false });

    /// <summary>One version of a file, by <see cref="FileVersions.Differs"/>.</summary>
    public static Expect Version(long size, string? modifiedUtc, string? hash) =>
        Of($"the version of {size} bytes", found =>
            found is { IsDirectory: false } file &&
            !FileVersions.Differs(size, modifiedUtc, hash, file.Size, file.ModifiedTime, file.Hash));

    /// <summary>What the store says the server has: the row's version, its folder, or nothing without a row.</summary>
    public static Expect Row(FileRecord? row) =>
        row is null ? Nothing
        : row.IsDirectory ? Folder
        : Version(row.Size, row.ModifiedUtc, row.Hash);

    /// <summary>What a test of the item found says; the test may read the local file.</summary>
    public static Expect Where(string text, Func<CloudItem?, CancellationToken, ValueTask<bool>> test) => new(text, test);

    public Expect Or(Expect other) =>
        new($"{Text} or {other.Text}", async (found, cancellationToken) =>
            await _test(found, cancellationToken).ConfigureAwait(false) ||
            await other._test(found, cancellationToken).ConfigureAwait(false));

    public ValueTask<bool> MatchesAsync(CloudItem? found, CancellationToken cancellationToken = default) =>
        _test(found, cancellationToken);

    public override string ToString() => Text;

    private static Expect Of(string text, Func<CloudItem?, bool> test) =>
        new(text, (found, _) => ValueTask.FromResult(test(found)));
}

/// <summary>One path a change touches.</summary>
/// <param name="Path">Relative to the drive's remote, as the store keeps it, without a trailing '/'.</param>
/// <param name="Before">What the change may be made over: anything else there is someone else's, and is not overwritten.</param>
/// <param name="After">What the path holds once the change is made.</param>
/// <param name="ServerRefuses">
/// The server refuses the change by itself when <paramref name="Before"/>
/// does not hold (a move whose source is gone): it costs no lookup first, and
/// is looked at only after a failure.
/// </param>
public sealed record Guard(string Path, Expect Before, Expect After, bool ServerRefuses = false);

/// <summary>
/// One change to the server, with what it expects there before and leaves
/// there after (<see cref="ServerChanges"/>).
/// </summary>
/// <param name="What">The change, for the log: "'a.txt'", "'a.txt' -> 'b.txt'".</param>
/// <param name="Act">Makes the change: one request, or a few that go together.</param>
public sealed record ServerChange(string What, IReadOnlyList<Guard> Guards, Func<CancellationToken, Task> Act)
{
    /// <summary>How often it is made again at once when it was lost on its way, each time looked at first.</summary>
    public int Resends { get; init; }

    /// <summary>The server may or may not have it: the connection broke, and it said nothing.</summary>
    public Func<Exception, bool> IsLost { get; init; } = static _ => false;
}

public enum ServerChangeOutcome
{
    /// <summary>Made now (also when its answer was lost, and the server has it).</summary>
    Made,

    /// <summary>The server was already as the change leaves it: an earlier try made it, or another device made the same change.</summary>
    AlreadyMade,

    /// <summary>The server has something else at <see cref="ServerChangeResult.At"/>: nothing was changed.</summary>
    Conflict,
}

/// <param name="Seen">What each path held when it was last looked up (paths not looked up are absent).</param>
/// <param name="At">Where a conflict is: the first guard that holds neither what was expected before nor after.</param>
public sealed record ServerChangeResult(ServerChangeOutcome Outcome, IReadOnlyDictionary<string, CloudItem?> Seen, Guard? At = null)
{
    /// <summary>What the server has where the conflict is.</summary>
    public CloudItem? Found => At is null ? null : Seen.GetValueOrDefault(At.Path);
}

/// <summary>
/// Makes changes to the server so that nothing on it is lost, by one rule
/// for every kind of change: look, then act, then look again if the answer
/// is in doubt.
/// <list type="bullet">
/// <item>Before acting, each path is looked up (one request each, unless the
/// server refuses the change by itself). If each holds what the change
/// expects before, it is made.</item>
/// <item>Otherwise every path is looked at, and each must hold what the
/// change expects before, or what it leaves there: a path that holds the
/// change's own result is no obstacle. Then the change is made already
/// (every path as after), or partly (an earlier try, a folder rclone moved
/// file by file and was stopped), and it is finished. A path that holds
/// neither is someone else's: a conflict, which the caller resolves; so is a
/// path the server checks itself that does not hold what is expected before
/// (a move whose source is gone cannot be made).</item>
/// <item>A change lost on its way is looked at again and made again.</item>
/// <item>A change that failed is looked at again, by the same rule: done
/// after all (the answer was lost), a conflict, or else the failure stands,
/// and the step is tried again later.</item>
/// </list>
/// rclone has no conditional request (an If-Match, as Nextcloud's client
/// sends), so between the look and the act another device can still write:
/// that window is one request long.
/// </summary>
/// <param name="lookUp">The server's item at a path (<c>operations/stat</c>), or null if there is none.</param>
/// <param name="isUnreachable">The server could not be reached: nothing to look at, and the run stops.</param>
public sealed class ServerChanges(
    Func<string, CancellationToken, Task<CloudItem?>> lookUp,
    Func<Exception, bool> isUnreachable,
    Action<string>? log = null)
{
    public async Task<ServerChangeResult> MakeAsync(ServerChange change, CancellationToken cancellationToken = default)
    {
        for (var resends = 0; ; resends++)
        {
            var seen = new Dictionary<string, CloudItem?>(StringComparer.Ordinal);
            if (await FirstOffAsync(change.Guards.Where(g => !g.ServerRefuses), g => g.Before, seen, cancellationToken).ConfigureAwait(false) is not null)
            {
                var (outcome, at) = await AssessAsync(change, seen, cancellationToken).ConfigureAwait(false);
                if (outcome is { } done)
                {
                    // Found made after it was lost on its way: it was made
                    // now, and only its answer was lost.
                    return new ServerChangeResult(done == ServerChangeOutcome.AlreadyMade && resends > 0 ? ServerChangeOutcome.Made : done, seen, at);
                }

                log?.Invoke($"{change.What} is partly made already (an earlier try); the rest is made now.");
            }

            try
            {
                await change.Act(cancellationToken).ConfigureAwait(false);
                return new ServerChangeResult(ServerChangeOutcome.Made, seen);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                if (resends < change.Resends && change.IsLost(ex))
                {
                    log?.Invoke($"{change.What} was lost on its way and is sent again: {ex.Message}");
                    continue;
                }

                if (isUnreachable(ex) || await AfterFailureAsync(change, cancellationToken).ConfigureAwait(false) is not { } result)
                {
                    throw;
                }

                log?.Invoke(result.Outcome == ServerChangeOutcome.Made
                    ? $"{change.What} failed ({ex.Message}), but the server has it: its answer was lost."
                    : $"{change.What} failed ({ex.Message}): the server has {Describe(result.Found)} at '{result.At!.Path}', not {result.At.Before}.");
                return result;
            }
        }
    }

    /// <summary>What a failed change did: made after all, a conflict, or null when it still is to be made (the failure stands).</summary>
    private async Task<ServerChangeResult?> AfterFailureAsync(ServerChange change, CancellationToken cancellationToken)
    {
        if (change.Guards.Count == 0)
        {
            return null;
        }

        var seen = new Dictionary<string, CloudItem?>(StringComparer.Ordinal);
        try
        {
            var (outcome, at) = await AssessAsync(change, seen, cancellationToken).ConfigureAwait(false);
            return outcome switch
            {
                ServerChangeOutcome.AlreadyMade => new ServerChangeResult(ServerChangeOutcome.Made, seen),
                ServerChangeOutcome.Conflict => new ServerChangeResult(ServerChangeOutcome.Conflict, seen, at),
                _ => null,
            };
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            log?.Invoke($"{change.What} failed, and what the server has now could not be looked up: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Where a change stands, from every path it touches (each looked up
    /// once): made already, a conflict at the guard returned, or null when it
    /// is still to be made, wholly or in part.
    /// </summary>
    private async Task<(ServerChangeOutcome? Outcome, Guard? At)> AssessAsync(
        ServerChange change,
        Dictionary<string, CloudItem?> seen,
        CancellationToken cancellationToken)
    {
        var made = true;
        Guard? cannot = null;
        foreach (var guard in change.Guards)
        {
            var found = await LookUpAsync(guard.Path, seen, cancellationToken).ConfigureAwait(false);
            var after = await guard.After.MatchesAsync(found, cancellationToken).ConfigureAwait(false);
            var before = ReferenceEquals(guard.Before, Expect.Anything) ||
                         await guard.Before.MatchesAsync(found, cancellationToken).ConfigureAwait(false);
            if (!before && !after)
            {
                return (ServerChangeOutcome.Conflict, guard);
            }

            made &= after;
            if (!before && guard.ServerRefuses)
            {
                cannot ??= guard;
            }
        }

        return made ? (ServerChangeOutcome.AlreadyMade, null)
            : cannot is not null ? (ServerChangeOutcome.Conflict, cannot)
            : (null, null);
    }

    private async Task<CloudItem?> LookUpAsync(string path, Dictionary<string, CloudItem?> seen, CancellationToken cancellationToken)
    {
        if (!seen.TryGetValue(path, out var found))
        {
            found = await lookUp(path, cancellationToken).ConfigureAwait(false);
            seen[path] = found;
        }

        return found;
    }

    /// <summary>What a path holds, for the log.</summary>
    public static string Describe(CloudItem? found) => found switch
    {
        null => "nothing",
        { IsDirectory: true } => "a folder",
        _ => $"a file of {found.Size} bytes",
    };

    /// <summary>The first guard whose path does not hold what is expected of it; each path looked up once.</summary>
    private async Task<Guard?> FirstOffAsync(
        IEnumerable<Guard> guards,
        Func<Guard, Expect> expected,
        Dictionary<string, CloudItem?> seen,
        CancellationToken cancellationToken)
    {
        foreach (var guard in guards)
        {
            var expect = expected(guard);
            if (ReferenceEquals(expect, Expect.Anything))
            {
                continue;
            }

            var found = await LookUpAsync(guard.Path, seen, cancellationToken).ConfigureAwait(false);
            if (!await expect.MatchesAsync(found, cancellationToken).ConfigureAwait(false))
            {
                return guard;
            }
        }

        return null;
    }
}
