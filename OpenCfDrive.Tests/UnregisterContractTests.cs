using System.Diagnostics;
using OpenCfDrive.App;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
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
        // What is not understood is not taken for "every drive".
        Assert.Equal(1, Run(settings, "--unregister", "--drive", _folder));
        Assert.Equal(1, Run(settings, "--unregister", $"--drive={Drives[1]}"));
        Assert.Equal([true, true, true], Drives.Select(SyncRootRegistrar.IsSyncRoot));

        // One that is still synced: its service would delete on the server
        // what goes from the folder.
        using (var running = new Mutex(initiallyOwned: true, ServiceControl.InstanceMutexName(Drives[1])))
        {
            Assert.Equal(1, Run(settings, "--unregister", "--drive", Drives[1]));
            running.ReleaseMutex();
        }

        Assert.Equal([true, true, true], Drives.Select(SyncRootRegistrar.IsSyncRoot));

        // The reason is the settings, not the drive.
        var broken = Path.Combine(_folder, "broken.json");
        File.WriteAllText(broken, "{ \"SyncRoot\": ");
        Assert.Equal(1, Run(broken, "--unregister", "--drive", Drives[1]));
        Assert.Contains(broken, _said);
        Assert.True(SyncRootRegistrar.IsSyncRoot(Drives[1]));

        Assert.Equal(0, Run(settings, "--unregister", "--drive", Drives[1]));
        Assert.Equal([true, false, true], Drives.Select(SyncRootRegistrar.IsSyncRoot));

        // The one that is none any more fails, and does not keep the others.
        Assert.Equal(1, Run(settings, "--unregister"));
        Assert.Equal([false, false, false], Drives.Select(SyncRootRegistrar.IsSyncRoot));
    }

    /// <summary>
    /// A folder the service refused to run, as a drive before it is inside
    /// it, is any folder: nothing in it is touched. (Edited by hand, the
    /// settings may name one.)
    /// </summary>
    [SkippableFact]
    public void Unregister_LeavesAFolderAlone_ThatNeverWasADrive()
    {
        Skip.IfNot(Prerequisites.CloudFilesAvailable, Prerequisites.CloudFilesReason);
        Assert.True(new SyncRootRegistrar().Register(Drives[0], Guid.NewGuid(), Guid.NewGuid()).Success);
        var settings = Path.Combine(_folder, "settings.json");
        DriveSettingsFile.Save(
            new DriveSettings { Drives = [new SavedDrive(Drives[0], null, "one:"), new SavedDrive(_folder, null, "all:")] },
            settings);

        // A link counts as a placeholder where one is looked for, and the file
        // looks like one that is only online.
        var mine = Path.Combine(_folder, "mine.txt");
        File.WriteAllText(mine, "mine");
        File.SetAttributes(mine, FileAttributes.Offline);
        var link = Path.Combine(_folder, "link");
        var linked = Directory.CreateDirectory(Path.Combine(_folder, "linked")).FullName;
        using (var made = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/j", link, linked]) { CreateNoWindow = true })!)
        {
            made.WaitForExit();
            Assert.Equal(0, made.ExitCode);
        }

        try
        {
            Assert.Equal(0, Run(settings, "--unregister"));
            Assert.False(SyncRootRegistrar.IsSyncRoot(Drives[0]));
            Assert.False(SyncRootRegistrar.IsSyncRoot(_folder));
            Assert.Equal("mine", File.ReadAllText(mine));
        }
        finally
        {
            Directory.Delete(link); // the link, not what it leads to
        }
    }

    private string _said = "";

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
        _said = process.StandardOutput.ReadToEnd();
        output.WriteLine($"{string.Join(' ', arguments)}: {_said}");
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
