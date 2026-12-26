# Installs a setup .exe the way a user does, checks what it put on disk and
# that the installed programs start, then removes it again, with two drives
# running, and checks that nothing is left and neither is a drive any more. CI
# (.github/workflows/test.yml) runs it for the x64 installer; the arm64 one is
# only built. Needs rclone on PATH.
#
#   .\scripts\tests\Test-Installer.ps1 -Setup .\artifacts\OpenCfDrive-0.0.1-x64-setup.exe -Architecture x64
#
# It installs into the user's own %LOCALAPPDATA%\Programs\OpenCfDrive: run it
# only where OpenCfDrive is not installed (a CI machine).

param(
    [Parameter(Mandatory = $true)][string]$Setup,
    [Parameter(Mandatory = $true)][ValidateSet("x64", "arm64")][string]$Architecture,
    [string]$LogFolder = (Join-Path ([System.IO.Path]::GetTempPath()) "opencfdrive-installer-test"),
    # Each program takes seconds; one that runs this long hangs.
    [int]$StepSeconds = 180
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$Setup = (Resolve-Path -LiteralPath $Setup).ProviderPath
$folder = Join-Path $env:LOCALAPPDATA "Programs\OpenCfDrive"
$programs = @("OpenCfDrive.exe", "OpenCfDrive.Service.exe")
New-Item -ItemType Directory -Path $LogFolder -Force | Out-Null

$settings = Join-Path $env:LOCALAPPDATA "OpenCfDrive\settings.json"
foreach ($path in $folder, $settings) {
    if (Test-Path -LiteralPath $path) { throw "OpenCfDrive is or was installed here already ($path)." }
}

. (Join-Path $PSScriptRoot "E2E-Common.ps1")

# Waits for the program itself, not for what it starts (Start-Process -Wait
# would), and gives its exit code. One that hangs ends the test after
# $StepSeconds, saying what still ran (Write-HangReport): left to the CI job's
# own time limit, the job would end without its log.
function Invoke-Program([string]$FilePath, [string[]]$Arguments, [string]$Output = "") {
    $start = @{ FilePath = $FilePath; ArgumentList = $Arguments; PassThru = $true; WindowStyle = "Hidden" }
    if ($Output) { $start.RedirectStandardOutput = $Output }
    $process = Start-Process @start
    $null = $process.Handle # kept, or the exit code is lost once it ends
    if (-not $process.WaitForExit($StepSeconds * 1000)) {
        Write-HangReport $process
        throw "$(Split-Path -Leaf $FilePath) $($Arguments -join ' ') did not end within $StepSeconds s. What still ran is listed above; its dumps and the setup's logs are in $LogFolder."
    }
    return $process.ExitCode
}

# What a hung program leaves, then it ends it and what it started:
#  - the processes it started, and the OpenCfDrive and Windows Installer
#    processes anywhere (the MSI's custom actions run under msiexec, not under
#    the setup), each with its command line;
#  - a dump of each of its processes and of each OpenCfDrive one, with their
#    threads' stacks, into $LogFolder\dumps;
#  - the end of each log in $LogFolder (the setup's, the service's output).
function Write-HangReport([System.Diagnostics.Process]$Process) {
    $all = @(Get-CimInstance Win32_Process)
    # Its own: the processes whose parent is one of them, started after it
    # (a process id is reused once its process has ended).
    $own = @{ $Process.Id = $true }
    do {
        $added = $false
        foreach ($candidate in $all) {
            if (-not $own.ContainsKey([int]$candidate.ProcessId) -and $own.ContainsKey([int]$candidate.ParentProcessId) -and
                $candidate.CreationDate -ge $Process.StartTime) {
                $own[[int]$candidate.ProcessId] = $true
                $added = $true
            }
        }
    } while ($added)

    $shown = @($all | Where-Object { $own.ContainsKey([int]$_.ProcessId) -or $_.Name -like "OpenCfDrive*" -or $_.Name -eq "msiexec.exe" } |
        Sort-Object CreationDate)
    Write-Host "Still running:"
    Write-Host ($shown | Format-Table -AutoSize -Wrap ProcessId, ParentProcessId,
        @{ Name = "Started"; Expression = { if ($_.CreationDate) { $_.CreationDate.ToString("HH:mm:ss") } } },
        Name, CommandLine | Out-String -Width 400)

    if (-not ("HangDump" -as [type])) {
        Add-Type -TypeDefinition @'
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class HangDump
{
    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(System.IntPtr process, int processId, SafeFileHandle file, int type,
        System.IntPtr exception, System.IntPtr userStream, System.IntPtr callback);

    // Its whole memory (managed stacks need it), handles and thread times.
    private const int FullMemory = 0x2, HandleData = 0x4, ThreadInfo = 0x1000;

    public static void Write(System.Diagnostics.Process process, string path)
    {
        using (var file = File.Create(path))
        {
            if (!MiniDumpWriteDump(process.Handle, process.Id, file.SafeFileHandle, FullMemory | HandleData | ThreadInfo,
                    System.IntPtr.Zero, System.IntPtr.Zero, System.IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
'@
    }
    $dumps = Join-Path $LogFolder "dumps"
    New-Item -ItemType Directory -Path $dumps -Force | Out-Null
    foreach ($candidate in @($shown | Where-Object { $own.ContainsKey([int]$_.ProcessId) -or $_.Name -like "OpenCfDrive*" })) {
        $path = Join-Path $dumps "$($candidate.Name)-$($candidate.ProcessId).dmp"
        try {
            $running = Get-Process -Id $candidate.ProcessId -ErrorAction Stop
            [HangDump]::Write($running, $path)
            Write-Host ("Dump of {0} ({1}): {2:N0} MB" -f $candidate.Name, $candidate.ProcessId, ((Get-Item -LiteralPath $path).Length / 1MB))
        } catch {
            Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
            Write-Host "No dump of $($candidate.Name) ($($candidate.ProcessId)): $($_.Exception.Message)"
        }
    }

    foreach ($log in @(Get-ChildItem -LiteralPath $LogFolder -File | Where-Object { $_.Extension -in ".log", ".txt" })) {
        Write-Host "--- The end of $($log.Name):"
        try {
            Get-Content -LiteralPath $log.FullName -Tail 30 -ErrorAction Stop | ForEach-Object { Write-Host $_ }
        } catch {
            Write-Host "(unreadable: $($_.Exception.Message))"
        }
    }

    foreach ($id in @($own.Keys)) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
}

# The machine a program is built for, from its PE header.
function Get-Machine([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $header = [BitConverter]::ToInt32($bytes, 0x3C)
    switch ([BitConverter]::ToUInt16($bytes, $header + 4)) {
        0x8664 { "x64" }
        0xAA64 { "arm64" }
        default { "0x{0:X4}" -f $_ }
    }
}

Write-Host "Installing $(Split-Path -Leaf $Setup) on $env:PROCESSOR_ARCHITECTURE Windows"
$exit = Invoke-Program $Setup @("/quiet", "/norestart", "/log", "`"$(Join-Path $LogFolder 'install.log')`"")
if ($exit -ne 0) { throw "The install failed (exit $exit); see install*.log in $LogFolder." }

foreach ($program in $programs) {
    $path = Join-Path $folder $program
    if (-not (Test-Path -LiteralPath $path)) { throw "The install has no $program." }
    $machine = Get-Machine $path
    if ($machine -ne $Architecture) { throw "$program is built for $machine, not $Architecture." }
    Write-Host "  $program ($machine)"
}

# Each program starts and does what the installer asks of it: the service
# stops its other copies (none), the app closes its running copy (none).
$output = Join-Path $LogFolder "service-stop.txt"
$exit = Invoke-Program (Join-Path $folder "OpenCfDrive.Service.exe") @("--stop") $output
$said = (Get-Content -LiteralPath $output -Raw -ErrorAction SilentlyContinue)
if ($exit -ne 0 -or "$said" -notmatch "Stopped 0 running instance") { throw "OpenCfDrive.Service.exe --stop failed (exit $exit): $said" }
Write-Host "  OpenCfDrive.Service.exe --stop: $("$said".Trim())"

$exit = Invoke-Program (Join-Path $folder "OpenCfDrive.exe") @("--quit")
if ($exit -ne 0) { throw "OpenCfDrive.exe --quit failed (exit $exit)." }
Write-Host "  OpenCfDrive.exe --quit: done"

# Two drives, as the app runs them. The server of each is a folder of this PC.
$work = Join-Path $env:LOCALAPPDATA "opencfdrive-installer-test"
$config = Join-Path $work "rclone.conf"
$drives = @("one", "two" | ForEach-Object {
    [pscustomobject]@{ Name = $_; Folder = Join-Path $work "drives\$_"; Server = Join-Path $work "servers\$_"; Service = $null }
})
try {
    New-Item -ItemType Directory -Path (@($drives.Folder) + @($drives.Server) + @(Split-Path -Parent $settings)) -Force | Out-Null
    $lines = foreach ($drive in $drives) {
        [System.IO.File]::WriteAllText((Join-Path $drive.Server "file.txt"), "file.txt of $($drive.Name)")
        "[$($drive.Name)]", "type = alias", "remote = $($drive.Server)", ""
    }
    [System.IO.File]::WriteAllLines($config, [string[]]$lines)
    [System.IO.File]::WriteAllText($settings, (ConvertTo-Json -Depth 4 ([ordered]@{
        SyncRoot = $drives[0].Folder; DriveName = "Installer test one"; Remote = "one:"
        RclonePath = (Get-Command rclone).Source; RcloneConfig = $config
        MoreDrives = @(@{ SyncRoot = $drives[1].Folder; DriveName = "Installer test two"; Remote = "two:" })
    })))
    foreach ($drive in $drives) {
        $drive.Service = Start-Process -FilePath (Join-Path $folder "OpenCfDrive.Service.exe") -ArgumentList @("--drive", "`"$($drive.Folder)`"") `
            -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $LogFolder "service-$($drive.Name).txt")
    }
    foreach ($drive in $drives) {
        $script:E2ESyncRoot = $drive.Folder
        Wait-ServicePulse { param($pulse) $pulse.State -eq "Syncing" } "The drive '$($drive.Name)' did not start." -TimeoutSeconds 60 | Out-Null
        $text = [System.IO.File]::ReadAllText((Join-Path $drive.Folder "file.txt"))
        if ($text -ne "file.txt of $($drive.Name)") { throw "file.txt in the drive '$($drive.Name)' holds '$text'." }
        if (@(Get-RegisteredDrives $drive.Folder).Count -ne 1) { throw "The drive '$($drive.Name)' is not registered with Explorer." }
    }
    Write-Host "  two drives run"

    Write-Host "Removing it"
    $exit = Invoke-Program $Setup @("/uninstall", "/quiet", "/norestart", "/log", "`"$(Join-Path $LogFolder 'uninstall.log')`"")
    if ($exit -ne 0) { throw "The uninstall failed (exit $exit); see uninstall*.log in $LogFolder." }
    if (Test-Path -LiteralPath $folder) {
        throw "The uninstall left $folder behind: $((Get-ChildItem -LiteralPath $folder -Force).Name -join ', ')"
    }
    foreach ($drive in $drives) {
        if (-not $drive.Service.HasExited) { throw "The service of the drive '$($drive.Name)' still runs." }
        if (@(Get-RegisteredDrives $drive.Folder).Count -ne 0) { throw "The drive '$($drive.Name)' is still registered with Explorer." }
        # An ordinary folder with what was on this PC, and the server keeps its own.
        foreach ($path in $drive.Folder, $drive.Server) {
            $text = [System.IO.File]::ReadAllText((Join-Path $path "file.txt"))
            if ($text -ne "file.txt of $($drive.Name)") { throw "$path\file.txt holds '$text' after the uninstall." }
        }
    }
} finally {
    # Nothing of the test stays, also when it failed: the two drives are in the
    # settings an OpenCfDrive installed here later would read. They are the
    # test's own, as it does not start where there are any.
    $service = Join-Path $folder "OpenCfDrive.Service.exe"
    if ((Test-Path -LiteralPath $service) -and (Test-Path -LiteralPath $settings)) {
        try {
            $null = Invoke-Program $service @("--stop", "--unregister") (Join-Path $LogFolder "service-unregister.txt")
        } catch {
            Write-Host "Cleaning up: $($_.Exception.Message)"
        }
    }
    Remove-IfExists $settings
    foreach ($drive in $drives) {
        $database = Get-StateDbPath $drive.Folder
        foreach ($suffix in "", "-journal", "-wal", "-shm") { Remove-IfExists ($database + $suffix) }
        $name = [System.IO.Path]::GetFileNameWithoutExtension($database)
        Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA "OpenCfDrive\logs\$name*") -File -ErrorAction SilentlyContinue | ForEach-Object { Remove-IfExists $_.FullName }
    }
    Remove-IfExists $work
}
Write-Host "Installed, ran and removed the $Architecture installer." -ForegroundColor Green
