using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using Drive = OpenCfDrive.Tests.UploadContractTests.Drive;

namespace OpenCfDrive.Tests;

/// <summary>
/// Files a program keeps open for writing while it works in them (a CAD or
/// BIM model), through the engine on a real drive with real rclone. The time
/// a file has to stay unchanged for passes when a test says so.
/// </summary>
public sealed class OpenFileUploadContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private static readonly string[] Models = [".rvt"];
    private const string Waits = "it is sent once it has not changed";

    private readonly ManualTime _time = new();

    [SkippableTheory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.ReadWrite)]
    public async Task ASaveOfAFileKeptOpen_IsSentOnce_AndMarkedInSyncOnceClosed(FileShare share)
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var path = drive.PathOf("model.rvt");
        var waits = drive.Next(Waits);
        using (var held = Hold(path, "saved while open", share))
        {
            await waits.WaitAsync(Timeout);
            Assert.Empty(server.Proxy!.Uploads);

            // The timer set for it fires: nothing else has to ask.
            var sent = drive.Next("Uploaded 'model.rvt'");
            _time.Pass(OpenFileCopies.SettleTime);
            _time.Fire();
            await sent.WaitAsync(Timeout);
            Assert.Equal("saved while open", server.Read("model.rvt"));

            // Held and unchanged: neither sent nor looked up again.
            var lookups = server.Proxy.Lookups("/model.rvt");
            await drive.RestAsync();
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            Assert.Single(server.Proxy.Uploads);
            Assert.Equal(lookups, server.Proxy.Lookups("/model.rvt"));
            Assert.False(InSync(path));
        }

        await drive.RestAsync();
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);

        Assert.Single(server.Proxy!.Uploads);
        Assert.True(InSync(path), "Not marked in sync after it was closed.");
        Assert.Empty(drive.Problems);
        var copies = OpenFileCopies.FolderFor(drive.Root, Path.Combine(Path.GetDirectoryName(drive.Root)!, "state.db"));
        Assert.Empty(Directory.GetDirectories(copies));
    }

    /// <summary>Nothing configured, or another extension: sent once the program closes it, as before.</summary>
    [SkippableTheory]
    [InlineData("")]
    [InlineData(".rfa")]
    public async Task AFileNotToBeSentWhileOpen_WaitsUntilItIsClosed(string extension)
    {
        await using var server = await ServerAsync(s3: false, extension.Length == 0 ? [] : [extension]);
        var drive = server.Drive;
        var waits = drive.Next("it is sent once that closes it");
        using (Hold(drive.PathOf("model.rvt"), "saved while open"))
        {
            await waits.WaitAsync(Timeout);
            _time.Pass(OpenFileCopies.SettleTime);
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            Assert.Empty(server.Proxy!.Uploads);
        }

        var sent = drive.Next("Uploaded 'model.rvt'");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
        Assert.Equal("saved while open", server.Read("model.rvt"));
    }

    [SkippableFact]
    public async Task AFileStillBeingWritten_IsNeverSentInPart()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var waits = drive.Next(Waits);
        using var held = Hold(drive.PathOf("model.rvt"), "[part]");
        await waits.WaitAsync(Timeout);
        for (var i = 0; i < 3; i++)
        {
            _time.Pass(TimeSpan.FromSeconds(9));
            Write(held, "[part]");
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            Assert.Empty(server.Proxy!.Uploads);
        }

        await SettleAndSendAsync(drive, "model.rvt");

        Assert.Equal("[part][part][part][part]", server.Read("model.rvt"));
        Assert.Single(server.Proxy!.Uploads);
    }

    [SkippableFact]
    public async Task AnEditThatKeepsSizeAndTime_AfterItWasSent_IsSentOnceClosed()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var waits = drive.Next(Waits);
        using (var held = Hold(drive.PathOf("model.rvt"), "as it was saved"))
        {
            await waits.WaitAsync(Timeout);
            await SettleAndSendAsync(drive, "model.rvt");
            await drive.RestAsync();
            var time = File.GetLastWriteTimeUtc(held.SafeFileHandle);
            held.Position = 0;
            held.Write("AS"u8);
            held.Flush(flushToDisk: true);
            File.SetLastWriteTimeUtc(held.SafeFileHandle, time);
        }

        var sent = drive.Next("Uploaded 'model.rvt'");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);

        Assert.Equal("AS it was saved", server.Read("model.rvt"));
    }

    /// <summary>
    /// A save as a BIM program makes it: the file renamed to a numbered
    /// backup, the oldest backup deleted, and a new file written under the
    /// name and kept open. The name is on the server all the while.
    /// </summary>
    /// <param name="sentWhileOpen">The save before this one was sent while the program held the file.</param>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ASaveThatKeepsABackup_LeavesTheNameOnTheServer(bool s3, bool sentWhileOpen)
    {
        await using var server = await ServerAsync(s3);
        var drive = server.Drive;
        var path = drive.PathOf("model.rvt");
        await SaveAsync(drive, "model.0001.rvt", "the oldest");
        if (sentWhileOpen)
        {
            var waits = drive.Next(Waits);
            using var earlier = Hold(path, "before this save");
            await waits.WaitAsync(Timeout);
            await SettleAndSendAsync(drive, "model.rvt");
            await drive.RestAsync();
        }
        else
        {
            await SaveAsync(drive, "model.rvt", "before this save");
        }

        var held = drive.Next(Waits);
        var copied = drive.Next("Copied remote");

        // By another process: Cloud Files tells a provider nothing of its own.
        UploadContractTests.Run($"/c ren \"{path}\" model.0002.rvt && del \"{drive.PathOf("model.0001.rvt")}\"");
        using var next = Hold(path, "after this save, longer");
        await copied.WaitAsync(Timeout);
        await held.WaitAsync(Timeout);

        // The new one is not sent yet: the name still has the one before.
        Assert.Equal("before this save", server.Read("model.rvt"));
        Assert.Equal("before this save", server.Read("model.0002.rvt"));

        await SettleAndSendAsync(drive, "model.rvt");
        await drive.RestAsync();
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);

        Assert.Equal("after this save, longer", server.Read("model.rvt"));
        Assert.Equal("before this save", server.Read("model.0002.rvt"));
        Assert.False(server.Has("model.0001.rvt"));
        Assert.Empty(server.Proxy?.Downloads ?? []); // the server made the copy itself
        Assert.Empty(drive.Problems);
        Assert.DoesNotContain(drive.Logged, line => line.StartsWith("Server changed", StringComparison.Ordinal));
        Assert.DoesNotContain(drive.Logged, line => line.StartsWith("Uploaded 'model.0002.rvt'", StringComparison.Ordinal));
    }

    /// <summary>
    /// The server has another device's version under the name: it is not
    /// copied but moved, as ever, and nothing is written over.
    /// </summary>
    [SkippableFact]
    public async Task ASaveThatKeepsABackup_OfAFileChangedOnTheServer_MovesIt()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var path = drive.PathOf("model.rvt");
        await SaveAsync(drive, "model.rvt", "this PC's");
        server.Put("model.rvt", "another device's version");

        var held = drive.Next(Waits);
        UploadContractTests.Run($"/c ren \"{path}\" model.0002.rvt");
        using var next = Hold(path, "the next save");
        await held.WaitAsync(Timeout);
        await SettleAndSendAsync(drive, "model.rvt");

        Assert.Equal("another device's version", server.Read("model.0002.rvt"));
        Assert.Equal("the next save", server.Read("model.rvt"));
        Assert.DoesNotContain(drive.Logged, line => line.StartsWith("Copied remote", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task ACopyWhoseAnswerIsLost_IsKnownForTheOneMade()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var path = drive.PathOf("model.rvt");
        await SaveAsync(drive, "model.rvt", "before this save");

        server.Proxy!.LoseNextAnswer("COPY");
        var held = drive.Next(Waits);
        var copied = drive.Next("Copied remote");
        UploadContractTests.Run($"/c ren \"{path}\" model.0002.rvt");
        using var next = Hold(path, "after this save");
        await copied.WaitAsync(Timeout);
        await held.WaitAsync(Timeout);
        await SettleAndSendAsync(drive, "model.rvt");

        Assert.Equal("after this save", server.Read("model.rvt"));
        Assert.Equal("before this save", server.Read("model.0002.rvt"));
        Assert.Contains(drive.Logged, line => line.EndsWith("its answer was lost.", StringComparison.Ordinal));
        Assert.Empty(drive.Problems);
    }

    [SkippableFact]
    public async Task AnotherDevicesChange_WhileTheFileIsHeld_KeepsBoth()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var path = drive.PathOf("model.rvt");
        await SaveAsync(drive, "model.rvt", "common");
        server.Put("model.rvt", "another device's version");

        var waits = drive.Next(Waits);
        using (Hold(path, "this PC's next save"))
        {
            await waits.WaitAsync(Timeout);
            var copySent = drive.Next("Uploaded 'model (conflicted copy");
            _time.Pass(OpenFileCopies.SettleTime);
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
            await copySent.WaitAsync(Timeout);
        }

        await drive.RestAsync();
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);

        Assert.Equal("another device's version", server.Read("model.rvt"));
        var copy = Assert.Single(Directory.GetFiles(drive.Root).Select(Path.GetFileName).OfType<string>(), ConflictCopies.IsConflictCopy);
        Assert.Equal("this PC's next save", server.Read(copy));
    }

    [SkippableFact]
    public async Task ASaveNotSentWhenTheServiceStops_IsSentAfterIt_AndCopiesLeftAreRemoved()
    {
        await using var server = await ServerAsync(s3: false);
        var drive = server.Drive;
        var waits = drive.Next(Waits);
        using var held = Hold(drive.PathOf("model.rvt"), "saved, not sent yet");
        await waits.WaitAsync(Timeout);
        await drive.StopAsync();
        var copies = OpenFileCopies.FolderFor(drive.Root, Path.Combine(Path.GetDirectoryName(drive.Root)!, "state.db"));
        var leftover = Path.Combine(copies, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "model.rvt"), "left by a run that was killed");

        waits = drive.Next(Waits);
        await drive.StartAsync();
        Assert.False(Directory.Exists(leftover));
        await waits.WaitAsync(Timeout);
        await SettleAndSendAsync(drive, "model.rvt");

        Assert.Equal("saved, not sent yet", server.Read("model.rvt"));
    }

    private static bool InSync(string path) => new CloudPlaceholderService().QueryState(path).InSync;

    private static FileStream Hold(string path, string content, FileShare share = FileShare.Read)
    {
        var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, share);
        Write(file, content);
        return file;
    }

    private static void Write(FileStream file, string content)
    {
        file.Write(System.Text.Encoding.UTF8.GetBytes(content));
        file.Flush(flushToDisk: true);
    }

    /// <summary>A file saved and closed, sent and marked in sync.</summary>
    private static async Task SaveAsync(Drive drive, string name, string content)
    {
        var sent = drive.Next($"Uploaded '{name}'");
        File.WriteAllText(drive.PathOf(name), content);
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();
    }

    /// <summary>The file stays as it is for the settle time, and a run sends it.</summary>
    private async Task SettleAndSendAsync(Drive drive, string name)
    {
        var sent = drive.Next($"Uploaded '{name}'");

        // One run to see it as it is now, one after the settle time.
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        _time.Pass(OpenFileCopies.SettleTime);
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await sent.WaitAsync(Timeout);
    }

    private async Task<Server> ServerAsync(bool s3, string[]? sendWhileOpen = null)
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        var env = RcloneTestEnvironment.Start();
        TamperingServer? proxy = null;
        S3Server? bucket = null;
        string remote;
        if (s3)
        {
            bucket = await S3Server.StartAsync(env.TempRoot, env.RcUrl);
            remote = bucket.Remote;
        }
        else
        {
            proxy = new TamperingServer(env.WebDavUrl);
            await UploadContractTests.AddRemoteAsync(env.RcUrl, "probe", proxy.Url);
            remote = "probe:";
        }

        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), remote)
        {
            SendWhileOpen = sendWhileOpen ?? Models,
            FileTime = _time,
        };
        await drive.StartAsync();
        return new Server(env, proxy, bucket, drive);
    }

    /// <summary>A server of its own, and the drive on it.</summary>
    private sealed record Server(RcloneTestEnvironment Env, TamperingServer? Proxy, S3Server? Bucket, Drive Drive) : IAsyncDisposable
    {
        private string Folder => Bucket?.Folder ?? Path.Combine(Env.TempRoot, "server-data");

        public bool Has(string name) => File.Exists(Path.Combine(Folder, name));

        public string Read(string name) => File.ReadAllText(Path.Combine(Folder, name));

        /// <summary>Another device's upload (WebDAV only).</summary>
        public void Put(string name, string content) =>
            RcloneTestEnvironment.PutFile(Env.WebDavUrl, name, System.Text.Encoding.UTF8.GetBytes(content));

        public async ValueTask DisposeAsync()
        {
            await Drive.DisposeAsync();
            Proxy?.Dispose();
            Bucket?.Dispose();
            Env.Dispose();
        }
    }
}
