# One end-to-end job of CI (.github/workflows/test.yml): a backend, or one of
# the ways -Backend remote can run. Those run against a server this script
# starts, which the suite treats as it does a user's own.
#
#   remote         the remote as it is
#   remote-path    with -RemoteAsPath: the drive's remote has a path
#   remote-chunks  with -ChunkSize: through rclone's chunker
#
# Or two-drives: E2E-TwoDrives.ps1, a run of its own.

param(
    [Parameter(Mandatory = $true)][string]$Backend,
    [Parameter(Mandatory = $true)][string]$TempRoot,
    [string]$Only = "",
    [switch]$Coverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($Backend -eq "two-drives") {
    & (Join-Path $PSScriptRoot "E2E-TwoDrives.ps1") -TempRoot $TempRoot -Coverage:$Coverage
    exit $LASTEXITCODE
}

$run = Join-Path $PSScriptRoot "E2E-Run.ps1"
$arguments = @{ Backend = $Backend; TempRoot = $TempRoot; Only = $Only; Coverage = $Coverage }
if ($Backend -notlike "remote*") {
    & $run @arguments
    exit $LASTEXITCODE
}

# Named apart from the suite's own folder: it stops every rclone that has that
# name on its command line before a run.
$folder = Join-Path (Split-Path -Parent $TempRoot) "real-server"
New-Item -ItemType Directory -Path (Join-Path $folder "data") -Force | Out-Null
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()

$config = Join-Path $folder "rclone.conf"
& rclone config create real webdav "url=http://127.0.0.1:$port/" vendor=other user=demo pass=demo --config $config | Out-Null
if ($LASTEXITCODE -ne 0) { throw "rclone config create failed (exit $LASTEXITCODE)" }
$server = Start-Process -FilePath (Get-Command rclone).Source -WindowStyle Hidden -PassThru -ArgumentList @(
    "serve", "webdav", "`"$(Join-Path $folder 'data')`"", "--addr", "127.0.0.1:$port", "--user", "demo", "--pass", "demo",
    "--log-file", "`"$(Join-Path $folder 'server.log')`"", "--log-level", "INFO")
try {
    # rclone tries until the server answers.
    & rclone lsf real: --config $config --retries 30 --retries-sleep 1s
    if ($LASTEXITCODE -ne 0) { throw "The server did not answer." }

    $arguments.Backend = "remote"
    $arguments.Remote = "real:"
    $arguments.RcloneConfig = $config
    switch ($Backend) {
        "remote" { }
        "remote-path" { $arguments.RemoteAsPath = $true }
        "remote-chunks" { $arguments.ChunkSize = "1M" }
        default { throw "No such backend: $Backend" }
    }
    & $run @arguments
    $exit = $LASTEXITCODE

    $left = @(Get-ChildItem -Path (Join-Path $folder "data") -Force)
    if ($left.Count -gt 0) { throw "The run left $($left.Name -join ', ') on the server." }
} finally {
    Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
}

exit $exit
