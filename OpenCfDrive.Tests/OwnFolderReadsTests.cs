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
    private const FileAttributes Keep = CloudSyncEngine.PinnedAttribute;
    private const FileAttributes Free = CloudSyncEngine.UnpinnedAttribute;
    private const FileAttributes Marks = Keep | Free;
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
            await MarkAndWaitAsync(last, Free);
            await engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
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
    private void Mark(string folder, FileAttributes mark) =>
        File.SetAttributes(At(folder), (File.GetAttributes(At(folder)) & ~Marks) | mark);

    /// <summary>
    /// ...and waits until that is acted on, to the end (it writes marks, too):
    /// all that was done in the drive before it was seen by then.
    /// </summary>
    private async Task MarkAndWaitAsync(string folder, FileAttributes mark)
    {
        var acted = ActedOn(folder);
        Mark(folder, mark);
        await acted.WaitAsync(Timeout);
        await _engine!.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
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
    [InlineData(Keep)]
    [InlineData(Free)]
    public async Task AFolderThatIsMarked_IsGoneThroughOnce_AndWhatChangesInItLaterIsNoRequest(FileAttributes mark)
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
        await MarkAndWaitAsync("docs", mark == Keep ? Free : Keep);
        await MarkAndWaitAsync("docs", mark);
        Assert.Equal(3, TimesActedOn("docs"));
    }

    /// <summary>
    /// "Free up space" is over for a folder once it was acted on: neither it nor
    /// a folder in it has the mark any more, so none that is made in it or moved
    /// there gets it from Windows, and it can be asked for again. A file the
    /// server does not have stays, and has the mark now: it is still to be freed.
    /// </summary>
    [Fact]
    public async Task AFolderThatWasFreed_IsAsAnyOther()
    {
        var file = At(@"docs\sub\file.txt");
        File.WriteAllText(file, "file");
        Mark(@"docs\sub", Free); // before the drive is watched: nothing tells of it
        Mark(@"docs\sub\deep", Free);
        var engine = Start();
        await MarkAndWaitAsync("docs", Free);
        await engine.WhenMarksAreActedOnAsync().WaitAsync(Timeout);
        Directory.CreateDirectory(At(@"docs\new"));
        Directory.Move(At("other"), At(@"docs\moved"));
        Assert.DoesNotContain(new[] { "docs", @"docs\sub", @"docs\sub\deep", @"docs\new", @"docs\moved" }.Select(At), HasOwnMark);
        Assert.True(HasOwnMark(file));
        Assert.Equal("file", File.ReadAllText(file));

        await MarkAndWaitAsync("docs", Free);
        Assert.Equal(2, TimesActedOn("docs"));
    }

    /// <summary>What a junction in the folder leads to is not in the folder: it is neither freed nor marked.</summary>
    [Fact]
    public async Task WhatALinkInAFreedFolderLeadsTo_IsLeftAlone()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere", "folder")).FullName;
        var file = Path.Combine(elsewhere, "file.txt");
        File.WriteAllText(file, "file");
        File.SetAttributes(elsewhere, File.GetAttributes(elsewhere) | Free);
        using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/d /c mklink /J \"{At(@"docs\link")}\" \"{Path.Combine(_folder, "elsewhere")}\"") { CreateNoWindow = true })!)
        {
            await link.WaitForExitAsync().WaitAsync(Timeout);
        }

        try
        {
            Assert.True(File.Exists(At(@"docs\link\folder\file.txt")));
            Start();
            await MarkAndWaitAsync("docs", Free);
            Assert.Equal((false, false, true), (HasOwnMark(At("docs")), HasOwnMark(file), HasOwnMark(elsewhere)));
        }
        finally
        {
            Directory.Delete(At(@"docs\link")); // the link only
        }
    }

    /// <summary>
    /// An empty file has nothing to free: its mark goes, or it would be freed
    /// one day, once something was written to it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEmptyFile_HasNoMark_OnceItsFolderWasFreed(bool markedItself)
    {
        var file = At(@"docs\empty.txt");
        File.WriteAllText(file, "");
        if (markedItself)
        {
            Mark(@"docs\empty.txt", Free);
        }

        Start();
        await MarkAndWaitAsync("docs", Free);
        Assert.False(HasOwnMark(file));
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
