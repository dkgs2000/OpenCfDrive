using System.ComponentModel;
using System.Diagnostics;
using OpenCfDrive.Core.CloudFiles;
using OpenCfDrive.Core.Configuration;
using OpenCfDrive.Core.Control;
using OpenCfDrive.Service;

ConsoleOutput.Connect();

// --stop: ends the other running copies of this same exe (the installer runs
// it before replacing or removing the files). Copies elsewhere are left alone.
// Before the settings are read: it needs none, and works whatever they say.
if (args.Contains("--stop", StringComparer.OrdinalIgnoreCase))
{
    var stopped = StopOtherInstances();
    Console.WriteLine($"Stopped {stopped} running instance(s).");
    if (!args.Contains("--unregister", StringComparer.OrdinalIgnoreCase))
    {
        return 0;
    }
}

if (args.Contains("--unregister", StringComparer.OrdinalIgnoreCase))
{
    var registrar = new SyncRootRegistrar();
    var result = registrar.Unregister(DriveSettingsFile.Current().SyncRoot.Value);
    Console.WriteLine(result.Message);
    return result.Success ? 0 : 1;
}

// Never on with the defaults when the settings can't be read: that would be
// another folder's drive, or this one with another remote.
EffectiveSettings settings;
try
{
    settings = DriveSettingsFile.Resolve(DriveSettingsFile.Load());
}
catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.WriteLine($"Nothing is synced: the settings can't be read. {ex.Message}");
    return 1;
}

var syncRoot = settings.SyncRoot.Value;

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
