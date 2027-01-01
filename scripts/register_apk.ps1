[CmdletBinding()]
param(
    [string]$WarExePath,
    [switch]$SetDefault,
    [switch]$Consent
)

$ErrorActionPreference = "Stop"

if (-not $WarExePath) {
    $RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
    $candidates = @(
        (Join-Path $RepoRoot "WAR.exe"),
        (Join-Path $RepoRoot "dist\WAR\WAR.exe"),
        (Join-Path $env:LOCALAPPDATA "Programs\WAR\WAR.exe")
    )
    $WarExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $WarExePath -or -not (Test-Path $WarExePath)) {
    throw "WAR.exe not found. Build WAR first or pass -WarExePath."
}

$FullExe = (Resolve-Path $WarExePath).Path

if ($SetDefault -and -not $Consent) {
    $reply = Read-Host "Set WAR ($FullExe) as your default Windows handler for .apk, .xapk, .apks, and .apkm files? (yes/no)"
    if ($reply -in @("yes", "y", "YES", "Y")) {
        $Consent = $true
    }
    else {
        Write-Host "Default handler unchanged; registering WAR under 'Open with' only."
        $SetDefault = $false
    }
}

$argsList = @("--register")
if ($SetDefault -and $Consent) {
    $argsList += @("--default", "--consent")
}

& $FullExe @argsList
if ($LASTEXITCODE -ne 0) {
    throw "WAR.exe returned exit code $LASTEXITCODE while registering Android package associations."
}
Write-Host "Done."
