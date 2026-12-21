using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// What the connection does around a download (FETCH_DATA), against a real
/// sync root: where it reads from, and how a download is known while it runs.
/// </summary>
public class DownloadContractTest(ITestOutputHelper output)
{
    /// <summary>
    /// A download reads from where the engine says the server has the file
    /// now (a move of it may have just reached the server), lets the engine's
    /// hold go once the read has begun, and fails at once, asking the server
    /// nothing, when the engine says it cannot be read now.
    /// </summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADownload_ReadsFromWhereTheEngineSays(bool readable)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var asked = new ConcurrentQueue<string>();
        var released = 0;
        using var server = new OneByteServer(() => Task.CompletedTask);
        using var drive = new Drive(output, server, remotePath =>
        {
            asked.Enqueue(remotePath);
            return readable
                ? new SyncRootConnection.DownloadSource("new.txt", new Release(() => Interlocked.Increment(ref released)))
                : null;
        });

        var read = drive.Read("a.txt");

        Assert.Equal("old.txt", Assert.Single(asked.Distinct()));
        if (readable)
        {
            Assert.Equal("z", read.Trim());
            Assert.NotEmpty(server.Requests);
            Assert.All(server.Requests, request => Assert.Contains("/new.txt", request));
            Assert.Equal(asked.Count, released);
        }
        else
        {
            // cmd's type reports the failure but exits 0.
            Assert.Equal("", read.Trim());
            Assert.Empty(server.Requests);
        }
    }

    /// <summary>
    /// While a download runs, the file counts as downloading by its own local
    /// path (and so does its folder); once it ends, sent or failed, it no
    /// longer does, and the end is announced with that path. Downloads carry
    /// their path only with CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH: without
    /// it this never held, and changes to a file being downloaded did not wait.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADownload_IsKnownByItsLocalPath_UntilItEnds(bool fails)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        Drive? drive = null;
        (bool File, bool Folder)? during = null;
        var ended = new ConcurrentQueue<(string Path, bool StillDownloading)>();
        using var endings = new SemaphoreSlim(0);
        using var server = new OneByteServer(
            () =>
            {
                during = (drive!.Connection.IsHydrating(drive.PathOf("a.txt")), drive.Connection.IsHydratingUnder(drive.SyncRoot));
                return Task.CompletedTask;
            },
            fail: fails);
        drive = new Drive(output, server, prepareDownload: null);
        using (drive)
        {
            drive.Connection.DownloadEnded += path =>
            {
                ended.Enqueue((path, drive.Connection.IsHydrating(path)));
                endings.Release();
            };

            var read = drive.Read("a.txt");

            // The reader has its bytes as soon as the last of them reach
            // Windows, which can be before the callback gets to end the
            // download: wait for each download's own end (one per request
            // to the server, all made before the reader finished).
            Assert.NotEmpty(server.Requests);
            foreach (var _ in server.Requests)
            {
                Assert.True(endings.Wait(TimeSpan.FromSeconds(30)), "A download's end was never announced.");
            }

            Assert.Equal((true, true), during);
            Assert.All(ended, end => Assert.Equal((drive.PathOf("a.txt"), false), end));
            Assert.False(drive.Connection.IsHydrating(drive.PathOf("a.txt")));
            Assert.Equal(fails ? "" : "z", read.Trim());
        }
    }

    /// <summary>
    /// A large download reports provider progress as bytes arrive (at least
    /// once before the first byte and then as it goes), so Windows can show a
    /// progress bar and keeps the callback alive. The read still completes and
    /// the bytes are whole.
    /// </summary>
    [SkippableFact]
    public void ADownload_ReportsProviderProgress_AsBytesArrive()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        const int length = 2 * 1024 * 1024;
        var body = Enumerable.Repeat((byte)'p', length).ToArray();
        using var server = new OneByteServer(
            () => Task.CompletedTask,
            body: body,
            chunkSize: 64 * 1024,
            pause: TimeSpan.FromMilliseconds(15));
        using var drive = new Drive(output, server, prepareDownload: null, name: "big.bin", identity: "big.bin", size: length);

        var read = drive.Read("big.bin");

        Assert.Equal(length, read.Length);

        // The whole file fits in one 4 MB transfer to Windows, so a report
        // only per transfer would make two. As bytes arrive it is at least one
        // per 256 KB.
        const int expected = length / (256 * 1024);
        Assert.True(drive.Connection.ProgressReports >= expected,
            $"Only {drive.Connection.ProgressReports} progress report(s) were made; expected at least {expected} as bytes arrived.");
    }

    private static readonly DateTimeOffset Listed = new(2026, 12, 1, 10, 20, 30, 456, TimeSpan.Zero);

    // As rclone gives a time: to the second.
    private static readonly DateTimeOffset ListedAsServed = new(2026, 12, 1, 10, 20, 30, TimeSpan.Zero);
    private static readonly DateTimeOffset ChangedAt = new(2026, 12, 1, 10, 25, 30, TimeSpan.Zero);

    /// <summary>
    /// A file changed on the server since its placeholder was made (grown,
    /// shrunk, emptied, or rewritten at the same size, told by its time) is
    /// downloaded as the server's version, whole, at its own size: the
    /// download is restarted as that version, so Windows asks for it again
    /// at that size. The reading program gets all of it, with no error. The
    /// file has the new size and time, all on disk and in sync, and that
    /// version is recorded as the server's (with no hash: the next listing
    /// that has one sets it), so the file does not look edited, and the next
    /// listing finds nothing changed.
    /// </summary>
    [SkippableTheory]
    [InlineData("z", "zz")]
    [InlineData("abc", "z")]
    [InlineData("abc", "")]
    [InlineData("z", "y")]
    public void AFileChangedOnTheServer_IsReadWhole_AtItsNewSize(string listed, string now)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        using var server = new OneByteServer(() => Task.CompletedTask, body: Encoding.UTF8.GetBytes(now), lastModified: ChangedAt);
        using var drive = new Drive(output, server, prepareDownload: null, size: listed.Length, recorded: Listed);
        var asked = DateTimeOffset.UtcNow;

        var read = drive.Read("a.txt");

        // Once restarted, Windows asks for the new version, unless it is empty.
        Assert.Equal(now, read);
        drive.AssertNoFailures();
        Assert.Equal(now.Length > 0 ? 2 : 1, server.Requests.Count);
        var path = drive.PathOf("a.txt");
        var file = new FileInfo(path);
        Assert.Equal((now.Length, ChangedAt.UtcDateTime), (file.Length, file.LastWriteTimeUtc));
        var state = new CloudPlaceholderService().QueryState(path);
        Assert.True(state.InSync, "The file is not in sync.");

        // An empty file holds no data to download: it stays online-only, as
        // an empty file listed from the server is, and opens at once.
        Assert.Equal(now.Length == 0, state.Partial);
        var row = drive.Store.GetByRemotePath("old.txt")!;
        Assert.Equal(((long)now.Length, ChangedAt.UtcDateTime), row.SyncedLocalState);
        Assert.Equal(((long)now.Length, ChangedAt), (row.Size, DateTimeOffset.Parse(row.ModifiedUtc!, CultureInfo.InvariantCulture)));
        Assert.Null(row.Hash);
        Assert.Null(row.LocalSize);

        // A listing asked for before this is not to take the version it had for a change.
        Assert.True(drive.Connection.VersionRecordedAt("old.txt") >= asked, "The time the version was recorded is not kept.");
    }

    /// <summary>
    /// A file whose folder was moved here, once the move reached the server
    /// and re-keyed its row, is read from where the move put it: its version
    /// is checked against, and recorded in, that row, not the path its
    /// placeholder still names (where no row is left).
    /// </summary>
    [SkippableFact]
    public void AFileWhoseRowMovedWithItsFolder_IsCheckedAgainstThatRow()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        using var server = new OneByteServer(() => Task.CompletedTask, body: "y"u8.ToArray(), lastModified: ChangedAt);
        using var drive = new Drive(
            output,
            server,
            prepareDownload: _ => new SyncRootConnection.DownloadSource("moved/old.txt", null));
        drive.Store.UpsertFile("moved/old.txt", drive.PathOf("a.txt"), "moved/old.txt", 0, isPlaceholder: true, isDirectory: false, 1, Listed);

        // Rewritten at the same size: only the row's time tells.
        Assert.Equal("y", drive.Read("a.txt"));

        drive.AssertNoFailures();
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Contains("moved/old.txt", request));
        var row = drive.Store.GetByRemotePath("moved/old.txt")!;
        Assert.Equal((1L, ChangedAt), (row.Size, DateTimeOffset.Parse(row.ModifiedUtc!, CultureInfo.InvariantCulture)));
        Assert.Null(drive.Store.GetByRemotePath("old.txt"));
        Assert.NotNull(drive.Connection.VersionRecordedAt("moved/old.txt"));
    }

    /// <summary>The version the placeholder describes (its time as rclone gives it) is downloaded at once, with nothing restarted or recorded.</summary>
    [SkippableFact]
    public void AFileAsListed_IsReadAtOnce()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        using var server = new OneByteServer(() => Task.CompletedTask, lastModified: ListedAsServed);
        using var drive = new Drive(output, server, prepareDownload: null, recorded: Listed);

        Assert.Equal("z", drive.Read("a.txt"));

        drive.AssertNoFailures();
        Assert.Single(server.Requests);
        Assert.Equal(Listed.UtcDateTime, File.GetLastWriteTimeUtc(drive.PathOf("a.txt")));
        Assert.Null(drive.Store.GetByRemotePath("old.txt")!.LocalSize);
        Assert.Null(drive.Connection.VersionRecordedAt("old.txt"));
    }

    /// <summary>
    /// A program that opened the file and asked its size before reading got
    /// the placeholder's, the old one. Reading on to the end it gets all of
    /// the new version, and the file's size is the new one once it has read.
    /// </summary>
    [SkippableFact]
    public void AProgramThatAskedTheSizeFirst_ReadsAllOfTheNewVersion()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        using var server = new OneByteServer(() => Task.CompletedTask, body: "zzzz"u8.ToArray(), lastModified: ChangedAt);
        using var drive = new Drive(output, server, prepareDownload: null, recorded: Listed);

        var answer = drive.RunPowerShell(
            $"$s = [IO.File]::OpenRead('{drive.PathOf("a.txt")}'); $before = $s.Length; $all = New-Object IO.MemoryStream; $s.CopyTo($all); " +
            "\"$before $($all.Length) $($s.Length) \" + [Text.Encoding]::ASCII.GetString($all.ToArray()); $s.Dispose()");

        Assert.Equal("1 4 4 zzzz", answer.Trim());
        drive.AssertNoFailures();
    }

    /// <summary>
    /// A program that opened the file to write, and writes after the server
    /// changed it, goes on: the download Windows makes before the write is
    /// of the server's new version, and the write is not failed for it (the
    /// engine then keeps the write beside the server's version, as for any
    /// file the server changed under an edit).
    /// </summary>
    [SkippableFact]
    public void AProgramWritingToAFileChangedOnTheServer_IsNotFailed()
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        using var server = new OneByteServer(() => Task.CompletedTask, body: "server-v2"u8.ToArray(), lastModified: ChangedAt);
        using var drive = new Drive(output, server, prepareDownload: null, recorded: Listed);
        var path = drive.PathOf("a.txt");

        var answer = drive.RunPowerShell(
            $"$s = [IO.File]::Open('{path}', 'Open', 'ReadWrite', 'ReadWrite'); $s.SetLength(0); " +
            "$b = [Text.Encoding]::ASCII.GetBytes('mine'); $s.Write($b, 0, $b.Length); $s.Dispose(); 'written'");

        Assert.Equal("written", answer.Trim());
        Assert.Equal("mine", File.ReadAllText(path));
        drive.AssertNoFailures();
    }

    /// <summary>
    /// A download that broke off part way leaves its first part on disk, and
    /// Windows asks for the rest: in the same read on some Windows, while
    /// others fail that read and ask at the next one. When the server's file
    /// changed before that, the download is restarted as the new version:
    /// the file is all of the new version, none of the old, at the new size,
    /// and the read gets it.
    /// </summary>
    [SkippableTheory]
    [InlineData(20)]
    [InlineData(0)]
    public void ADownloadThatBrokeOff_IsFinishedAsTheNewVersion_NotAMix(int grows)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        const int length = 4 * 1024 * 1024 + 10;
        OneByteServer? server = null;
        var answers = 0;
        server = new OneByteServer(
            () =>
            {
                // The rest of the file is asked for: the server has another version now.
                if (Interlocked.Increment(ref answers) == 2)
                {
                    server!.Body = Enumerable.Repeat((byte)'b', length + grows).ToArray();
                    server.LastModified = ChangedAt;
                }

                return Task.CompletedTask;
            },
            body: Enumerable.Repeat((byte)'a', length).ToArray(),
            lastModified: ListedAsServed)
        {
            BreakAfter = 4 * 1024 * 1024,
        };
        using (server)
        using (var drive = new Drive(output, server, prepareDownload: null, name: "big.bin", identity: "big.bin", size: length, recorded: Listed))
        {
            var path = drive.PathOf("big.bin");

            var read = drive.Read("big.bin");
            if (read.Length != length + grows)
            {
                read = drive.Read("big.bin");
            }

            Assert.Equal(length + grows, read.Length);
            Assert.True(read.All(c => c == 'b'), $"The file holds {read.Count(c => c == 'a')} bytes of the old version.");
            Assert.Equal(length + grows, new FileInfo(path).Length);
            Assert.False(new CloudPlaceholderService().QueryState(path).Partial, "The file is not all on disk.");
            Assert.Empty(drive.Changed);
            Assert.Contains(server.Requests, request => request.Contains("big.bin"));
        }
    }

    /// <summary>A sync root with one online-only file, a.txt, whose placeholder names "old.txt".</summary>
    private sealed class Drive : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _root;
        private readonly SyncRootRegistrar _registrar = new();
        private readonly RcloneServeClient _serve;
        private readonly ConcurrentQueue<string> _log = new();

        /// <param name="recorded">The server's time the store records for the file's version; none when null.</param>
        public Drive(ITestOutputHelper output, OneByteServer server, SyncRootConnection.PrepareDownload? prepareDownload,
            string name = "a.txt", string identity = "old.txt", long size = 1, DateTimeOffset? recorded = null)
        {
            _output = output;
            _root = Path.Combine(Path.GetTempPath(), "opencfdrive-download", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_root, "drive"));

            // The long form, as callbacks give paths (the temp folder is an
            // 8.3 name on CI runners).
            SyncRoot = LongPath(Path.Combine(_root, "drive"));
            var now = DateTimeOffset.UtcNow;
            var store = new SqliteMetadataStore(Path.Combine(_root, "state.db"));
            store.Initialize();
            Store = store;
            if (recorded is { } time)
            {
                store.UpsertFile(identity, PathOf(name), identity, 0, isPlaceholder: true, isDirectory: false, size, time);
            }
            _serve = new RcloneServeClient(server.Url, "e2e:");
            Assert.True(_registrar.Register(SyncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);
            Connection = new SyncRootConnection(
                store,
                _serve,
                _log.Enqueue,
                listDirectory: (directory, _, _) => Task.FromResult<SyncRootConnection.DirectoryListing?>(
                    new SyncRootConnection.DirectoryListing(
                        directory.Length == 0 ? [new PlaceholderEntry(name, false, size, recorded ?? now, identity)] : [],
                        Listed: true)),
                prepareDownload: prepareDownload);
            Connection.DownloadFailed += (_, ex) => Failures.Enqueue(ex);
            Connection.ServerFileChanged += Changed.Enqueue;
            try
            {
                Assert.True(Connection.Connect(SyncRoot), "CfConnectSyncRoot failed.");
                Assert.True(new CloudPlaceholderService().EnableOnDemandPopulation(SyncRoot), "On-demand population could not be enabled.");
            }
            catch
            {
                // Left connected, Windows goes on calling a connection that
                // nothing holds any more: that ends the whole test run.
                Dispose();
                throw;
            }
        }

        public string SyncRoot { get; }

        public SyncRootConnection Connection { get; }

        public SqliteMetadataStore Store { get; }

        public ConcurrentQueue<string> Changed { get; } = new();

        public ConcurrentQueue<Exception> Failures { get; } = new();

        /// <summary>No download failed, and none was announced as a file the server changed.</summary>
        public void AssertNoFailures()
        {
            Assert.Empty(Failures);
            Assert.Empty(Changed);
        }

        public string PathOf(string name) => Path.Combine(SyncRoot, name);

        /// <summary>Reads a file from another process (the provider's own reads raise no callbacks), as text.</summary>
        public string Read(string name) =>
            Run(new ProcessStartInfo("cmd.exe", $"/d /c \"type \"{PathOf(name)}\"\""), $"type {name}");

        /// <summary>Runs a PowerShell script in another process (the provider's own file access raises no callbacks); its output.</summary>
        public string RunPowerShell(string script)
        {
            var start = new ProcessStartInfo("powershell.exe");
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script })
            {
                start.ArgumentList.Add(argument);
            }

            return Run(start, "powershell");
        }

        private string Run(ProcessStartInfo start, string label)
        {
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var finished = process.WaitForExit(TimeSpan.FromSeconds(70));
            if (!finished)
            {
                process.Kill(entireProcessTree: true);
            }

            // The service's side first, so a read that hangs (on CI) still shows why.
            foreach (var line in _log)
            {
                _output.WriteLine(line);
            }

            Assert.True(finished, $"{label} did not finish.");
            _output.WriteLine($"{label}: exit {process.ExitCode} {stderr.Result.Trim()}");
            return stdout.Result;
        }

        public void Dispose()
        {
            Connection.Disconnect();
            Connection.Dispose();
            _serve.Dispose();
            _registrar.Unregister(SyncRoot);
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }

        private static string LongPath(string path)
        {
            var buffer = new StringBuilder(1024);
            var length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
            return length > 0 && length < buffer.Capacity ? buffer.ToString() : path;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                release();
            }
        }
    }
}
