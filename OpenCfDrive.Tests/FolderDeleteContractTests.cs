using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// A folder deleted on a real drive goes from the server too, however it is
/// deleted (<see cref="ShellDelete"/>, <c>rd /s</c>) and whatever it holds; a
/// delete that Windows refuses changes nothing there. The sync runs of the
/// interval are off, so each test has the runs it asks for.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class FolderDeleteContractTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string? _interval = Environment.GetEnvironmentVariable(SyncScheduler.IntervalVariable);
    private readonly RcloneTestEnvironment? _env;

    public FolderDeleteContractTests(ITestOutputHelper output)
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

    public enum DeletedWith
    {
        /// <summary>Shift+Delete.</summary>
        ExplorerForGood,

        /// <summary>Delete.</summary>
        ExplorerToTheRecycleBin,
        Rd,
    }

    /// <summary>
    /// Folders opened before and holding nothing local, like a repository
    /// that was only looked at, and ones holding a download: each is gone
    /// here and on the server after one delete, with no empty folder left.
    /// </summary>
    [SkippableTheory]
    [InlineData(DeletedWith.ExplorerForGood)]
    [InlineData(DeletedWith.ExplorerToTheRecycleBin)]
    [InlineData(DeletedWith.Rd)]
    public async Task AFolderOpenedBefore_IsDeleted_HereAndOnTheServer(DeletedWith with)
    {
        string[] folders = ["flat", "nested", "empty", "downloaded", "read-only", "read-only folder"];
        Put("flat/a.txt", "nested/a.txt", "nested/sub/b.txt", "nested/sub/deep/c.txt", "nested/sub/deep/deeper/d.txt", "nested/other/e.txt",
            "empty/x", "downloaded/a.txt", "downloaded/sub/b.txt", "read-only/a.txt", "read-only/sub/b.txt",
            "read-only folder/a.txt", "read-only folder/sub/b.txt", "stays/a.txt");
        RcloneTestEnvironment.DeleteFile(Url, "empty/x");
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        Assert.Equal("downloaded/sub/b.txt", Cmd($"type \"{drive.PathOf(@"downloaded\sub\b.txt")}\""));
        Cmd($"attrib +r \"{drive.PathOf(@"read-only\sub\b.txt")}\"");
        Cmd($"attrib +r \"{drive.PathOf("read-only folder")}\"");
        await SyncTwiceAsync(drive);

        if (with == DeletedWith.Rd)
        {
            // rd refuses what is read-only, as anywhere in Windows.
            Cmd($"attrib -r \"{drive.PathOf(@"read-only\sub\b.txt")}\"");
            Cmd($"attrib -r \"{drive.PathOf("read-only folder")}\"");
            Cmd(string.Join(" & ", folders.Select(folder => $"rd /s /q \"{drive.PathOf(folder)}\"")));
        }
        else
        {
            var results = ShellDelete.Run(folders.Select(drive.PathOf).ToList(), toRecycleBin: with == DeletedWith.ExplorerToTheRecycleBin);
            Assert.All(results, result => Assert.Equal(0, result));
        }

        await SyncTwiceAsync(drive);
        Assert.Equal(["stays"], LocalFolders(drive));
        Assert.Equal([], folders.Where(OnServer));
        Assert.True(OnServer("stays/a.txt"));

        // And they stay gone: nothing brings them back.
        await SyncTwiceAsync(drive);
        Assert.Equal(["stays"], LocalFolders(drive));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The other way: the server deleted read-only files, also with the folders
    /// they are in, and they go here too. One with an edit that was not sent
    /// stays, with its folders, and is sent.
    /// </summary>
    [SkippableFact]
    public async Task ReadOnlyFilesTheServerDeleted_GoHereToo_ButNotAnUnsentEdit()
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/b.txt", "repo/a.txt", "repo/objects/ab/c.txt", "edited/a.txt", "edited/sub/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        Cmd($"type \"{drive.PathOf(@"repo\objects\ab\c.txt")}\" \"{drive.PathOf(@"edited\sub\b.txt")}\"");
        foreach (var file in new[] { @"docs\a.txt", @"repo\a.txt", @"repo\objects\ab\c.txt", @"edited\a.txt" })
        {
            Cmd($"attrib +r \"{drive.PathOf(file)}\"");
        }

        await SyncTwiceAsync(drive);
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        var edited = drive.PathOf(@"edited\sub\b.txt");
        Cmd($"echo edit>\"{edited}\"");
        Cmd($"attrib +r \"{edited}\"");
        foreach (var gone in new[] { "docs/a.txt", "repo/", "edited/" })
        {
            RcloneTestEnvironment.DeleteFile(Url, gone);
        }

        var uploaded = drive.Next("Uploaded 'edited/sub/b.txt'");
        server.ComeBack();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await uploaded.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        Assert.Equal(["docs", "edited", @"edited\sub"], LocalFolders(drive));
        Assert.Equal([@"docs\b.txt", @"edited\sub\b.txt"], Directory.EnumerateFiles(drive.Root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(drive.Root, path)).Order(StringComparer.Ordinal));
        Assert.Equal("edit", RcloneTestEnvironment.GetFile(Url, "edited/sub/b.txt").Trim());
        Assert.True(File.GetAttributes(edited).HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder goes with all that is in it on the server: what this PC never
    /// listed, and what another device changed or added there since.
    /// </summary>
    [SkippableTheory]
    [InlineData(DeletedWith.ExplorerForGood)]
    [InlineData(DeletedWith.ExplorerToTheRecycleBin)]
    [InlineData(DeletedWith.Rd)]
    public async Task AFolder_GoesWithWhatThisPcNeverSaw(DeletedWith with)
    {
        Put("closed/a.txt", "closed/sub/b.txt", "half/a.txt", "half/closed/b.txt", "half/closed/deep/c.txt", "changed/a.txt", "changed/sub/b.txt", "stays/a.txt");
        await using var drive = await StartAsync();
        foreach (var opened in new[] { "half", "changed", @"changed\sub" })
        {
            Cmd($"dir /b \"{drive.PathOf(opened)}\"");
        }

        await SyncTwiceAsync(drive);
        Put("changed/new.txt", "changed/new/d.txt");
        RcloneTestEnvironment.PutFile(Url, "changed/sub/b.txt", "changed by another device"u8.ToArray());

        string[] folders = ["closed", "half", "changed"];
        if (with == DeletedWith.Rd)
        {
            Cmd(string.Join(" & ", folders.Select(folder => $"rd /s /q \"{drive.PathOf(folder)}\"")));
        }
        else
        {
            Assert.All(ShellDelete.Run(folders.Select(drive.PathOf).ToList(), toRecycleBin: with == DeletedWith.ExplorerToTheRecycleBin), result => Assert.Equal(0, result));
        }

        await SyncTwiceAsync(drive);
        Assert.Equal([], folders.Where(OnServer));
        Assert.Equal(["stays"], LocalFolders(drive));
        Assert.True(OnServer("stays/a.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The server keeps the folder, whether it says so or not (207: Apache's
    /// answer when it could not delete all of it). That is told once, the
    /// folder comes back here, and it is not deleted there later: by then it
    /// can hold what others put in it.
    /// </summary>
    [SkippableTheory]
    [InlineData(403)]
    [InlineData(409)]
    [InlineData(207)]
    public async Task AFolderTheServerKeeps_IsToldOnce_AndComesBack(int answer)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/sub/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        server.RefusalStatus = answer;
        server.Refuses = "DELETE";
        var told = drive.Next("Delete propagation failed for 'docs/'");
        Cmd($"rd /s /q \"{drive.PathOf("docs")}\"");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await told.WaitAsync(Timeout);
        server.Refuses = null;
        await SyncTwiceAsync(drive);

        Assert.True(OnServer("docs/sub/b.txt"));
        Assert.Contains("docs", LocalFolders(drive));
        Assert.Single(drive.Problems);
    }

    /// <summary>
    /// Offline, what a folder never opened holds is not known. It is not shown
    /// as empty: moved away then, an empty folder would arrive, and the server
    /// would delete the real one.
    /// </summary>
    [SkippableTheory]
    [InlineData("docs", "move \"{0}\" \"{1}\"")]
    [InlineData("docs", "robocopy \"{0}\" \"{1}\" /E /MOVE /R:0")]
    [InlineData("opened", "move \"{0}\" \"{1}\"")]
    public async Task AFolderNeverOpened_CannotBeMovedAwayOffline(string folder, string command)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "opened/closed/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /b \"{drive.PathOf("opened")}\"");
        await SyncTwiceAsync(drive);
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);

        var outside = Path.Combine(Path.GetDirectoryName(drive.Root)!, "outside");
        _output.WriteLine(Cmd(string.Format(System.Globalization.CultureInfo.InvariantCulture, command, drive.PathOf(folder), outside) + " 2>&1"));
        Assert.True(Directory.Exists(drive.PathOf(folder)));

        var online = drive.Next("answers again");
        server.ComeBack();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await online.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        Assert.True(OnServer("docs/a.txt"));
        Assert.True(OnServer("opened/closed/b.txt"));
        Assert.Equal("a.txt", Cmd($"dir /b \"{drive.PathOf("docs")}\""));
    }

    /// <summary>A name that starts with two dots is a name in the drive, not a way out of it.</summary>
    [SkippableTheory]
    [InlineData("...docs")]
    [InlineData("..docs")]
    public async Task AFolderRenamedToANameThatStartsWithDots_IsRenamedOnTheServer(string name)
    {
        Put("docs/a.txt", "docs/closed/b.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /b \"{drive.PathOf("docs")}\"");
        await SyncTwiceAsync(drive);

        Cmd($"ren \"{drive.PathOf("docs")}\" {name}");
        await SyncTwiceAsync(drive);

        Assert.True(OnServer($"{name}/closed/b.txt"));
        Assert.False(OnServer("docs"));
        Assert.Equal("docs/a.txt", Cmd($"type \"{Path.Combine(drive.PathOf(name), "a.txt")}\""));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder moved out of the drive is deleted on the server too, so all of
    /// it has to be where it was moved to, also what was never opened here.
    /// </summary>
    [SkippableFact]
    public async Task AFolderMovedOutOfTheDrive_TakesAllOfItAlong()
    {
        Put("half/a.txt", "half/closed/b.txt", "half/closed/deep/c.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /b \"{drive.PathOf("half")}\"");
        await SyncTwiceAsync(drive);

        var outside = Path.Combine(Path.GetDirectoryName(drive.Root)!, "outside");
        _output.WriteLine("move: " + Cmd($"move \"{drive.PathOf("half")}\" \"{outside}\" 2>&1"));
        await SyncTwiceAsync(drive);

        var arrived = Directory.Exists(outside)
            ? Directory.EnumerateFiles(outside, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(outside, path)).Order(StringComparer.Ordinal).ToList()
            : [];
        _output.WriteLine($"arrived: {string.Join(", ", arrived)}; on the server: {string.Join(", ", new[] { "half/a.txt", "half/closed/b.txt", "half/closed/deep/c.txt" }.Where(OnServer))}");
        Assert.Equal(["a.txt", @"closed\b.txt", @"closed\deep\c.txt"], arrived);
        Assert.Equal("half/closed/deep/c.txt", Cmd($"type \"{Path.Combine(outside, @"closed\deep\c.txt")}\""));
        Assert.False(OnServer("half"));
    }

    /// <summary>Another device put a file where the folder was: that is not what was deleted here.</summary>
    [SkippableFact]
    public async Task AFileOnTheServerByTheNameOfADeletedFolder_Stays()
    {
        Put("docs/a.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /b \"{drive.PathOf("docs")}\"");
        await SyncTwiceAsync(drive);
        RcloneTestEnvironment.DeleteFile(Url, "docs/");
        Put("docs");

        Cmd($"rd /s /q \"{drive.PathOf("docs")}\"");
        await SyncTwiceAsync(drive);
        Assert.Equal("docs", Cmd($"type \"{drive.PathOf("docs")}\""));
        Assert.True(OnServer("docs"));
    }

    /// <summary>
    /// <c>rd</c> without <c>/s</c> is for empty folders: a program that tries
    /// it on one with files is refused, and nothing goes on the server, also
    /// when what is in it is deleted next.
    /// </summary>
    [SkippableFact]
    public async Task AFolderWithFiles_IsRefusedToAPlainRd_AndStays()
    {
        Put("docs/a.txt", "docs/sub/b.txt", "kept/a.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        Assert.Contains("not empty", Cmd($"rd \"{drive.PathOf("docs")}\" 2>&1"));
        Assert.Contains("not empty", Cmd($"rd \"{drive.PathOf("kept")}\" 2>&1"));
        await SyncTwiceAsync(drive);
        Assert.Equal((true, true), (OnServer("docs/a.txt"), OnServer("docs/sub/b.txt")));

        Cmd($"del \"{drive.PathOf(@"kept\a.txt")}\"");
        await SyncTwiceAsync(drive);
        Assert.False(OnServer("kept/a.txt"));
        Assert.Equal(["docs", @"docs\sub", "kept"], LocalFolders(drive));
    }

    /// <summary>
    /// Versions up to 0.7.4 left opened folders marked to be listed again. One
    /// that has all it was listed with is taken from disk at the start, and
    /// deleted as any other. One that has lost something (its online-only files
    /// go when the drive is registered anew) is still listed when it is opened.
    /// </summary>
    [SkippableFact]
    public async Task FoldersMarkedByAnEarlierVersion_AreDeleted_AndOneWithSomethingMissingIsListed()
    {
        Put("docs/a.txt", "docs/sub/b.txt", "lost/a.txt", "lost/b.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);
        await drive.StopAsync();
        var placeholders = new CloudPlaceholderService();
        string[] marked = ["docs", @"docs\sub", "lost"];
        Assert.All(marked, folder => Assert.True(placeholders.EnableOnDemandPopulation(drive.PathOf(folder))));
        File.Delete(drive.PathOf(@"lost\a.txt"));

        await drive.StartAsync();
        Assert.Equal([false, false, true], marked.Select(folder => placeholders.QueryState(drive.PathOf(folder)).Partial));
        Assert.Equal([0], ShellDelete.Run(drive.PathOf("docs")));
        Assert.Equal("a.txt\r\nb.txt", Cmd($"dir /b \"{drive.PathOf("lost")}\""));
        await SyncTwiceAsync(drive);
        Assert.Equal(["lost"], LocalFolders(drive));
        Assert.Equal((false, true, true), (OnServer("docs/a.txt"), OnServer("lost/a.txt"), OnServer("lost/b.txt")));
    }

    /// <summary>
    /// A folder that has lost something it was listed with is opened while the
    /// server is gone: it shows what is here, and is listed when it is opened
    /// once the server is back.
    /// </summary>
    [SkippableFact]
    public async Task AFolderWithSomethingMissing_OpenedOffline_IsStillListedLater()
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);
        await drive.StopAsync();
        Assert.True(new CloudPlaceholderService().EnableOnDemandPopulation(drive.PathOf("docs")));
        File.Delete(drive.PathOf(@"docs\a.txt"));
        await drive.StartAsync();

        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        Assert.Equal("b.txt", Cmd($"dir /b \"{drive.PathOf("docs")}\""));
        Assert.True(new CloudPlaceholderService().QueryState(drive.PathOf("docs")).Partial);

        var online = drive.Next("answers again");
        server.ComeBack();
        Cmd($"dir /b \"{drive.PathOf("docs")}\""); // has the server checked
        await online.WaitAsync(Timeout);
        Assert.Equal("a.txt\r\nb.txt", Cmd($"dir /b \"{drive.PathOf("docs")}\""));
    }

    /// <summary>
    /// "Sync now" looks at every opened folder, also at more that hold nothing
    /// local than one run takes.
    /// </summary>
    [SkippableFact]
    public async Task SyncNow_LooksAtEveryOnlineOnlyFolder_AlsoAtMoreThanARunTakes()
    {
        var folders = Enumerable.Range(0, (2 * CloudSyncEngine.OnlineOnlyPerRun) + 3).Select(i => $"f{i:00}").ToList();
        Put(folders.Select(folder => $"{folder}/a.txt").ToArray());
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(folders.Count + 1, drive.Engine.FoldersKeptCurrent);

        Put(folders.Select(folder => $"{folder}/b.txt").ToArray());
        await SyncTwiceAsync(drive);
        Assert.All(folders, folder => Assert.True(File.Exists(drive.PathOf($@"{folder}\b.txt")), folder));
    }

    /// <summary>
    /// "Sync now" is no folder's turn: however often it is asked for, each one
    /// is next looked at when it would have been. (It was a turn of each once:
    /// a quiet folder waited twice as long after every one.)
    /// </summary>
    [SkippableFact]
    public async Task SyncNow_LeavesEveryFoldersTurnsAsTheyAre()
    {
        Put("quiet/a.txt", "quiet/sub/b.txt", "downloaded/a.txt");
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        Cmd($"type \"{drive.PathOf(@"downloaded\a.txt")}\"");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        string[] folders = ["quiet", "quiet/sub", "downloaded"];
        (DateTimeOffset?, TimeSpan?)[] Turns() => [.. folders.Select(f => (drive.Engine.PollSchedule.NextTurnOf(f), drive.Engine.PollSchedule.WaitOf(f)))];
        var before = Turns();
        Assert.DoesNotContain((null, null), before);

        Put("quiet/sub/new.txt");
        for (var time = 0; time < 3; time++)
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        Assert.True(File.Exists(drive.PathOf(@"quiet\sub\new.txt")));
        Assert.Equal(before, Turns());
    }

    /// <summary>
    /// What "sync now" finds and can't put in place, as a program has the file
    /// open, is tried again at the folder's next turn. That is brought forward:
    /// it may have been half an hour off.
    /// </summary>
    [SkippableFact]
    public async Task WhatSyncNowCannotPutInPlace_HasTheFolderLookedAtSoonAgain()
    {
        var longest = Environment.GetEnvironmentVariable(FolderPollSchedule.MaxIntervalVariable);
        Environment.SetEnvironmentVariable(FolderPollSchedule.MaxIntervalVariable, "864000");
        try
        {
            Put("open/a.txt", "quiet/a.txt");
            await using var drive = await StartAsync();
            Cmd($"dir /s /b \"{drive.Root}\"");
            Cmd($"type \"{drive.PathOf(@"open\a.txt")}\"");
            var schedule = drive.Engine.PollSchedule;
            schedule.MakeAllDue();
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            var longer = schedule.Interval * 2;
            Assert.Equal((longer, longer), (schedule.WaitOf("open"), schedule.WaitOf("quiet")));

            await using (File.Open(drive.PathOf(@"open\a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                RcloneTestEnvironment.PutFile(Url, "open/a.txt", "another version"u8.ToArray());
                await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            }

            Assert.Equal((schedule.Interval, longer), (schedule.WaitOf("open"), schedule.WaitOf("quiet")));
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            Assert.Equal("another version", Cmd($"type \"{drive.PathOf(@"open\a.txt")}\""));
        }
        finally
        {
            Environment.SetEnvironmentVariable(FolderPollSchedule.MaxIntervalVariable, longest);
        }
    }

    /// <summary>What is saved while "sync now" looks at the folders is sent at once, not after the last of them.</summary>
    [SkippableFact]
    public async Task WhatIsSavedDuringASyncNow_IsSentMeanwhile()
    {
        await using var drive = await HalfWayAsync(out var halfWay, out var goOn);
        var check = drive.Engine.CheckNowAsync();
        await halfWay.WaitAsync(Timeout);

        var sent = drive.Next("Uploaded");
        await File.WriteAllTextAsync(drive.PathOf("mine.txt"), "mine");
        await sent.WaitAsync(Timeout);
        Assert.True(OnServer("mine.txt"));
        Assert.False(check.IsCompleted);

        goOn.SetResult();
        await (await check.WaitAsync(Timeout)).WaitAsync(Timeout);
    }

    /// <summary>"Sync now" ends where it is cancelled, whole folders at a time; the next one looks at all of them.</summary>
    [SkippableFact]
    public async Task ACancelledSyncNow_LooksAtNoMoreFolders()
    {
        await using var drive = await HalfWayAsync(out var halfWay, out var goOn);
        string[] folders = [.. LocalFolders(drive)];
        Put([.. folders.Select(folder => $"{folder}/new.txt")]);
        int Here() => folders.Count(folder => File.Exists(drive.PathOf($@"{folder}\new.txt")));
        using var cancel = new CancellationTokenSource();
        var check = drive.Engine.CheckNowAsync(cancel.Token);
        await halfWay.WaitAsync(Timeout);
        cancel.Cancel();
        goOn.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(Timeout));
        Assert.Null(drive.Engine.Activity.Checked);
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.InRange(Here(), 1, folders.Length - 1);

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal(folders.Length, Here());
        Assert.Empty(drive.Problems);
    }

    /// <summary>One asked for while another is under way looks at every folder itself: the other may be past what changed since.</summary>
    [SkippableFact]
    public async Task ASecondSyncNow_LooksAtEveryFolderAgain()
    {
        await using var drive = await HalfWayAsync(out var halfWay, out var goOn);
        var first = drive.Engine.SyncNowAsync();
        await halfWay.WaitAsync(Timeout);
        var folder = LocalFolders(drive)[0];
        Put($"{folder}/late.txt");
        var second = drive.Engine.SyncNowAsync();
        goOn.SetResult();

        await Task.WhenAll(first, second).WaitAsync(Timeout);
        Assert.True(File.Exists(drive.PathOf($@"{folder}\late.txt")));
    }

    /// <summary>
    /// "Sync now" looks at the folders beside an upload, and is over before it.
    /// A folder renamed here that the server does not know of yet, as its turn
    /// comes after the upload, is looked at after that.
    /// </summary>
    [SkippableFact]
    public async Task ASyncNow_DoesNotWaitForAnUpload_ButARenamedFolderDoes()
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "trip/a.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        server.Hold();
        await File.WriteAllTextAsync(drive.PathOf("large.txt"), "large");
        await server.Held.Task.WaitAsync(Timeout);
        Cmd($"ren \"{drive.PathOf("trip")}\" travel");
        Put("docs/new.txt", "trip/new.txt");

        var rest = await drive.Engine.CheckNowAsync().WaitAsync(Timeout);
        Assert.True(File.Exists(drive.PathOf(@"docs\new.txt")));
        Assert.False(rest.IsCompleted);
        Assert.Null(drive.Engine.Activity.Checked);

        server.Release();
        await rest.WaitAsync(Timeout);
        Assert.Equal((true, true, false), (OnServer("large.txt"), OnServer("travel/new.txt"), OnServer("trip")));
        Assert.True(File.Exists(drive.PathOf(@"travel\new.txt")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>"Sync now" says how far it is, up to the last folder, and then no more; the runs the interval starts say nothing.</summary>
    [SkippableFact]
    public async Task SyncNow_SaysHowFarItIs()
    {
        var folders = Enumerable.Range(0, CloudSyncEngine.OnlineOnlyPerRun + 8).Select(i => $"f{i:00}").ToList();
        Put([.. folders.Select(folder => $"{folder}/a.txt"), "downloaded/a.txt"]);
        await using var drive = await StartAsync();
        Cmd($"dir /s /b \"{drive.Root}\"");
        Cmd($"type \"{drive.PathOf(@"downloaded\a.txt")}\"");

        var said = new System.Collections.Concurrent.ConcurrentQueue<int?>();
        drive.Engine.ActivityChanged += () => said.Enqueue(drive.Engine.Activity.Checked);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        // The top folder and the others, each in its turn.
        var all = folders.Count + 2;
        var percents = said.TakeWhile(percent => percent is not null).Distinct().ToList();
        Assert.Equal(Enumerable.Range(0, all + 1).Select(i => (int?)(i * 100 / all)), percents);
        Assert.Null(drive.Engine.Activity.Checked);

        said.Clear();
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        Assert.All(said, Assert.Null);
    }

    /// <summary>Deleted, made again on the server, opened and deleted again.</summary>
    [SkippableFact]
    public async Task AFolderThatCameBack_IsDeletedAgain()
    {
        await using var drive = await StartAsync();
        for (var time = 0; time < 2; time++)
        {
            Put("docs/a.txt", "docs/sub/b.txt");
            await SyncTwiceAsync(drive);
            Cmd($"dir /s /b \"{drive.Root}\"");
            await SyncTwiceAsync(drive);
            Assert.Equal(["docs", @"docs\sub"], LocalFolders(drive));

            Assert.Equal([0], ShellDelete.Run(drive.PathOf("docs")));
            await SyncTwiceAsync(drive);
            Assert.Equal([], LocalFolders(drive));
            Assert.False(OnServer("docs"));
        }

        Assert.Empty(drive.Problems);
    }

    /// <summary>Deleted while the server is gone: sent once it is back, also after the service was started again meanwhile.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderDeletedWhileOffline_GoesOnceTheServerIsBack(bool restarted)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/sub/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        Assert.Equal([0], ShellDelete.Run(drive.PathOf("docs")));
        var deleted = drive.Next("Deleted remote folder");
        if (restarted)
        {
            // At once: no run has seen the folder Explorer left behind.
            await drive.StopAsync();
            Assert.True(OnServer("docs/sub/b.txt"));
            server.ComeBack();
            await drive.StartAsync();
        }
        else
        {
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            Assert.Equal([], LocalFolders(drive));
            Assert.True(OnServer("docs/sub/b.txt"));
            server.ComeBack();
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        }

        await deleted.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        Assert.False(OnServer("docs"));
        Assert.Equal([], LocalFolders(drive));
    }

    /// <summary>
    /// A folder that was refused to <c>rd</c> before is deleted, and between
    /// the two something was moved out of it: that is moved on the server too,
    /// not deleted there with the folder.
    /// </summary>
    [SkippableTheory]
    [InlineData(DeletedWith.ExplorerForGood)]
    [InlineData(DeletedWith.Rd)]
    public async Task WhatWasMovedOutOfAFolder_IsKept_WhenTheFolderIsDeletedAfterIt(DeletedWith with)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/keep/k.txt", "docs/sub/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        // Offline, so that one run plans all of it.
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        var docs = drive.PathOf("docs");
        Assert.Contains("not empty", Cmd($"rd \"{docs}\" 2>&1"));
        Cmd($"move \"{docs}\\keep\" \"{drive.PathOf("keep")}\"");
        if (with == DeletedWith.Rd)
        {
            Cmd($"rd /s /q \"{docs}\"");
        }
        else
        {
            Assert.Equal([0], ShellDelete.Run(docs));
        }

        var deleted = drive.Next("Deleted remote folder");
        server.ComeBack();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await deleted.WaitAsync(Timeout);
        await SyncTwiceAsync(drive);
        Assert.Equal((true, false), (OnServer("keep/k.txt"), OnServer("docs")));
        Assert.Equal(["keep"], LocalFolders(drive));
        Assert.Equal("docs/keep/k.txt", Cmd($"type \"{drive.PathOf(@"keep\k.txt")}\""));
    }

    /// <summary>
    /// Windows refuses to delete a folder that is not empty, or a read-only
    /// file, after it has told of the delete. Renamed then, and the service
    /// stopped before a run saw any of it: it is renamed on the server, also
    /// when it was renamed only while the service was stopped, which nobody
    /// reports.
    /// </summary>
    [SkippableTheory]
    [InlineData("docs", "rd", false)]
    [InlineData(@"docs\a.txt", "del /q /a", false)]
    [InlineData("docs", "rd", true)]
    [InlineData(@"docs\a.txt", "del /q /a", true)]
    public async Task WhatIsRenamed_AfterItsDeleteWasRefused_IsKept_AlsoAfterARestart(string item, string delete, bool whileStopped)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        using var server = new TamperingServer(Url);
        Put("docs/a.txt", "docs/sub/b.txt");
        await using var drive = await StartAsync(server.Url);
        Cmd($"dir /s /b \"{drive.Root}\"");
        await SyncTwiceAsync(drive);

        // Offline, so that no run plans the delete alone.
        var offline = drive.Next("working offline until it answers");
        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await offline.WaitAsync(Timeout);
        var path = drive.PathOf(item);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        var refused = drive.Next("NOTIFY_DELETE");
        Cmd($"{delete} \"{path}\" 2>&1");
        await refused.WaitAsync(Timeout);
        if (whileStopped)
        {
            await drive.StopAsync();
        }

        Assert.Equal("", Cmd($"ren \"{path}\" renamed 2>&1"));
        if (!whileStopped)
        {
            await drive.StopAsync();
        }

        server.ComeBack();
        await drive.StartAsync();
        await SyncTwiceAsync(drive);
        var (old, now) = item == "docs" ? ("docs/a.txt", "renamed/a.txt") : ("docs/a.txt", "docs/renamed");
        Assert.True(OnServer(now));
        Assert.False(OnServer(old));
        Assert.Equal("docs/a.txt", Cmd($"type \"{drive.PathOf(now.Replace('/', '\\'))}\""));
    }

    private string Url => _env!.WebDavUrl;

    private async Task<Drive> StartAsync(string? url = null)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        await AddRemoteAsync(_env.RcUrl, "probe", url ?? Url);
        var drive = new Drive(_output, new RcloneEndpoint(_env.RcUrl), "probe:");
        await drive.StartAsync();
        return drive;
    }

    /// <summary>Files on the server, each holding its own path.</summary>
    private void Put(params string[] files)
    {
        Skip.If(_env is null, "rclone.exe or Cloud Files unavailable.");
        foreach (var file in files)
        {
            RcloneTestEnvironment.PutFile(Url, file, System.Text.Encoding.UTF8.GetBytes(file));
        }
    }

    /// <summary>A drive with some opened folders, whose next "sync now" stops half way until it is let go on.</summary>
    private Task<Drive> HalfWayAsync(out Task halfWay, out TaskCompletionSource goOn)
    {
        var (reached, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource());
        (halfWay, goOn) = (reached.Task, go);
        return PrepareAsync();

        async Task<Drive> PrepareAsync()
        {
            Put([.. Enumerable.Range(0, 6).Select(i => $"f{i}/a.txt")]);
            var drive = await StartAsync();
            Cmd($"dir /s /b \"{drive.Root}\"");
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            drive.Engine.ActivityChanged += () =>
            {
                // Told by the look itself, in between two folders.
                if (drive.Engine.Activity.Checked >= 50 && reached.TrySetResult())
                {
                    go.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                }
            };
            return drive;
        }
    }

    private bool OnServer(string path) => RcloneTestEnvironment.RemoteFileExists(Url, path);

    /// <summary>What one run finds, the next applies.</summary>
    private static async Task SyncTwiceAsync(Drive drive)
    {
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
    }

    /// <summary>The folders in the drive, seen from this process: it has the provider list nothing.</summary>
    private static List<string> LocalFolders(Drive drive) =>
        Directory.EnumerateDirectories(drive.Root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(drive.Root, path))
            .Order(StringComparer.Ordinal)
            .ToList();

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
