[CmdletBinding()]
param(
    [string]$Version = "v0.11.5",
    [string]$InstallDir = "",
    [switch]$Portable,
    [switch]$AcceptLicense
)

$ErrorActionPreference = "Stop"

if (-not $InstallDir) {
    if ($Portable) {
        $InstallDir = Join-Path (Resolve-Path (Join-Path $PSScriptRoot "..")).Path "runtime\tinydroid"
    } else {
        $InstallDir = Join-Path $env:LOCALAPPDATA "WAR\runtime\tinydroid"
    }
}

Write-Host "=============================================================="
Write-Host "  Tinydroid Runtime Setup (External Third-Party Runtime)"
Write-Host "=============================================================="
Write-Host ""
Write-Host "Tinydroid is NOT part of WAR and is NOT bundled with WAR."
Write-Host "Repository : https://github.com/zhinea/tinydroid"
Write-Host "Version    : $Version (Windows 64-bit)"
Write-Host "License    : PolyForm Noncommercial License 1.0.0"
Write-Host "             https://polyformproject.org/licenses/noncommercial/1.0.0"
Write-Host ""
Write-Host "Required Notice from Tinydroid:"
Write-Host "  Copyright The Tinydroid Authors (https://github.com/zhinea/tinydroid)"
Write-Host "  Tinydroid is free for noncommercial use."
Write-Host "  Business / commercial / product-bundling use needs a paid license:"
Write-Host "    fadla@biome.id"
Write-Host ""
Write-Host "Note: Tinydroid requires bare-metal 64-bit Windows 10 (1803+) or 11."
Write-Host "It does not start in VMs, containers, or Wine, and runs one app at a time."
Write-Host ""

if (-not $AcceptLicense) {
    $answer = Read-Host "Do you accept Tinydroid's license terms and want to download $Version (~50 MB)? (yes/no)"
    if ($answer -notin @("yes", "y", "YES", "Y")) {
        Write-Host "Cancelled. No files were downloaded."
        exit 0
    }
}

$ZipName = "tinydroid-$Version.zip"
$BaseUrl = "https://github.com/zhinea/tinydroid/releases/download/$Version"
$TempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("war-td-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $TempDir | Out-Null

try {
    $ZipPath = Join-Path $TempDir $ZipName
    $SumsPath = Join-Path $TempDir "SHA256SUMS"

    Write-Host "Downloading $ZipName from GitHub Releases..."
    Invoke-WebRequest -Uri "$BaseUrl/$ZipName" -OutFile $ZipPath -UseBasicParsing
    Write-Host "Downloading SHA256SUMS..."
    Invoke-WebRequest -Uri "$BaseUrl/SHA256SUMS" -OutFile $SumsPath -UseBasicParsing

    # Verify SHA-256 checksum strictly before extracting.
    $expectedLine = Get-Content $SumsPath | Where-Object { $_ -match "\s+\*?$([Regex]::Escape($ZipName))$" } | Select-Object -First 1
    if (-not $expectedLine) {
        throw "Could not find checksum entry for $ZipName in SHA256SUMS."
    }
    $expectedHash = ($expectedLine -split "\s+")[0].Trim().ToUpperInvariant()
    $actualHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 verification FAILED! Expected $expectedHash, got $actualHash."
    }
    Write-Host "SHA-256 verified: $actualHash"

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Write-Host "Extracting to $InstallDir..."
    if (Get-Command tar.exe -ErrorAction SilentlyContinue) {
        & tar.exe -xf $ZipPath -C $InstallDir
        if ($LASTEXITCODE -ne 0) {
            throw "tar.exe failed to extract $ZipName (exit code $LASTEXITCODE)."
        }
    } else {
        Expand-Archive -Path $ZipPath -DestinationPath $InstallDir -Force
    }

    # If the archive wraps contents in a single subfolder, flatten carefully.
    $entries = Get-ChildItem -Path $InstallDir
    if ($entries.Count -eq 1 -and $entries[0].PSIsContainer) {
        $inner = $entries[0].FullName
        Get-ChildItem -Path $inner -Force | Move-Item -Destination $InstallDir -Force
        Remove-Item -Path $inner -Recurse -Force
    }

    $exe = Get-ChildItem -Path $InstallDir -Filter "tinydroid*.exe" | Select-Object -First 1
    if (-not $exe -or -not (Test-Path (Join-Path $InstallDir "image\system"))) {
        throw "Extracted archive does not contain tinydroid*.exe and image\system."
    }

    Write-Host ""
    Write-Host "Tinydroid installed successfully at: $InstallDir"
    Write-Host "Executable: $($exe.FullName)"
    Write-Host "Note: WAR passes --no-stats by default when launching Tinydroid."
}
finally {
    if (Test-Path $TempDir) {
        Remove-Item -Path $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
