[CmdletBinding()]
param(
    [string]$WarExePath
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

if ($WarExePath -and (Test-Path $WarExePath)) {
    & (Resolve-Path $WarExePath).Path --unregister
    exit $LASTEXITCODE
}

# Fallback direct HKCU cleanup if WAR.exe was already deleted.
$extKey = "HKCU:\Software\Classes\.apk"
if (Test-Path $extKey) {
    $openWith = Join-Path $extKey "OpenWithProgids"
    if (Test-Path $openWith) {
        Remove-ItemProperty -Path $openWith -Name "WAR.APK" -ErrorAction SilentlyContinue
    }
    $props = Get-ItemProperty -Path $extKey -ErrorAction SilentlyContinue
    if ($props.'(default)' -eq "WAR.APK") {
        if ($props.'WAR.PreviousHandler') {
            Set-ItemProperty -Path $extKey -Name "(default)" -Value $props.'WAR.PreviousHandler'
        } else {
            Remove-ItemProperty -Path $extKey -Name "(default)" -ErrorAction SilentlyContinue
        }
    }
    Remove-ItemProperty -Path $extKey -Name "WAR.PreviousHandler" -ErrorAction SilentlyContinue
}
Remove-Item -Path "HKCU:\Software\Classes\WAR.APK" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "HKCU:\Software\WAR" -Recurse -Force -ErrorAction SilentlyContinue
Remove-ItemProperty -Path "HKCU:\Software\RegisteredApplications" -Name "Win-Android Runtime (WAR)" -ErrorAction SilentlyContinue
Write-Host "Removed WAR .apk association keys from HKCU."
