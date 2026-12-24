using System.Diagnostics;
using OpenCfDrive.App;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Tests.TestSupport;
using Xunit.Abstractions;

namespace OpenCfDrive.Tests;

/// <summary>The service's --unregister, which the uninstaller runs, with real drives: it leaves none behind.</summary>
public sealed class UnregisterContractTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "opencfdrive-unregister", Guid.NewGuid().ToString("N"));

    private string[] Drives => [Path.Combine(_folder, "one"), Path.Combine(_folder, "two"), Path.Combine(_folder, "three")];

    [SkippableFact]
    public void Unregister_DoesTheDriveNamed_OrAllOfThem()
    {
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        foreach (var drive in Drives)
        {
            Assert.True(new SyncRootRegistrar().Register(drive, Guid.NewGuid(), Guid.NewGuid()).Success);
        }

        var settings = Path.Combine(_folder, "settings.json");
        DriveSettingsFile.Save(
            new DriveSettings { Drives = [.. Drives.Select((drive, i) => new SavedDrive(drive, null, $"remote{i}:"))] },
            settings);

        // One that is none of the settings' could be another client's folder.
        Assert.Equal(1, Run(settings, "--unregister", "--drive", _folder));
        Assert.Equal([true, true, true], Drives.Select(SyncRootRegistrar.IsSyncRoot));

        Assert.Equal(0, Run(settings, "--unregister", "--drive", Drives[1]));
        Assert.Equal([true, false, true], Drives.Select(SyncRootRegistrar.IsSyncRoot));

        // The one that is none any more fails, and does not keep the others.
        Assert.Equal(1, Run(settings, "--unregister"));
        Assert.Equal([false, false, false], Drives.Select(SyncRootRegistrar.IsSyncRoot));
    }

    private int Run(string settings, params string[] arguments)
    {
        var info = new ProcessStartInfo(SyncService.ExePath!, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        info.Environment[DriveSettingsFile.PathVariable] = settings;
        using var process = Process.Start(info)!;
        output.WriteLine($"{string.Join(' ', arguments)}: {process.StandardOutput.ReadToEnd()}");
        process.WaitForExit();
        return process.ExitCode;
    }

    public void Dispose()
    {
        foreach (var drive in Drives.Where(SyncRootRegistrar.IsSyncRoot))
        {
            new SyncRootRegistrar().Unregister(drive);
        }

        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }
}
