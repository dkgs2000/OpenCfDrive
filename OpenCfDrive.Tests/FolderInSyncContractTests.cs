using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Services;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.UploadContractTests;

namespace OpenCfDrive.Tests;

/// <summary>
/// Explorer shows a folder that is not marked in sync with the sync arrows,
/// and Windows takes that mark off at every rename. So a folder has to get it
/// back once the server has it under its new name, whatever was done in it
/// meanwhile, or it keeps the arrows for good.
/// </summary>
public sealed class FolderInSyncContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private const FileAttributes Pinned = (FileAttributes)0x00080000;

    /// <summary>
    /// Renamed, and a file moved into it before the rename is sent, which
    /// changes the folder's own modified time ("New folder" in Explorer, given
    /// its name and filled at once).
    /// </summary>
    [SkippableFact]
    public async Task AFolderFilledBeforeItsRenameIsSent_IsInSync_OnceItIs()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var (made, docs) = (drive.PathOf("made"), drive.PathOf("docs"));

        var renamed = drive.Next("Renamed remote folder 'probe:made' -> 'docs'");
        var moved = drive.Next("Renamed remote 'probe:other.txt' -> 'docs/other.txt'");
        Run($"/c ren \"{made}\" docs&move \"{drive.PathOf("other.txt")}\" \"{docs}\"");
        await Task.WhenAll(renamed, moved).WaitAsync(Timeout);
        await drive.RestAsync();

        // In sync as soon as the rename was made, not only once the folder was
        // looked at: Explorer is told of it right after the first.
        Assert.True(drive.ItemsTold.First(told => told.Path == docs).InSync, "The folder was not in sync once its rename was sent.");
        Assert.True(InSync(docs), "The folder is not in sync.");
        Assert.All(Directory.GetFiles(docs), file => Assert.True(InSync(file), $"{file} is not in sync."));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// Renamed again at the moment the server has made the first rename: not
    /// in sync while the second one waits, and in sync once that is sent.
    /// </summary>
    [SkippableFact]
    public async Task AFolderRenamedAgain_AsItsRenameIsMade_IsInSync_OnlyOnceThatIsSent()
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var (made, docs, papers) = (drive.PathOf("made"), drive.PathOf("docs"), drive.PathOf("papers"));

        int? exit = null;
        bool? whileItWaited = null;
        drive.OnLogged = message =>
        {
            // The engine goes on when this returns.
            if (message.Contains("Renamed remote folder 'probe:made' -> 'docs'", StringComparison.Ordinal))
            {
                exit = TryRun($"/c ren \"{docs}\" papers");
            }
            else if (message.Contains("Renamed remote folder 'probe:docs' -> 'papers'", StringComparison.Ordinal))
            {
                whileItWaited = InSync(papers);
            }
        };
        var sent = drive.Next("Renamed remote folder 'probe:docs' -> 'papers'");
        Run($"/c ren \"{made}\" docs");
        await sent.WaitAsync(Timeout);
        await drive.RestAsync();

        Assert.Equal(0, exit);
        Assert.False(whileItWaited, "The folder was in sync while its second rename waited.");
        Assert.True(drive.ItemsTold.First(told => told.Path == papers).InSync, "The folder was not in sync once its second rename was sent.");
        Assert.True(InSync(papers), "The folder is not in sync.");
        Assert.Equal("papers/", new CloudPlaceholderService().ServerPathOf(papers));
        Assert.Equal("note", RcloneTestEnvironment.GetFile(env.WebDavUrl, "papers/note.txt"));
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// One that has lost its mark, however that came (v0.8.0 left some so),
    /// gets it back when it is listed, with no request but the listing; and
    /// "Always keep on this device" stays on it.
    /// </summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderNotInSync_WithNothingWaiting_IsMarked_WhenItIsListed(bool kept)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var made = drive.PathOf("made");
        if (kept)
        {
            Run($"/c attrib +P \"{made}\"");
            await drive.RestAsync();
        }

        Placeholders.ClearInSync(made);
        drive.ItemsTold.Clear();
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.True(InSync(made), "The folder is not in sync.");
        Assert.Contains((made, true), drive.ItemsTold);
        Assert.Equal(kept, (File.GetAttributes(made) & Pinned) != 0);
        Assert.Empty(drive.Problems);
    }

    /// <summary>
    /// A folder whose rename the server has not made is not in sync, though all
    /// that is in it is, and is not marked by any look at the server; nor is
    /// what has its old name by now. Once the server makes it, it is.
    /// </summary>
    [SkippableTheory]
    [InlineData("md made")]
    [InlineData("ren second made")]
    public async Task AFolderWhoseRenameWaits_IsNotMarked_UntilItIsSent(string then)
    {
        SkipIfUnavailable();
        using var env = RcloneTestEnvironment.Start();
        using var server = new TamperingServer(env.WebDavUrl);
        await using var drive = await StartDriveAsync(env, server);
        var (made, docs) = (drive.PathOf("made"), drive.PathOf("docs"));

        server.RefusalStatus = 409;
        server.Refuses = "MOVE";
        var failed = drive.Next("Rename propagation failed for 'made/'");
        Run($"/c cd /d \"{drive.Root}\"&ren made docs&{then}");
        await failed.WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);

        Assert.True(InSync(Path.Combine(docs, "note.txt")), "The file in it is not in sync.");
        Assert.False(InSync(docs), "The folder was marked in sync, and the server has it under its old name.");
        Assert.False(InSync(made), "What has its old name was marked in sync.");

        server.Refuses = null;
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
        Assert.Equal("note", RcloneTestEnvironment.GetFile(env.WebDavUrl, "docs/note.txt"));
        Assert.True(InSync(docs), "The folder is not in sync.");
        Assert.True(InSync(made), "What has its old name is not in sync.");
        Assert.Equal("docs/", new CloudPlaceholderService().ServerPathOf(docs));
        Assert.Equal("made/", new CloudPlaceholderService().ServerPathOf(made));
    }

    /// <summary>A drive with the folders made (with note.txt) and second, and other.txt, all sent and listed.</summary>
    private async Task<Drive> StartDriveAsync(RcloneTestEnvironment env, TamperingServer server)
    {
        await AddRemoteAsync(env.RcUrl, "probe", server.Url);
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "made/note.txt", "note"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "second/more.txt", "more"u8.ToArray());
        RcloneTestEnvironment.PutFile(env.WebDavUrl, "other.txt", "other"u8.ToArray());
        var drive = new Drive(output, new RcloneEndpoint(env.RcUrl), "probe:");
        await drive.StartAsync();
        foreach (var folder in new[] { "made", "second" })
        {
            Run($"/c dir /b \"{drive.PathOf(folder)}\"");
            Assert.True(InSync(drive.PathOf(folder)), $"{folder} is not in sync to begin with.");
        }

        await drive.RestAsync();
        return drive;
    }

    private static bool InSync(string path) => new CloudPlaceholderService().QueryState(path).InSync;

    private static void SkipIfUnavailable()
    {
        Skip.IfNot(Prerequisites.RcloneEnvironmentAvailable, "rclone.exe unavailable.");
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
    }
}
