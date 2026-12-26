using System.ComponentModel;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Service;

// --drive <folder>: which drive this is about. Without it, the only one there is.
var named = Array.FindIndex(args, arg => string.Equals(arg, "--drive", StringComparison.OrdinalIgnoreCase));
var folder = named < 0 ? null : args.ElementAtOrDefault(named + 1) ?? "";
var stop = args.Contains("--stop", StringComparer.OrdinalIgnoreCase);
var unregister = args.Contains("--unregister", StringComparer.OrdinalIgnoreCase);
if (stop || unregister)
{
    ConsoleOutput.Connect();
}

// "--unregister --drive=<folder>" means one drive: never every drive, as if
// none were named.
if (unregister && args.Where((_, i) => named < 0 || (i != named && i != named + 1))
        .FirstOrDefault(arg => arg.ToLowerInvariant() is not ("--stop" or "--unregister")) is { } unknown)
{
    Console.WriteLine($"'{unknown}' is not known, so nothing is unregistered. The options are --stop, --unregister and --drive <folder>.");
    return 1;
}

// --stop: ends the other running copies of this same exe (the installer runs
// it before replacing or removing the files). Copies elsewhere are left alone.
// Before the settings are read: it needs none, and works whatever they say.
if (stop)
{
    var stopped = StopOtherInstances();
    Console.WriteLine($"Stopped {stopped} running instance(s).");
    if (!unregister)
    {
        return 0;
    }
}

// --unregister: every drive, or the one named. The uninstaller runs it, and
// leaves none behind.
if (unregister)
{
    return Unregister(folder);
}

// Never on with the defaults when the settings can't be read: that would be
// another folder's drive, or this one with another remote.
EffectiveSettings settings;
string? overlap;
try
{
    var drives = DriveSettingsFile.ResolveDrives(DriveSettingsFile.Load());
    settings = DriveSettingsFile.FindDrive(drives, folder);
    overlap = DriveOverlap.Find(settings, drives.TakeWhile(drive => drive != settings));
}
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
{
    ConsoleOutput.Connect(string.IsNullOrWhiteSpace(folder) ? null : folder);
    Console.WriteLine($"Nothing is synced. {ex.Message}");
    return 1;
}

var syncRoot = settings.SyncRoot.Value;
ConsoleOutput.Connect(syncRoot);

// The app offers no such drive; the settings were edited by hand. The one
// before it in the file runs.
if (overlap is not null)
{
    Console.WriteLine($"'{syncRoot}' is not synced. {overlap}");
    return 1;
}

// One provider per drive: a second start (the Start Menu shortcut clicked
// twice) would connect to the same sync root and upload everything twice.
// Owned, not just created: the app opens the mutex for a moment to see whether
// the drive's service runs, so its existence alone proves nothing. The wait
// covers such a moment.
using var instance = new Mutex(initiallyOwned: false, ServiceControl.InstanceMutexName(syncRoot));
bool firstInstance;
try
{
    firstInstance = instance.WaitOne(TimeSpan.FromSeconds(2));
}
catch (AbandonedMutexException)
{
    firstInstance = true; // the previous copy ended without releasing it
}

if (!firstInstance)
{
    Console.WriteLine($"OpenCfDrive is already running for '{syncRoot}'.");
    return 0;
}

var builder = Host.CreateApplicationBuilder(args);
var activity = new ActivityLog();
builder.Logging.AddProvider(activity);
builder.Services.AddSingleton(activity);
builder.Services.AddSingleton(settings);
builder.Services.AddHostedService<SyncWorker>();

var host = builder.Build();
host.Run();
return 0;

static int Unregister(string? folder)
{
    IReadOnlyList<EffectiveSettings> all;
    var failed = 0;
    try
    {
        all = DriveSettingsFile.ResolveDrives(DriveSettingsFile.Load());
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
    {
        Console.WriteLine(ex.Message);
        if (folder is not null)
        {
            return 1;
        }

        all = DriveSettingsFile.ResolveDrives(new DriveSettings());
        Console.WriteLine($"Which drives there are is not known: only '{all[0].SyncRoot.Value}' is unregistered.");
        failed++;
    }

    IReadOnlyList<EffectiveSettings> drives;
    try
    {
        drives = folder is null ? all : [DriveSettingsFile.FindDrive(all, folder)];
    }
    catch (InvalidDataException ex)
    {
        Console.WriteLine(ex.Message);
        return 1;
    }

    // One that can't be does not keep the others from it.
    for (var i = 0; i < drives.Count; i++)
    {
        var (drive, root) = (drives[i], drives[i].SyncRoot.Value);

        // Its service would take the online-only files that go from the folder
        // for files the user deleted, and delete them on the server.
        if (ServiceControl.IsRunning(root))
        {
            Console.WriteLine($"'{root}' is still synced, so it is not unregistered. Stop it first.");
            failed++;
            continue;
        }

        // The service never ran one that shares files with a drive before it:
        // its folder may be any folder, and what is in it none of ours.
        var before = folder is null ? all.Take(i) : all.TakeWhile(d => d != drive);
        if (DriveOverlap.Find(drive, before) is not null && !SyncRootRegistrar.IsRegistered(root))
        {
            Console.WriteLine($"'{root}' was not registered.");
            continue;
        }

        try
        {
            var result = new SyncRootRegistrar().Unregister(root);
            Console.WriteLine(result.Message);
            failed += result.Success ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"'{root}' could not be unregistered: {ex.Message}");
            failed++;
        }
    }

    return failed == 0 ? 0 : 1;
}

static int StopOtherInstances()
{
    var self = Environment.ProcessPath;
    var stopped = 0;
    foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(self)))
    {
        using (process)
        {
            try
            {
                if (process.Id == Environment.ProcessId ||
                    !string.Equals(process.MainModule?.FileName, self, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                process.Kill();
                process.WaitForExit(10_000);
                stopped++;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Another user's copy, or already gone.
            }
        }
    }

    return stopped;
}
