# Gets the server that -Backend onedrive runs (E2E-OneDrive.cjs):
# microsoft-onedrive-mock and Express, which it is built on, from npm into
# $Folder. Needs Node. OPENCFDRIVE_E2E_ONEDRIVE then names that folder.

param(
    [Parameter(Mandatory = $true)][string]$Folder
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$packages = @("microsoft-onedrive-mock@1.1.1", "express@5.2.1")
New-Item -ItemType Directory -Path $Folder -Force | Out-Null

# No package's own install scripts are run. npm.cmd: PowerShell would take
# npm.ps1, which its execution policy may refuse.
for ($attempt = 1; ; $attempt++) {
    & npm.cmd install --prefix $Folder --ignore-scripts --no-audit --no-fund --save-exact @packages
    if ($LASTEXITCODE -eq 0) { break }
    if ($attempt -ge 3) { throw "npm could not install $($packages -join ' and ') (exit $LASTEXITCODE)" }
}
& npm.cmd ls --prefix $Folder
