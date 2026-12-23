using System.Collections.Concurrent;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// What the drive itself does with the folders it follows is no program's read,
/// and is not done again and again. On plain folders, by an engine that is not
/// connected: its watch of the folders and the oplocks on them are the real
/// ones. <see cref="FolderReadContractTests"/> has the same on a drive.
/// </summary>
public sealed class OwnFolderReadsTests : IAsyncLifetime
{
    private const FileAttributes Marks = CloudSyncEngine.PinnedAttribute | CloudSyncEngine.UnpinnedAttribute;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _folder = Directory.CreateTempSubdirectory("opencfdrive-own-reads-").FullName;
    private readonly SqliteMetadataStore _store;
    private readonly BlockingCollection<string> _read = [];
    private readonly ConcurrentQueue<string> _logged = new();
    private readonly ConcurrentDictionary<TaskCompletionSource, string> _awaited = new();
    private ManualTime _time = null!;
    private FolderReads _reads = null!;
    private CloudSyncEngine? _engine;

    /// <summary>What a test does at a message of the engine, which waits for it.</summary>
    private Action<string>? _atMessage;

    public OwnFolderReadsTests()
    {
        _store = new SqliteMetadataStore(Path.Combine(_folder, "state.db"));
        _store.Initialize();
        foreach (var folder in new[] { "docs", @"docs\sub", @"docs\sub\deep", "other" })
        {
            Directory.CreateDirectory(At(folder));
            var remote = folder.Replace('\\', '/') + "/";
            _store.UpsertFile(remote, At(folder), remote, 0, isPlaceholder: true, isDirectory: true, 0, null);
        }
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var item in Directory.EnumerateFileSystemEntries(_folder, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(item, File.GetAttributes(item) & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(_folder, recursive: true);
    }

    private string At(string path) => Path.Combine(_folder, "drive", path);

    private CloudSyncEngine Start()
    {
        _time = new ManualTime();
        _reads = new FolderReads(time: _time, whileScreenIsOff: true);
        _engine = new CloudSyncEngine(
            Path.Combine(_folder, "drive"), "none:", new RcloneEndpoint("http://127.0.0.1:1"), _store.DbPath, Log,
            folderChanged: _ => { }, itemChanged: _ => { }, windows: new TestWindows(), reads: _reads);
        _reads.Read += _read.Add; // after the engine's own: what is told here, it has taken up
        _engine.StartWatcher();
        return _engine;
    }

    /// <summary>
    /// Stops the engine once it has seen all that was done in the drive, and
    /// acted on it: nothing uses its store then.
    /// </summary>
    private async Task StopAsync()
    {
        if (_engine is { } engine)
        {
            var last = $"last{Guid.NewGuid():N}";
            Directory.CreateDirectory(At(last));
            await MarkAndWaitAsync(last, PinMark.Free);
            await engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
            _engine = null;
            await engine.DisposeAsync();
        }
    }

    private void Log(string message)
    {
        _atMessage?.Invoke(message);
        _logged.Enqueue(message);
        foreach (var (source, text) in _awaited)
        {
            if (message.Contains(text, StringComparison.Ordinal) && _awaited.TryRemove(source, out _))
            {
                source.TrySetResult();
            }
        }
    }

    /// <summary>Marks a folder as Explorer or <c>attrib</c> does.</summary>
    private void Mark(string folder, PinMark mark) =>
        File.SetAttributes(At(folder), (File.GetAttributes(At(folder)) & ~Marks) | mark switch
        {
            PinMark.Keep => CloudSyncEngine.PinnedAttribute,
            PinMark.Free => CloudSyncEngine.UnpinnedAttribute,
            _ => 0,
        });

    /// <summary>...and waits until that is acted on: all that was done in the drive before it was seen by then.</summary>
    private async Task MarkAndWaitAsync(string folder, PinMark mark)
    {
        var acted = ActedOn(folder);
        Mark(folder, mark);
        await acted.WaitAsync(Timeout);
    }

    /// <summary>When the folder is next gone through for its mark.</summary>
    private Task ActedOn(string folder)
    {
        var acted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaited[acted] = $"'{folder}' was marked";
        return acted.Task;
    }

    private static bool HasOwnMark(string file) => (File.GetAttributes(file) & Marks) != 0;

    /// <summary>
    /// Makes a file in a folder and deletes it. Windows reports the folder as
    /// changed by that, but not at the first change in it: it is made sure of here.
    /// </summary>
    private void ChangeSomethingIn(string folder)
    {
        var file = At(Path.Combine(folder, "new.txt"));
        File.WriteAllText(file, "new");
        File.Delete(file);
        Directory.SetLastWriteTimeUtc(At(folder), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    private int TimesActedOn(string folder) => _logged.Count(message => message.Contains($"'{folder}' was marked", StringComparison.Ordinal));

    private void Hold(params string[] folders)
    {
        _time.Pass(FolderReads.AfterARead);
        _reads.FollowUntilHeld(_time, [.. folders.Select(At)]);
    }

    /// <summary>The first that is told is what a program reads now.</summary>
    private void NothingWasTold()
    {
        var marker = Directory.CreateDirectory(At($"marker{Guid.NewGuid():N}")).FullName;
        _time.Pass(FolderReads.AfterARead);
        _reads.FollowUntilHeld(_time, marker);
        Directory.GetFileSystemEntries(marker);
        Assert.True(_read.TryTake(out var told, Timeout));
        Assert.Equal(marker, told);
    }

    [Theory]
    [InlineData(PinMark.Keep)]
    [InlineData(PinMark.Free)]
    public async Task AFolderThatIsMarked_IsGoneThroughOnce_AndWhatChangesInItLaterIsNoRequest(PinMark mark)
    {
        File.WriteAllText(At(@"docs\sub\deep\file.txt"), "file");
        Start();
        Hold(@"docs\sub", @"docs\sub\deep");
        await MarkAndWaitAsync("docs", mark);
        NothingWasTold();

        Hold(@"docs\sub", @"docs\sub\deep");
        ChangeSomethingIn("docs");
        await MarkAndWaitAsync("other", mark);
        Assert.Equal(1, TimesActedOn("docs"));
        Assert.Equal((true, true), (_reads.IsHeld(At(@"docs\sub")), _reads.IsHeld(At(@"docs\sub\deep"))));
        NothingWasTold();

        // Asked for again, it is done again.
        await MarkAndWaitAsync("docs", mark == PinMark.Keep ? PinMark.Free : PinMark.Keep);
        await MarkAndWaitAsync("docs", mark);
        Assert.Equal(3, TimesActedOn("docs"));
    }

    /// <summary>A mark from before the last stop is no request; one set while the service was stopped is.</summary>
    [Fact]
    public async Task AfterARestart_OnlyAMarkSetMeanwhile_IsActedOn()
    {
        Start();
        await MarkAndWaitAsync("docs", PinMark.Free);
        await MarkAndWaitAsync("other", PinMark.Free);
        await StopAsync();
        _logged.Clear();

        Mark("other", PinMark.Keep);
        Start();
        ChangeSomethingIn("docs");
        var acted = ActedOn("other");
        ChangeSomethingIn("other");
        await acted.WaitAsync(Timeout);
        Assert.Equal(0, TimesActedOn("docs"));
    }

    /// <summary>
    /// The service stops when the first file of a folder was freed: the others
    /// are at the first change in the folder after the next start. (A file that
    /// was not sent, as a plain one, is freed once it is, by its own mark.)
    /// </summary>
    [Fact]
    public async Task AMarkTheServiceStoppedOn_IsActedOnAgain_UntilItIsThrough()
    {
        string[] files = [At(@"docs\a.txt"), At(@"docs\sub\b.txt"), At(@"docs\sub\deep\c.txt")];
        foreach (var file in files)
        {
            File.WriteAllText(file, "file");
        }

        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopped = new ManualResetEventSlim();
        _atMessage = message =>
        {
            if (message.Contains("has changes that are not on the server yet", StringComparison.Ordinal))
            {
                first.TrySetResult();
                stopped.Wait(Timeout);
            }
        };
        var engine = Start();
        Mark("docs", PinMark.Free);
        await first.Task.WaitAsync(Timeout);
        _engine = null;
        await engine.DisposeAsync();
        stopped.Set();
        await engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.Single(files, HasOwnMark);

        _atMessage = null;
        engine = Start();
        var acted = ActedOn("docs");
        ChangeSomethingIn("docs");
        await acted.WaitAsync(Timeout);
        await engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Assert.All(files, file => Assert.True(HasOwnMark(file), $"'{file}' was left out."));

        // All through now: no request after the next start.
        await StopAsync();
        _logged.Clear();
        Start();
        ChangeSomethingIn("docs");
        await MarkAndWaitAsync("other", PinMark.Free);
        Assert.Equal(0, TimesActedOn("docs"));
    }

    /// <summary>Windows gives a folder the mark of the one it is made in or moved to: that is no request, and its files get none.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderThatIsNewInAMarkedOne_IsNotActedOn_UntilItIsMarkedItself(bool moved)
    {
        Start();
        await MarkAndWaitAsync("docs", PinMark.Free);
        if (moved)
        {
            Directory.Move(At("other"), At(@"docs\new"));
        }
        else
        {
            Directory.CreateDirectory(At(@"docs\new"));
        }

        Assert.True(HasOwnMark(At(@"docs\new")), "Windows did not give it the mark.");
        var file = At(@"docs\new\file.txt");
        File.WriteAllText(file, "file");
        ChangeSomethingIn(@"docs\new");
        Directory.CreateDirectory(At("next"));
        await MarkAndWaitAsync("next", PinMark.Free); // at once: maybe before it is seen that it was made
        Assert.Equal(0, TimesActedOn("docs/new"));
        Assert.False(HasOwnMark(file));

        await MarkAndWaitAsync("docs/new", PinMark.Keep);
        await MarkAndWaitAsync("docs/new", PinMark.Free);
        Assert.Equal(2, TimesActedOn("docs/new"));
    }

    /// <summary>A new folder has not the mark of the one that had its name before: marked as that was, it is gone through.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewFolderUnderTheNameOfAMarkedOne_IsActedOn(bool renamed)
    {
        Start();
        await MarkAndWaitAsync("other", PinMark.Free);
        if (renamed)
        {
            Directory.Move(At("other"), At("aside"));
            Directory.CreateDirectory(At("made"));
            Directory.Move(At("made"), At("other"));
        }
        else
        {
            Directory.Delete(At("other"));
            Directory.CreateDirectory(At("other"));
        }

        await MarkAndWaitAsync("docs", PinMark.Free); // what was done before is seen by then
        await MarkAndWaitAsync("other", PinMark.Free);
        Assert.Equal(2, TimesActedOn("other"));
    }

    /// <summary>
    /// The server deleted a folder: it goes with all the folders in it, a
    /// read-only one too, and none of them is told as read.
    /// </summary>
    [Fact]
    public void AFolderTheServerDeleted_IsRemoved_AndIsNoRead()
    {
        var engine = Start();
        File.SetAttributes(At(@"docs\sub\deep"), File.GetAttributes(At(@"docs\sub\deep")) | FileAttributes.ReadOnly);
        Hold("docs", @"docs\sub", @"docs\sub\deep", "other");
        engine.ApplyServerDirectoryDelete(_store.GetByRemotePath("docs/")!, DateTimeOffset.UtcNow);
        Assert.False(Directory.Exists(At("docs")));
        Assert.Equal("other/", Assert.Single(_store.GetDirectories()).RemotePath);
        Assert.True(_reads.IsHeld(At("other")));
        NothingWasTold();
    }

    /// <summary>
    /// Nor is the folder it was in, in which it is looked up to be deleted.
    /// Each is held anew before: what was still to be told of it by then would
    /// have it let go otherwise, and the read not told.
    /// </summary>
    [Fact]
    public void AFolderTheServerDeleted_IsNoReadOfTheOneItWasIn()
    {
        var engine = Start();
        string[] folders = ["docs", @"docs\sub", @"docs\sub\deep"];
        Hold(folders);
        foreach (var folder in folders)
        {
            Directory.GetFileSystemEntries(At(folder));
            Assert.True(_read.TryTake(out var told, Timeout));
            Assert.Equal(At(folder), told);
        }

        Hold(folders);
        engine.ApplyServerDirectoryDelete(_store.GetByRemotePath("docs/sub/")!, DateTimeOffset.UtcNow);
        Assert.Equal((true, false), (Directory.Exists(At("docs")), Directory.Exists(At(@"docs\sub"))));
        NothingWasTold();
    }

    /// <summary>...but for a file with changes that were not sent (as a plain one is), read-only or not, and the folders it is in.</summary>
    [Fact]
    public void WhatWasNotSent_StaysInAFolderTheServerDeleted_AndIsNoRead()
    {
        File.WriteAllText(At(@"docs\sub\edited.txt"), "edited");
        File.SetAttributes(At(@"docs\sub\edited.txt"), FileAttributes.ReadOnly);
        File.SetAttributes(At(@"docs\sub\deep"), File.GetAttributes(At(@"docs\sub\deep")) | FileAttributes.ReadOnly);
        var engine = Start();
        Hold("docs", @"docs\sub", @"docs\sub\deep");
        engine.ApplyServerDirectoryDelete(_store.GetByRemotePath("docs/")!, DateTimeOffset.UtcNow);
        Assert.Equal([At(@"docs\sub"), At(@"docs\sub\edited.txt")], Directory.EnumerateFileSystemEntries(At("docs"), "*", SearchOption.AllDirectories));
        Assert.Equal("edited", File.ReadAllText(At(@"docs\sub\edited.txt")));
        Assert.True(File.GetAttributes(At(@"docs\sub\edited.txt")).HasFlag(FileAttributes.ReadOnly));
        NothingWasTold();
    }

    /// <summary>S3 has no empty folders: whether one here is empty is looked at each time the folder above it is listed.</summary>
    [Fact]
    public void WhetherAFolderIsEmpty_IsNoRead()
    {
        var engine = Start();
        engine.RemoteKeepsEmptyFolders = false;
        Hold("docs", "other");
        Assert.True(engine.IsEmptyFolderTheServerCannotKeep(_store.GetByRemotePath("other/")!));
        Assert.False(engine.IsEmptyFolderTheServerCannotKeep(_store.GetByRemotePath("docs/")!));
        NothingWasTold();
    }
}
