# E2E: two drives of one settings file (MoreDrives), as the app runs them: a
# service for each (--drive), which runs an rclone of its own, each drive on a
# server of its own.
#
# E2E-Run.ps1 has everything one drive does. This has what only two can show:
# each keeps to its own server; a file moved from one to the other arrives; one
# whose server is down, or whose service died, does not hold up the other; and
# uninstalling leaves neither registered.
#
#   .\scripts\tests\E2E-TwoDrives.ps1
#   -Coverage   measure which of the service's code the run executes, as in
#               E2E-Run.ps1
#
# No elevation is needed. Everything is in -TempRoot, and nothing of the user's
# own drives is touched: they are in other settings.

param(
    [string]$TempRoot = "",
    [switch]$Coverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "E2E-Common.ps1")

# In the folder's name: what Stop-StaleProcesses goes by.
if (-not $TempRoot) { $TempRoot = Join-Path $env:TEMP "opencfdrive-e2e-two-drives" }
$TempRoot = [System.IO.Path]::GetFullPath($TempRoot)
$serviceExe = Join-Path $script:E2ERoot "OpenCfDrive.Service\bin\Debug\net10.0-windows10.0.19041.0\OpenCfDrive.Service.exe"
$settingsPath = Join-Path $TempRoot "settings.json"
$rcloneConf = Join-Path $TempRoot "rclone.conf"
$rclone = Resolve-RclonePath
$patience = 60

function New-Drive([string]$Name) {
    return [pscustomobject]@{
        Name    = $Name
        Folder  = Join-Path $TempRoot "drives\$Name"
        Data    = Join-Path $TempRoot "servers\$Name"   # what its server has
        Port    = Get-FreeTcpPort
        Server  = $null
        Service = $null
        Starts  = 0
    }
}

function Start-Server($Drive) {
    # Its log goes on over a restart.
    $Drive.Server = Start-Process -FilePath $rclone -WindowStyle Hidden -PassThru -ArgumentList @(
        "serve", "webdav", "`"$($Drive.Data)`"", "--addr", "127.0.0.1:$($Drive.Port)", "--user", "demo", "--pass", "demo",
        "--log-file", "`"$(Join-Path $TempRoot "$($Drive.Name)-server.log")`"", "--log-level", "INFO")
    if (-not (Wait-ForCondition { Test-HttpReady "http://127.0.0.1:$($Drive.Port)/" } -TimeoutSeconds $patience)) {
        throw "The server of '$($Drive.Name)' did not start."
    }
}

function Start-Service($Drive) {
    $Drive.Starts++
    $log = Join-Path $TempRoot "$($Drive.Name)-service-$($Drive.Starts)"
    $Drive.Service = Start-Process -FilePath $serviceExe -ArgumentList @("--drive", "`"$($Drive.Folder)`"") -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput "$log.log" -RedirectStandardError "$log.err"
}

function Wait-Service($Drive) {
    $log = Join-Path $TempRoot "$($Drive.Name)-service-$($Drive.Starts).log"
    $ready = Wait-ForCondition { $Drive.Service.HasExited -or (Read-LogText $log) -match "Mode: cloud" } -TimeoutSeconds $patience
    if (-not $ready -or $Drive.Service.HasExited) { throw "The service of '$($Drive.Name)' did not start: $(Read-LogText $log)" }
    Wait-State $Drive "Syncing"
}

# The control pipe's helpers in E2E-Common.ps1 talk to the drive at $script:E2ESyncRoot.
function Wait-State($Drive, [string]$State, [int]$Waiting = 0) {
    $script:E2ESyncRoot = $Drive.Folder
    Wait-ServicePulse { param($pulse) $pulse.State -eq $State -and $pulse.Activity.Waiting -ge $Waiting } `
        "'$($Drive.Name)' is not $State." -TimeoutSeconds $patience | Out-Null
}

function Get-Status($Drive) {
    $script:E2ESyncRoot = $Drive.Folder
    return Get-ServiceAnswer "status"
}

function Sync-Drive($Drive) {
    $script:E2ESyncRoot = $Drive.Folder
    Sync-Remote
}

function Write-File([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text)
}

function Wait-OnServer($Drive, [string]$Name, [string]$Text) {
    $path = Join-Path $Drive.Data $Name
    $there = Wait-ForCondition { try { [System.IO.File]::ReadAllText($path) -ceq $Text } catch { $false } } -TimeoutSeconds $patience
    if (-not $there) { throw "$Name is not on the server of '$($Drive.Name)' as it should be." }
}

function Assert-Names([string]$Folder, [string[]]$Expected) {
    $names = @(Get-ChildItem -LiteralPath $Folder -Force | ForEach-Object { $_.Name } | Sort-Object)
    if (($names -join ", ") -ne ((@($Expected) | Sort-Object) -join ", ")) {
        throw "$Folder has $($names -join ', '), not $((@($Expected) | Sort-Object) -join ', ')."
    }
}

# What the uninstaller runs (installer\msi\Package.wxs). Never without this
# run's settings: the service would unregister the drive in the default folder,
# which is the user's own.
function Invoke-Uninstall {
    if (-not (Test-Path -LiteralPath $settingsPath)) { return [pscustomobject]@{ ExitCode = 0; Said = "There are no drives yet." } }
    $result = Invoke-Native -FilePath $serviceExe -Arguments @("--stop", "--unregister") -PassThruOutput
    return [pscustomobject]@{ ExitCode = $result.ExitCode; Said = (@($result.Output) -join " ").Trim() }
}

function Write-Settings {
    # No byte order mark, as the app writes it.
    [System.IO.File]::WriteAllText($settingsPath, (ConvertTo-Json -Depth 4 ([ordered]@{
        SyncRoot     = $first.Folder
        DriveName    = "OpenCfDrive E2E first"
        Remote       = "first:"
        RclonePath   = $rclone
        RcloneConfig = $rcloneConf
        MoreDrives   = @(@{ SyncRoot = $second.Folder; DriveName = "OpenCfDrive E2E second"; Remote = "second:" })
    })))
}

$first = New-Drive "first"
$second = New-Drive "second"
$both = @($first, $second)

# Put back at the end: they would stay in the window this was started from.
$environment = @{}
foreach ($name in "ROOT", "REMOTE", "RC_URL", "RC_USER", "RC_PASS", "SETTINGS", "REMOTE_POLL_SECONDS") {
    $environment["OPENCFDRIVE_$name"] = [Environment]::GetEnvironmentVariable("OPENCFDRIVE_$name", "Process")
}

# Only the settings say what drives there are: with these set there is one.
foreach ($name in "ROOT", "REMOTE", "RC_URL", "RC_USER", "RC_PASS") {
    [Environment]::SetEnvironmentVariable("OPENCFDRIVE_$name", $null, "Process")
}
$env:OPENCFDRIVE_SETTINGS = $settingsPath
# The server is asked only when the test says so (Sync-Drive).
$env:OPENCFDRIVE_REMOTE_POLL_SECONDS = "86400"
$script:E2ETempRoot = $TempRoot
$failure = $null

try {
    Write-E2ELog "=== OpenCfDrive E2E with two drives ==="
    Write-E2ELog "Temp root: $TempRoot"
    Stop-StaleProcesses

    $script:E2EDotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
    if (-not $script:E2EDotnet) { $script:E2EDotnet = Join-Path $env:ProgramFiles "dotnet\dotnet.exe" }
    $build = Invoke-Native -FilePath $script:E2EDotnet -Arguments @("build", (Join-Path $script:E2ERoot "OpenCfDrive.slnx"), "-nologo", "-v:m") -PassThruOutput
    if ($build.ExitCode -ne 0) { throw "Build failed (exit $($build.ExitCode)): $($build.Output -join "`n")" }

    # What an interrupted run left: unregistered before its folders go.
    New-Item -ItemType Directory -Path $TempRoot -Force | Out-Null
    Write-Settings
    Invoke-Uninstall | Out-Null
    foreach ($drive in $both) {
        foreach ($suffix in "", "-journal", "-wal", "-shm") { Remove-IfExists ((Get-StateDbPath $drive.Folder) + $suffix) }
    }
    Remove-IfExists $TempRoot
    if (Test-Path -LiteralPath $TempRoot) { throw "Could not clear the previous run's folder, $TempRoot." }
    New-Item -ItemType Directory -Path (@($both.Folder) + @($both.Data)) -Force | Out-Null
    Write-Settings
    $script:E2ESummaryLog = Join-Path $TempRoot "summary.log"

    if ($Coverage) {
        Start-E2ECoverage -BinFolder (Split-Path -Parent $serviceExe) `
            -Assemblies @("OpenCfDrive.Core.dll", "OpenCfDrive.Service.dll") -Session "opencfdrive-coverage-two-drives"
    }

    foreach ($drive in $both) {
        $made = Invoke-Native -FilePath $rclone -PassThruOutput -Arguments @("config", "create", $drive.Name, "webdav",
            "url=http://127.0.0.1:$($drive.Port)/", "vendor=other", "user=demo", "pass=demo", "--config", $rcloneConf)
        if ($made.ExitCode -ne 0) { throw "rclone config create failed: $($made.Output -join ' ')" }
        Write-File (Join-Path $drive.Data "$($drive.Name).txt") "only $($drive.Name) has it"
        Write-File (Join-Path $drive.Data "same.txt") "same.txt of $($drive.Name)"
        Start-Server $drive
    }
    Write-File (Join-Path $first.Data "moved.txt") "it was on the first server"

    # --- each has its own files, service and rclone -------------------------
    foreach ($drive in $both) { Start-Service $drive }
    foreach ($drive in $both) { Wait-Service $drive }
    Assert-Names $first.Folder "first.txt", "moved.txt", "same.txt"
    Assert-Names $second.Folder "same.txt", "second.txt"
    foreach ($drive in $both) {
        $text = [System.IO.File]::ReadAllText((Join-Path $drive.Folder "same.txt"))
        if ($text -ne "same.txt of $($drive.Name)") { throw "same.txt in '$($drive.Name)' holds '$text'." }
    }
    $registered = @(Get-RegisteredDrives $both.Folder)
    if ($registered.Count -ne 2) { throw "Registered with Explorer: $($registered -join ', ')" }
    $rclones = @($both | ForEach-Object { (Get-Status $_).Rclone })
    if (@($rclones | Where-Object { $_.Managed -and $_.State -eq "Running" }).Count -ne 2 -or $rclones[0].ProcessId -eq $rclones[1].ProcessId) {
        throw "The drives do not each run an rclone: $($rclones | ConvertTo-Json -Compress)"
    }
    Write-E2ELog "[T1] both drives show their own server's files, each with its own rclone: OK"

    # --- each sends to its own server ---------------------------------------
    foreach ($drive in $both) { Write-File (Join-Path $drive.Folder "made.txt") "made in $($drive.Name)" }
    foreach ($drive in $both) { Wait-OnServer $drive "made.txt" "made in $($drive.Name)" }
    Write-E2ELog "[T2] a file made in each is on its own server: OK"

    # --- from one to the other: online-only until then ----------------------
    & cmd.exe /d /c "move `"$(Join-Path $first.Folder 'moved.txt')`" `"$($second.Folder)`"" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "moved.txt could not be moved (exit $LASTEXITCODE)." }
    Wait-OnServer $second "moved.txt" "it was on the first server"
    if (-not (Wait-ForCondition { -not (Test-Path -LiteralPath (Join-Path $first.Data "moved.txt")) } -TimeoutSeconds $patience)) {
        throw "moved.txt is still on the first server."
    }
    Write-E2ELog "[T3] a file moved from one drive to the other changed servers: OK"

    # --- the second one's server is down ------------------------------------
    Stop-Process -Id $second.Server.Id -Force
    $second.Server.WaitForExit()
    Write-File (Join-Path $second.Folder "while-down.txt") "waits for its server"
    Wait-State $second "Offline" -Waiting 1
    Write-File (Join-Path $first.Folder "while-down.txt") "does not wait"
    Wait-OnServer $first "while-down.txt" "does not wait"
    Sync-Drive $first
    Wait-State $first "Syncing"
    Wait-State $second "Offline" -Waiting 1
    Write-E2ELog "[T4] with the second server down, the first drive goes on: OK"
    Start-Server $second
    Sync-Drive $second
    Wait-OnServer $second "while-down.txt" "waits for its server"
    Wait-State $second "Syncing"
    Write-E2ELog "[T5] the second drive catches up once its server is back: OK"

    # --- the second one's service dies ---------------------------------------
    $rcloneOfSecond = Get-Process -Id (Get-Status $second).Rclone.ProcessId
    Stop-Process -Id $second.Service.Id -Force
    if (-not $rcloneOfSecond.WaitForExit($patience * 1000)) { throw "The second drive's rclone runs on without its service." }
    Write-File (Join-Path $second.Folder "while-dead.txt") "made with no service"
    Write-File (Join-Path $first.Folder "while-dead.txt") "made meanwhile"
    Wait-OnServer $first "while-dead.txt" "made meanwhile"
    $status = Get-Status $first
    if ($status.ProcessId -ne $first.Service.Id -or $status.State -ne "Syncing" -or $status.ProblemsReported -ne 0) {
        throw "The first drive did not go on as before: $($status | ConvertTo-Json -Compress -Depth 4)"
    }
    Start-Service $second
    Wait-Service $second
    Wait-OnServer $second "while-dead.txt" "made with no service"
    Write-E2ELog "[T6] with the second service dead, the first drive goes on; started again, the second catches up: OK"

    # --- uninstalled ----------------------------------------------------------
    $rclones = @($both | ForEach-Object { Get-Process -Id (Get-Status $_).Rclone.ProcessId })
    $said = Invoke-Uninstall
    if ($said.ExitCode -ne 0 -or $said.Said -notmatch "Stopped 2 running instance") { throw "Uninstalling failed (exit $($said.ExitCode)): $($said.Said)" }
    foreach ($process in $rclones) {
        if (-not $process.WaitForExit($patience * 1000)) { throw "An rclone runs on after the drives were uninstalled." }
    }
    $registered = @(Get-RegisteredDrives $both.Folder)
    if ($registered.Count -ne 0) { throw "Still registered with Explorer: $($registered -join ', ')" }
    # Ordinary folders, with what was on this PC; the servers keep everything.
    foreach ($drive in $both) {
        $text = [System.IO.File]::ReadAllText((Join-Path $drive.Folder "made.txt"))
        if ($text -ne "made in $($drive.Name)") { throw "made.txt in '$($drive.Name)' holds '$text' after uninstalling." }
    }
    Assert-Names $first.Data "first.txt", "made.txt", "same.txt", "while-dead.txt", "while-down.txt"
    Assert-Names $second.Data "made.txt", "moved.txt", "same.txt", "second.txt", "while-dead.txt", "while-down.txt"
    Write-E2ELog "[T7] uninstalled: neither is registered, and nothing is lost: OK"
} catch {
    $failure = $_
} finally {
    if ($failure) { Write-E2ELog "FAILED: $($failure.Exception.Message) ($($failure.ScriptStackTrace -split "`n" | Select-Object -First 1))" }
    $cleaned = Invoke-Uninstall
    if ($failure -and $cleaned.ExitCode -ne 0) { Write-E2ELog "Cleaning up: $($cleaned.Said)" }
    foreach ($drive in $both) {
        if ($drive.Server) { Stop-Process -Id $drive.Server.Id -Force -ErrorAction SilentlyContinue }
        foreach ($suffix in "", "-journal", "-wal", "-shm") { Remove-IfExists ((Get-StateDbPath $drive.Folder) + $suffix) }
        # Kept with the run's own logs; the service writes them elsewhere.
        $logs = [System.IO.Path]::GetFileNameWithoutExtension((Get-StateDbPath $drive.Folder))
        foreach ($log in @(Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA "OpenCfDrive\logs\$logs*") -File -ErrorAction SilentlyContinue)) {
            Move-Item -LiteralPath $log.FullName -Destination (Join-Path $TempRoot ($log.Name -replace [regex]::Escape($logs), "$($drive.Name)-kept")) -Force -ErrorAction SilentlyContinue
        }
    }
    Stop-E2ECoverage
    Remove-IfExists (Join-Path $TempRoot "drives")
    foreach ($name in $environment.Keys) { [Environment]::SetEnvironmentVariable($name, $environment[$name], "Process") }
}

if ($failure) { Write-E2ELog "=== TWO DRIVES: FAILED ==="; exit 1 }
Write-E2ELog "=== TWO DRIVES: PASSED ==="
exit 0
