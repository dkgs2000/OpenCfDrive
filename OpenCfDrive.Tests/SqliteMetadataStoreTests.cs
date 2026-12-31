using Microsoft.Data.Sqlite;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

public class SqliteMetadataStoreTests
{
    private static string TempDbPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "opencfdrive-db", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "test.db");
    }

    [Fact]
    public void Initialize_CreatesSchema()
    {
        var path = TempDbPath();
        var store = new SqliteMetadataStore(path);
        store.Initialize();

        Assert.True(File.Exists(path));

        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('Files');";
        using var reader = command.ExecuteReader();

        var columns = new List<string>();
        while (reader.Read())
        {
            columns.Add(reader.GetString(0));
        }

        Assert.Contains("RemotePath", columns);
        Assert.Contains("FileIdentity", columns);
        Assert.Contains("FileId", columns);
        Assert.Contains("IsHydrated", columns);
        Assert.Contains("InSync", columns);
    }

    /// <summary>A new drive gets a new database; the next start opens that one.</summary>
    [Fact]
    public void Open_MakesOneForANewDrive_AndOpensItAgain()
    {
        var path = TempDbPath();
        Assert.Equal("box:", SqliteMetadataStore.Open(path, isDrive: false, "box:").Remote);

        Assert.Equal("box:", SqliteMetadataStore.Open(path, isDrive: true, "box:").Remote);
    }

    /// <summary>
    /// A database is about one remote's files. With another remote, the drive
    /// would delete here what that one does not have, so it is not opened, and
    /// still says whose it is. The message names both, for the user to choose.
    /// </summary>
    [Theory]
    [InlineData("nas:")]
    [InlineData("box:photos")]
    [InlineData("Box:")]
    public void Open_WithAnotherRemote_IsAnError_AndChangesNothing(string other)
    {
        var path = TempDbPath();
        SqliteMetadataStore.Open(path, isDrive: false, "box:");

        var error = Assert.Throws<InvalidDataException>(() => SqliteMetadataStore.Open(path, isDrive: true, other));

        Assert.Contains("belongs to box:", error.Message);
        Assert.Contains($"not to {other}", error.Message);
        Assert.Equal("box:", SqliteMetadataStore.Open(path, isDrive: true, "box:").Remote);
    }

    /// <summary>One made for a folder that starts anew does not say whose it is until the drive starts.</summary>
    [Fact]
    public void Open_OfOneWithoutARemote_TakesTheDrives()
    {
        var path = TempDbPath();
        new SqliteMetadataStore(path).Initialize();
        Assert.Null(new SqliteMetadataStore(path).Remote);

        Assert.Equal("nas:", SqliteMetadataStore.Open(path, isDrive: true, "nas:").Remote);
    }

    /// <summary>
    /// A drive whose database is gone (an empty file is one that was cut off)
    /// or does not open must not start with an empty one: that knows nothing
    /// of the files here, and old ones would go over newer ones on the server.
    /// </summary>
    [Theory]
    [InlineData(null, "is missing")]
    [InlineData("", "is missing")]
    [InlineData("this is no database, but it is long enough to have been one", "could not be opened")]
    public void Open_OfADriveWithoutItsDatabase_IsAnError_AndMakesNone(string? content, string says)
    {
        var path = TempDbPath();
        if (content is not null)
        {
            File.WriteAllText(path, content);
        }

        var error = Assert.Throws<InvalidDataException>(() => SqliteMetadataStore.Open(path, isDrive: true, "box:"));

        Assert.Contains(says, error.Message);
        Assert.Contains(path, error.Message);
        SqliteConnection.ClearAllPools(); // the failed one still has the file open
        Assert.Equal(content, File.Exists(path) ? File.ReadAllText(path) : null);
    }

    /// <summary>One another program keeps to itself is an error too.</summary>
    [Fact]
    public void Open_OfADatabaseInUse_IsAnError()
    {
        var path = TempDbPath();
        SqliteMetadataStore.Open(path, isDrive: false, "box:");
        SqliteConnection.ClearAllPools();
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = Assert.Throws<InvalidDataException>(() => SqliteMetadataStore.Open(path, isDrive: true, "box:"));
            Assert.Contains("could not be opened", error.Message);
        }

        SqliteMetadataStore.Open(path, isDrive: true, "box:");
    }

    /// <summary>What is in the folder, at any depth, but not in one whose name begins the same.</summary>
    [Fact]
    public void GetWithFileIdIn_IsWhatIsInTheFolder_WithAnId()
    {
        var store = SqliteMetadataStore.Open(TempDbPath(), isDrive: false, "box:");
        foreach (var path in new[] { "a/new/", "a/new/1.txt", "a/new/sub/2.txt", "a/new/no id.txt", "a/new 2/3.txt", "a/new.txt", "a/new0" })
        {
            store.UpsertFile(path, @"C:\drive\" + path, path, fileId: 0, isPlaceholder: true, isDirectory: path.EndsWith('/'), size: 1, modifiedUtc: null);
            if (path != "a/new/no id.txt")
            {
                store.SetFileId(path, 7);
            }
        }

        Assert.Equal(["a/new/1.txt", "a/new/sub/2.txt"], store.GetWithFileIdIn("a/new").Select(row => row.RemotePath).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Delete_RemovesADatabaseThatWasJustRead()
    {
        var path = TempDbPath();
        var store = new SqliteMetadataStore(path);
        store.Initialize();
        store.Remote = "box:";
        Assert.Equal("box:", store.Remote);
        Assert.Equal(0, store.Count());

        // And what was downloaded for that drive and not put in place yet.
        var downloads = Directory.CreateDirectory(SqliteMetadataStore.DownloadsFolder(path));
        File.WriteAllText(Path.Combine(downloads.FullName, "part"), "x");

        SqliteMetadataStore.Delete(path);

        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(downloads.FullName));
    }

    [Fact]
    public void SyncedLocalState_IsTheServersUntilAnUploadRecordsTheFilesOwn()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        var serverTime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1234567);

        // A placeholder made from the listing has the server's size and time.
        store.UpsertFile("a.txt", @"C:\drive\a.txt", "a.txt", 0, true, false, 10, serverTime, inSync: true);
        Assert.Equal<(long, DateTime)?>((10, serverTime.UtcDateTime), store.GetByRemotePath("a.txt")!.SyncedLocalState);

        // An upload records the file's own: the server stamps its time.
        var written = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(42);
        store.UpsertFile("a.txt", @"C:\drive\a.txt", "a.txt", 0, true, false, 12, serverTime.AddMinutes(1), inSync: true,
            localSize: 11, localWriteUtc: written);
        Assert.Equal<(long, DateTime)?>((11, written), store.GetByRemotePath("a.txt")!.SyncedLocalState);

        // A rename keeps it; a server update gives the file the server's again.
        store.RenameRemotePath("a.txt", "b.txt", @"C:\drive\b.txt", "b.txt");
        Assert.Equal<(long, DateTime)?>((11, written), store.GetByRemotePath("b.txt")!.SyncedLocalState);
        store.UpdateRemoteMetadata("b.txt", 20, serverTime.AddMinutes(2), dehydrated: true);
        Assert.Equal<(long, DateTime)?>((20, serverTime.AddMinutes(2).UtcDateTime), store.GetByRemotePath("b.txt")!.SyncedLocalState);

        // Without a server time there is nothing to compare with.
        store.UpsertFile("c.txt", @"C:\drive\c.txt", "c.txt", 0, true, false, 5, null, inSync: true);
        Assert.Null(store.GetByRemotePath("c.txt")!.SyncedLocalState);
    }

    /// <summary>
    /// A move is recorded once the server has made it over nothing: a row
    /// still at the new name is stale, and gives way (before, the unique
    /// path refused the move, and the placeholder kept an identity with no row).
    /// </summary>
    [Fact]
    public void ARename_OntoANameWithAStaleRow_TakesItsPlace()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        store.UpsertFile("a.txt", @"C:\drive\a.txt", "a.txt", 0, true, false, 1, null, inSync: true);
        store.UpsertFile("b.txt", @"C:\drive\b.txt", "b.txt", 0, true, false, 2, null, inSync: true);
        store.UpsertFile("d/x.txt", @"C:\drive\d\x.txt", "d/x.txt", 0, true, false, 3, null, inSync: true);
        store.UpsertFile("e/y.txt", @"C:\drive\e\y.txt", "e/y.txt", 0, true, false, 4, null, inSync: true);

        Assert.True(store.RenameRemotePath("a.txt", "b.txt", @"C:\drive\b.txt", "b.txt"));
        Assert.Null(store.GetByRemotePath("a.txt"));
        Assert.Equal(1, store.GetByRemotePath("b.txt")!.Size);
        Assert.Equal("b.txt", store.GetByRemotePath("b.txt")!.FileIdentity);

        store.RenameTree("d", "e", @"C:\drive\e");
        Assert.Equal(["e/x.txt"], store.GetTree("e").Select(r => r.RemotePath).ToArray());
        Assert.Empty(store.GetTree("d"));

        // The same move recorded again (its answer was lost, and the next
        // try found it made): nothing to move, and nothing goes.
        Assert.True(store.RenameRemotePath("a.txt", "b.txt", @"C:\drive\b.txt", "b.txt"));
        Assert.Equal(1, store.GetByRemotePath("b.txt")!.Size);
        store.RenameTree("d", "e", @"C:\drive\e");
        Assert.Equal(["e/x.txt"], store.GetTree("e").Select(r => r.RemotePath).ToArray());
    }

    /// <summary>
    /// Two files of the server whose names differ only in case are one path to
    /// Windows. A lookup finds the one that has exactly this name, and else
    /// the other.
    /// </summary>
    [Fact]
    public void ALookupByLocalPath_PrefersTheExactName()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        store.UpsertFile("README.txt", @"C:\drive\README.txt", "README.txt", 0, true, false, 1, null);
        store.UpsertFile("readme.txt", @"C:\drive\readme.txt", "readme.txt", 0, true, false, 2, null);

        Assert.Equal("readme.txt", store.GetByLocalPath(@"C:\drive\readme.txt")!.RemotePath);
        Assert.Equal("README.txt", store.GetByLocalPath(@"C:\drive\README.txt")!.RemotePath);
        store.DeleteByRemotePath("readme.txt");
        Assert.Equal("README.txt", store.GetByLocalPath(@"C:\drive\readme.txt")!.RemotePath);
    }

    /// <summary>
    /// A folder moved aside here under its conflict name, then moved there on
    /// the server: its rows' local paths follow their remote paths, whatever
    /// they held in between. They were cut at the length of the old name.
    /// </summary>
    [Fact]
    public void AFolderRenamedTwice_HasTheLocalPathsOfItsLastName()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        var drive = @"C:\drive";
        store.UpsertFile("Docs/", Path.Combine(drive, "Docs"), "Docs/", 0, true, true, 0, null);
        store.UpsertFile("Docs/sub/", Path.Combine(drive, "Docs", "sub"), "Docs/sub/", 0, true, true, 0, null);
        store.UpsertFile("Docs/sub/a.txt", Path.Combine(drive, "Docs", "sub", "a.txt"), "Docs/sub/a.txt", 0, true, false, 1, null);

        store.RenameTree("Docs", "Docs", Path.Combine(drive, "Documents"));
        const string aside = "Documents (conflicted copy 2026-12-21 120000)";
        store.RenameTree("Docs", aside, Path.Combine(drive, aside));

        Assert.Equal(
            [Path.Combine(drive, aside), Path.Combine(drive, aside, "sub"), Path.Combine(drive, aside, "sub", "a.txt")],
            store.GetTree(aside).OrderBy(r => r.RemotePath, StringComparer.Ordinal).Select(r => r.LocalPath));
        Assert.Empty(store.GetTree("Docs"));
    }

    /// <summary>
    /// The conflict copies are found by their own names, files and folders;
    /// not what is merely in such a folder. They are looked for at every sync
    /// run, so only they are read, not every row.
    /// </summary>
    [Fact]
    public void ConflictCopies_AreFoundByTheirNames_WithoutReadingEveryRow()
    {
        var path = TempDbPath();
        var store = new SqliteMetadataStore(path);
        store.Initialize();
        void Add(string remotePath) => store.UpsertFile(
            remotePath, Path.Combine(@"C:\drive", remotePath.TrimEnd('/').Replace('/', '\\')), remotePath, 0, true, remotePath.EndsWith('/'), 0, null);
        const string file = "docs/a (conflicted copy 2026-12-22 101500).txt";
        const string folder = "docs (conflicted copy 2026-12-22 101500)/";
        foreach (var remotePath in new[] { "docs/", "docs/a.txt", file, folder, folder + "b.txt" })
        {
            Add(remotePath);
        }

        Assert.Equal(
            [@"C:\drive\docs (conflicted copy 2026-12-22 101500)", @"C:\drive\docs\a (conflicted copy 2026-12-22 101500).txt"],
            store.GetConflictCopies().Order(StringComparer.Ordinal));

        store.RenameRemotePath(file, "docs/mine.txt", @"C:\drive\docs\mine.txt", "docs/mine.txt");
        Assert.Equal([@"C:\drive\docs (conflicted copy 2026-12-22 101500)"], store.GetConflictCopies());

        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var plan = connection.CreateCommand();
        plan.CommandText = "EXPLAIN QUERY PLAN SELECT LocalPath FROM Files WHERE instr(RemotePath, ' (conflicted copy ') > 0;";
        using var reader = plan.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Contains("idx_files_conflict_copies", reader.GetString(3), StringComparison.Ordinal);
    }

    [Fact]
    public void PendingChanges_AreKeptInOrder_OnceEach_AcrossReopening()
    {
        var path = TempDbPath();
        var store = new SqliteMetadataStore(path);
        store.Initialize();

        var delete = store.AddPendingChange(PendingChangeKind.Delete, "a.txt", @"C:\drive\a.txt");
        var rename = store.AddPendingChange(PendingChangeKind.Rename, "old/", @"C:\drive\old", @"C:\drive\new");
        Assert.Equal(delete, store.AddPendingChange(PendingChangeKind.Delete, "a.txt", @"C:\drive\a.txt"));
        Assert.NotEqual(delete, rename);

        var reopened = new SqliteMetadataStore(path);
        reopened.Initialize();
        var changes = reopened.GetPendingChanges();
        Assert.Equal([delete, rename], changes.Select(c => c.Id));
        Assert.Collection(
            changes,
            delete => Assert.Equal((PendingChangeKind.Delete, "a.txt", (string?)null), (delete.Kind, delete.RemotePath, delete.NewLocalPath)),
            rename => Assert.Equal((PendingChangeKind.Rename, "old/", @"C:\drive\new"), (rename.Kind, rename.RemotePath, rename.NewLocalPath)));

        reopened.RemovePendingChange(changes[0].Id);
        Assert.Equal("old/", Assert.Single(reopened.GetPendingChanges()).RemotePath);
    }

    [Fact]
    public void AListedMark_StaysWithTheFolder_ThroughAnUpsertAndARename()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        var now = DateTimeOffset.UtcNow;
        store.UpsertFile("docs/", @"C:\drive\docs", "docs/", 0, isPlaceholder: true, isDirectory: true, size: 0, modifiedUtc: now, inSync: true);
        store.UpsertFile("docs/a.txt", @"C:\drive\docs\a.txt", "docs/a.txt", 0, isPlaceholder: true, isDirectory: false, size: 1, modifiedUtc: now, inSync: true);

        Assert.False(store.WasListed("docs"));
        store.MarkListed("docs/a.txt"); // a file is never marked
        store.MarkListed("docs");
        Assert.True(store.WasListed("docs"));
        Assert.True(store.WasListed("docs/"));
        Assert.False(store.WasListed("docs/a.txt"));

        // Listed again by its parent: the folder row is written again, the mark stays.
        store.UpsertFile("docs/", @"C:\drive\docs", "docs/", 0, isPlaceholder: true, isDirectory: true, size: 0, modifiedUtc: now, inSync: true);
        Assert.True(store.WasListed("docs"));

        // Renamed here: the mark moves with it.
        store.RenameTree("docs", "papers", @"C:\drive\papers");
        Assert.True(store.WasListed("papers"));
        Assert.False(store.WasListed("docs"));
    }

    [Fact]
    public void Hashes_AreKept_UpdatedWithTheServersVersion_AndForgotten()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();

        store.UpsertFile("a.txt", @"C:\drive\a.txt", "a.txt", 0, true, false, 5, DateTimeOffset.UtcNow, hash: "md5:aa");
        store.UpsertFile("b.txt", @"C:\drive\b.txt", "b.txt", 0, true, false, 5, DateTimeOffset.UtcNow);
        Assert.Equal("md5:aa", store.GetByRemotePath("a.txt")?.Hash);
        Assert.Null(store.GetByRemotePath("b.txt")?.Hash);

        store.UpdateRemoteMetadata("a.txt", 6, DateTimeOffset.UtcNow, dehydrated: true, hash: "md5:bb");
        store.SetHash("b.txt", "md5:cc");
        Assert.Equal("md5:bb", store.GetByRemotePath("a.txt")?.Hash);
        Assert.Equal("md5:cc", store.GetByRemotePath("b.txt")?.Hash);

        store.ClearHashes();
        Assert.Null(store.GetByRemotePath("a.txt")?.Hash);
        Assert.Null(store.GetByRemotePath("b.txt")?.Hash);
    }

    [Fact]
    public void GetDirectories_ReturnsOnlyFolders()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        store.UpsertFile("docs/", @"C:\drive\docs", "docs/", 0, true, true, 0, null);
        store.UpsertFile("docs/a.txt", @"C:\drive\docs\a.txt", "docs/a.txt", 0, true, false, 1, null);

        Assert.Equal("docs/", Assert.Single(store.GetDirectories()).RemotePath);
    }

    [Fact]
    public void Upsert_AndLookups_RoundTrip()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();

        store.UpsertFile(
            remotePath: "folder/file.txt",
            localPath: @"C:\root\folder\file.txt",
            fileIdentity: "folder/file.txt",
            fileId: 0x1234_5678_9ABC,
            isPlaceholder: true,
            isDirectory: false,
            size: 4096,
            modifiedUtc: DateTimeOffset.UtcNow);

        var byRemote = store.GetByRemotePath("folder/file.txt");
        Assert.NotNull(byRemote);
        Assert.Equal(0x1234_5678_9ABC, byRemote!.FileId);
        Assert.True(byRemote.IsPlaceholder);

        var byLocal = store.GetByLocalPath(@"C:\ROOT\folder\file.txt");
        Assert.NotNull(byLocal);
    }

    [Fact]
    public void Upsert_IsIdempotentPerRemotePath()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();

        store.UpsertFile("a.txt", @"C:\root\a.txt", "a.txt", 1, true, false, 10, null);
        store.UpsertFile("a.txt", @"C:\root\a.txt", "a.txt", 2, true, false, 20, null);

        var all = store.GetAll();
        Assert.Single(all);
        Assert.Equal(2, all[0].FileId);
        Assert.Equal(20, all[0].Size);
    }

    [Fact]
    public void Initialize_KeepsTheDatabaseInWalMode_AsNextcloudDoes()
    {
        var path = TempDbPath();
        new SqliteMetadataStore(path).Initialize();

        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", command.ExecuteScalar() as string);
    }

    [Fact]
    public void UpsertFiles_WritesEveryRow_AndUpdatesTheOnesItHas()
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        var serverTime = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var written = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        store.UpsertFile("photos/IMG_00001.jpg", @"C:\drive\photos\IMG_00001.jpg", "photos/IMG_00001.jpg", 7, false, false, 1, null);

        // What a listing of a folder of 10,000 files writes, in one call.
        var rows = Enumerable.Range(1, 10_000)
            .Select(i => new FileRow(
                $"photos/IMG_{i:D5}.jpg",
                $@"C:\drive\photos\IMG_{i:D5}.jpg",
                FileIdentity: $"photos/IMG_{i:D5}.jpg",
                FileId: 0,
                IsPlaceholder: true,
                IsDirectory: false,
                Size: i,
                ModifiedUtc: serverTime,
                InSync: true,
                Hash: i % 2 == 0 ? $"md5:{i}" : null))
            .Append(new FileRow("photos/sub/", @"C:\drive\photos\sub", "photos/sub/", 0, true, true, 0, serverTime, InSync: true,
                LocalSize: 3, LocalWriteUtc: written))
            .ToList();
        store.UpsertFiles(rows);
        store.UpsertFiles([]);

        Assert.Equal(10_001, store.Count());
        var updated = store.GetByRemotePath("photos/IMG_00001.jpg")!;
        Assert.Equal((0L, true, true, 1L, (string?)null), (updated.FileId, updated.IsPlaceholder, updated.InSync, updated.Size, updated.Hash));
        var last = store.GetByRemotePath("photos/IMG_10000.jpg")!;
        Assert.Equal((10_000L, "md5:10000", serverTime.UtcDateTime), (last.Size, last.Hash, DateTime.Parse(last.ModifiedUtc!, null, System.Globalization.DateTimeStyles.RoundtripKind)));
        var folder = store.GetByRemotePath("photos/sub/")!;
        Assert.True(folder.IsDirectory);
        Assert.Equal<(long, DateTime)?>((3, written), folder.SyncedLocalState);
        Assert.Equal(10_001, store.GetChildren("photos").Count);
    }

    /// <summary>
    /// What is directly in a folder, also where names sort just before or
    /// after what is in another one, and where a folder has no row of its own.
    /// </summary>
    [Theory]
    [InlineData("", "a!,a.txt,a/,a0,b/,ab/,z.txt,\u05d0/")]
    [InlineData("a", "a/!,a/b/,a/b.txt,a/b0,a/%,a/\U0001F600.txt")]
    [InlineData("a/b", "a/b/c.txt,a/b/d/")]
    [InlineData("a/b/d", "")]
    [InlineData("b", "b/\U0010FFFFx.txt")] // the rest of it is in a folder that has no row
    [InlineData("b/c", "b/c/d.txt")]
    [InlineData("A", "")]
    [InlineData("nowhere", "")]
    public void GetChildren_AreThoseDirectlyInTheFolder(string folder, string expected)
    {
        var store = new SqliteMetadataStore(TempDbPath());
        store.Initialize();
        foreach (var path in new[]
                 {
                     "a!", "a.txt", "a/", "a0", "b/", "ab/", "z.txt", "\u05d0/", "\u05d0/x.txt", "a/!", "a/b/", "a/b.txt", "a/b0", "a/%", "a/\U0001F600.txt",
                     "a/b/c.txt", "a/b/d/", "ab/c.txt", "b/c/d.txt", "b/\U0010FFFFx.txt",
                 })
        {
            store.UpsertFile(path, @"C:\drive\" + path.Replace('/', '\\'), path, 0, true, path.EndsWith('/'), 0, null);
        }

        Assert.Equal(
            expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal),
            store.GetChildren(folder).Select(r => r.RemotePath).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A database v0.1.0 made, the first release: it gets the columns added
    /// since, keeps its rows, and loses the indexes no query uses any more.
    /// </summary>
    [Fact]
    public void Initialize_BringsADatabaseOfTheFirstReleaseUpToDate()
    {
        var path = TempDbPath();
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                CREATE TABLE Files (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RemotePath TEXT NOT NULL UNIQUE,
                    LocalPath TEXT NOT NULL,
                    FileIdentity TEXT NOT NULL DEFAULT '',
                    FileId INTEGER NOT NULL DEFAULT 0,
                    IsPlaceholder INTEGER NOT NULL DEFAULT 0,
                    IsHydrated INTEGER NOT NULL DEFAULT 0,
                    InSync INTEGER NOT NULL DEFAULT 0,
                    IsDirectory INTEGER NOT NULL DEFAULT 0,
                    Size INTEGER NOT NULL DEFAULT 0,
                    ModifiedUtc TEXT,
                    LocalSize INTEGER,
                    LocalWriteUtc INTEGER,
                    CreatedUtc TEXT NOT NULL DEFAULT (datetime('now'))
                );
                CREATE INDEX idx_files_remote_path ON Files(RemotePath);
                CREATE INDEX idx_files_local_path ON Files(LocalPath);
                CREATE INDEX idx_files_file_identity ON Files(FileIdentity);
                CREATE INDEX idx_files_file_id ON Files(FileId);
                INSERT INTO Files (RemotePath, LocalPath, FileIdentity, FileId, IsPlaceholder, Size)
                VALUES ('a.txt', 'C:\drive\a.txt', 'a.txt', 7, 1, 10);";
            command.ExecuteNonQuery();
        }

        var store = new SqliteMetadataStore(path);
        store.Initialize();

        var row = store.GetByRemotePath("a.txt")!;
        Assert.Equal((7L, 10L, (string?)null), (row.FileId, row.Size, row.Hash));
        Assert.False(store.WasListed("folder"));

        using var verify = new SqliteConnection($"Data Source={path}");
        verify.Open();
        using var indexes = verify.CreateCommand();
        indexes.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'Files' AND sql IS NOT NULL ORDER BY name;";
        using var reader = indexes.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        Assert.Equal(["idx_files_conflict_copies", "idx_files_local_path_nocase"], names);
    }
}
