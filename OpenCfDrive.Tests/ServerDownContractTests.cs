using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// A server that is down while something in front of it still answers, as a
/// tunnel or a proxy does (Cloudflare: 530, "error code: 1033"). rclone passes
/// that on as any failed request, so nothing in it says that the server is
/// gone. The drive goes offline all the same, which the user is told once,
/// however much of what it was doing fails.
/// </summary>
public sealed class ServerDownContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const FileAttributes Pinned = (FileAttributes)0x00080000;

    private const string WentOffline = "working offline until it answers";

    private static readonly string[] Folders = ["one", "two", "three", "four", "five", "six"];

    /// <summary>
    /// The incident: each folder kept current was a problem of its own, and
    /// the run went on to the next.
    /// </summary>
    [SkippableFact]
    public async Task FoldersThatCannotBeListed_PutTheDriveOffline_AndNoneIsAProblem()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);

        server.GoDown();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.False(drive.Engine.IsOnline, "The drive is online, and its server is down.");
        Assert.Empty(drive.Problems);
        Assert.Single(drive.Logged, line => line.Contains(WentOffline, StringComparison.Ordinal));

        // The run stopped at the first: the top folder.
        Assert.All(Folders, folder => Assert.Equal(0, server.LookupsWhileDown($"/{folder}/")));

        // Back again, what changed on the server meanwhile comes in.
        await StillDownAsync(drive);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "two/new.txt", "new"u8.ToArray());
        server.ComeBack();
        var added = drive.Next("Server added in 'two'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await added.WaitAsync(Timeout);
        Assert.True(drive.Engine.IsOnline, "The drive is offline, and its server is back.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// The server is there, and refuses one folder: the others are looked at,
    /// and that one shows as not synced until it can be listed again. No
    /// notification: every look tries it again.
    /// </summary>
    [SkippableFact]
    public async Task OneFolderThatCannotBeListed_IsAProblem_AndTheDriveStaysOnline()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);

        server.RefusesListingOf = "/three/";
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "six/new.txt", "new"u8.ToArray());
        var added = drive.Next("Server added in 'six'");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await added.WaitAsync(Timeout);

        Assert.True(drive.Engine.IsOnline, "The drive went offline for one folder.");
        Assert.Contains("could not list 'three'", Assert.Single(drive.Problems));
        Assert.Empty(drive.GivenUp);
        Assert.Equal("three", Assert.Single(drive.Engine.NotSynced()).Path);
        Assert.Equal(new SyncActivity(NotReceived: 1), drive.Engine.Activity);

        server.RefusesListingOf = null;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Empty(drive.Engine.NotSynced());
        Assert.Equal(new SyncActivity(), drive.Engine.Activity);
    }

    /// <summary>
    /// A folder the server does not find is gone once the one above was listed.
    /// That it is still there after that is a problem, which its own turns
    /// tell: "sync now" looks beside the runs, and may come between the two.
    /// </summary>
    [SkippableFact]
    public async Task AFolderTheServerDoesNotFind_IsAProblemAtItsTurns_NotAtASyncNow()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);

        server.RefusesListingWith = 404;
        server.RefusesListingOf = "/three/";
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Contains(drive.Logged, line => line.Contains("The server no longer has 'three'", StringComparison.Ordinal));
        Assert.Empty(drive.Problems);

        for (var turn = 0; turn < 2; turn++)
        {
            drive.Engine.PollSchedule.MakeAllDue();
            await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        }

        Assert.Contains("could not list 'three'", Assert.Single(drive.Problems));
    }

    /// <summary>
    /// The server takes connections and says nothing, and rclone asks it at
    /// the start what it can do: the drive starts all the same, offline. It is
    /// asked again once it answers.
    /// </summary>
    [SkippableFact]
    public async Task AServerThatNeverAnswers_DoesNotHoldUpTheStart()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var address = silent.LocalEndpoint.ToString()!;
        using (var client = new HttpClient())
        {
            using var made = await client.PostAsJsonAsync($"{env.RcUrl}/config/create", new
            {
                name = "silent",
                type = "ftp",
                parameters = new { host = "127.0.0.1", port = ((IPEndPoint)silent.LocalEndpoint).Port.ToString(), user = "demo", pass = "demo" },
                opt = new { obscure = true },
            });
            Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        }

        await using var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "silent:");
        Directory.CreateDirectory(drive.Root);
        File.WriteAllText(drive.PathOf("here.txt"), "here"); // else the top folder cannot be opened offline
        await drive.StartAsync();
        Assert.False(drive.Engine.IsOnline, "The drive is online, and its server does not answer.");
        Assert.Single(drive.Logged, line => line.Contains(WentOffline, StringComparison.Ordinal));
        Assert.DoesNotContain(drive.Logged, IsWhatItCanDo);

        silent.Stop();
        using var server = RcloneTestEnvironment.ServeFtp(env.TempRoot, address);
        try
        {
            var sent = drive.Next("Uploaded 'here.txt'");
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            await sent.WaitAsync(Timeout);
            Assert.Single(drive.Logged, IsWhatItCanDo);
            Assert.Empty(drive.Problems);
        }
        finally
        {
            server.Kill();
        }

        static bool IsWhatItCanDo(string line) => line.StartsWith("'silent:' ", StringComparison.Ordinal);
    }

    /// <summary>What is made here meanwhile waits, as offline: it did not fail.</summary>
    [SkippableFact]
    public async Task FilesThatCannotBeSent_WaitForTheServer_AndNoneIsAProblem()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);

        server.GoDown();
        var offline = drive.Next(WentOffline);
        var names = new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt" };
        foreach (var name in names)
        {
            File.WriteAllText(drive.PathOf(name), $"in {name}");
        }

        await offline.WaitAsync(Timeout);
        await StillDownAsync(drive);
        Assert.Empty(drive.Problems);
        Assert.Equal(0, drive.Engine.Activity.Failing);

        // Those under way when the first failed; the others were not tried.
        Assert.InRange(names.Count(name => server.LookupsWhileDown($"/{name}") > 0), 1, 3);
        Assert.Single(drive.Logged, line => line.Contains(WentOffline, StringComparison.Ordinal));

        server.ComeBack();
        var sent = names.Select(name => drive.Next($"Uploaded '{name}'")).ToList();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await Task.WhenAll(sent).WaitAsync(Timeout);
        Assert.All(names, name => Assert.Equal($"in {name}", RcloneTestEnvironment.GetFile(env.WebDavUrl, name)));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Two uploads of one run: the server is down for the one that ends first,
    /// and back before the other ends. The run ends only then, and the outage
    /// is over: the drive goes offline when the first fails, and not again.
    /// Also for a failure that says itself that the server is gone, which
    /// needs no check.
    /// </summary>
    [SkippableTheory]
    [InlineData(TamperingServer.TunnelError)]
    [InlineData("dial tcp: lookup server.example: no such host")]
    public async Task AnOutageThatIsOverBeforeTheRunEnds_IsNotTakenForANewOne(string says)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "one/online-only.txt", "there"u8.ToArray());
        await using var drive = await StartDriveAsync(env, server);

        // Both made while the drive is offline, so one run sends them.
        server.GoDown();
        var offline = drive.Next(WentOffline);
        File.WriteAllText(drive.PathOf("long.txt"), "takes long");
        File.WriteAllText(drive.PathOf("short.txt"), "is short");
        await offline.WaitAsync(Timeout);
        await StillDownAsync(drive);
        var longHeld = server.HoldUploadOf("long.txt");
        var shortHeld = server.HoldUploadOf("short.txt");
        server.ComeBack();
        var run = drive.Engine.SyncNowAsync();
        await Task.WhenAll(longHeld, shortHeld).WaitAsync(Timeout);

        server.GoDown(says: says);
        offline = drive.Next(WentOffline);
        server.ReleaseUploadOf("short.txt");
        await offline.WaitAsync(Timeout);

        // Back: a file opened offline has the server checked.
        server.ComeBack();
        var online = drive.Next("working online");
        TryRun($"/c type \"{Path.Combine(drive.PathOf("one"), "online-only.txt")}\" > nul 2> nul");
        await online.WaitAsync(Timeout);

        var sent = new[] { "long.txt", "short.txt" }.Select(name => drive.Next($"Uploaded '{name}'")).ToList();
        server.ReleaseUploadOf("long.txt");
        await Task.WhenAll(sent.Append(run)).WaitAsync(Timeout);
        Assert.Equal(2, drive.Logged.Count(line => line.Contains(WentOffline, StringComparison.Ordinal)));
        Assert.True(drive.Engine.IsOnline, "The drive is offline, and its server is back.");
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder deleted here is asked for once, not again and again while the
    /// server is down, and goes with what is in it once that is back.
    /// </summary>
    [SkippableFact]
    public async Task ADeletedFolder_IsAskedForOnce_AndGoesOnceTheServerIsBack()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        var names = Enumerable.Range(1, 6).Select(i => $"file{i}.txt").ToList();
        foreach (var name in names)
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, $"gone/{name}", "old"u8.ToArray());
        }

        await using var drive = await StartDriveAsync(env, server);
        Run($"/c dir /b \"{drive.PathOf("gone")}\"");
        await drive.RestAsync();

        server.GoDown();
        var offline = drive.Next(WentOffline);
        Run($"/c rmdir /s /q \"{drive.PathOf("gone")}\"");
        await offline.WaitAsync(Timeout);
        await StillDownAsync(drive);
        Assert.Empty(drive.Problems);
        Assert.InRange(server.LookupsWhileDown("/gone") + names.Sum(name => server.LookupsWhileDown($"/gone/{name}")), 0, 1);

        server.ComeBack();
        var deleted = drive.Next("Deleted remote folder");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await deleted.WaitAsync(Timeout);
        Assert.All(names, name => Assert.False(RcloneTestEnvironment.RemoteFileExists(env.WebDavUrl, $"gone/{name}")));
        Assert.Empty(drive.Problems);
    }

    /// <summary>An online-only file that is opened: it cannot be, and the drive is offline.</summary>
    [SkippableFact]
    public async Task AFileThatCannotBeDownloaded_PutsTheDriveOffline_AndIsNoProblem()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "one/online-only.txt", "there"u8.ToArray());
        await using var drive = await StartDriveAsync(env, server);

        server.GoDown();
        var offline = drive.Next(WentOffline);
        var file = Path.Combine(drive.PathOf("one"), "online-only.txt");

        // (type ends with 0 also when it could not read.)
        Assert.NotEqual("there", RunAndRead($"/c type \"{file}\"").Said);
        await offline.WaitAsync(Timeout);
        Assert.Empty(drive.Problems);
        Assert.DoesNotContain((await drive.Engine.GetTransfersAsync()).Recent, transfer => transfer.State == TransferState.Failed);

        await StillDownAsync(drive);
        server.ComeBack();
        var online = drive.Next("working online");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await online.WaitAsync(Timeout);
        Assert.Equal("there", RunAndRead($"/c type \"{file}\"").Said);
        Assert.Empty(drive.Problems);
    }

    /// <summary>The server goes down between the listing that finds a kept file's new version and its download.</summary>
    [SkippableFact]
    public async Task AKeptFilesNewVersion_ThatCannotBeDownloaded_ComesOnceTheServerIsBack()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var file = Path.Combine(drive.PathOf("one"), "here.txt");
        File.SetAttributes(file, File.GetAttributes(file) | Pinned);

        RcloneTestEnvironment.PutFile(env.WebDavUrl, "one/here.txt", "the second version"u8.ToArray());
        server.HoldDownloads();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await server.DownloadHeld.Task.WaitAsync(Timeout);
        server.GoDown();
        var offline = drive.Next(WentOffline);
        server.ReleaseDownloads();
        await offline.WaitAsync(Timeout);
        Assert.Empty(drive.Problems);

        await StillDownAsync(drive);
        server.ComeBack();
        var applied = drive.Next("the new version is on this PC");
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await applied.WaitAsync(Timeout);
        Assert.Equal("the second version", File.ReadAllText(file));
        Assert.Empty(drive.Problems);
    }

    private static void SkipIfUnavailable()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
    }

    /// <summary>A drive whose folders each hold a downloaded file, so that every full run lists them all.</summary>
    private async Task<Drive> StartDriveAsync(RcloneTestEnvironment env, TamperingServer server)
    {
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        foreach (var folder in Folders)
        {
            RcloneTestEnvironment.PutFile(env.WebDavUrl, $"{folder}/here.txt", "here"u8.ToArray());
        }

        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        foreach (var folder in Folders)
        {
            Run($"/c type \"{Path.Combine(drive.PathOf(folder), "here.txt")}\" > nul");
        }

        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Empty(drive.Problems);
        return drive;
    }

    /// <summary>
    /// A run while the drive is offline, and the end of the check it starts:
    /// the next run then starts a check of its own.
    /// </summary>
    private static async Task StillDownAsync(Drive drive)
    {
        var checkedAgain = drive.Next("The server still cannot be reached");
        await drive.Engine.ScheduledSyncAsync().WaitAsync(Timeout);
        await checkedAgain.WaitAsync(Timeout);
    }
}
