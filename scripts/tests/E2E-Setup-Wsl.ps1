# Makes the WSL distribution that -Backend sftp-openssh runs its server in, for
# CI (OPENCFDRIVE_E2E_WSL): Ubuntu's base image with E2E-OpenSSH.sh run in it.
# WSL 1, which needs no virtual machine. What it makes is kept in $Folder
# (openssh.tar), so the next run downloads nothing.

param(
    [Parameter(Mandatory = $true)][string]$Distribution,
    [Parameter(Mandatory = $true)][string]$Folder
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$env:WSL_UTF8 = "1"

$base = "ubuntu-base-24.04.5-base-amd64.tar.gz"
$sha256 = "e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86"
$made = Join-Path $Folder "openssh.tar"
New-Item -ItemType Directory -Path $Folder -Force | Out-Null

function Invoke-Wsl([string[]]$Arguments) {
    & wsl.exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "wsl $($Arguments -join ' ') failed (exit $LASTEXITCODE)" }
}

$from = $made
if (-not (Test-Path $made)) {
    $from = Join-Path $Folder $base
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -Uri "https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/$base" -OutFile $from -UseBasicParsing -TimeoutSec 120
            break
        } catch {
            Write-Host "Attempt $attempt failed: $($_.Exception.Message)"
            if ($attempt -ge 4) { throw }
        }
    }
    $actual = (Get-FileHash -Path $from -Algorithm SHA256).Hash
    if ($actual -ne $sha256) { throw "$base is not the file expected: SHA-256 $actual" }
}

Invoke-Wsl @("--import", $Distribution, (Join-Path $Folder "root"), $from, "--version", "1")
if ($from -ne $made) {
    # Read from its standard input, with the line ends of Linux.
    $script = Join-Path $Folder "setup.sh"
    $text = [System.IO.File]::ReadAllText((Join-Path $PSScriptRoot "E2E-OpenSSH.sh")).Replace("`r`n", "`n")
    [System.IO.File]::WriteAllText($script, $text)
    & cmd.exe /c "wsl.exe -d $Distribution -u root -- sh -s < `"$script`""
    if ($LASTEXITCODE -ne 0) { throw "Setting up OpenSSH in $Distribution failed (exit $LASTEXITCODE)" }
    Invoke-Wsl @("--terminate", $Distribution)
    Invoke-Wsl @("--export", $Distribution, $made)
    Remove-Item -Path $from -Force
}

Invoke-Wsl @("-l", "-v")
Invoke-Wsl @("-d", $Distribution, "--", "ssh", "-V")
