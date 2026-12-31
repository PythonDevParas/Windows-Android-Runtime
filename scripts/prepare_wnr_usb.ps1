<#
.SYNOPSIS
    Safe USB media inspection and preparation guide for WAR Native Runtime (WNR).

.DESCRIPTION
    Defaults strictly to -DryRun (read-only). Lists connected removable USB disks,
    optionally verifies a user-supplied Android-x86 / Bliss OS ISO via WAR.exe
    --wnr-verify-iso, and prints safe bootable USB / dual-boot instructions.

    NEVER modifies Windows partitions, system drives, or firmware settings.
    Does NOT automatically write to disks or erase drives.
#>
[CmdletBinding()]
param(
    [string]$IsoPath = "",
    [string]$ExpectedSha256 = "",
    [switch]$DryRun = $true
)

$ErrorActionPreference = "Stop"

Write-Host "=========================================================" -ForegroundColor Cyan
Write-Host "  WAR Native Runtime (WNR) — Bootable USB Assistant" -ForegroundColor Cyan
Write-Host "  Experimental | Paras Tech Industries" -ForegroundColor Cyan
Write-Host "=========================================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "SAFETY NOTICE:" -ForegroundColor Yellow
Write-Host "  - This script is strictly read-only (-DryRun) and NEVER modifies"
Write-Host "    Windows partitions, bootloaders, or UEFI Secure Boot."
Write-Host "  - Do NOT overwrite your Windows drive (usually C: / Disk 0)."
Write-Host "  - Always test via a Live USB first before considering dual-boot."
Write-Host ""

# 1. Verify ISO if supplied
if ($IsoPath) {
    $warExe = Join-Path (Split-Path -Parent $PSScriptRoot) "WAR.exe"
    if (-not (Test-Path $warExe)) {
        $warExe = Join-Path (Split-Path -Parent $PSScriptRoot) "dist\WAR\WAR.exe"
    }
    if (-not (Test-Path $IsoPath)) {
        throw "ISO file not found: $IsoPath"
    }
    if (Test-Path $warExe) {
        Write-Host "==> Verifying ISO image using WAR.exe --wnr-verify-iso..."
        $argsList = @("--wnr-verify-iso", $IsoPath)
        if ($ExpectedSha256) { $argsList += @("--sha256", $ExpectedSha256) }
        & $warExe @argsList | Out-Host
    } else {
        Write-Host "==> Computing SHA-256 of '$IsoPath'..."
        $h = Get-FileHash -LiteralPath $IsoPath -Algorithm SHA256
        Write-Host "    SHA-256: $($h.Hash)"
        if ($ExpectedSha256 -and ($h.Hash -ne $ExpectedSha256.Trim().ToUpperInvariant())) {
            throw "SHA-256 mismatch! Aborting."
        }
    }
    Write-Host ""
}

# 2. List ONLY USB removable disks (never fixed / system disks)
Write-Host "==> Connected USB removable disks (read-only):"
try {
    $usbDisks = Get-Disk | Where-Object { $_.BusType -eq "USB" -and -not $_.IsBoot -and -not $_.IsSystem }
    if (-not $usbDisks) {
        Write-Host "    (No non-system USB disks detected. Plug in an 8 GB+ USB flash drive.)"
    } else {
        $usbDisks | Select-Object Number, FriendlyName, @{N="SizeGB";E={[Math]::Round($_.Size/1GB, 1)}}, PartitionStyle, OperationalStatus | Format-Table -AutoSize
    }
} catch {
    Write-Host "    Could not enumerate disks via Get-Disk (non-admin or unavailable): $($_.Exception.Message)"
}

Write-Host "==> Recommended Safe USB Creation Steps (Manual, User-Confirmed):"
Write-Host "  1. Back up anything important on your USB flash drive (creating bootable media erases the USB)."
Write-Host "  2. Open Rufus (https://rufus.ie/) or Ventoy (https://www.ventoy.net/)."
Write-Host "  3. Select ONLY your USB flash drive (verify size & model — never select your internal HDD/SSD)."
Write-Host "  4. Select your verified Bliss OS (x86_64-v2 / SSE4.2+) or Android-x86 9.0-r2 ISO."
Write-Host "  5. For UEFI PCs, disable Secure Boot manually in firmware setup before booting from USB."
Write-Host "  6. Boot in 'Live' mode first and run through the physical boot checklist in docs\WNR_NATIVE_RUNTIME.md."
Write-Host ""
Write-Host "DryRun complete — no disk or partition was modified." -ForegroundColor Green
