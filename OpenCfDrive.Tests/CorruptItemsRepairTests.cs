using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// The drive repairs the items Windows wrote unreadable when earlier versions
/// made several placeholders in one call (see CorruptPlaceholdersContractTest):
/// it removes them, never as a delete on the server, and the server's copies
/// are shown again. Once, at the first start; and wherever a folder's listing
/// meets one.
/// </summary>
public sealed class CorruptItemsRepairTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Long enough a name that "a/&lt;it&gt;/" breaks the items made after it in the same call.</summary>
    private static readonly string Opener = new('o', 150);

    [SkippableFact]
    public async Task AFolderListed_RemovesItsUnreadableItems_AndShowsTheServersAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(FolderA);
        var server = Path.Combine(env.TempRoot, "server-data");
        var folder = NewFolder();
        try
        {
            await using (var drive = await Drive.StartAsync(output, env, folder, background: false))
            {
                ListFromAnotherProgram(drive.Root);
                var a = Path.Combine(drive.Root, "a");
                Skip.If(BreakItemsOfA(a).Count == 0, CorruptPlaceholders.NotOnThisWindows);

                // Windows asks the drive for the folder's contents.
                var listed = ListFromAnotherProgram(a);

                Assert.Equal(new[] { "file.txt", "folder", Opener }.Order(), listed.Order());
                AssertReadablePlaceholders(a);
                Assert.Equal("server", ReadFromAnotherProgram(Path.Combine(a, "file.txt")));
                Assert.Empty(drive.Problems);
            }

            Assert.True(Directory.Exists(Path.Combine(server, "a", "folder")));
            Assert.True(File.Exists(Path.Combine(server, "a", "file.txt")));
        }
        finally
        {
            Clean(folder);
        }
    }

    [SkippableFact]
    public async Task TheFirstStart_RemovesUnreadableItems_NotOnTheServer_WhichShowsThemAgain()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(FolderA);
        var server = Path.Combine(env.TempRoot, "server-data");
        var folder = NewFolder();
        try
        {
            string a;
            await using (var before = await Drive.StartAsync(output, env, folder, background: false))
            {
                ListFromAnotherProgram(before.Root);
                a = Path.Combine(before.Root, "a");
                Skip.If(BreakItemsOfA(a).Count == 0, CorruptPlaceholders.NotOnThisWindows);
            }

            await using (var drive = await Drive.StartAsync(output, env, folder, background: true, waitFor: "item(s) Windows could no longer read"))
            {
                Assert.Contains(drive.Lines, line => line.StartsWith("Removed 2 item(s) Windows could no longer read", StringComparison.Ordinal));

                // Gone from the disk, not from the server: the run that
                // sends local changes sends none.
                Assert.Equal([Opener], Directory.GetFileSystemEntries(a).Select(Path.GetFileName));
                await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
                Assert.True(Directory.Exists(Path.Combine(server, "a", "folder")));
                Assert.True(File.Exists(Path.Combine(server, "a", "file.txt")));

                // Shown again from the server.
                Assert.Equal(new[] { "file.txt", "folder", Opener }.Order(), ListFromAnotherProgram(a).Order());
                AssertReadablePlaceholders(a);
                Assert.Empty(drive.Problems);
            }

            // Once per drive: the store keeps that it was done.
            Assert.NotEmpty(new SqliteMetadataStore(Path.Combine(folder, "state.db")).GetConfig("CorruptItemsChecked"));
        }
        finally
        {
            Clean(folder);
        }
    }

    [SkippableFact]
    public async Task UnreadableItemsLeft_TheStartSkipsTheFolder_AndSendsNoFile()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        using var env = RcloneTestEnvironment.Start(FolderA);
        var server = Path.Combine(env.TempRoot, "server-data");
        var folder = NewFolder();
        try
        {
            await using (var before = await Drive.StartAsync(output, env, folder, background: false))
            {
                ListFromAnotherProgram(before.Root);
                Skip.If(BreakItemsOfA(Path.Combine(before.Root, "a")).Count == 0, CorruptPlaceholders.NotOnThisWindows);
            }

            // As if the first start had looked already and left them, as it
            // leaves one it cannot remove.
            new SqliteMetadataStore(Path.Combine(folder, "state.db")).SetConfig("CorruptItemsChecked", "test");

            await using var drive = await Drive.StartAsync(output, env, folder, background: true, waitFor: "skipped 'a/folder' and all in it");
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

            // The folder is left out, and the rest still looked at: the
            // file beside it is no change of the user's to send.
            var problem = Assert.Single(drive.Problems);
            Assert.Contains("skipped 'a/folder' and all in it", problem, StringComparison.Ordinal);
            Assert.DoesNotContain(drive.Lines, line => line.StartsWith("Changes made while OpenCfDrive was not running", StringComparison.Ordinal));
            Assert.Equal("server", File.ReadAllText(Path.Combine(server, "a", "file.txt")));
        }
        finally
        {
            Clean(folder);
        }
    }

    /// <summary>On the server: a/&lt;opener&gt;/, a/folder/ (each with a file), a/file.txt.</summary>
    private static readonly Dictionary<string, byte[]> FolderA = new()
    {
        [$"a/{Opener}/kept.txt"] = "kept"u8.ToArray(),
        ["a/folder/kept.txt"] = "kept"u8.ToArray(),
        ["a/file.txt"] = "server"u8.ToArray(),
    };

    /// <summary>
    /// Makes a's items as versions before one per call did, in one call:
    /// "folder" and "file.txt" come out unreadable. What came out so.
    /// </summary>
    private static IReadOnlyList<string> BreakItemsOfA(string a)
    {
        var now = DateTimeOffset.UtcNow;
        return CorruptPlaceholders.CreateInOneCall(a,
        [
            new PlaceholderEntry(Opener, true, 0, now, $"a/{Opener}/"),
            new PlaceholderEntry("folder", true, 0, now, "a/folder/"),
            new PlaceholderEntry("file.txt", false, 6, now, "a/file.txt"),
        ]);
    }

    private static void AssertReadablePlaceholders(string a)
    {
        foreach (var name in new[] { "folder", "file.txt" })
        {
            var state = new CloudPlaceholderService().QueryState(Path.Combine(a, name));
            Assert.True(state.IsPlaceholder && !state.Corrupt, $"{name}: {state}");
        }
    }

    private static string NewFolder() =>
        Path.Combine(Path.GetTempPath(), "opencfdrive-repair", Guid.NewGuid().ToString("N"));

    private static void Clean(string folder)
    {
        var root = Path.Combine(folder, "drive");
        new SyncRootRegistrar().Unregister(root);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still in use: LeftoverTestDrives clears it later.
        }
    }

    /// <summary>A folder's names as another program lists them (which makes Windows ask the drive).</summary>
    private static IReadOnlyList<string> ListFromAnotherProgram(string folder) =>
        CorruptPlaceholdersContractTest.TestRoot.ListFromAnotherProgram(folder);

    private static string ReadFromAnotherProgram(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c type \"{path}\"")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var content = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return content;
    }

    /// <summary>The engine on a drive folder of the test's, in this process.</summary>
    private sealed class Drive : IAsyncDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly ConcurrentDictionary<TaskCompletionSource, string> _awaited = new();

        private Drive(ITestOutputHelper output, RcloneTestEnvironment env, string folder)
        {
            _output = output;
            Root = Path.Combine(folder, "drive");
            Directory.CreateDirectory(Root);
            Engine = new CloudSyncEngine(Root, env.RemoteSpec, new RcloneEndpoint(env.RcUrl), Path.Combine(folder, "state.db"), Log);
            Engine.ProblemReported += message =>
            {
                Problems.Enqueue(message);
                Log(message);
            };
        }

        public string Root { get; }

        public CloudSyncEngine Engine { get; }

        public ConcurrentQueue<string> Problems { get; } = new();

        public ConcurrentQueue<string> Lines { get; } = new();

        /// <summary>
        /// Started; with <paramref name="background"/>, watched and synced
        /// as the service does, once the engine has said <paramref name="waitFor"/>.
        /// </summary>
        public static async Task<Drive> StartAsync(
            ITestOutputHelper output, RcloneTestEnvironment env, string folder, bool background, string? waitFor = null)
        {
            var drive = new Drive(output, env, folder);
            try
            {
                var said = waitFor is null ? Task.CompletedTask : drive.Said(waitFor);
                var status = await drive.Engine.InitializeAsync().WaitAsync(Timeout);
                Assert.True(status.Registered && status.Connected, "the drive was not registered and connected");
                if (background)
                {
                    drive.Engine.StartWatcher();
                    drive.Engine.StartBackgroundSync();
                }

                await said.WaitAsync(Timeout);
                return drive;
            }
            catch
            {
                // Closes the store, so the test's folder can be deleted.
                await drive.DisposeAsync();
                throw;
            }
        }

        private Task Said(string text)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _awaited[source] = text;
            return source.Task;
        }

        private void Log(string message)
        {
            Lines.Enqueue(message);
            foreach (var (source, text) in _awaited)
            {
                if (message.Contains(text, StringComparison.Ordinal) && _awaited.TryRemove(source, out _))
                {
                    source.TrySetResult();
                }
            }

            try
            {
                _output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // After the test.
            }
        }

        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }
}
