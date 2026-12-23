using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;

namespace OpenCfDrive.Tests;

/// <summary>
/// Being told that a program lists a folder, on plain folders: which reads are
/// told, and above all that no program notices. The clock is the test's, so a
/// folder that was let go is held again when the test says so.
/// </summary>
public sealed class FolderReadsTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly string _root = Directory.CreateTempSubdirectory("opencfdrive-reads-").FullName;
    private readonly ManualTime _time = new();
    private readonly BlockingCollection<string> _read = [];
    private readonly FolderReads _reads;

    public FolderReadsTests()
    {
        Directory.CreateDirectory(At(@"a\b"));
        File.WriteAllText(At(@"a\file.txt"), "file");
        File.WriteAllText(At(@"a\b\file.txt"), "file");
        _reads = new FolderReads(time: _time, whileScreenIsOff: true);
        _reads.Read += _read.Add;
    }

    public void Dispose()
    {
        _reads.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string At(string path) => Path.Combine(_root, path);

    /// <summary>Lists the folder as another program does: this process is as much a stranger to the oplock.</summary>
    private static int List(string folder) => Directory.GetFileSystemEntries(folder).Length;

    private void Told(string folder)
    {
        Assert.True(_read.TryTake(out var told, Timeout), $"Reading '{folder}' was not told.");
        Assert.Equal(folder, told);
    }

    /// <summary>Nothing was told but the read of a folder made for this: what came before it would be told before it.</summary>
    private void NothingWasTold()
    {
        var marker = Directory.CreateDirectory(At($"marker{Guid.NewGuid():N}")).FullName;
        using var other = new FolderReads(time: _time, whileScreenIsOff: true);
        using var told = new BlockingCollection<string>();
        other.Read += told.Add;
        other.Follow([marker]);
        Assert.True(other.IsHeld(marker));
        List(marker);
        Assert.True(told.TryTake(out _, Timeout));
        Assert.Empty(_read);
    }

    private void Follow(params string[] folders)
    {
        _reads.Follow(folders);
        Assert.All(folders, folder => Assert.True(_reads.IsHeld(folder), $"'{folder}' is not held."));
    }

    [Fact]
    public void AFolderAProgramLists_IsTold_AndTheProgramGetsTheList()
    {
        Follow(At("a"), At(@"a\b"));
        Assert.Equal(2, List(At("a")));
        Told(At("a"));
        Assert.False(_reads.IsHeld(At("a")));
        Assert.True(_reads.IsHeld(At(@"a\b")));
        Assert.Equal(1, List(At(@"a\b")));
        Told(At(@"a\b"));
        NothingWasTold();
    }

    /// <summary>At once it is not: what the first read has looked at need not be again, and the program may still read.</summary>
    [Fact]
    public void AFolderThatWasRead_IsToldAgain_ButNotAtOnce()
    {
        Follow(At("a"));
        List(At("a"));
        Told(At("a"));
        List(At("a"));
        _reads.Follow([At("a")]);
        Assert.False(_reads.IsHeld(At("a")));
        NothingWasTold();

        _time.Pass(FolderReads.AfterARead);
        _time.Fire();
        Assert.True(_reads.IsHeld(At("a")));
        List(At("a"));
        Told(At("a"));
    }

    [Fact]
    public void WhatIsDoneInAFolder_OrToIt_Works_AndIsNoRead()
    {
        Follow(At("a"), At(@"a\b"));
        File.WriteAllText(At(@"a\b\new.txt"), "new");
        File.AppendAllText(At(@"a\file.txt"), "more");
        Assert.True(File.GetAttributes(At("a")).HasFlag(FileAttributes.Directory));
        Assert.True(File.Exists(At(@"a\b\file.txt")));
        Again(At("a"), At(@"a\b"));
        Directory.Move(At("a"), At("renamed")); // with one that is held in it
        Again(At("renamed"), At(@"renamed\b"));
        File.Delete(At(@"renamed\b\file.txt"));
        File.Delete(At(@"renamed\b\new.txt"));
        Again(At("renamed"), At(@"renamed\b"));
        Directory.Delete(At(@"renamed\b"));
        Assert.False(Directory.Exists(At(@"renamed\b")));
        NothingWasTold();

        void Again(params string[] folders)
        {
            _time.Pass(FolderReads.AfterAChange);
            _reads.FollowUntilHeld(_time, folders);
        }
    }

    [Fact]
    public void AWholeTree_CanBeDeleted()
    {
        Follow(At("a"), At(@"a\b"));
        Directory.Delete(At("a"), recursive: true);
        Assert.False(Directory.Exists(At("a")));
    }

    /// <summary>
    /// Renaming a folder has Windows ask for each one held below it, and it
    /// refuses the rename where one is held again before it is through. With
    /// the real clock, as that is what holds them again.
    /// </summary>
    [Fact]
    public void AFolderAboveManyThatAreHeld_CanBeRenamed()
    {
        var folders = Enumerable.Range(0, 2000).Select(i => Directory.CreateDirectory(At($@"many\d{i}")).FullName).ToList();
        using var reads = new FolderReads(whileScreenIsOff: true);
        reads.Follow(folders);
        Assert.All(folders, folder => Assert.True(reads.IsHeld(folder)));
        Directory.Move(At("many"), At("renamed"));
        Assert.Equal(folders.Count, List(At("renamed")));
    }

    /// <summary>No folder is taken for a while after one was changed: it may be a folder above both that is.</summary>
    [Fact]
    public void AfterAChangeInOneFolder_NoOtherIsTaken_ForAWhile()
    {
        Directory.CreateDirectory(At("other"));
        Follow(At("a"));
        File.WriteAllText(At(@"a\new.txt"), "new");
        Exclusive(At("a")); // Windows waits with this until it is let go, but not with a new file
        _reads.Follow([At("a"), At("other")]);
        Assert.False(_reads.IsHeld(At("other")));

        _time.Pass(FolderReads.AfterAChange);
        _time.Fire();
        Assert.True(_reads.IsHeld(At("other")));
        Assert.True(_reads.IsHeld(At("a")));
    }

    /// <summary>...and where many are changed at once, all are let go, and stay so for longer.</summary>
    [Fact]
    public void ManyChangedAtOnce_HaveAllLetGo_AndHeldAgainLater()
    {
        var folders = Enumerable.Range(0, FolderReads.Many).Select(i => Directory.CreateDirectory(At($"d{i}")).FullName).ToList();
        Follow([.. folders, At("a")]);
        foreach (var folder in folders)
        {
            Assert.True(_reads.IsHeld(At("a")));
            File.WriteAllText(Path.Combine(folder, "new.txt"), "new");
            Exclusive(folder); // as above: it is let go by now
        }

        Assert.False(_reads.IsHeld(At("a")));
        _time.Pass(FolderReads.AfterAChange);
        _reads.Follow([At("a")]);
        Assert.False(_reads.IsHeld(At("a")));

        _time.Pass(FolderReads.AfterMany);
        _time.Fire();
        Assert.True(_reads.IsHeld(At("a")));
        NothingWasTold();
    }

    /// <summary>
    /// A program lists a folder at the very moment it is taken hold of, or let
    /// go: it is never told that the folder is in use, and never kept waiting.
    /// </summary>
    [Fact]
    public void ProgramsThatListAFolderAllTheTime_AreNeverRefused()
    {
        var folder = At("a");
        var errors = new ConcurrentBag<int>();
        var stop = false;
        var lists = new long[2];
        var readers = Enumerable.Range(0, lists.Length).Select(reader => new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                var error = TryList(folder);
                if (error != 0)
                {
                    errors.Add(error);
                }

                Interlocked.Increment(ref lists[reader]);
            }
        })).ToList();
        readers.ForEach(reader => reader.Start());

        // As often as it takes for some to be read while held, whoever is quicker.
        var clock = Stopwatch.StartNew();
        var told = 0;
        while (told < 200 && clock.Elapsed < Timeout)
        {
            _reads.Follow([folder]);
            _time.Pass(FolderReads.AfterARead);
            while (_read.TryTake(out _))
            {
                told++;
            }
        }

        Volatile.Write(ref stop, true);
        Assert.All(readers, reader => Assert.True(reader.Join(Timeout), "A program still waits for the folder."));
        Assert.Empty(errors);
        Assert.All(lists, count => Assert.True(count > 0));
        Assert.True(told > 0, "The folder was never held while it was listed.");
    }

    /// <summary>A window or a command prompt has it open: it is left alone, and followed once that is over.</summary>
    [Fact]
    public void AFolderThatIsOpenInAProgram_IsNotHeld_UntilItIsClosed()
    {
        using (var watcher = new FileSystemWatcher(At("a")) { EnableRaisingEvents = true })
        {
            _reads.Follow([At("a")]);
            Assert.False(_reads.IsHeld(At("a")));
            Assert.Equal(2, List(At("a")));
        }

        NothingWasTold();
        _time.Pass(FolderReads.AfterARead);
        _time.Fire();
        Assert.True(_reads.IsHeld(At("a")));
    }

    [Fact]
    public void WhileThisProcessReadsOneFolder_ItIsNotTold_ButOthersAre()
    {
        Directory.CreateDirectory(At("other"));
        Follow(At(@"a\b"), At("other"));
        using (_reads.LetGoOf(At(@"a\b")))
        {
            using (_reads.LetGoOf(At(@"a\b")))
            {
                List(At(@"a\b"));
            }

            _reads.Follow([At(@"a\b"), At("other")]);
            List(At(@"a\b"));
            Assert.Equal((false, true), (_reads.IsHeld(At(@"a\b")), _reads.IsHeld(At("other"))));
        }

        NothingWasTold();
        List(At("other"));
        Told(At("other"));
        _time.Pass(FolderReads.AfterAChange);
        _time.Fire();
        Assert.True(_reads.IsHeld(At(@"a\b")));
    }

    /// <summary>...nor one below a folder it goes through, also one followed only since. Others are, whatever their name begins with.</summary>
    [Fact]
    public void WhileThisProcessGoesThroughAFolder_NoneInItIsTold_NorHeldAgain()
    {
        Directory.CreateDirectory(At("ab"));
        Directory.CreateDirectory(At(@"a\b\c"));
        Follow(At("a"), At(@"a\b"), At("ab"));
        using (_reads.LetGoUnder(At("a")))
        {
            Assert.Equal((false, false, true), (_reads.IsHeld(At("a")), _reads.IsHeld(At(@"a\b")), _reads.IsHeld(At("ab"))));
            _time.Pass(FolderReads.AfterARead);
            _reads.Follow([At("a"), At(@"a\b"), At(@"a\b\c"), At("ab")]);
            List(At("a"));
            List(At(@"a\b"));
            List(At(@"a\b\c"));
        }

        NothingWasTold();
        List(At("ab"));
        Told(At("ab"));
        _time.Pass(FolderReads.AfterAChange);
        _time.Fire();
        Assert.All(new[] { "a", @"a\b", @"a\b\c" }, folder => Assert.True(_reads.IsHeld(At(folder)), $"'{folder}' is not held again."));
    }

    [Fact]
    public void AFolderNotFollowedAnyMore_IsNotTold_NorOneThatIsGone()
    {
        Follow(At("a"), At(@"a\b"));
        _reads.Follow([At("a"), At("gone")]);
        List(At(@"a\b"));
        Assert.False(_reads.IsHeld(At("gone")));
        NothingWasTold();
    }

    /// <summary>
    /// Windows freezes programs in Modern Standby, and a frozen one could not
    /// let go: whoever lists the folder would wait until the PC is used again.
    /// </summary>
    [Fact]
    public void WhileTheScreenIsOff_NoFolderIsHeld()
    {
        Follow(At("a"), At(@"a\b"));
        _reads.Screen(off: true);
        _reads.Follow([At(@"a\b")]);
        Exclusive(At("a"));
        Exclusive(At(@"a\b"));

        _reads.Screen(off: false);
        _time.Fire();
        Assert.True(_reads.IsHeld(At(@"a\b")));
        List(At(@"a\b"));
        Told(At(@"a\b"));
    }

    [Fact]
    public void WhileThisProcessReadsTheFolders_NoneIsTold()
    {
        Follow(At("a"), At(@"a\b"));
        using (_reads.LetGo())
        {
            using (_reads.LetGo())
            {
                List(At("a"));
            }

            List(At(@"a\b"));
            Exclusive(At(@"a\b"));
        }

        Assert.True(_reads.IsHeld(At(@"a\b")));
        NothingWasTold();
    }

    [Fact]
    public void Disposed_ItHoldsNothing()
    {
        Follow(At("a"), At(@"a\b"));
        _reads.Dispose();
        Exclusive(At("a"));
        Exclusive(At(@"a\b"));
        _reads.Follow([At("a")]);
        _reads.Dispose();
        Exclusive(At("a"));
    }

    /// <summary>Windows says at once whether the screen is on. Where it does not say, no folder is held.</summary>
    [Fact]
    public void WindowsTellsOfTheScreen()
    {
        using var told = new ManualResetEventSlim();
        using var following = DisplayState.Follow(_ => told.Set(), log: null);
        Assert.NotNull(following);
        Assert.True(told.Wait(Timeout));
    }

    /// <summary>Nobody has the folder open: it can be opened for one alone, without anyone being asked for it.</summary>
    private static void Exclusive(string folder)
    {
        var handle = CreateFileW(folder, 0x1, 0, 0, 3, 0x02000000 | 0x00040000, 0);
        var error = Marshal.GetLastWin32Error();
        Assert.False(handle == -1, $"'{folder}' is open: {error}.");
        CloseHandle(handle);
    }

    /// <summary>Lists the folder with the call every program ends up in; the error, or 0.</summary>
    private static int TryList(string folder)
    {
        var found = FindFirstFileW(folder + @"\*", new byte[592]);
        if (found == -1)
        {
            return Marshal.GetLastWin32Error();
        }

        FindClose(found);
        return 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(string name, int access, int share, nint security, int disposition, int flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstFileW(string pattern, byte[] data);

    [DllImport("kernel32.dll")]
    private static extern bool FindClose(nint find);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
