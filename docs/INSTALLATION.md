# Installation Guide

## Requirements

- **OS:** Windows 10 64-bit (1803 / build 17134 or newer) or Windows 11 64-bit.
- **Hardware:** Bare-metal PC (Tinydroid refuses to start in VMs, containers, or Wine).
  - Minimum optimization target: Dual-core CPU, 1 GB RAM, HDD, integrated graphics.
  - Recommended: 2 GB+ RAM, dual-core CPU, SSD.
- **Dependencies:**
  - **None for WAR itself** when using the default portable build / `WAR-Setup.exe`
    (bundles self-contained .NET 8 and standalone `WARInstaller.exe`).
  - Only needed when building with `-FrameworkDependent -SkipBundledPython`:
    .NET 8 Runtime and Python 3.10+ with `PySide6-Essentials`.
  - External Tinydroid Windows 64-bit release (NOT bundled).

## Step 1: Install WAR

Either run `dist\WAR-Setup.exe` or build from source:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
```

## Step 2: (Source-only / `-SkipBundledPython`) Install Python Dependency

Skip this step if you are using the default portable `WAR-Setup.exe` or `dist\WAR\installer\WARInstaller.exe`.

```powershell
python -m pip install -r .\src\WAR.Installer\requirements.txt
```

## Step 3: Set Up the Android Runtime (Tinydroid)

WAR does **not** bundle Tinydroid due to its PolyForm Noncommercial License 1.0.0.
After reviewing Tinydroid's license terms:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\install_runtime.ps1
```

This script downloads the official Windows ZIP from GitHub Releases only after
explicit confirmation, verifies `SHA256SUMS`, and extracts it to
`%LOCALAPPDATA%\WAR\runtime\tinydroid`.

Alternatively, extract the official Tinydroid release manually into
`%LOCALAPPDATA%\WAR\runtime\tinydroid` (or set the `TINYDROID_PATH` environment
variable or `tinydroidPath` in `%LOCALAPPDATA%\WAR\config.json`).

## Step 4: Associate `.apk` Files (Optional, User Consent Required)

```powershell
# Add WAR to "Open with" menu only (preserves existing default):
.\scripts\register_apk.ps1

# Set WAR as default handler for double-click (prompts for confirmation):
.\scripts\register_apk.ps1 -SetDefault
```

On Windows 11, if a different program already owns `.apk` via UserChoice, Windows
may ask you once to confirm WAR under **Settings → Apps → Default apps → .apk**.

## Repair or Uninstall

- Repair association: `WAR.exe --repair`
- Remove association: `WAR.exe --unregister` (or `.\scripts\unregister_apk.ps1`)
- Full uninstall: Use **Settings → Apps → Installed apps → Win-Android Runtime (WAR) → Uninstall**.
  (Your Tinydroid runtime folder under `%LOCALAPPDATA%\WAR\runtime\tinydroid` is
  left untouched unless you choose to delete it.)
