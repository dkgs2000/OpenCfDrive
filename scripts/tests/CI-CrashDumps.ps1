# Keeps a dump of a program when it crashes on a CI machine
# (.github/workflows/test.yml), to find out why the service now and then dies
# without a word: no exception in its log, nothing on stderr. Windows Error
# Reporting's LocalDumps writes a full dump of each program named here when it
# ends by a crash: a native one, a fail-fast, or a .NET exception nothing
# caught (the runtime ends those with a fail-fast too).
#
#   -Setup     turns it on for -Program, then crashes a probe on purpose to
#              check that a dump is written (a warning on the run if not)
#   -Collect   after the run: lists the dumps and what Windows logged about the
#              crashes (the faulting module and exception code, and for .NET
#              the exception and its stack), and copies -Build next to the
#              dumps, for their symbols. Sets the step output found=true if a
#              dump was written.
#
#   .\scripts\tests\CI-CrashDumps.ps1 -Setup -Folder $env:RUNNER_TEMP\crash-dumps -Program OpenCfDrive.Service.exe
#   .\scripts\tests\CI-CrashDumps.ps1 -Collect -Folder $env:RUNNER_TEMP\crash-dumps -Build OpenCfDrive.Service\bin\Debug
#
# It changes the machine's registry (HKLM) and reads its Application log as if
# all of it were this job's: run it only on a CI machine, which is new for
# each job. Windows PowerShell: the probe is compiled with its Add-Type.

#Requires -PSEdition Desktop

param(
    [Parameter(Mandatory = $true)][string]$Folder,
    [switch]$Setup,
    [switch]$Collect,
    [string[]]$Program = @(),
    [string[]]$Build = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($Setup -eq $Collect) { throw "Give -Setup or -Collect." }
if (-not $env:CI) { throw "This changes the machine's crash reporting: it runs on CI machines only." }

$wer = "HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting"
$Folder = [System.IO.Path]::GetFullPath($Folder)

# Writes a full dump of $Name into $Folder when it crashes.
function Set-LocalDumps([string]$Name) {
    $key = Join-Path $wer "LocalDumps\$Name"
    New-Item -Path $key -Force | Out-Null
    New-ItemProperty -Path $key -Name DumpFolder -Value $Folder -PropertyType ExpandString -Force | Out-Null
    New-ItemProperty -Path $key -Name DumpType -Value 2 -PropertyType DWord -Force | Out-Null
    # A full dump of the service is a few hundred MB: a crash loop keeps the first ones.
    New-ItemProperty -Path $key -Name DumpCount -Value 3 -PropertyType DWord -Force | Out-Null
}

# Waits for Windows Error Reporting to finish with the crashes so far, so
# their dumps are written: it handles each in a WerFault process.
function Wait-ErrorReporting {
    Get-Process -Name WerFault, WerFaultSecure -ErrorAction SilentlyContinue |
        Wait-Process -Timeout 120 -ErrorAction SilentlyContinue
}

if ($Setup) {
    if ($Program.Count -eq 0) { throw "Name the programs to keep dumps of with -Program." }
    New-Item -ItemType Directory -Path $Folder -Force | Out-Null

    # On, and without a dialog: one would hold the crashed program open.
    New-Item -Path $wer -Force | Out-Null
    New-ItemProperty -Path $wer -Name Disabled -Value 0 -PropertyType DWord -Force | Out-Null
    New-ItemProperty -Path $wer -Name DontShowUI -Value 1 -PropertyType DWord -Force | Out-Null
    $policy = "HKLM:\SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting"
    $values = Get-ItemProperty -Path $policy -ErrorAction SilentlyContinue
    if ($null -ne $values -and $values.PSObject.Properties["Disabled"] -and $values.Disabled -eq 1) {
        Set-ItemProperty -Path $policy -Name Disabled -Value 0
    }
    if ((Get-Service -Name WerSvc).StartType -eq "Disabled") {
        Set-Service -Name WerSvc -StartupType Manual
    }
    foreach ($name in $Program) { Set-LocalDumps $name }

    # The probe ends with a fail-fast, as a crash that prints nothing does.
    $probeFolder = Join-Path ([System.IO.Path]::GetTempPath()) "opencfdrive-crash-probe"
    New-Item -ItemType Directory -Path $probeFolder -Force | Out-Null
    $probe = Join-Path $probeFolder "crash-probe.exe"
    Add-Type -OutputType ConsoleApplication -OutputAssembly $probe -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class CrashProbe
{
    [DllImport("kernel32.dll")]
    private static extern void RaiseFailFastException(IntPtr record, IntPtr context, uint flags);

    public static void Main()
    {
        RaiseFailFastException(IntPtr.Zero, IntPtr.Zero, 0);
    }
}
'@
    Set-LocalDumps "crash-probe.exe"
    $process = Start-Process -FilePath $probe -WindowStyle Hidden -PassThru
    $null = $process.Handle # kept, or the exit code is lost once it ends
    $process.WaitForExit()
    Wait-ErrorReporting
    $probeDumps = @(Get-ChildItem -LiteralPath $Folder -Filter "crash-probe.exe*.dmp" -File -ErrorAction SilentlyContinue)
    Remove-Item -LiteralPath (Join-Path $wer "LocalDumps\crash-probe.exe") -Recurse -Force
    $probeDumps | Remove-Item -Force
    Remove-Item -LiteralPath $probeFolder -Recurse -Force -ErrorAction SilentlyContinue

    $exit = "0x{0:X8}" -f $process.ExitCode
    if ($probeDumps.Count -gt 0) {
        Write-Host "Crash dumps: on for $($Program -join ', '), into $Folder (a probe's crash, $exit, was caught)."
    } else {
        Write-Host "::warning title=No crash dumps::A probe crashed ($exit) but Windows wrote no dump of it into $Folder; a crash of $($Program -join ', ') would not be kept either."
    }
    exit 0
}

# -Collect
Wait-ErrorReporting
$dumps =@(Get-ChildItem -LiteralPath $Folder -Filter *.dmp -File -ErrorAction SilentlyContinue)

# What Windows logged: Application Error (1000) names the program, the faulting
# module and the exception code; .NET Runtime (1026) the exception and its
# stack. (.NET Runtime's 1000 is not a crash: it is what a program logs as a
# warning, the service's own included.) Every one on this machine is this
# job's (crash-probe's excepted).
$events = @(Get-WinEvent -FilterHashtable @{ LogName = "Application"; ProviderName = "Application Error", ".NET Runtime"; Id = 1000, 1026 } -ErrorAction SilentlyContinue |
    Where-Object {
        (($_.ProviderName -eq "Application Error" -and $_.Id -eq 1000) -or ($_.ProviderName -eq ".NET Runtime" -and $_.Id -eq 1026)) -and
        $_.Message -notmatch "crash-probe"
    } | Sort-Object TimeCreated)
foreach ($event in $events) {
    Write-Host "--- $($event.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss')) $($event.ProviderName) ($($event.Id))"
    Write-Host $event.Message
}

if ($dumps.Count -eq 0) {
    if ($events.Count -gt 0) {
        Write-Host "::warning title=A program crashed::Windows logged $($events.Count) crash(es) (above), but no dump was written into $Folder."
    } else {
        Write-Host "No crashes."
    }
    exit 0
}

# Each build folder (Project\bin\Debug) goes into build\Project.
foreach ($folderToKeep in $Build) {
    if (-not (Test-Path -LiteralPath $folderToKeep)) { continue }
    $project = Split-Path -Leaf (Split-Path -Parent (Split-Path -Parent (Resolve-Path -LiteralPath $folderToKeep).ProviderPath))
    $target = Join-Path $Folder "build\$project"
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item -Path (Join-Path $folderToKeep "*") -Destination $target -Recurse -Force
}
foreach ($dump in $dumps) {
    Write-Host ("::warning title=A program crashed::{0} ({1:N0} MB), kept with this job's artifacts." -f $dump.Name, ($dump.Length / 1MB))
}
if ($env:GITHUB_OUTPUT) { [System.IO.File]::AppendAllText($env:GITHUB_OUTPUT, "found=true`n") }
