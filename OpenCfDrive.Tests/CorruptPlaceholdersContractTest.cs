using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Items Windows writes unreadable ("The cloud file metadata is corrupt and
/// unreadable", 363) when it is given several in one call: once one has a
/// long identity, every later one with a shorter identity comes out so,
/// though the call reports success (pinned below, skipped on a Windows that
/// does not). Such an item can be
/// neither opened, listed, renamed nor deleted the usual way, and unregistering
/// cannot remove it. What is pinned: items are made one per call, which never
/// breaks one; an unreadable item is told apart and removed without admin
/// rights; unregistering removes them and finishes.
/// </summary>
public class CorruptPlaceholdersContractTest(ITestOutputHelper output)
{
    [SkippableFact]
    public void SeveralItemsInOneCall_AfterALongIdentity_AreUnreadable_MadeOnePerCall_NoneIs()
    {
        using var root = TestRoot.Start(output);
        var now = DateTimeOffset.UtcNow;
        PlaceholderEntry[] items =
        [
            new("long-folder", true, 0, now, CorruptPlaceholders.LongIdentity("long-folder/")),
            new("folder", true, 0, now, "folder/"),
            new("long-file.txt", false, 5, now, CorruptPlaceholders.LongIdentity("long-file.txt")),
            new("file.txt", false, 5, now, "file.txt"),
            new("another.txt", false, 5, now, "another.txt"),
        ];

        var inOneCall = Path.Combine(root.Path, "in-one-call");
        Directory.CreateDirectory(inOneCall);
        var broken = CorruptPlaceholders.CreateInOneCall(inOneCall, items);
        output.WriteLine($"In one call, unreadable: {string.Join(", ", broken.Select(Path.GetFileName))}");
        Skip.If(broken.Count == 0, CorruptPlaceholders.NotOnThisWindows);
        Assert.Equal(["folder", "file.txt", "another.txt"], broken.Select(Path.GetFileName!));

        var onePerCall = Path.Combine(root.Path, "one-per-call");
        var made = new CloudPlaceholderService().CreatePlaceholders(
            onePerCall,
            items.Select(i => new RcloneItemMetadata(i.FileIdentity, i.RelativeName, i.Size, i.ModifiedUtc, i.IsDirectory)).ToList());

        Assert.Equal(items.Length, made.Created);
        Assert.All(items, item => Assert.False(
            CloudPlaceholderService.IsCorrupt(Path.Combine(onePerCall, item.RelativeName)),
            $"'{item.RelativeName}' was made unreadable."));
    }

    /// <summary>A folder's listing for Windows (FETCH_PLACEHOLDERS) hands its items out one per call too.</summary>
    [SkippableFact]
    public void AListingForWindows_LeavesNoItemUnreadable()
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<PlaceholderEntry> listing =
        [
            new("long-folder", true, 0, now, CorruptPlaceholders.LongIdentity("listed/long-folder/")),
            new("folder", true, 0, now, "listed/folder/"),
            new("long-file.txt", false, 5, now, CorruptPlaceholders.LongIdentity("listed/long-file.txt")),
            new("file.txt", false, 5, now, "listed/file.txt"),
        ];
        using var root = TestRoot.Start(output, directory => directory switch
        {
            "" => [new PlaceholderEntry("listed", true, 0, now, "listed/"), new PlaceholderEntry("check", true, 0, now, "check/")],
            "listed" => listing,
            _ => [],
        });

        TestRoot.ListFromAnotherProgram(root.Path);
        Skip.IfNot(
            CorruptPlaceholders.Make(Path.Combine(root.Path, "check"), "broken", isDirectory: true),
            CorruptPlaceholders.NotOnThisWindows);

        var listed = TestRoot.ListFromAnotherProgram(Path.Combine(root.Path, "listed"));

        Assert.Equal(listing.Select(e => e.RelativeName).Order(), listed.Order());
        Assert.All(listing, item => Assert.False(
            CloudPlaceholderService.IsCorrupt(Path.Combine(root.Path, "listed", item.RelativeName)),
            $"'{item.RelativeName}' was made unreadable."));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnreadableItem_IsToldApart_AndRemovedWithoutAdmin_ThenMadeAgain(bool isDirectory)
    {
        using var root = TestRoot.Start(output);
        var path = Path.Combine(root.Path, "broken");
        Skip.IfNot(CorruptPlaceholders.Make(root.Path, "broken", isDirectory), CorruptPlaceholders.NotOnThisWindows);

        // .NET still sees it (from the folder's listing); nothing can open it.
        Assert.True(isDirectory ? Directory.Exists(path) : File.Exists(path));
        var state = new CloudPlaceholderService().QueryState(path);
        Assert.True(state.Exists && state.Corrupt && !state.IsPlaceholder, $"{state}");
        Assert.Throws<IOException>(() =>
        {
            if (isDirectory)
            {
                Directory.Delete(path);
            }
            else
            {
                File.ReadAllBytes(path);
            }
        });

        Assert.Equal(CorruptRemoval.Removed, CloudPlaceholderService.RemoveCorrupt(path));

        Assert.DoesNotContain("broken", Directory.GetFileSystemEntries(root.Path).Select(Path.GetFileName));
        Assert.False(CloudPlaceholderService.IsCorrupt(path));

        // Made again, as the folder's next listing does: readable.
        var made = new CloudPlaceholderService().CreatePlaceholders(
            root.Path,
            [new RcloneItemMetadata(isDirectory ? "broken/" : "broken", "broken", isDirectory ? 0 : 5, DateTimeOffset.UtcNow, isDirectory)]);
        Assert.Equal(1, made.Created);
        Assert.True(new CloudPlaceholderService().QueryState(path).IsPlaceholder);
    }

    [SkippableFact]
    public void RemoveCorrupt_LeavesWhatWindowsCanRead()
    {
        using var root = TestRoot.Start(output);
        var now = DateTimeOffset.UtcNow;
        new CloudPlaceholderService().CreatePlaceholders(
            root.Path,
            [
                new RcloneItemMetadata("online/", "online", 0, now, true),
                new RcloneItemMetadata("online.txt", "online.txt", 5, now, false),
            ]);
        File.WriteAllText(Path.Combine(root.Path, "here.txt"), "kept");
        Directory.CreateDirectory(Path.Combine(root.Path, "plain"));
        string[] names = ["online", "online.txt", "here.txt", "plain", "missing"];

        foreach (var name in names)
        {
            Assert.Equal(CorruptRemoval.NotCorrupt, CloudPlaceholderService.RemoveCorrupt(Path.Combine(root.Path, name)));
        }

        Assert.Equal(names.SkipLast(1).Order(), Directory.GetFileSystemEntries(root.Path).Select(Path.GetFileName).Order());
        Assert.Equal("kept", File.ReadAllText(Path.Combine(root.Path, "here.txt")));
    }

    /// <summary>
    /// Unregistering could not walk past an unreadable folder: it stopped,
    /// leaving the folder registered with the driver and the items there.
    /// </summary>
    [SkippableFact]
    public void Unregister_RemovesUnreadableItems_AndLeavesAPlainFolder()
    {
        var root = TestRoot.Start(output);
        var sub = Path.Combine(root.Path, "sub");
        try
        {
            new CloudPlaceholderService().CreatePlaceholders(root.Path, [new RcloneItemMetadata("sub/", "sub", 0, DateTimeOffset.UtcNow, true)]);
            Skip.IfNot(CorruptPlaceholders.Make(root.Path, "broken-folder", isDirectory: true), CorruptPlaceholders.NotOnThisWindows);
            Assert.True(CorruptPlaceholders.Make(root.Path, "broken.txt", isDirectory: false));
            Assert.True(CorruptPlaceholders.Make(sub, "broken-inside", isDirectory: true));
            root.Disconnect();

            var result = new SyncRootRegistrar().Unregister(root.Path);
            output.WriteLine(result.Message);

            Assert.True(result.Success, result.Message);
            Assert.Contains("3 item(s) Windows could no longer read", result.Message);
            Assert.False(SyncRootRegistrar.IsSyncRoot(root.Path));
            Assert.DoesNotContain(
                Directory.EnumerateFileSystemEntries(root.Path, "*", SearchOption.AllDirectories),
                path => !Directory.Exists(path));
        }
        finally
        {
            root.Dispose();
        }
    }

    /// <summary>A registered sync root, connected in this process (which Windows lets make placeholders).</summary>
    internal sealed class TestRoot : IDisposable
    {
        private readonly string _folder;
        private readonly SqliteMetadataStore _store;
        private readonly RcloneServeClient _serve;
        private readonly SyncRootConnection _connection;
        private bool _connected;

        private TestRoot(string folder, ITestOutputHelper output, Func<string, IReadOnlyList<PlaceholderEntry>>? listing)
        {
            _folder = folder;
            Path = System.IO.Path.Combine(folder, "drive");
            Directory.CreateDirectory(Path);
            _store = new SqliteMetadataStore(System.IO.Path.Combine(folder, "state.db"));
            _store.Initialize();
            _serve = new RcloneServeClient("http://127.0.0.1:1", "unused:");
            var log = new ConcurrentQueue<string>();
            _connection = new SyncRootConnection(
                _store,
                _serve,
                message =>
                {
                    try
                    {
                        output.WriteLine(message);
                    }
                    catch (InvalidOperationException)
                    {
                        // After the test.
                    }
                },
                listDirectory: listing is null
                    ? null
                    : (directory, _, _) => Task.FromResult<SyncRootConnection.DirectoryListing?>(
                        new SyncRootConnection.DirectoryListing(listing(directory), Listed: true)),
                listingReuseWindow: TimeSpan.Zero);
        }

        public string Path { get; }

        public static TestRoot Start(ITestOutputHelper output, Func<string, IReadOnlyList<PlaceholderEntry>>? listing = null)
        {
            Skip.IfNot(Prerequisites.CloudFilesAvailable, $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
            var root = new TestRoot(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opencfdrive-corrupt", Guid.NewGuid().ToString("N")), output, listing);
            var registration = new SyncRootRegistrar().Register(root.Path, Guid.NewGuid(), Guid.NewGuid());
            Assert.True(registration.Success, registration.Message);
            Assert.True(root._connection.Connect(root.Path), "CfConnectSyncRoot failed.");
            root._connected = true;
            if (listing is not null)
            {
                Assert.True(new CloudPlaceholderService().EnableOnDemandPopulation(root.Path));
            }

            return root;
        }

        /// <summary>
        /// A folder's names as another program lists them (Windows asks this
        /// process, the provider, for a listing; its own never do).
        /// </summary>
        public static IReadOnlyList<string> ListFromAnotherProgram(string folder)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c dir /b \"{folder}\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var names = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return names.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        }

        public void Disconnect()
        {
            if (_connected)
            {
                _connection.Disconnect();
                _connected = false;
            }
        }

        public void Dispose()
        {
            if (_connected)
            {
                CorruptPlaceholders.RemoveAll(Path);
            }

            Disconnect();
            _connection.Dispose();
            _serve.Dispose();
            new SyncRootRegistrar().Unregister(Path);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // LeftoverTestDrives clears it later.
            }
        }
    }
}
