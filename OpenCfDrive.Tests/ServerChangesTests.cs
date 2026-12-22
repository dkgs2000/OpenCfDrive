using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Models;
using OpenCfDrive.Core.Services;

namespace OpenCfDrive.Tests;

/// <summary>
/// The one rule every change to the server follows (<see cref="ServerChanges"/>):
/// look, act, and look again when the answer is in doubt. Against a server
/// kept in a dictionary.
/// </summary>
public sealed class ServerChangesTests
{
    private readonly Dictionary<string, CloudItem> _server = new(StringComparer.Ordinal);
    private readonly List<string> _lookups = [];
    private readonly List<string> _log = [];

    private ServerChanges New() => new(
        (path, _) =>
        {
            _lookups.Add(path);
            return Task.FromResult(_server.GetValueOrDefault(path));
        },
        ex => ex is TimeoutException,
        _log.Add);

    private static CloudItem ServerFile(string path, long size, string hash) =>
        new() { Path = path, Name = Path.GetFileName(path), Size = size, Hash = $"md5:{hash}" };

    private static CloudItem Folder(string path) =>
        new() { Path = path, Name = Path.GetFileName(path), IsDirectory = true };

    private static Expect Version(CloudItem file) => Expect.Version(file.Size, null, file.Hash);

    /// <summary>An upload of "a.txt": over the version last seen, or where there is nothing.</summary>
    private ServerChange Upload(Expect before, CloudItem sent, Func<Task>? act = null) => new(
        "'a.txt'",
        [new Guard("a.txt", before.Or(Expect.Nothing), Version(sent))],
        async _ =>
        {
            if (act is not null)
            {
                await act();
            }

            _server["a.txt"] = sent;
        });

    /// <summary>A move of "a.txt" to "b.txt": rclone moves over whatever is at b.txt, so b.txt is looked at first.</summary>
    private ServerChange Move(CloudItem moved, Func<Task>? act = null) => new(
        "'a.txt' -> 'b.txt'",
        [
            new Guard("b.txt", Expect.Nothing, Version(moved)),
            new Guard("a.txt", Expect.AnyFile, Expect.Nothing, ServerRefuses: true),
        ],
        async _ =>
        {
            if (act is not null)
            {
                await act();
            }

            if (!_server.Remove("a.txt", out var item))
            {
                throw new InvalidOperationException("operations/movefile failed (500): object not found");
            }

            _server["b.txt"] = item;
        });

    [Fact]
    public async Task AChange_IsMade_WhenTheServerHasWhatItExpects()
    {
        var seen = ServerFile("a.txt", 3, "old");
        _server["a.txt"] = seen;
        var sent = ServerFile("a.txt", 5, "new");

        var result = await New().MakeAsync(Upload(Version(seen), sent));

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.Same(sent, _server["a.txt"]);
        Assert.Equal(["a.txt"], _lookups);
    }

    [Fact]
    public async Task AnUploadWhereTheServerHasNothing_IsMade()
    {
        var result = await New().MakeAsync(Upload(Expect.Nothing, ServerFile("a.txt", 5, "new")));

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
    }

    /// <summary>E1, E3: another device's file is never written over or deleted, whatever the store had.</summary>
    [Fact]
    public async Task AVersionThisClientNeverSaw_IsAConflict_AndNothingIsChanged()
    {
        var theirs = ServerFile("a.txt", 4, "theirs");
        _server["a.txt"] = theirs;

        var result = await New().MakeAsync(Upload(Expect.Nothing, ServerFile("a.txt", 5, "mine")));

        Assert.Equal(ServerChangeOutcome.Conflict, result.Outcome);
        Assert.Equal("a.txt", result.At!.Path);
        Assert.Same(theirs, result.Found);
        Assert.Same(theirs, _server["a.txt"]);
    }

    [Fact]
    public async Task TheSameChangeMadeAlready_IsNotMadeAgain()
    {
        var sent = ServerFile("a.txt", 5, "new");
        _server["a.txt"] = sent;
        var acted = false;

        var result = await New().MakeAsync(Upload(Version(ServerFile("a.txt", 3, "old")), ServerFile("a.txt", 5, "new"), () =>
        {
            acted = true;
            return Task.CompletedTask;
        }));

        Assert.Equal(ServerChangeOutcome.AlreadyMade, result.Outcome);
        Assert.False(acted);
    }

    /// <summary>E2: a move never replaces what another device put at the new name.</summary>
    [Fact]
    public async Task AMoveOntoANameTheServerHas_IsAConflict()
    {
        var moved = ServerFile("a.txt", 3, "a");
        var theirs = ServerFile("b.txt", 4, "b");
        _server["a.txt"] = moved;
        _server["b.txt"] = theirs;

        var result = await New().MakeAsync(Move(moved));

        Assert.Equal(ServerChangeOutcome.Conflict, result.Outcome);
        Assert.Equal("b.txt", result.At!.Path);
        Assert.Same(theirs, _server["b.txt"]);
        Assert.Same(moved, _server["a.txt"]);
    }

    [Fact]
    public async Task WhatTheServerRefusesByItself_IsNotLookedUpFirst()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["a.txt"] = moved;

        var result = await New().MakeAsync(Move(moved));

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.Equal(["b.txt"], _lookups);
        Assert.Same(moved, _server["b.txt"]);
    }

    /// <summary>E6: the move was made, its answer lost; the next try finds it made.</summary>
    [Fact]
    public async Task AMoveTriedAgainAfterItsAnswerWasLost_IsFoundMade()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["b.txt"] = moved;

        var result = await New().MakeAsync(Move(moved));

        Assert.Equal(ServerChangeOutcome.AlreadyMade, result.Outcome);
        Assert.Equal(["b.txt", "a.txt"], _lookups);
    }

    [Fact]
    public async Task AChangeThatFailedButWasMade_IsMade()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["a.txt"] = moved;
        var changes = New();
        var move = Move(moved) with
        {
            Act = _ =>
            {
                _server.Remove("a.txt");
                _server["b.txt"] = moved;
                throw new InvalidOperationException("operations/movefile failed (500): 502 Bad Gateway");
            },
        };

        var result = await changes.MakeAsync(move);

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
    }

    [Fact]
    public async Task AChangeThatFailedAndChangedNothing_Fails()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["a.txt"] = moved;
        var move = Move(moved, () => throw new InvalidOperationException("operations/movefile failed (500): 423 Locked"));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => New().MakeAsync(move));

        Assert.Contains("423 Locked", failure.Message);
        Assert.Same(moved, _server["a.txt"]);
    }

    /// <summary>The source was deleted on the server meanwhile: the move cannot be made, and is not tried again and again.</summary>
    [Fact]
    public async Task AMoveWhoseSourceIsGone_IsAConflictAtTheSource()
    {
        var result = await New().MakeAsync(Move(ServerFile("a.txt", 3, "a")));

        Assert.Equal(ServerChangeOutcome.Conflict, result.Outcome);
        Assert.Equal("a.txt", result.At!.Path);
        Assert.Null(result.Found);
    }

    /// <summary>
    /// A move the server left half done (S3 copies, then deletes; a folder is
    /// moved file by file, and was stopped): the new name holds the moved
    /// item, and the old name still does too. That is this change's own
    /// result, not someone else's item: the move is finished, no conflict.
    /// </summary>
    [Fact]
    public async Task AMoveLeftHalfDone_IsFinished()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["a.txt"] = moved;
        _server["b.txt"] = moved;

        var result = await New().MakeAsync(Move(moved));

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.False(_server.ContainsKey("a.txt"));
        Assert.Same(moved, _server["b.txt"]);
        Assert.Contains(_log, line => line.Contains("partly made", StringComparison.Ordinal));
    }

    /// <summary>A move that failed half way: the failure stands (it is tried again later), and that try finishes it.</summary>
    [Fact]
    public async Task AMoveThatFailedHalfWay_Fails_AndTheNextTryFinishesIt()
    {
        var moved = ServerFile("a.txt", 3, "a");
        _server["a.txt"] = moved;
        var changes = New();
        var halfWay = Move(moved) with
        {
            Act = _ =>
            {
                _server["b.txt"] = moved;
                throw new InvalidOperationException("operations/movefile failed (500): 500 Internal Server Error");
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => changes.MakeAsync(halfWay));
        var result = await changes.MakeAsync(Move(moved));

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.False(_server.ContainsKey("a.txt"));
        Assert.Same(moved, _server["b.txt"]);
    }

    [Fact]
    public async Task AChangeLostOnItsWay_IsLookedAtAndSentAgain()
    {
        var sent = ServerFile("a.txt", 5, "new");
        var tries = 0;
        var upload = Upload(Expect.Nothing, sent, () =>
            ++tries == 1 ? throw new UploadFailedException("connection broke", answered: false) : Task.CompletedTask) with
        {
            Resends = 2,
            IsLost = ex => ex is UploadFailedException { Answered: false },
        };

        var result = await New().MakeAsync(upload);

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.Equal(2, tries);
        Assert.Equal(["a.txt", "a.txt"], _lookups);
        Assert.Contains(_log, line => line.Contains("was lost on its way and is sent again"));
    }

    /// <summary>
    /// Lost on its way, but the server has it: it was made now, and only its
    /// answer was lost. It is not sent again, and not taken for one made
    /// before (the caller records what it sent).
    /// </summary>
    [Fact]
    public async Task AChangeLostOnItsWayThatTheServerHas_IsMade()
    {
        var old = ServerFile("a.txt", 3, "old");
        _server["a.txt"] = old;
        var sent = ServerFile("a.txt", 5, "new");
        var tries = 0;
        var upload = Upload(Version(old), sent, () =>
        {
            tries++;
            _server["a.txt"] = sent;
            throw new UploadFailedException("connection broke", answered: false);
        }) with
        {
            Resends = 2,
            IsLost = ex => ex is UploadFailedException { Answered: false },
        };

        var result = await New().MakeAsync(upload);

        Assert.Equal(ServerChangeOutcome.Made, result.Outcome);
        Assert.Equal(1, tries);
    }

    [Fact]
    public async Task AnUnreachableServer_IsNotLookedAtAgain()
    {
        var upload = Upload(Expect.Nothing, ServerFile("a.txt", 5, "new"), () => throw new TimeoutException());

        await Assert.ThrowsAsync<TimeoutException>(() => New().MakeAsync(upload));

        Assert.Equal(["a.txt"], _lookups);
    }

    [Fact]
    public async Task ADeleteOfAFileTheServerNoLongerHas_IsMadeAlready()
    {
        var delete = new ServerChange(
            "'a.txt'",
            [new Guard("a.txt", Version(ServerFile("a.txt", 3, "a")), Expect.Nothing)],
            _ => throw new InvalidOperationException("never sent"));

        var result = await New().MakeAsync(delete);

        Assert.Equal(ServerChangeOutcome.AlreadyMade, result.Outcome);
    }

    [Fact]
    public async Task AFolderWhereTheServerHasAFolder_IsMadeAlready_AndAFileThereIsAConflict()
    {
        ServerChange Mkdir() => new("'d'", [new Guard("d", Expect.NoFile, Expect.Folder, ServerRefuses: true)], _ =>
        {
            if (_server.GetValueOrDefault("d") is { IsDirectory: false })
            {
                throw new InvalidOperationException("operations/mkdir failed (500): not a directory");
            }

            _server["d"] = Folder("d");
            return Task.CompletedTask;
        });

        Assert.Equal(ServerChangeOutcome.Made, (await New().MakeAsync(Mkdir())).Outcome);
        Assert.Empty(_lookups);

        _server["d"] = ServerFile("d", 1, "f");
        var conflict = await New().MakeAsync(Mkdir());
        Assert.Equal(ServerChangeOutcome.Conflict, conflict.Outcome);
        Assert.False(conflict.Found!.IsDirectory);
    }
}
