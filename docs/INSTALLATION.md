# Installation Guide (WAR 1.1.0)

## Requirements

- **OS:** Windows 10 64-bit (1803 / build 17134 or newer) or Windows 11 64-bit.
- **Hardware:** Bare-metal PC (Tinydroid refuses to run inside VMs, containers, or Wine).
  - Minimum optimization target: Dual-core CPU, 1 GB RAM (with `ultra_lightweight`
    profile; heavy 3D games may still fail), HDD, integrated graphics.
  - Recommended: 4 GB+ RAM, quad-core CPU, SSD, OpenGL 4.3+ GPU for GLES 3 offload.
- **End-User Dependencies:** **None** when using `WAR 1.1.0 installer.exe`
  (includes portable .NET 8, standalone `WARInstaller.exe`, `WAR-Uninstaller.exe`,
  `store.exe`, and embedded `Android.engine` Tinydroid v0.11.5).

## Option A: Install with `WAR 1.1.0 installer.exe`

1. Run `WAR 1.1.0 installer.exe` (installs per-user to `%LOCALAPPDATA%\Programs\WAR\`,
   no administrator rights required).
2. Choose optional tasks during setup:
   - Register WAR in **Open with** for `.apk` files (checked by default)
   - Set WAR as default `.apk` handler (requires explicit opt-in)
   - Create **Aurora Store** Start Menu shortcut (checked by default)
3. Double-click any compatible `.apk`, `.xapk`, `.apks`, or `.apkm` file — or
   run `scripts\register_war_associations.reg` to register `.apk`/`.xapk`/`.apks`/`.apkm`
   for the current user.

## Option B: Build from Source

```powershell
# Default portable build (self-contained .NET 8 + PyInstaller WARInstaller.exe)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Also compile dist\WAR 1.1.0 installer.exe (requires Inno Setup 6)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -BuildInstaller
```

If building without the embedded `Android.engine\` folder, review Tinydroid's
license and run `.\scripts\install_runtime.ps1` (or extract Tinydroid into
`%LOCALAPPDATA%\WAR\runtime\tinydroid`).

## Repair or Uninstall

- Repair `.apk` association: `WAR.exe --repair`
- Remove `.apk` association: `WAR.exe --unregister` (or `.\scripts\unregister_apk.ps1`)
- Uninstall individual Android apps (single or split bundles): launch
  **WAR App Uninstaller** (`WAR-Uninstaller.exe`) from Start Menu → `WAR Apps`.
- Uninstall WAR itself: **Settings → Apps → Installed apps → Win-Android Runtime (WAR) → Uninstall**.
