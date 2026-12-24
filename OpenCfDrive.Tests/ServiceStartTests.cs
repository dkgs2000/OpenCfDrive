using System.Diagnostics;
using OpenCfDrive.App;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Core.Storage;

namespace OpenCfDrive.Tests;

/// <summary>
/// The service as a program of its own, with settings it must not start a
/// drive with. It stops before it registers the folder or runs rclone, so
/// none of these makes a drive.
/// </summary>
[Collection(SettingsCollection.Name)]
public sealed class ServiceStartTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string? _settings = Environment.GetEnvironmentVariable(DriveSettingsFile.PathVariable);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-start", Guid.NewGuid().ToString("N"));

    private string Drive => Path.Combine(_folder, "drive");

    private string Second => Path.Combine(_folder, "second");

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    public ServiceStartTests() => Directory.CreateDirectory(Drive);

    /// <summary>
    /// The settings name another remote than the folder's: the service runs, to
    /// say so, and leaves the folder and what is known about it alone.
    /// </summary>
    [Fact]
    public async Task WithAnotherRemotesFolder_NothingIsSynced_AndTheAppIsTold()
    {
        var database = SyncStatePaths.DatabasePath(Drive);
        SqliteMetadataStore.Open(database, isDrive: false, "box:");
        DriveSettingsFile.Save(new DriveSettings { SyncRoot = Drive, Remote = "nas:" }, SettingsPath);

        using var service = Start([]);
        try
        {
            using var enough = new CancellationTokenSource(Patience);
            var failed = new TaskCompletionSource<ServicePulse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = ServiceControl.WatchAsync(
                Drive,
                pulse =>
                {
                    if (pulse.State != ServiceState.Starting)
                    {
                        failed.TrySetResult(pulse);
                    }
                },
                Patience,
                enough.Token);

            var pulse = await failed.Task.WaitAsync(Patience);
            Assert.Equal(ServiceState.Failed, pulse.State);
            Assert.Contains("belongs to box:, not to nas:", pulse.Detail);

            await ServiceControl.RequestStopAsync(Drive, Patience);
            await service.WaitForExitAsync(enough.Token);
            await watch;
        }
        finally
        {
            End(service);
        }

        Assert.Equal(0, service.ExitCode);
        Assert.False(SyncRootRegistrar.IsSyncRoot(Drive));
        Assert.Equal("box:", new SqliteMetadataStore(database).Remote);
    }

    /// <summary>
    /// Of several drives, the app starts the one it means. (The second one's
    /// folder is another remote's, so that no drive is made of it.)
    /// </summary>
    [Fact]
    public async Task OfSeveralDrives_TheAppStartsTheOneItMeans()
    {
        SqliteMetadataStore.Open(SyncStatePaths.DatabasePath(Second), isDrive: false, "box:");
        SaveTwoDrives("work:");
        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, SettingsPath);

        Assert.Null(await SyncService.StartAsync(Second));
        try
        {
            Assert.False(ServiceControl.IsRunning(Drive));
            var status = await ServiceControl.GetStatusAsync(Second, Patience);
            Assert.Equal((Second, "work:"), (status!.SyncRoot, status.Remote));
        }
        finally
        {
            Assert.Null(await SyncService.StopAsync(Second));
        }
    }

    /// <summary>
    /// With several drives, one has to be named; and one that shares files with
    /// one before it, which only settings edited by hand have, does not run.
    /// </summary>
    [Theory]
    [InlineData("work:", null, "There are 2 drives")]
    [InlineData("work:", "nowhere", "is not the folder of a drive")]
    [InlineData("nas:photos", "second", "nas:photos is inside nas:")]
    public async Task ADriveThatCantBeTold_OrSharesFiles_DoesNotStart(string remote, string? named, string says)
    {
        SaveTwoDrives(remote);

        using var service = Start(named is null ? [] : ["--drive", Path.Combine(_folder, named)]);
        try
        {
            var said = await service.StandardOutput.ReadToEndAsync().WaitAsync(Patience);
            await service.WaitForExitAsync().WaitAsync(Patience);

            Assert.Equal(1, service.ExitCode);
            Assert.Contains(says, said);
        }
        finally
        {
            End(service);
        }
    }

    private void SaveTwoDrives(string secondRemote) =>
        DriveSettingsFile.Save(
            new DriveSettings { Drives = [new SavedDrive(Drive, null, "nas:"), new SavedDrive(Second, null, secondRemote)] },
            SettingsPath);

    /// <summary>
    /// Settings that can't be read are an error, never the default folder with
    /// the default remote.
    /// </summary>
    [Fact]
    public async Task WithSettingsThatCantBeRead_ItDoesNotStart()
    {
        File.WriteAllText(SettingsPath, "{ \"SyncRoot\": ");

        // Should it start all the same, then on this folder, not on the
        // default one, which may be a real drive.
        using var service = Start([], (DriveSettingsFile.SyncRootVariable, Drive));
        try
        {
            var said = await service.StandardOutput.ReadToEndAsync().WaitAsync(Patience);
            await service.WaitForExitAsync().WaitAsync(Patience);

            Assert.Equal(1, service.ExitCode);
            Assert.Contains("Nothing is synced", said);
            Assert.Contains(SettingsPath, said);
        }
        finally
        {
            End(service);
        }
    }

    private Process Start(string[] arguments, params (string Name, string Value)[] variables)
    {
        var info = new ProcessStartInfo(SyncService.ExePath!, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var name in info.Environment.Keys.Where(name => name.StartsWith("OPENCFDRIVE_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name);
        }

        info.Environment[DriveSettingsFile.PathVariable] = SettingsPath;
        foreach (var (name, value) in variables)
        {
            info.Environment[name] = value;
        }

        return Process.Start(info)!;
    }

    private static void End(Process service)
    {
        if (!service.HasExited)
        {
            service.Kill();
            service.WaitForExit();
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DriveSettingsFile.PathVariable, _settings);
        foreach (var drive in new[] { Drive, Second })
        {
            SqliteMetadataStore.Delete(SyncStatePaths.DatabasePath(drive));
            File.Delete(SyncStatePaths.LogPath(drive));
        }

        Directory.Delete(_folder, recursive: true);
    }
}
