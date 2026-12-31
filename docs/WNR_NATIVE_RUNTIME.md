# WAR Native Runtime (WNR) — Experimental Guide

> **Status: EXPERIMENTAL** — Host hardware probing, OS catalog comparison, and
> ISO9660/El Torito/SHA-256 verification are implemented and verified on Windows.
> **Bare-metal cold boot, kernel drivers, audio, network, GPU acceleration, and
> Android app execution on physical hardware have NOT been executed by WAR from
> Windows** and require manual Live USB testing by the user.

**Project Owner:** Paras Tech Industries  
**Target Release:** WAR 1.2.0

## Two Independent Architectures

WAR 1.2.0 keeps two strictly separate execution models:

| Track | Name | Execution Flow |
|---|---|---|
| **A (Default)** | **WAR Windows Runtime** | `Windows Host -> WAR Core -> WAR-ACL -> Tinydroid -> Android Apps` |
| **B (Experimental)** | **WAR Native Runtime (WNR)** | `Physical PC Hardware -> UEFI/BIOS -> Android-x86 Bootloader -> Genuine Android OS Kernel -> Android Framework -> Android Apps` |

Nothing in WNR modifies, replaces, or interferes with **WAR Windows Runtime**.

## Android-x86-Compatible OS Evaluation

WAR **never** bundles third-party OS ISOs. Users obtain and import an image
directly after reviewing its license:

| Project | Maintenance Status | License | CPU Baseline | Kernel / GPU | Verdict |
|---|---|---|---|---|---|
| **Bliss OS** | Active transition (mainstream public ISOs paused; SourceForge 14/15/16 are unmaintained archives) | **Dual:** GNU **GPL v3** (personal/FOSS) or commercial via Navotpala Tech / Bliss Co-Labs Inc. (required for commercial use or proprietary GApps/Native Bridge/Widevine/fonts) | **`x86_64-v2` mandatory** (SSE4.2 + POPCNT + CX16 + LAHF) | Linux 5.10–6.x+, Mesa Crocus (older Intel), Iris (modern Intel), radeonsi (AMD); Secure Boot OFF | **Primary experimental target** (personal FOSS build, SSE4.2+ PCs) |
| **Android-x86 (9.0-r2 / 8.1-r6)** | **Dormant** (last stable 2020/2021) | Apache-2.0 / GPL-2.0 | Legacy x86 / x86_64 (no SSE4.2 required) | Linux 4.19 LTS (older Intel good; newer Ryzen weak) | **Legacy fallback only** (pre-SSE4.2 PCs) |
| **Brunch Framework** | Active | Framework GPL-3.0 (requires proprietary ChromeOS images) | Modern x86_64 | ChromeOS kernel + ArcVM container | Not selected (not pure Android kernel) |
| **PrimeOS** | Standalone PC open-source discontinued (~2022) | Proprietary (Primebook) | x86_64 | Legacy Android-x86 fork | Rejected |
| **Phoenix OS** | Abandoned / dormant | Partial / closed desktop | x86_64 | Outdated fork | Rejected |
| **FydeOS** | Active commercial (`openFyde` upstream) | Proprietary commercial | x86_64 / ARM | ChromiumOS fork + container | Rejected |

## Practical Hardware Requirements

- **Preferred:** Dual-core or quad-core x86-64 CPU (`x86_64-v2` / SSE4.2+), **4 GB+ RAM**, SSD or HDD, Intel Skylake+ (Mesa `iris`) or AMD APU (`radeonsi`, Linux 5.10+).
- **Minimum practical:** 2 GB RAM (expect tight multitasking; 1 GB RAM cannot reliably run modern Android games).
- **Pre-Skylake Intel HD Graphics (e.g., Sandy Bridge / HD 2000–4000):** Uses Mesa `crocus`; OpenGL ES 3.0 typical, Vulkan often unavailable/incomplete.
- **NVIDIA GPUs:** Open-source `nouveau` often struggles with 3D acceleration in Android-x86 / Bliss OS.
- **UEFI Secure Boot:** Must be disabled **manually** in firmware setup to boot Bliss OS / Android-x86.

## Safe CLI Commands

```powershell
# Compare both WAR execution architectures
WAR.exe --runtimes

# Inspect WNR status, warnings, and experimental flags
WAR.exe --wnr-status

# Full read-only hardware/firmware/USB/network/audio probe
WAR.exe --wnr-hw

# View OS comparison matrix and license notes
WAR.exe --wnr-catalog

# Verify a user-supplied ISO (ISO9660 'CD001', El Torito boot record, SHA-256)
WAR.exe --wnr-verify-iso "C:\path\to\bliss-os.iso" --sha256 <official-hex-sha256>

# Save JSON + TXT diagnostic report under %LOCALAPPDATA%\WAR\logs\
WAR.exe --wnr-diagnostics
WAR.exe --wnr-diagnostics "C:\path\to\bliss-os.iso" --sha256 <official-hex-sha256>
```

## Bootable USB Workflow (Safe Live Test First)

WAR includes a strictly read-only assistant script ([prepare_wnr_usb.ps1](../scripts/prepare_wnr_usb.ps1)):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\prepare_wnr_usb.ps1 -IsoPath "C:\path\to\bliss-os.iso" -ExpectedSha256 <hash>
```

It never writes to disks or modifies partitions. Once you verify your ISO and USB
drive model/size, write the image manually using **Rufus** (`https://rufus.ie/`)
or **Ventoy** (`https://www.ventoy.net/`), disable Secure Boot manually if
needed, and boot **Live mode** first.

## Manual Dual-Boot, Recovery & Uninstall

**WAR never automatically shrinks or modifies your Windows partition.** If you
decide to dual-boot after verifying Live USB stability:

1. **Back up** all important Windows files first.
2. Shrink a non-system portion of disk via **Windows Disk Management** (`diskmgmt.msc`), leaving **≥ 32 GB** unallocated (do not touch the EFI System Partition or Recovery Partition).
3. Boot the Android-x86 / Bliss OS installer from USB and install **only** into the newly created partition (do **not** format your Windows NTFS partition!).
4. Choose whether to install GRUB carefully; keep a Windows recovery USB handy.
5. **Recovery / Uninstall:**
   - Boot into **Windows Boot Manager** from UEFI boot menu if GRUB fails (`F9`/`F12`/`Esc`/`Del` depending on PC vendor).
   - Remove the Android-x86/Bliss OS partition inside `diskmgmt.msc` and remove its UEFI boot entry via `bcdedit /enum firmware` / `efibootmgr` (or run Windows Startup Repair from recovery USB if MBR/BIOS boot needs restoring).

## Anti-Cheat & Security Boundaries

- Running a genuine Android OS natively on x86-64 hardware does **not** automatically pass Google Play Integrity or satisfy anti-cheat requirements for competitive games (e.g., Free Fire MAX, PUBG/BGMI, COD Mobile).
- WAR never spoofs physical phone hardware, hides runtime identity, modifies APKs, or bypasses security/anti-cheat checks.

## Physical-Boot Test Matrix (Current Honest Status)

| Test | Status |
|---|---|
| Host hardware / firmware / Secure Boot / USB / NIC / audio probe | **VERIFIED** on Windows 10 build 19044 |
| ISO9660 + El Torito + BCrypt SHA-256 verifier | **VERIFIED** (automated unit tests) |
| Cold boot on physical hardware | **NOT TESTED** (requires physical USB boot) |
| Restart & shutdown | **NOT TESTED** (requires physical boot) |
| Native APK installation & launch | **NOT TESTED** (requires physical boot) |
| Native OpenGL ES / Vulkan GPU rendering | **NOT TESTED** (requires physical boot) |
| Native Wi-Fi / Ethernet / Audio | **NOT TESTED** (requires physical boot) |
| Memory / storage stability on 2–4 GB HDD PC | **NOT TESTED** (requires physical boot) |
