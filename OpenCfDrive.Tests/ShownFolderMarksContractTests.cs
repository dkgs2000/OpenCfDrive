using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;
using static OpenCfDrive.Tests.ShownFoldersContractTests;

namespace OpenCfDrive.Tests;

/// <summary>Tests that change a setting of the whole process: they run when no other does.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SettingsCollection
{
    public const string Name = "Settings of the process";
}

/// <summary>
/// An online-only folder is left to Windows to list when it is next read, but
/// not while a window shows it: nothing reads it then, so nothing new would
/// turn up. Here every sync run marks such a folder, as 30 s after its last
/// listing otherwise.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class ShownFolderMarksContractTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [SkippableFact]
    public async Task AnOnlineOnlyFolder_IsMarkedToBeListed_OnlyOnceNoWindowShowsIt()
    {
        SkipIfUnavailable();
        var before = Environment.GetEnvironmentVariable(SyncScheduler.RelistVariable);
        Environment.SetEnvironmentVariable(SyncScheduler.RelistVariable, "0");
        try
        {
            using var env = RcloneTestEnvironment.Start();
            using var server = new TamperingServer(env.WebDavUrl);
            var windows = new TestWindows();
            await using var drive = await StartDriveAsync(env, server, windows, output);
            var docs = drive.PathOf("docs");
            windows.Open(docs);
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            Assert.False(MarkedToBeListed(docs), "Marked though a window shows it.");

            // The window was open before the service started, too.
            await drive.StopAsync();
            await drive.StartAsync();
            Assert.False(MarkedToBeListed(docs), "Marked at the start though a window shows it.");

            windows.Close(docs);
            await drive.Engine.SyncNowAsync().WaitAsync(Timeout);
            Assert.True(MarkedToBeListed(docs), "Not marked once its window is closed.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(SyncScheduler.RelistVariable, before);
        }
    }
}
