# Win-Android Runtime (WAR)

Win-Android Runtime (**WAR**) is an ultra-lightweight, open-source Windows APK
installer and local Android runtime orchestrator.

Double-click an `.apk` file in Windows File Explorer → `WAR.exe` validates the
APK → ensures the local Android runtime (Tinydroid) is running → streams the APK
over local loopback ADB → displays the compact **WAR Installer** progress window
→ launches the installed Android app locally on Windows.

> **No dashboard. No Electron background process. No phone, cloud, or remote execution.**

## Status & Important Limitations

- **External Runtime Required:** WAR integrates with **Tinydroid**
  (`https://github.com/zhinea/tinydroid`, inspected at `v0.11.5`) via
  `TinydroidRuntimeAdapter`. **WAR does NOT bundle Tinydroid** because Tinydroid
  is licensed under the **PolyForm Noncommercial License 1.0.0** (commercial use
  or bundling requires a paid license from `fadla@biome.id`). See
  [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and
  [runtime/documentation/TINYDROID_AUDIT.md](runtime/documentation/TINYDROID_AUDIT.md).
- **Hardware Reality (1 GB RAM target):** WAR Core and the Python `WAR Installer`
  window stay small and exit when idle. While Tinydroid uses far less RAM than a
  full Android VM emulator, **not every Android app can run on a 1 GB RAM PC.**
  WAR detects low RAM/disk and shows honest warnings before starting.
- **Compatibility Boundaries (Tinydroid):**
  - Bare-metal 64-bit Windows 10 (1803+) or Windows 11 (does not run inside VMs, containers, or Wine).
  - Android 11 (API 30) compatibility layer; **ARM64 (`arm64-v8a`) only** for apps with native `.so` libraries.
  - No Google Play Services / Play Store / Play Integrity (`libpairipcore.so`).
  - No camera, microphone, Bluetooth, sensors, or JDWP debugger.
  - Single Android display window (one foreground app at a time); per-app native Windows windows are **not** supported by Tinydroid.
  - `.xapk` and `.apks` archives are not auto-extracted by WAR Core double-click yet (standard `.apk` files and adapter-level split APK sets are supported).

## Architecture (Hybrid)

| Layer | Language | Location | Responsibility |
|---|---|---|---|
| **WAR Core** | C# / .NET 8 | `src/WAR.Core/` | Windows `.apk` association, install queue, APK AXML inspection, runtime orchestration, logging, Named Pipe IPC server |
| **Runtime Adapters** | C# | `runtime/adapters/` | `IAndroidRuntime` contract and `TinydroidRuntimeAdapter` |
| **Native Bridge** | C++20 | `src/WAR.Native/` | Safe `CreateProcessW` spawning, process lifecycle, ZIP/SHA-256 preflight validation, direct loopback WinSock2 ADB client (`abb_exec:` & streaming upload) |
| **System Helpers** | C11 | `src/WAR.Native.C/` | Win32 RAM/CPU/OS queries, container/VM pre-checks, canonical path validation, mutex probes, owner-ACL temp directories |
| **WAR Installer** | Python + PySide6 | `src/WAR.Installer/` | Small progress window **only** — starts for an install and exits immediately afterward |

## Build from Source

Prerequisites on Windows 10/11 x64:
- .NET 8 SDK
- GCC / G++ (MinGW-w64 UCRT, e.g. `BrechtSanders.WinLibs.POSIX.UCRT`)
- Python 3.10+ with `PySide6-Essentials` (`pip install -r src/WAR.Installer/requirements.txt`)
- Optional: Inno Setup 6 (`JRSoftware.InnoSetup`) to build `dist/WAR-Setup.exe`

```powershell
# Build portable WAR (self-contained .NET 8 + bundled WARInstaller.exe when PyInstaller is installed)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Also build dist\WAR-Setup.exe (requires Inno Setup 6)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -BuildInstaller

# Optional: build a tiny framework-dependent copy without bundled runtimes
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -FrameworkDependent -SkipBundledPython
```

By default, `dist\WAR\` and `dist\WAR-Setup.exe` bundle a **portable .NET 8 runtime**
(and standalone `WARInstaller.exe` when PyInstaller is available), so end users
do **not** need to install .NET or Python separately — only the external
Tinydroid runtime.

## Quick Setup

1. Review Tinydroid's license and optionally install it using:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\install_runtime.ps1
   ```
2. Register `.apk` association (adds WAR to **Open with**; setting as default asks for explicit consent):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\register_apk.ps1 -SetDefault
   ```
3. Double-click any compatible `.apk` file in File Explorer.

To inspect an APK or check runtime health without modifying anything:
```powershell
.\dist\WAR\WAR.exe --status
.\dist\WAR\WAR.exe --inspect "C:\path\to\app.apk"
```

To remove `.apk` file association cleanly:
```powershell
.\dist\WAR\WAR.exe --unregister
```

## Documentation

- [Architecture](docs/ARCHITECTURE.md)
- [Installation](docs/INSTALLATION.md)
- [Runtime & Tinydroid Audit](docs/RUNTIME.md)
- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Security Policy](SECURITY.md)
- [Contributing](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [Third-Party Notices](THIRD_PARTY_NOTICES.md)

## License

Original WAR code is licensed under the [MIT License](LICENSE).
Tinydroid and other third-party software are licensed separately; see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
