using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Core.Storage;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>
/// Windows asks before a delete or rename and can take the question back
/// before it is answered: here because the program that asked ends first. The
/// answer is then refused, which is no problem to tell the user about (one
/// came up while Explorer deleted a folder of many files).
/// </summary>
public class WithdrawnRequestContractTest(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [SkippableTheory]
    [InlineData("del \"{0}\"")]
    [InlineData("ren \"{0}\" b.txt")]
    public void ARequestWindowsTookBack_IsNoProblem(string command)
    {
        Skip.IfNot(
            Prerequisites.CloudFilesAvailable,
            $"Cloud Files API unavailable on this host: {Prerequisites.CloudFilesReason}");

        var root = Path.Combine(Path.GetTempPath(), "opencfdrive-withdrawn", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(root, "drive");
        Directory.CreateDirectory(syncRoot);
        var log = new ConcurrentQueue<string>();
        var problems = new ConcurrentQueue<string>();
        using var asked = new ManualResetEventSlim();
        using var programEnded = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();

        void Hold()
        {
            asked.Set();
            programEnded.Wait(Timeout);
        }

        void Log(string line)
        {
            log.Enqueue(line);
            if (line.StartsWith("CF_OPERATION_TYPE_ACK_", StringComparison.Ordinal))
            {
                answered.Set();
            }
        }

        var store = new SqliteMetadataStore(Path.Combine(root, "state.db"));
        store.Initialize();
        using var server = new OneByteServer(() => Task.CompletedTask);
        using var serve = new RcloneServeClient(server.Url, "e2e:");
        var registrar = new SyncRootRegistrar();
        Assert.True(registrar.Register(syncRoot, Guid.NewGuid(), Guid.NewGuid()).Success);
        using var connection = new SyncRootConnection(
            store,
            serve,
            Log,
            localDelete: (_, _, _, _) => Hold(),
            localRename: (_, _, _, _, _) => Hold(),
            listDirectory: (_, _, _) => Task.FromResult<SyncRootConnection.DirectoryListing?>(
                new([new PlaceholderEntry("a.txt", false, 1, DateTimeOffset.UtcNow, "a.txt")])),
            problem: problems.Enqueue);

        try
        {
            Assert.True(connection.Connect(syncRoot), "CfConnectSyncRoot failed.");
            Assert.True(new CloudPlaceholderService().EnableOnDemandPopulation(syncRoot));

            // From another process: Windows does not ask about the drive's own.
            using (var program = Start(string.Format(command, Path.Combine(syncRoot, "a.txt"))))
            {
                Assert.True(asked.Wait(Timeout), "Windows did not ask.");
                program.Kill();
                Assert.True(program.WaitForExit(Timeout), "The program did not end while Windows waited for the answer.");
            }

            programEnded.Set();
            Assert.True(answered.Wait(Timeout), "The answer was not refused.");
        }
        finally
        {
            programEnded.Set();
            connection.Disconnect();
            registrar.Unregister(syncRoot);
            foreach (var line in log)
            {
                output.WriteLine(line);
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // ignored
            }
        }

        var answer = Assert.Single(log, line => line.StartsWith("CF_OPERATION_TYPE_ACK_", StringComparison.Ordinal));
        Assert.Contains(@"\a.txt' not needed", answer);
        Assert.Contains("0x8007018E", answer);
        Assert.Empty(problems);
    }

    private static Process Start(string command) =>
        Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c \"{command}\"") { UseShellExecute = false, CreateNoWindow = true })!;
}
