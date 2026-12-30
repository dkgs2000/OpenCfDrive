using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// What is renamed or moved in a real drive while the service is stopped is
/// renamed on the server once it runs again: the names there are the ones
/// here, every file still holds what it did, nothing is sent again, and
/// nothing comes back under its old name. The sync runs of the interval are
/// off, so each test has the runs it asks for.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed partial class RenamedWhileStoppedContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string? _interval = Environment.GetEnvironmentVariable(SyncScheduler.IntervalVariable);
    private readonly RcloneTestEnvironment? _env;

    public RenamedWhileStoppedContractTests(ITestOutputHelper output)
    {
        _output = output;
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, "86400");
        _env = Prerequisites.RcloneEnvironmentAvailable && Prerequisites.CloudFilesAvailable ? RcloneTestEnvironment.Start() : null;
    }

    public void Dispose()
    {
        _env?.Dispose();
        Environment.SetEnvironmentVariable(SyncScheduler.IntervalVariable, _interval);
    }

    /// <summary>
    /// The drive has a\1.txt (downloaded), a\sub\2.txt, b\3.txt, c\4.txt and
    /// 5.txt, each holding its own number; all but the first are only online.
    /// </summary>
    /// <param name="commands">Done in the drive while the service is stopped, as cmd takes them.</param>
    /// <param name="files">What the server and the drive have then: each file's path and what is in it. "~" stands for a conflict name.</param>
    [SkippableTheory]
    [InlineData(@"ren a z", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"move a b", "b/a/1.txt=1 b/a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"md new & move a new", "new/a/1.txt=1 new/a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & ren z\sub deep", "z/1.txt=1 z/deep/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"move a\sub top & ren a z", "z/1.txt=1 top/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"move a\sub top & move a top", "top/a/1.txt=1 top/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren c d & ren b c & ren a b", "b/1.txt=1 b/sub/2.txt=2 c/3.txt=3 d/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a & echo new>a\1.txt", "z/1.txt=1 z/sub/2.txt=2 a/1.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & echo new>z\1.txt", "z/1.txt=new z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren b\3.txt 9.txt & ren a\1.txt 8.txt", "a/8.txt=1 a/sub/2.txt=2 b/9.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a\1.txt 8.txt & echo new>>a\8.txt", "a/8.txt=1new a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"del b\3.txt & move a\1.txt b\3.txt", "a/sub/2.txt=2 b/3.txt=1 c/4.txt=4 5.txt=5")]
    [InlineData(@"move 5.txt b & ren b z & move a\1.txt c\6.txt & ren a y", "y/sub/2.txt=2 z/3.txt=3 z/5.txt=5 c/6.txt=1 c/4.txt=4")]
    [InlineData(@"ren a t & ren b a & ren t b", "b/1.txt=1 b/sub/2.txt=2 a~/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"rd /s /q b & ren a b", "b~/1.txt=1 b~/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"rd /s /q b & ren a b & echo new>>b\1.txt & move 5.txt b", "b~/1.txt=1new b~/sub/2.txt=2 b~/5.txt=5 b/3.txt=3 c/4.txt=4")]
    [InlineData(@"ren a t & md a & move t a\old", "a~/old/1.txt=1 a~/old/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren c d & move a d & md a & move 5.txt a\1.txt", "d/4.txt=4 d/a/1.txt=1 d/a/sub/2.txt=2 a/1.txt=5 b/3.txt=3")]
    [InlineData(@"move a\sub zz & ren a z", "z/1.txt=1 zz/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    public async Task WhatIsRenamed_WhileTheServiceIsStopped_IsRenamedOnTheServer(string commands, string files)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.Equal(files.Contains("new ") ? 1 : 0, drive.Logged.Count(m => m.StartsWith("Uploaded", StringComparison.Ordinal)));
        Assert.Equal(files.Contains('~') ? 1 : 0, drive.Problems.Count);
        Assert.DoesNotContain(drive.Logged, m => m.Contains("no longer has it", StringComparison.Ordinal));

        // Found once.
        await drive.StopAsync();
        drive.Logged.Clear();
        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.DoesNotContain(drive.Logged, m => m.StartsWith("Renamed remote", StringComparison.Ordinal) || m.StartsWith("Changes found", StringComparison.Ordinal));
    }

    /// <summary>
    /// With what was done just before the service stopped, and did not get to
    /// the server: a rename, and a delete or rename that Windows refused.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"ren a y", @"ren y z", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a y", @"md a & move y\1.txt a", "a/1.txt=1 y/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a y", @"ren y a", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a b", @"ver>nul", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a b", @"ren b z & ren a b", "b/1.txt=1 b/sub/2.txt=2 z/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"rd b", @"ren b z", "a/1.txt=1 a/sub/2.txt=2 z/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"attrib +r b\3.txt & del /a b\3.txt", @"ren b z", "a/1.txt=1 a/sub/2.txt=2 z/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"attrib +r b\3.txt & del /a b\3.txt", @"move b\3.txt c", "a/1.txt=1 a/sub/2.txt=2 c/3.txt=3 c/4.txt=4 5.txt=5")]
    public async Task WhatWasNotSentYet_AndThenRenamed_WhileTheServiceIsStopped_EndsAsItIsHere(string before, string commands, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        In(drive, before);
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        server.ComeBack();
        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        In(drive, "attrib -r /s"); // or it cannot be removed
        AssertHolds(drive, files);
    }

    /// <summary>
    /// A file moved out of a folder while the service was stopped, and the
    /// folder deleted before the server could be told: the file stays there.
    /// </summary>
    [SkippableFact]
    public async Task WhatWasMovedOutOfAFolder_WhileTheServiceIsStopped_IsNotDeletedWithIt()
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        await drive.StopAsync();
        Assert.Equal("", In(drive, @"move a\sub\2.txt b"));

        await drive.StartAsync();
        Assert.Equal("", In(drive, "rd /s /q a"));
        await SyncAsync(drive);
        var online = drive.Next("The server answers again");
        server.ComeBack();
        await SyncAsync(drive);
        await online.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "b/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5");
    }

    /// <summary>
    /// Something done once the drive can be used, but before what was done
    /// earlier was found or sent, comes after that: b was deleted offline, and
    /// is made again while the service is stopped. What is told of it then is
    /// no rename to find.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"move a\sub\2.txt b", "a/1.txt=1 b/2.txt=2 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z", "z/1.txt=1 z/sub/2.txt=2 c/4.txt=4 5.txt=5")]
    [InlineData(@"rd b & ren c b", "a/1.txt=1 a/sub/2.txt=2 b/4.txt=4 5.txt=5")]
    public async Task WhatIsDone_BeforeTheSyncStarts_ComesAfterWhatWasDoneEarlier(string commands, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.Equal("", In(drive, "rd /s /q b"));
        await SyncAsync(drive);
        await drive.StopAsync();
        Assert.Equal("", In(drive, "md b"));

        // A folder is renamed once what was done earlier is found.
        server.ComeBack();
        Task<string>? done = null;
        await drive.StartAsync(connected: () => done = Task.Run(() => In(drive, commands)));
        Assert.Equal("", await done!.WaitAsync(Timeout));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.DoesNotContain(drive.Problems, p => p.Contains("while OpenCfDrive was not running", StringComparison.Ordinal));
    }

    /// <summary>
    /// A rename waits for the server when the service stops, and the item is
    /// renamed again while it is stopped. Until that is found, the names it
    /// had are no one else's: the server is told of the first rename first,
    /// and what is done to the name next would be done to that item.
    /// </summary>
    [SkippableTheory]
    [InlineData("ren 5.txt 6.txt", "ren 6.txt 7.txt", @"move c\4.txt 6.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 7.txt=5")]
    [InlineData(@"ren 5.txt r & move c\4.txt 5.txt", "ren 5.txt q & ren r 5.txt", "del 5.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5 q=4")]
    [InlineData(@"ren 5.txt r & move c\4.txt 5.txt", "ren 5.txt q & ren r 5.txt", "ren 5.txt 9.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5 q=4")]
    [InlineData(@"move /y c\4.txt b\3.txt <b\3.txt >nul 2>nul", @"ren c\4.txt 9.txt", @"move 5.txt c\4.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/9.txt=4 5.txt=5")] // that one was refused
    public async Task ANameARenameThatWaitsWentThrough_IsNotUsed_BeforeTheRenamesAreFound(string offline, string stopped, string then, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.Equal("", In(drive, offline));
        await SyncAsync(drive);
        await drive.StopAsync();
        Assert.Equal("", In(drive, stopped));

        server.ComeBack();
        var said = "";
        await drive.StartAsync(connected: () => said = In(drive, then));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.NotEqual("", said);
        Assert.DoesNotContain(drive.Problems, p => p.Contains("while OpenCfDrive was not running", StringComparison.Ordinal));
    }

    /// <summary>
    /// What the server never had is made and deleted at such a name before the
    /// renames are found: Windows does not ask for that, and the server is
    /// told nothing of it.
    /// </summary>
    [SkippableTheory]
    [InlineData("ren 5.txt 6.txt", "ren 6.txt 7.txt & echo new>6.txt", "del 6.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 7.txt=5")]
    [InlineData("ren 5.txt 6.txt", "ren 6.txt 7.txt & echo new>6.txt", "move 6.txt b", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/6.txt=new c/4.txt=4 7.txt=5")]
    [InlineData("ren a p", @"ren p\sub q", @"md p\sub & rd p\sub", "p/1.txt=1 p/q/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    public async Task WhatTheServerNeverHad_CanGo_FromANameARenameThatWaitsWentThrough(string offline, string stopped, string then, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.Equal("", In(drive, offline));
        await SyncAsync(drive);
        await drive.StopAsync();
        Assert.Equal("", In(drive, stopped));

        server.ComeBack();
        await drive.StartAsync(watched: () =>
        {
            var seen = drive.Next("'last' is new or renamed since the start"); // told in order
            Assert.Equal("", In(drive, then + " & md last"));
            Assert.True(seen.Wait(Timeout));
        });
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.DoesNotContain(drive.Problems, p => p.Contains("while OpenCfDrive was not running", StringComparison.Ordinal));
    }

    /// <summary>
    /// The drive's top folder is opened as soon as the service is back, as
    /// Explorer does, and shows what is here. Listed before the renames are
    /// found, it would show the old name again, or take what has it now for
    /// what was renamed: the rename was lost, and a new file replaced the old
    /// one on the server.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"ren a z", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a & echo new>a\1.txt", "z/1.txt=1 z/sub/2.txt=2 a/1.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a\sub & echo new>a\sub\2.txt", "z/1.txt=1 z/sub/2.txt=2 a/sub/2.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren 5.txt 6.txt & echo new>5.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5 5.txt=new")]
    [InlineData(@"rd /s /q b & ren a b", "b~/1.txt=1 b~/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    public async Task TheTopFolder_OpenedBeforeTheRenamesAreFound_IsListedAfterwards(string commands, string files)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        var here = Directory.EnumerateFileSystemEntries(drive.Root).Select(Path.GetFileName).Order().ToList();
        await drive.StartAsync(connected: () => Assert.Equal(here, NamesIn(drive.Root)));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
    }

    /// <summary>
    /// With something renamed in it, Windows does not ask for the top folder
    /// either: told that it is not listed yet, it asks a hundred times, and
    /// can keep Explorer waiting for 20 s more. What the server has new there
    /// comes without anyone opening it.
    /// </summary>
    [SkippableFact]
    public async Task TheTopFolder_IsNotAskedForAtTheStart_AndIsKeptCurrent()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, "ren a z"));
        RcloneTestEnvironment.PutFile(_env!.WebDavUrl, "new.txt", "new"u8.ToArray());

        await drive.StartAsync(connected: () => Assert.False(new CloudPlaceholderService().QueryState(drive.Root).Partial));
        await SyncTwiceAsync(drive);
        Assert.True(File.Exists(drive.PathOf("new.txt")));
        Assert.DoesNotContain(drive.Logged, m => m.Contains("FETCH_PLACEHOLDERS '' ", StringComparison.Ordinal));
        AssertHolds(drive, "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5 new.txt=new");
    }

    /// <summary>
    /// What was renamed while the service was stopped is not renamed, moved or
    /// deleted again before that is found, nor does anything else get its old
    /// name, nor is any folder: the server would be told of the second change
    /// without the first, and a file that is only there could be lost.
    /// </summary>
    [SkippableTheory]
    [InlineData("ren a z", "ren z y", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData("ren a z", @"del z\sub\2.txt", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData("ren a z", @"move c\4.txt z", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData("ren a z", "ren b a", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren b\3.txt 9.txt", @"ren b\9.txt 8.txt", "a/1.txt=1 a/sub/2.txt=2 b/9.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren b\3.txt 9.txt", @"move 5.txt b\3.txt", "a/1.txt=1 a/sub/2.txt=2 b/9.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"move b\3.txt c", "ren c d", "a/1.txt=1 a/sub/2.txt=2 c/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren 5.txt 6.txt & move c\4.txt 5.txt", "del 5.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 6.txt=5 5.txt=4")]
    [InlineData("ren a z", @"md N & move c\4.txt N & ren N M", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")] // Windows does not ask for the folder
    [InlineData("ren c d", @"md n & ren 5.txt 4.txt & move 4.txt n & ren n c", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 d/4.txt=4 4.txt=5")]
    public async Task WhatWasRenamed_IsNotRenamedOrDeletedAgain_BeforeThatIsFound(string commands, string then, string files)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        var said = "";
        await drive.StartAsync(connected: () => said = In(drive, then));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.NotEqual("", said);
        Assert.Empty(drive.Problems);
        Assert.Single(drive.Logged, m => m.StartsWith("A rename or delete waits", StringComparison.Ordinal)); // however often Windows asks
    }

    /// <summary>What the server never had, and files that were not renamed, can be renamed and deleted from the first moment, as a program does that saves a file.</summary>
    [SkippableTheory]
    [InlineData("ren 5.txt 6.txt & echo new>5.txt", "ren 5.txt 7.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5 7.txt=new")]
    [InlineData("ren 5.txt 6.txt", "echo new>t & ren t 5.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5 5.txt=new")]
    [InlineData("ren 5.txt 6.txt & echo old>5.txt", "echo new>t & ren 5.txt u & ren t 5.txt & del u", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5 5.txt=new")]
    [InlineData("ren a z", @"echo new>z\t & ren z\t 7.txt & echo old>z\u & del z\u", "z/1.txt=1 z/sub/2.txt=2 z/7.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData("ren a z", @"echo new>t & ren 5.txt u & ren t 5.txt & del u & move c\4.txt b", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 b/4.txt=4 5.txt=new")]
    [InlineData("ren a z", @"md t & ren t a & echo new>a\1.txt", "z/1.txt=1 z/sub/2.txt=2 a/1.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a & echo new>a\1.txt", "ren a q", "z/1.txt=1 z/sub/2.txt=2 q/1.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a & echo new>a\1.txt", "move a c", "z/1.txt=1 z/sub/2.txt=2 c/a/1.txt=new b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"ren a z & md a & echo new>a\1.txt", "rd /s /q a", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData("ren 5.txt 6.txt & echo new>5.txt", "del 5.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5")]
    [InlineData(@"md N & move c\4.txt N & echo new>c\4.txt", "ren N M", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 M/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData(@"md N & move c\4.txt N & echo new>c\4.txt", "move N b", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/N/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData("ren a z", @"move /y 5.txt b\3.txt", "z/1.txt=1 z/sub/2.txt=2 b/3.txt=5 c/4.txt=4")]
    [InlineData("ren a z", @"(move /y c\4.txt b\3.txt <b\3.txt 2>nul >nul) & del b\3.txt & move c\4.txt b", "z/1.txt=1 z/sub/2.txt=2 b/4.txt=4 5.txt=5")]
    public async Task WhatWasNotRenamed_CanBe_BeforeTheRenamesAreFound(string commands, string then, string files)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        await drive.StartAsync(watched: () => Assert.Equal("", In(drive, then)));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The same while the renames are being found. What was found by then may
    /// be elsewhere again.
    /// </summary>
    /// <param name="percent">Done once this much was looked at: over 42 all files were listed, and at 83 every folder but the last was looked at.</param>
    /// <param name="folder">The new folder that turns up by it; null where Windows tells of it all before it is done.</param>
    /// <param name="after">Done once that was seen.</param>
    [SkippableTheory]
    [InlineData(@"md N & move c\4.txt N & echo new>c\4.txt", 43, "ren N M", "M", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 M/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData(@"md N & move c\4.txt N & echo new>c\4.txt", 43, "move N b", "b/N", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/N/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData(@"md N & move c N & md c & echo new>c\4.txt", 43, "ren N M", "M", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 M/c/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData(@"md N & move c N & md c & echo new>c\4.txt & md d\e\f", 83, "ren N T", "T", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 T/c/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData(@"md N\S & move c\4.txt N\S & echo new>c\4.txt", 43, @"ren N M & ren M\S T", "M/T", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 M/T/4.txt=4 c/4.txt=new 5.txt=5")]
    [InlineData("ren 5.txt 6.txt & echo new>5.txt", 43, "md t", "t", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 6.txt=5 5.txt=new t=new", "rd t & echo new>t")]
    [InlineData("ren a z", 43, "ren 5.txt 8.txt", null, "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 8.txt=5")]
    [InlineData("ren a z", 43, @"move /y 5.txt b\3.txt", null, "z/1.txt=1 z/sub/2.txt=2 b/3.txt=5 c/4.txt=4")]
    public async Task WhatWasNotRenamed_CanBe_WhileTheRenamesAreFound(string commands, int percent, string then, string? folder, string files, string after = "ver>nul")
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        string? said = null;
        void Told()
        {
            if (drive.Engine.Activity.Looked < percent || said is not null)
            {
                return;
            }

            said = "not done";
            var turnsUp = folder is null ? Task.CompletedTask : drive.Next($"'{folder}' is new or renamed since the start");
            var done = In(drive, then);
            said = turnsUp.Wait(Timeout) ? done + In(drive, after) : $"'{folder}' was not seen";
        }

        await drive.StartAsync(watched: () => drive.Engine.ActivityChanged += Told);
        Assert.Equal("", said);
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The same, and the watch of the drive tells of it only once the renames
    /// were found: a found item that is not there any more has the drive read
    /// again.
    /// </summary>
    [SkippableFact]
    public async Task WhatWasRenamed_AndIsMovedOnWhileThatIsFound_IsFoundWhereItIs()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, @"md N & move c N & md c & echo new>c\4.txt & md d\e\f"));

        // The watch is held at one folder, and tells of the next one later.
        using var held = new ManualResetEventSlim();
        using var found = new ManualResetEventSlim();
        drive.OnLogged = message =>
        {
            if (message.StartsWith("'held' is new", StringComparison.Ordinal))
            {
                held.Set();
                found.Wait(Timeout);
            }
            else if (message.StartsWith("Changes found on the drive", StringComparison.Ordinal))
            {
                found.Set();
            }
        };

        string? said = null;
        void Told()
        {
            if (drive.Engine.Activity.Looked >= 83 && said is null)
            {
                said = "not done";
                var done = In(drive, "md held");
                said = held.Wait(Timeout) ? done + In(drive, "ren N T") : "'held' was not seen";
            }
        }

        await drive.StartAsync(watched: () => drive.Engine.ActivityChanged += Told);
        Assert.Equal("", said);
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 T/c/4.txt=4 c/4.txt=new 5.txt=5");
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Registering the drive anew takes away what was only online, and nobody
    /// saw that it was there: until the top folder was listed again, nothing
    /// new gets a name there, and so nothing on the server is replaced.
    /// </summary>
    [SkippableFact]
    public async Task AfterTheDriveWasUnregistered_NothingTakesTheNameOfWhatIsOnlyOnline()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.True(CloudPlaceholderService.IsListedDrive(drive.Root));
        Assert.True(new SyncRootRegistrar().Unregister(drive.Root).Success);
        Assert.False(CloudPlaceholderService.IsListedDrive(drive.Root));
        Assert.False(File.Exists(drive.PathOf("5.txt")));
        Assert.True(File.Exists(drive.PathOf(@"a\1.txt")));

        var said = "";
        await drive.StartAsync(connected: () => said = In(drive, "echo new>5.txt"));
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5");
        Assert.NotEqual("", said);
    }

    /// <summary>What was opened before the service stopped does not wait for the renames to be found, so Explorer does not hang.</summary>
    [SkippableFact]
    public async Task WhatWasOpenedEarlier_OpensBeforeTheRenamesAreFound()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        await drive.StartAsync(connected: () =>
        {
            Assert.Equal(["5.txt", "a", "b", "c"], NamesIn(drive.Root));
            Assert.Equal(["1.txt", "sub"], NamesIn(drive.PathOf("a")));
            Assert.Equal("1", Cmd($"type \"{drive.PathOf(@"a\1.txt")}\""));
            Assert.DoesNotContain(drive.Logged, m => m.Contains("' waits until", StringComparison.Ordinal));
        });
    }

    /// <summary>
    /// A folder never opened before has nothing to show until then. It is an
    /// error before a window that waits for it counts as hung, and fills in
    /// by itself.
    /// </summary>
    [SkippableFact]
    public async Task WhatWasNeverOpened_IsNotWaitedForLong_AndFillsInLater()
    {
        await using var drive = await StartWithUnopenedAsync();
        await drive.StopAsync();

        var filled = drive.Next("Listing 'n' ended after Windows stopped waiting for it");
        await drive.StartAsync(connected: () =>
        {
            Assert.Equal([], NamesIn(drive.PathOf("n")));
            Assert.Contains(drive.Logged, m => m.Contains("still being listed after 4 s", StringComparison.Ordinal));
        });
        await filled.WaitAsync(Timeout);
        Assert.Equal(["6.txt"], NamesIn(drive.PathOf("n")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>The app shows how far the look for the renames is, up to its end, also where the drive is read again after something got its conflict name.</summary>
    [SkippableTheory]
    [InlineData("ver>nul", 7, 99)] // 5 files, and 4 folders twice, of 5 + 4 + 4
    [InlineData("rd /s /q b & ren a b", 8, 83)] // 4 files, and 3 folders twice, of 5 + 4 + 3
    public async Task TheLookAtTheStart_SaysHowFarItIs(string commands, int first, int last)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, commands));

        var told = new ConcurrentQueue<SyncActivity>();
        await drive.StartAsync(connected: () => drive.Engine.ActivityChanged += () => told.Enqueue(drive.Engine.Activity));
        var looked = told.Where(a => a.Looking).Select(a => a.Looked).ToList();
        Assert.Equal(looked.Order(), looked);
        Assert.Equal((first, last), (looked.First(), looked.Last()));
        Assert.False(drive.Engine.Activity.Looking);
    }

    /// <summary>
    /// The renames cannot be found while a program holds a file in a folder
    /// that is to get its conflict name. Nothing is synced until they are: the
    /// icon shows it, and the user is told once it still is so at the second
    /// look. The drive opens meanwhile, with what is on this PC.
    /// What was renamed is not lost, also if the service stops before.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatWasRenamed_AndCannotBeFoundAtFirst_IsFoundLater(bool stopped)
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, @"rd /s /q b & ren a b & echo new>6.txt"));
        drive.Logged.Clear();

        using (new FileStream(drive.PathOf(@"b\1.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await drive.StartAsync(connected: () => Assert.Equal(["5.txt", "6.txt", "b", "c"], NamesIn(drive.Root)));
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            Assert.All(drive.Problems, p => Assert.StartsWith("Nothing is synced until 'b' can be renamed here", p));
            Assert.Equal(new SyncActivity(NotReceived: 1, Looking: true), drive.Engine.Activity);
            Assert.DoesNotContain(drive.Logged, m => m.StartsWith("Uploaded", StringComparison.Ordinal));
            if (stopped)
            {
                await drive.StopAsync();
            }
        }

        if (stopped)
        {
            await drive.StartAsync();
        }

        await SyncTwiceAsync(drive);
        Assert.Equal(new SyncActivity(Conflicts: 1), drive.Engine.Activity);
        Assert.StartsWith("Nothing is synced until 'b' can be renamed here", Assert.Single(drive.GivenUp));

        AssertHolds(drive, "b~/1.txt=1 b~/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5 6.txt=new");
    }

    /// <summary>
    /// The drive cannot be read to its end, and never will be: it holds a link
    /// that leads back to it. The user is told, and the drive syncs.
    /// </summary>
    [SkippableFact]
    public async Task ADriveThatCannotBeReadAtTheStart_SyncsAllTheSame()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        var link = drive.PathOf(new string('l', 200)); // the longer, the sooner a path is too long
        Assert.Contains("<<===>>", Cmd($"mklink /J \"{link}\" \"{drive.Root}\""));
        try
        {
            await drive.StartAsync();
            Assert.Contains("while OpenCfDrive was not running", Assert.Single(drive.GivenUp));
            Assert.Equal("", In(drive, "echo new>6.txt"));
            await SyncTwiceAsync(drive);
        }
        finally
        {
            Directory.Delete(link); // not what it leads to
        }

        AssertHolds(drive, "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5 6.txt=new");
    }

    /// <summary>A program that waits for a folder does not go on waiting for a service that stops.</summary>
    [SkippableFact]
    public async Task AFolder_WaitedForWhenTheServiceStops_IsNotWaitedForAnyLonger()
    {
        await using var drive = await StartWithUnopenedAsync();
        await drive.StopAsync();
        Assert.Equal("", In(drive, "ren a z"));

        Task<string>? opened = null;
        await Assert.ThrowsAsync<OperationCanceledException>(() => drive.StartAsync(connected: () =>
        {
            opened = OpenUnopened(drive);
            throw new OperationCanceledException(); // before the sync starts
        }));
        await drive.StopAsync();
        await opened!.WaitAsync(Timeout);
        Assert.DoesNotContain(drive.Logged, m => m.Contains("still being listed after", StringComparison.Ordinal)); // its time was not up
        Assert.Empty(drive.Problems);

        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "z/1.txt=1 z/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5 n/6.txt=6");
    }

    /// <summary>Nor for one whose start failed once the drive was connected.</summary>
    [SkippableFact]
    public async Task AFolder_WaitedForWhenTheStartFails_IsNotWaitedForAnyLonger()
    {
        await using var drive = await StartWithUnopenedAsync();
        await drive.StopAsync();

        Task<string>? opened = null;
        await Assert.ThrowsAsync<OperationCanceledException>(() => drive.StartAsync(connected: () =>
        {
            opened = OpenUnopened(drive);
            throw new OperationCanceledException(); // the start goes no further
        }));
        drive.Engine.StartFailed();
        Assert.Equal("", await opened!.WaitAsync(Timeout));
        Assert.DoesNotContain(drive.Logged, m => m.Contains("still being listed after", StringComparison.Ordinal)); // its time was not up
        Assert.Equal(["5.txt", "a", "b", "c", "n"], NamesIn(drive.Root));
    }

    /// <summary>
    /// A file and the conflict copy of it swap names, to make the other version
    /// the main one, and their folder is renamed as well: both versions stay.
    /// </summary>
    [SkippableFact]
    public async Task AFileAndItsConflictCopy_ThatTookEachOthersNames_KeepBothVersions()
    {
        const string Copy = "2 (conflicted copy 2026-01-02 030405).txt";
        await using var drive = await StartAsync();
        Assert.Equal("", In(drive, $"echo mine>\"a\\sub\\{Copy}\""));
        await SyncTwiceAsync(drive);
        await drive.StopAsync();
        Assert.Equal("", In(drive, $"cd a\\sub & ren 2.txt t & ren \"{Copy}\" 2.txt & ren t \"{Copy}\" & cd ..\\.. & ren a z"));

        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "z/1.txt=1 z/sub/2.txt=mine z/sub/2~~.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5");
    }

    /// <summary>
    /// Another item that says it is one the drive still has at its own place
    /// (its server path was not brought up to date) is no rename of it.
    /// </summary>
    [SkippableFact]
    public async Task AnItem_ThatSaysItIsAnotherOne_WhichIsThere_IsNotRenamed()
    {
        await using var drive = await StartAsync();
        await drive.StopAsync();
        var placeholders = new CloudPlaceholderService();
        Assert.Equal("b/", placeholders.ServerPathOf(drive.PathOf("b")));
        Assert.True(placeholders.UpdateFileIdentity(drive.PathOf("b"), CloudPlaceholderService.BuildFileIdentity("a/")));

        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5");
        Assert.DoesNotContain(drive.Logged, m => m.StartsWith("Renamed remote", StringComparison.Ordinal));
    }

    /// <summary>
    /// A folder made here and moved to another one before it was sent: Windows
    /// says that it was deleted, and that there is a new one elsewhere, and
    /// nothing of what was moved into it. That is only on the server, and goes
    /// where it is here; also when the folder it was in is deleted then.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 b/3.txt=3 5.txt=5")]
    [InlineData(@"md b\N & move a\sub b\N & move b\N c", "a/1.txt=1 c/N/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & rd /s /q b", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & rd /s /q b & rd c", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & move a\N c", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/N/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & move a\N b", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/N/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & move a\N\4.txt c", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & md b\N & echo new>b\N\4.txt", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 b/3.txt=3 b/N/4.txt=new 5.txt=5")]
    [InlineData(@"md b\N & md b\N\S & move c\4.txt b\N\S & echo new>b\N\6.txt & move b\N a", "a/1.txt=1 a/sub/2.txt=2 a/N/S/4.txt=4 a/N/6.txt=new b/3.txt=3 5.txt=5")]
    [InlineData(@"md b\N & move a\1.txt b\N & move b\N c & ren c z", "a/sub/2.txt=2 b/3.txt=3 z/N/1.txt=1 z/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & rd /s /q b\N", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move b\N a & rd /s /q a\N", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5")]
    [InlineData(@"md b\N & move c\4.txt b\N & move /y 5.txt b\N\4.txt & move b\N a", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=5 b/3.txt=3")]
    [InlineData(@"md b\N & move c\4.txt b\N & move /y 5.txt b\N\4.txt & ren b\N\4.txt 6.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/N/6.txt=5")]
    [InlineData(@"md N & move c\4.txt N & rd /s /q c & ren N M", "M/4.txt=4 a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5")]
    [InlineData(@"md N & move c\4.txt N & rd /s /q c & move N b", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/N/4.txt=4 5.txt=5")]
    [InlineData(@"ren b z & md b & move c\4.txt b & move b a", "a/1.txt=1 a/sub/2.txt=2 a/b/4.txt=4 z/3.txt=3 5.txt=5")]
    [InlineData(@"move c\4.txt b & move /y 5.txt b\4.txt & ren b\4.txt 6.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 b/6.txt=5")]
    public async Task ANewFolderMoved_BeforeItWasSent_TakesWhatWasMovedIntoItAlong(string commands, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.Equal("", In(drive, commands));

        var online = drive.Next("The server answers again");
        server.ComeBack();
        await SyncAsync(drive);
        await online.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.Empty(drive.Problems);
    }

    /// <summary>The same, and the service stops before anything was sent.</summary>
    [SkippableTheory]
    [InlineData("ver>nul", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 b/3.txt=3 5.txt=5")]
    [InlineData("rd /s /q b", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 5.txt=5")]
    public async Task ANewFolderMoved_AndThenTheServiceStops_TakesWhatWasMovedIntoItAlong(string then, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        var found = drive.Next("moved with its folder");
        Assert.Equal("", In(drive, @"md b\N & move c\4.txt b\N & move b\N a"));
        await found.WaitAsync(Timeout);
        Assert.Equal("", In(drive, then));
        await drive.StopAsync();

        server.ComeBack();
        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
    }

    /// <summary>The same while a run is sending what was moved into the folder: one file is on the server there, and the other just got there.</summary>
    [SkippableTheory]
    [InlineData("ver>nul", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 a/N/5.txt=5 b/3.txt=3")]
    [InlineData("rd /s /q b", "a/1.txt=1 a/sub/2.txt=2 a/N/4.txt=4 a/N/5.txt=5")]
    public async Task ANewFolderMoved_WhileWhatIsInItIsSent_TakesItAlong(string then, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.Equal("", In(drive, @"md b\N & move c\4.txt b\N & move 5.txt b\N"));
        var said = "not moved";
        drive.OnLogged = message =>
        {
            if (message.StartsWith("Renamed remote", StringComparison.Ordinal) && message.Contains("b/N/5.txt", StringComparison.Ordinal))
            {
                drive.OnLogged = null;
                said = In(drive, @"move b\N a & " + then);
            }
        };

        var online = drive.Next("The server answers again");
        server.ComeBack();
        await SyncAsync(drive);
        await online.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        Assert.Equal("", said);
        AssertHolds(drive, files);
    }

    /// <summary>
    /// A move, rename or delete that Windows refuses (a program has the file
    /// open, the folder is not empty) is reported before that all the same: it
    /// was not made, whatever is done to the item next.
    /// </summary>
    [SkippableTheory]
    [InlineData(@"move 5.txt b & (move /y b\5.txt b\3.txt <b\3.txt) & ren b z & del z\5.txt", "a/1.txt=1 a/sub/2.txt=2 c/4.txt=4 z/3.txt=3")]
    [InlineData(@"move 5.txt b & (move /y b\5.txt b\3.txt <b\3.txt) & ren b z & ren z\5.txt 6.txt", "a/1.txt=1 a/sub/2.txt=2 c/4.txt=4 z/3.txt=3 z/6.txt=5")]
    [InlineData(@"move 5.txt b & (ren b d <b\3.txt) & ren b z & move z\5.txt a & rd /s /q z", "a/1.txt=1 a/5.txt=5 a/sub/2.txt=2 c/4.txt=4")]
    [InlineData(@"md b\N & move 5.txt b\N & (ren b d <b\3.txt) & move b\N\5.txt a & rd /s /q b", "a/1.txt=1 a/5.txt=5 a/sub/2.txt=2 c/4.txt=4")]
    [InlineData(@"md b\N & move 5.txt b\N & (move /y b\N\5.txt b\3.txt <b\3.txt) & move b\N a", "a/1.txt=1 a/N/5.txt=5 a/sub/2.txt=2 b/3.txt=3 c/4.txt=4")]
    [InlineData(@"md b\N & move 5.txt b\N & (move /y b\N\5.txt b\3.txt <b\3.txt) & ren b\3.txt 6.txt & move b\N\5.txt b\3.txt", "a/1.txt=1 a/sub/2.txt=2 b/3.txt=5 b/6.txt=3 c/4.txt=4")]
    [InlineData(@"(move /y c\4.txt b\3.txt <b\3.txt) & move c b & md N & move b\c N", "N/c/4.txt=4 a/1.txt=1 a/sub/2.txt=2 b/3.txt=3 5.txt=5")]
    [InlineData(@"ren b z & md N & move z\3.txt N & (move /y N\3.txt c\4.txt <c\4.txt) & rd z", "N/3.txt=3 a/1.txt=1 a/sub/2.txt=2 c/4.txt=4 5.txt=5")]
    [InlineData(@"md b\N & move a\sub b\N & rd b\N\sub & move b\N c", "a/1.txt=1 b/3.txt=3 c/4.txt=4 c/N/sub/2.txt=2 5.txt=5")]
    public async Task WhatWindowsRefused_WasNotMade(string commands, string files)
    {
        using var server = new TamperingServer(_env?.WebDavUrl ?? "http://127.0.0.1:1/");
        await using var drive = await StartAsync(server.Url);
        await GoOfflineAsync(drive, server);
        Assert.NotEqual("", In(drive, commands)); // what Windows says of the one it refuses

        var online = drive.Next("The server answers again");
        server.ComeBack();
        await SyncAsync(drive);
        await online.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        AssertHolds(drive, files);
        Assert.Empty(drive.Problems);
    }

    /// <summary>The server and the drive have these files and no others, as WhatIsRenamed_ says them.</summary>
    private void AssertHolds(Drive drive, string files)
    {
        static string Named(string path, string content) => ConflictName().Replace(path, "~") + "=" + content;
        var expected = files.Split(' ').Order(StringComparer.Ordinal);
        In(drive, "dir /s /b"); // a folder that came back lists what is in it once it is opened
        Assert.Equal(expected, FilesIn(Path.Combine(_env!.TempRoot, "server-data")).Select(file => Named(file, File.ReadAllText(Path.Combine(_env.TempRoot, "server-data", file)).Trim())).Order(StringComparer.Ordinal));
        Assert.Equal(expected, FilesIn(drive.Root).Select(file => Named(file, In(drive, $"type \"{file.Replace('/', '\\')}\""))).Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@" \(conflicted copy [^)]*\)")]
    private static partial Regex ConflictName();

    /// <summary>Every file there, seen from this process: it has the provider list nothing.</summary>
    private static List<string> FilesIn(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToList();

    /// <summary>Offline, so that no run sends what is done next.</summary>
    private static async Task GoOfflineAsync(Drive drive, TamperingServer server)
    {
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await SyncAsync(drive);
        await offline.WaitAsync(Timeout);
    }

    private static Task SyncAsync(Drive drive) => drive.Engine.SyncNowAsync().WaitAsync(Timeout);

    /// <summary>What one run finds, the next applies.</summary>
    private static async Task SyncTwiceAsync(Drive drive)
    {
        await SyncAsync(drive);
        await SyncAsync(drive);
    }

    private async Task<Drive> StartAsync(string? url = null)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        foreach (var file in new[] { "a/1.txt", "a/sub/2.txt", "b/3.txt", "c/4.txt", "5.txt" })
        {
            RcloneTestEnvironment.PutFile(_env.WebDavUrl, file, Encoding.UTF8.GetBytes(Path.GetFileNameWithoutExtension(file)));
        }

        await AddRemoteAsync(_env.RcUrl, "probe", url ?? _env.WebDavUrl);
        var drive = new Drive(_output, new RcloneEndpoint(_env.RcUrl), "probe:");
        await drive.StartAsync();
        In(drive, "dir /s /b");
        Assert.Equal("1", In(drive, @"type a\1.txt"));
        await SyncTwiceAsync(drive);
        await drive.RestAsync();
        drive.Logged.Clear();
        return drive;
    }

    /// <summary>The same drive, with a folder n that has 6.txt on the server and was never opened here.</summary>
    private async Task<Drive> StartWithUnopenedAsync()
    {
        var drive = await StartAsync();
        RcloneTestEnvironment.PutFile(_env!.WebDavUrl, "n/6.txt", "6"u8.ToArray());
        await SyncTwiceAsync(drive);
        Assert.True(new CloudPlaceholderService().QueryState(drive.PathOf("n")).Partial);
        drive.Logged.Clear();
        return drive;
    }

    /// <summary>Another program opens that folder. Returns once that waits for the look at the start.</summary>
    private static Task<string> OpenUnopened(Drive drive)
    {
        var waits = drive.Next("Listing 'n' waits");
        var opened = Task.Run(() => Cmd($"dir /b \"{drive.PathOf("n")}\""));
        waits.WaitAsync(Timeout).GetAwaiter().GetResult();
        return opened;
    }

    /// <summary>What another program finds in a folder.</summary>
    private static IEnumerable<string> NamesIn(string folder) =>
        Cmd($"dir /b \"{folder}\"").Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Order();

    /// <summary>Done in the drive's folder by another program: what it said, but for what it moved.</summary>
    private static string In(Drive drive, string commands) =>
        Cmd($"cd /d \"{drive.Root}\" & ({commands}) 2>&1").Replace("1 file(s) moved.", "").Replace("1 dir(s) moved.", "").Trim();

    private static string Cmd(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /c \"{command}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text.TrimEnd('\r', '\n', ' ');
    }
}
