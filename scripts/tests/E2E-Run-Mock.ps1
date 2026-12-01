# Mock E2E: the same end-to-end flow, without a Cloud Files mount.
#
# Identical to E2E-Run.ps1 (server process -> rclone rcd --rc-serve -> sync
# engine -> download / edit / upload -> scenario matrix, state isolation
# checks) except that it launches OpenCfDrive.MockService, which runs the
# engine in forced mock mode: no sync root registration, and the sync root is
# a plain directory whose files hold the real remote bytes. Mock mode lists
# the server only at startup, so the server-side (S##) scenarios are skipped;
# the client-side (C##) ones all run.
#
#   -Backend webdav|s3   which server to run (default webdav)
#   -Backend webdav-apache   Apache's own image in Docker (docker pull httpd:2.4 first),
#                        or the httpd.exe that OPENCFDRIVE_E2E_HTTPD names
#   -Backend sftp-openssh|sftp-rclone   SFTP in Docker: OpenSSH on Ubuntu (build
#                        E2E-OpenSSH.Dockerfile first), or rclone's own server
#                        (docker pull rclone/rclone first)
#   -Only "C0*"          run only these scenarios
#   -Coverage            measure which of the service's code the run executes:
#                        coverage.cobertura.xml in the temp root (see
#                        docs/testing.md)

param(
    [ValidateSet("webdav", "s3", "webdav-apache", "sftp-openssh", "sftp-rclone")][string]$Backend = "webdav",
    [string]$Only = "",
    [string]$SyncRoot = "",
    [string]$RemoteName = "e2e",
    [int]$RcPort = 0,
    [string]$TempRoot = "",
    [string]$SummaryLog = "",
    [switch]$Coverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "E2E-Common.ps1")

Invoke-OpenCfDriveE2E `
    -Mode "mock" `
    -Backend $Backend `
    -Only $Only `
    -SyncRoot $SyncRoot `
    -RemoteName $RemoteName `
    -RcPort $RcPort `
    -TempRoot $TempRoot `
    -SummaryLog $SummaryLog `
    -Coverage:$Coverage

# A failure throws above. Otherwise succeed explicitly, whatever exit code the
# last native command left in $LASTEXITCODE (see E2E-Run.ps1).
exit 0
