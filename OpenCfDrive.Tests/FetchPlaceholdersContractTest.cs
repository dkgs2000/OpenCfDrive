using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Pins the population contract against the real platform, the model
/// Nextcloud's and OneDrive's folders follow: the first enumeration of a
/// folder is answered by FETCH_PLACEHOLDERS, which leaves the folder fully
/// populated for good. Windows then lists it from disk (and shows it as
/// available, not online-only); what the server adds later is handed out by
/// the background sync as placeholders of its own.
/// </summary>
public class FetchPlaceholdersContractTest(ITestOutputHelper output)
{
    private ITestOutputHelper Output => output;

    [SkippableFact]
    public void FirstEnumeration_ListsTheFolder_WhichThenStaysPopulated()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-fetchph", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        Directory.CreateDirectory(syncRoot);

        // The fake remote: directory -> entries the provider has not handed out yet.
        var pending = new ConcurrentDictionary<string, List<PlaceholderEntry>>(StringComparer.OrdinalIgnoreCase);
        var calls = new ConcurrentQueue<string>();

        void Add(string directory, PlaceholderEntry entry) =>
            pending.AddOrUpdate(directory, _ => [entry], (_, list) => { lock (list) { list.Add(entry); } return list; });

        // Explorer may list the drive by itself as soon as it is there: it waits
        // for what the server has, too.
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<SyncRootConnection.DirectoryListing?> ListDirectory(string directory, string localDirectory, CancellationToken cancellationToken)
        {
            await filled.Task.WaitAsync(cancellationToken);
            calls.Enqueue(directory);
            if (!pending.TryRemove(directory, out var list))
            {
                return new SyncRootConnection.DirectoryListing([]);
            }

            lock (list)
            {
                return new SyncRootConnection.DirectoryListing(list.ToList());
            }
        }

        var store = new SqliteMetadataStore(Path.Combine(root, "state.db"));
        store.Initialize();
        using var serve = new RcloneServeClient("http://127.0.0.1:1", "unused:");

        var registrar = new SyncRootRegistrar();
        var registration = registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid());
        Assert.True(registration.Success, registration.Message);

        using var connection = new SyncRootConnection(
            store, serve, output.WriteLine, listDirectory: ListDirectory);
        var placeholders = new CloudPlaceholderService();

        try
        {
            Assert.True(connection.Connect(syncRoot), "CfConnectSyncRoot failed.");
            Assert.True(placeholders.EnableOnDemandPopulation(syncRoot), "Could not enable on-demand population on the root.");
            Assert.True(placeholders.QueryState(syncRoot).Partial, "A root never listed must be partially populated.");

            var now = DateTimeOffset.UtcNow;
            Add("", new PlaceholderEntry("first.txt", false, 5, now, "first.txt"));
            Add("", new PlaceholderEntry("docs", true, 0, now, "docs/"));
            filled.SetResult();

            var first = Enumerate(syncRoot);
            Assert.Contains("first.txt", first);
            Assert.Contains("docs", first);
            Assert.False(placeholders.QueryState(syncRoot).Partial, "The listed root must stay fully populated.");

            // Listed once: from now on Windows lists it from disk, so a server
            // addition only shows once the provider hands it out itself.
            Add("", new PlaceholderEntry("late.txt", false, 4, now, "late.txt"));
            var listings = calls.Count;
            Assert.DoesNotContain("late.txt", Enumerate(syncRoot));
            Assert.Equal(listings, calls.Count);

            // ...as the background sync does: a placeholder made in the folder,
            // which stays fully populated.
            var created = placeholders.CreatePlaceholders(syncRoot, [new RcloneItemMetadata("late.txt", "late.txt", 4, now, false)]);
            Assert.Equal(1, created.Created);
            Assert.Contains("late.txt", Enumerate(syncRoot));
            Assert.False(placeholders.QueryState(syncRoot).Partial);

            // A folder handed out is listed on its own first enumeration.
            var docs = Path.Combine(syncRoot, "docs");
            Assert.True(placeholders.QueryState(docs).Partial, "A folder never opened must be partially populated.");
            Add("docs", new PlaceholderEntry("nested.txt", false, 6, now, "docs/nested.txt"));
            Assert.Contains("nested.txt", Enumerate(docs));
            Assert.False(placeholders.QueryState(docs).Partial);

            // Creating a new name needs a populated folder; in a partially
            // populated one the create is retried until it fails with "The
            // name of the file cannot be resolved by the system".
            CreateFileFromAnotherProcess(Path.Combine(syncRoot, "created-locally.txt"));
            CreateFileFromAnotherProcess(Path.Combine(docs, "created-locally.txt"));

            // One enumeration raises many FETCH_PLACEHOLDERS callbacks; the
            // remote must see one listing per folder, once.
            output.WriteLine($"remote listings: {string.Join(", ", calls.Select(c => $"'{c}'"))}");
            Assert.Equal(1, calls.Count(c => c.Length == 0));
            Assert.Equal(1, calls.Count(c => c == "docs"));
        }
        finally
        {
            connection.Disconnect();
            registrar.Unregister(syncRoot);

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }
    }

    /// <summary>
    /// Offline (the server could not be reached), a folder never listed is an
    /// error at once, not an empty folder, and the server is not asked. It is
    /// left unlisted, so once a check reaches the server opening it lists it.
    /// </summary>
    [SkippableFact]
    public void Offline_AFolderNeverListedIsAnError_AndIsListedOnceTheServerAnswers()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-fetchph", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        Directory.CreateDirectory(syncRoot);
        var now = DateTimeOffset.UtcNow;
        var calls = new ConcurrentQueue<string>();

        Task<SyncRootConnection.DirectoryListing?> ListDirectory(string directory, string localDirectory, CancellationToken cancellationToken)
        {
            calls.Enqueue(directory);
            return Task.FromResult<SyncRootConnection.DirectoryListing?>(
                new SyncRootConnection.DirectoryListing(
                    [new PlaceholderEntry("first.txt", false, 5, now, "first.txt")]));
        }

        // The server answers checks only once the test says it is back.
        var serverBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new ServerConnection(cancellationToken => serverBack.Task.WaitAsync(cancellationToken), TimeSpan.FromSeconds(30));
        var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Changed += isOnline =>
        {
            if (isOnline)
            {
                online.TrySetResult();
            }
        };

        var store = new SqliteMetadataStore(Path.Combine(root, "state.db"));
        store.Initialize();
        using var serve = new RcloneServeClient("http://127.0.0.1:1", "unused:");
        var registrar = new SyncRootRegistrar();
        Assert.True(registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);
        using var connection = new SyncRootConnection(store, serve, output.WriteLine, listDirectory: ListDirectory, server: server);
        var placeholders = new CloudPlaceholderService();

        try
        {
            // Before it is connected: Explorer may list a new drive at once.
            server.Failed("the test took it offline");
            Assert.True(connection.Connect(syncRoot), "CfConnectSyncRoot failed.");
            Assert.True(placeholders.EnableOnDemandPopulation(syncRoot));

            Assert.False(Opens(syncRoot), "A folder that cannot be listed was shown as empty.");
            Assert.Empty(calls);
            Assert.True(placeholders.QueryState(syncRoot).Partial, "An offline answer must leave the folder unlisted.");

            // Using the drive started a check; the server is back.
            serverBack.SetResult();
            Assert.True(online.Task.Wait(TimeSpan.FromSeconds(30)), "The drive did not go back online.");
            Assert.Contains("first.txt", Enumerate(syncRoot));
            Assert.Single(calls);
            Assert.False(placeholders.QueryState(syncRoot).Partial);
        }
        finally
        {
            connection.Disconnect();
            registrar.Unregister(syncRoot);

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }
    }

    // Timers of the hand-driven clock in the tests below, in the order they
    // are made: 0 is the server connection's own schedule.
    private const int CheckAfterTimer = 1; // the listing's 10 s without an answer
    private const int FirstOpenTimer = 2;  // Windows' request waits 50 s for it
    private const int ListingTimer = 3;    // the listing's 5 min, made once the server answered
    private const int SecondOpenTimer = 4; // a second request waits for the same listing

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A sync root whose one folder is listed only when the test says so, on a
    /// server that answers its checks; time is driven by hand.
    /// </summary>
    private sealed class SlowFolder : IDisposable
    {
        private readonly FetchPlaceholdersContractTest _test;
        private readonly string _root;
        private readonly SyncRootRegistrar _registrar = new();
        private readonly TaskCompletionSource _listingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _checked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> _problem = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SyncRootConnection.DirectoryListing?> _listed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RcloneServeClient _serve = new("http://127.0.0.1:1", "unused:");
        private readonly ConcurrentQueue<(string Folder, bool Partial)> _told = new();
        private int _listings;

        public SlowFolder(FetchPlaceholdersContractTest test)
        {
            _test = test;
            _root = Path.Combine(Path.GetTempPath(), "opencfdrive-fetchph", Guid.NewGuid().ToString("N"));
            SyncRoot = Path.Combine(_root, "drive");
            Directory.CreateDirectory(SyncRoot);

            Server = new ServerConnection(_ =>
            {
                _checked.TrySetResult();
                return Task.CompletedTask;
            }, TimeSpan.FromSeconds(10), test.Output.WriteLine, Time);

            var store = new SqliteMetadataStore(Path.Combine(_root, "state.db"));
            store.Initialize();
            Assert.True(_registrar.Register(SyncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);
            Connection = new SyncRootConnection(
                store, _serve, test.Output.WriteLine, listDirectory: ListDirectory, server: Server,
                problem: problem => _problem.TrySetResult(problem), time: Time,
                folderChanged: folder => _told.Enqueue((folder, Placeholders.QueryState(folder).Partial)));
            Assert.True(Connection.Connect(SyncRoot), "CfConnectSyncRoot failed.");
            Assert.True(Placeholders.EnableOnDemandPopulation(SyncRoot));
        }

        public string SyncRoot { get; }

        public ManualTime Time { get; } = new();

        public ServerConnection Server { get; }

        public SyncRootConnection Connection { get; }

        public CloudPlaceholderService Placeholders { get; } = new();

        public int Listings => Volatile.Read(ref _listings);

        public Task<string> Problem => _problem.Task;

        /// <summary>The folders Explorer was told changed, and whether each was still partially populated then.</summary>
        public IReadOnlyList<(string Folder, bool Partial)> Told => _told.ToArray();

        private Task<SyncRootConnection.DirectoryListing?> ListDirectory(string directory, string localDirectory, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _listings);
            _listingStarted.TrySetResult();
            return _listed.Task.WaitAsync(cancellationToken);
        }

        /// <summary>Opens the folder from another process, as Explorer does.</summary>
        public Task<List<string>?> Open() => Task.Run(() => _test.EnumerateOrFail(SyncRoot));

        /// <summary>Opens the folder, and waits 10 s for its listing: the server is checked, and answers.</summary>
        public async Task<Task<List<string>?>> OpenAndCheckAsync()
        {
            var opened = Open();
            await _listingStarted.Task.WaitAsync(Wait);
            await Time.Scheduled(CheckAfterTimer).WaitAsync(Wait);
            Time.Fire(CheckAfterTimer);
            await _checked.Task.WaitAsync(Wait);
            return opened;
        }

        /// <summary>Waits until the listing is given its 5 min, and checks that it is.</summary>
        public async Task ListingGetsFiveMinutesAsync()
        {
            await Time.Scheduled(ListingTimer).WaitAsync(Wait);
            Assert.InRange(
                Time.DueInFor(ListingTimer)!.Value,
                SyncRootConnection.BackgroundListingLimit - TimeSpan.FromSeconds(10),
                SyncRootConnection.BackgroundListingLimit);
        }

        /// <summary>Windows' request for the folder has waited <see cref="SyncRootConnection.ListingLimit"/>.</summary>
        public async Task PassWindowsWaitAsync(int timer)
        {
            await Time.Scheduled(timer).WaitAsync(Wait);
            Assert.Equal<TimeSpan?>(SyncRootConnection.ListingLimit, Time.DueInFor(timer));
            Time.Fire(timer);
        }

        /// <summary>The server answers the listing.</summary>
        public void Answer(params string[] names)
        {
            var now = DateTimeOffset.UtcNow;
            _listed.SetResult(new SyncRootConnection.DirectoryListing(
                names.Select(name => new PlaceholderEntry(name, false, 5, now, name)).ToList()));
        }

        public Task NextListed()
        {
            var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Connection.DirectoryListed += _ => listed.TrySetResult();
            return listed.Task.WaitAsync(Wait);
        }

        public bool Partial => Placeholders.QueryState(SyncRoot).Partial;

        public void Dispose()
        {
            Connection.Disconnect();
            Connection.Dispose();
            _registrar.Unregister(SyncRoot);
            Server.Dispose();
            _serve.Dispose();
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }
    }

    /// <summary>
    /// Issue #33: a folder whose listing takes the server more than 10 s is
    /// not shown empty while the server answers. After 10 s the server is
    /// checked with a small request; it answers, so the listing is waited for
    /// and the folder opens with all its files, the drive still online.
    /// </summary>
    [SkippableFact]
    public async Task ASlowListing_IsWaitedFor_WhileTheServerAnswers()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
        using var folder = new SlowFolder(this);

        var above = Path.GetDirectoryName(folder.SyncRoot)!;
        var ending = new ConcurrentQueue<(string Path, bool Counts)>();
        folder.Connection.ReadEnding += path => ending.Enqueue((path, folder.Connection.IsBeingRead(above)));

        // While Windows waits, the folder and those above it are being read.
        // Not checked before: Explorer may open a new drive's folder at once.
        var opened = await folder.OpenAndCheckAsync();
        await folder.ListingGetsFiveMinutesAsync();
        Assert.True(folder.Connection.IsBeingRead(folder.SyncRoot));
        Assert.True(folder.Connection.IsBeingRead(above));
        Assert.False(folder.Connection.IsBeingRead(folder.SyncRoot + "2"));
        Assert.Empty(ending);
        folder.Answer("photo-1.jpg", "photo-2.jpg");
        var names = await opened.WaitAsync(Wait);
        Assert.NotEmpty(ending);
        Assert.All(ending, end => Assert.Equal((folder.SyncRoot, true), end));

        Assert.NotNull(names);
        Assert.Contains("photo-1.jpg", names);
        Assert.Contains("photo-2.jpg", names);
        Assert.True(folder.Server.IsOnline);
        Assert.False(folder.Partial, "The listed folder must stay fully populated.");
        Assert.Empty(folder.Told); // Windows' own request shows them
    }

    /// <summary>
    /// A listing still not done when Windows stops waiting (50 s) goes on, as
    /// any background listing, and fills the folder when it ends: its files
    /// are handed out as placeholders and the folder is marked fully
    /// populated, so it opens with them from disk without another listing.
    /// Explorer is told the folder changed, once it is fully populated: a
    /// window open on it shows them without a refresh, and Windows does not
    /// ask for the folder again.
    /// </summary>
    [SkippableFact]
    public async Task AListingPastWindowsWait_FillsTheFolder_WhenItEnds()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
        using var folder = new SlowFolder(this);

        var opened = await folder.OpenAndCheckAsync();
        await folder.ListingGetsFiveMinutesAsync();
        await folder.PassWindowsWaitAsync(FirstOpenTimer);
        Assert.Null(await opened.WaitAsync(Wait)); // an error, not an empty folder
        Assert.True(folder.Partial, "A folder not listed yet must stay partially populated.");

        var filled = folder.NextListed();
        folder.Answer("photo-1.jpg", "photo-2.jpg");
        await filled;

        Assert.False(folder.Partial, "The folder must be fully populated once its listing ended.");
        var told = Assert.Single(folder.Told);
        Assert.Equal(folder.SyncRoot, told.Folder);
        Assert.False(told.Partial, "Explorer was told before the folder was fully populated: Windows would ask for its listing again.");
        var names = await folder.Open().WaitAsync(Wait);
        Assert.NotNull(names);
        Assert.Contains("photo-1.jpg", names);
        Assert.Contains("photo-2.jpg", names);
        Assert.Equal(1, folder.Listings);
        Assert.True(folder.Server.IsOnline);
    }

    /// <summary>
    /// The folder opened again while its listing goes on: that request waits
    /// for the same listing, never a second one, and shows what it found.
    /// </summary>
    [SkippableFact]
    public async Task AFolderOpenedAgain_WaitsForTheListingUnderWay()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
        using var folder = new SlowFolder(this);

        var opened = await folder.OpenAndCheckAsync();
        await folder.ListingGetsFiveMinutesAsync();
        await folder.PassWindowsWaitAsync(FirstOpenTimer);
        Assert.Null(await opened.WaitAsync(Wait)); // an error, not an empty folder

        // Past the 1 s in which a request gets nothing new.
        folder.Time.Pass(TimeSpan.FromSeconds(2));
        var again = folder.Open();
        await folder.Time.Scheduled(SecondOpenTimer).WaitAsync(Wait);
        folder.Answer("photo-1.jpg", "photo-2.jpg");
        var names = await again.WaitAsync(Wait);

        Assert.NotNull(names);
        Assert.Contains("photo-1.jpg", names);
        Assert.Contains("photo-2.jpg", names);
        Assert.Equal(1, folder.Listings);
        Assert.False(folder.Partial);
        Assert.Empty(folder.Told); // handed out to Windows' own request
    }

    /// <summary>
    /// A listing past its 5 min, as any background listing, is given up: the
    /// folder shows what is on this PC and stays unlisted, the drive online,
    /// and a problem says why.
    /// </summary>
    [SkippableFact]
    public async Task AListingPastFiveMinutes_IsGivenUp_AndTheFolderStaysUnlisted()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");
        using var folder = new SlowFolder(this);

        var opened = await folder.OpenAndCheckAsync();
        await folder.ListingGetsFiveMinutesAsync();
        await folder.PassWindowsWaitAsync(FirstOpenTimer);
        Assert.Null(await opened.WaitAsync(Wait)); // an error, not an empty folder

        folder.Time.Fire(ListingTimer);
        var problem = await folder.Problem.WaitAsync(Wait);

        Assert.Contains("no answer within 5 min, though the server answers", problem);
        Assert.True(folder.Partial, "A folder never listed must stay partially populated.");
        Assert.True(folder.Server.IsOnline);
    }

    private void CreateFileFromAnotherProcess(string path)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /c \"echo created> \"{path}\"\"")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(70)), $"Creating '{path}' did not finish.");
        output.WriteLine($"created '{path}': exit {process.ExitCode} {error.Trim()}");
        Assert.True(process.ExitCode == 0 && File.Exists(path), $"Creating '{path}' failed: {error.Trim()}");
    }

    /// <summary>
    /// Lists the directory from another process, the way Explorer does.
    /// </summary>
    /// <summary>Whether another program can list the folder: <c>dir</c> ends with 1 where it gets an error, or nothing.</summary>
    private static bool Opens(string directory)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c dir /b /a \"{directory}\\..\\drive\" > nul 2>&1 & robocopy \"{directory}\" \"{directory}.copy\" /L /R:0 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(70)), $"Listing '{directory}' did not finish.");
        return process.ExitCode < 8; // 8 and up: robocopy could not read it
    }

    private List<string> Enumerate(string directory)
    {
        var names = EnumerateOrFail(directory);
        Assert.True(names is not null, $"Listing '{directory}' failed.");
        return names;
    }

    /// <returns>Null for an error.</returns>
    private List<string>? EnumerateOrFail(string directory)
    {
        var clock = Stopwatch.StartNew();
        var start = new ProcessStartInfo("cmd.exe", $"/d /c dir /b /a \"{directory}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd().Trim();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(70)), $"Listing '{directory}' did not finish.");
        var names = stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(n => n != "File Not Found")
            .ToList();
        clock.Stop();
        output.WriteLine($"enumerated '{directory}' in {clock.ElapsedMilliseconds} ms: {string.Join(", ", names)} {error}");

        // Anything near the 60 s cfapi timeout means the callback was not answered.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"Enumerating '{directory}' took {clock.Elapsed}.");
        return process.ExitCode == 0 ? names : null;
    }
}
