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
public sealed class OwnFolderReadsTests : IAsyncDisposable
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

    public async ValueTask DisposeAsync()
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
        _reads.Read += _read.Add;
        _engine = new CloudSyncEngine(
            Path.Combine(_folder, "drive"), "none:", new RcloneEndpoint("http://127.0.0.1:1"), _store.DbPath, Log,
            folderChanged: _ => { }, itemChanged: _ => { }, windows: new TestWindows(), reads: _reads);
        _engine.StartWatcher();
        return _engine;
    }

    private async Task StopAsync()
    {
        if (_engine is { } engine)
        {
            _engine = null;
            await engine.DisposeAsync();
        }
    }

    private void Log(string message)
    {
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
        var acted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaited[acted] = $"'{folder}' was marked";
        Mark(folder, mark);
        await acted.Task.WaitAsync(Timeout);
    }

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
        var acted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaited[acted] = "Always keep on this device: 'other' was marked";
        ChangeSomethingIn("other");
        await acted.Task.WaitAsync(Timeout);
        Assert.Equal(0, TimesActedOn("docs"));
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
