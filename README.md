# Win-Android Runtime (WAR) 1.0.2

**WAR 1.0.2 — Compatibility, WAR-ACL, WNR & Auto-Updater** · *Paras Tech Industries*

- **Update endpoint (GitHub Pages):** https://pythondevparas.github.io/Windows-Android-Runtime/
- **New CLI commands:** `WAR.exe --info`, `--v` / `--version`, `--android`, `--test`, `--update` (writes `%USERPROFILE%\.war.update\update.bat`, verifies SHA-256, and preserves installed Android apps).

Win-Android Runtime (**WAR**) offers two independent, clearly separated Android
execution tracks on Windows PCs:

- **A. WAR Windows Runtime (Default):** Double-click `.apk`, `.xapk`, `.apks`, or
  `.apkm` → `WAR.exe` → **WAR-ACL** → embedded `Android.engine` (Tinydroid v0.11.5)
  → **WAR installer** progress window → Desktop & Start Menu shortcuts → optional
  official **Aurora Store** (`store.exe`).
- **B. WAR Native Runtime — WNR (Experimental):** Evaluates booting a genuine,
  user-supplied Android-x86-compatible OS (**Bliss OS** primary target /
  **Android-x86** legacy fallback) directly on physical x86-64 hardware via
  UEFI/BIOS. **No OS ISO is bundled and Windows partitions are never modified
  automatically.** See [docs/WNR_NATIVE_RUNTIME.md](docs/WNR_NATIVE_RUNTIME.md).

> **No permanent dashboard. No Electron background process. No hardware spoofing or anti-cheat bypass.**

## What's New in WAR 1.2.0

- **WAR Native Runtime (`WNR` — Experimental):**
  - Native C++20 hardware, firmware (`UEFI`/`BIOS`), read-only Secure Boot,
    display GPU, storage volume (fixed + removable USB), network adapter, and
    audio device probe (`src/WAR.Native/WnrProbe.{h,cpp}`).
  - Native ISO 9660 (`CD001`) + El Torito boot record + streaming cancellable
    BCrypt SHA-256 verifier (`--wnr-verify-iso`).
  - OS comparison catalog covering **Bliss OS** (dual GPLv3/commercial),
    **Android-x86** (dormant legacy fallback), **Brunch**, **PrimeOS**,
    **Phoenix OS**, and **FydeOS** (`--wnr-catalog`).
  - Safe read-only USB assistant script (`scripts/prepare_wnr_usb.ps1`, defaults
    to `-DryRun`) and full dual-boot/recovery/uninstall guide.
  - New CLI commands: `--runtimes`, `--wnr-status`, `--wnr-hw`, `--wnr-catalog`,
    `--wnr-verify-iso`, and `--wnr-diagnostics`.
  - Complete automated test suite (`tests/test_wnr/WnrTests.cs`).
- **Developer attribution:** Paras Tech Industries.

## What's Included from WAR 1.1.0

- **WAR Android OS Compatibility Layer (`WAR-ACL`, `--acl`, `--acl-config`):**
  New lazy-initialized C++20 + C# layer (`AclLayer.{h,cpp}` + `AndroidCompatLayer.cs`)
  between WAR Core and Tinydroid providing consistent system info, read-only live
  `getprop` checks, real CPUID SIMD / raw input / display probes, graphics policy
  resolution, and separate user device preferences (`acl_device.json`). See
  [docs/WAR_ACL.md](docs/WAR_ACL.md).
- **WAR Compatibility Engine (`--compat`):** Inspects host specs, Windows OpenGL/Vulkan
  capabilities, Android API / `build.prop` / `system/lib64`, ARM64 ELF64 `DT_NEEDED`
  dependencies, unimplemented syscalls and translation/crash events in
  `tinydroid.log`, Google Services / Play Integrity dependencies, and transparent
  anti-cheat incompatibility warnings.
- **Performance Engine (`--profile`, `--perf`):** Zero-daemon CPU/RAM/process
  monitoring and three configurable profiles: **Ultra Lightweight**, **Balanced**,
  and **Compatibility**, plus automatic stale temp cleanup.
- **WAR Diagnostics (`--diagnostics`):** Saves secret-redacted JSON + TXT
  diagnostic reports to `%LOCALAPPDATA%\WAR\logs\`.
- **Graphics Probe (`GraphicsProbe.cpp`):** Real Win32 OpenGL, `WGL_ARB_create_context`,
  and dynamic Vulkan ICD detection with honest CPU rendering fallback advice.
- **Window & Installer Polish:** Exact `WAR installer` window title, stopped
  progress bar on failure/cancel, compact compatibility status line, and
  `war-window.exe` `--stop`/`--close`/timeout-safe branding/fallback icon fixes.
- **Store Shortcut Fix:** Split-APK apps installed from Aurora Store
  (`data-app-<pkg>.txt` / `.png` / `data\app\<pkg>\`) now automatically receive
  Desktop + Start Menu shortcuts with converted `.ico` icons and work cleanly in
  `WAR-Uninstaller.exe`.

## Important Limitations (Honest Disclosure)

- **1 GB RAM / Dual-Core Target:** WAR Core, `store.exe`, and `WAR installer`
  stay lightweight and exit when idle. While **Ultra Lightweight** mode caps
  Tinydroid's cold-page budget (`50 MB` on ≤ 2 GB RAM PCs), **not every Android
  app or 3D game will run smoothly on 1 GB RAM or HDD systems.**
- **Embedded / External Runtime (`Android.engine`):**
  - Source code in git does **not** commit `Android.engine\` binaries; portable
    release installers (`WAR 1.1.0 installer.exe`) embed Tinydroid v0.11.5 under
    the **PolyForm Noncommercial License 1.0.0** (free for noncommercial use;
    commercial use requires a paid license from `fadla@biome.id`). See
    [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and
    [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md).
  - Prebuilt Tinydroid binary boundaries cannot be patched by WAR (ARM64-only
    native libraries, Android 11 / API 30, unimplemented syscalls such as
    `process_vm_writev` / `#271`, single display window, no AOSP
    `PackageInstaller.apk`, no camera/mic/Bluetooth/GPS/sensors).
- **No Google Play Services / No Play Integrity Spoofing:** WAR does not bundle
  or fake Google Play Services, Google Play Store, or Play Integrity
  (`libpairipcore.so`).
- **Anti-Cheat / Protected Games:** WAR never hides itself, spoofs device
  identity, or bypasses anti-cheat systems. Games that enforce strict
  anti-cheat or reject uncertified `userdebug` / translated runtimes may fail or
  suspend accounts (WAR warns transparently before launch).

## Architecture (Hybrid)

| Layer | Language | Location | Responsibility |
|---|---|---|---|
| **WAR Core** | C# / .NET 8 | `src/WAR.Core/` | APK/bundle handling, Compatibility Engine, Performance Engine, Diagnostics Engine, Aurora Store bridge, SQLite registry, shortcuts, Named Pipe IPC |
| **Runtime Adapters** | C# | `runtime/adapters/` | `IAndroidRuntime` contract and `TinydroidRuntimeAdapter` |
| **Native Bridge** | C++20 | `src/WAR.Native/` | Safe `CreateProcessW`, ZIP/SHA-256 preflight, APK v2/v3 verifier, `winsqlite3` registry, WinHTTP Aurora backend, **OpenGL/Vulkan GraphicsProbe**, loopback ADB client |
| **System Helpers** | C11 | `src/WAR.Native.C/` | Win32 RAM/CPU/OS/disk/arch/process-memory queries, container/VM checks, path validation, `war-window.exe`, `store.exe` |
| **Uninstaller** | C# WinForms | `src/WAR.Uninstaller/` | Standalone `WAR-Uninstaller.exe` for single & split-APK removal |
| **WAR installer** | Python + PySide6 | `src/WAR.Installer/` | Small progress window **only** — exits immediately after completion |

## Build from Source

Prerequisites on Windows 10/11 x64:
- .NET 8 SDK
- GCC / G++ (MinGW-w64 UCRT, e.g. `BrechtSanders.WinLibs.POSIX.UCRT`)
- Python 3.10+ with `PySide6-Essentials` (optional `PyInstaller` for bundled `WARInstaller.exe`)
- Optional: Inno Setup 6 (`ISCC.exe`) to compile `dist\WAR 1.1.0 installer.exe`

```powershell
# Build portable WAR 1.1.0 (self-contained .NET 8 + bundled WARInstaller.exe)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Build WAR 1.1.0 + dist\WAR 1.1.0 installer.exe (requires Inno Setup 6)
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1 -BuildInstaller

# Run automated C# and Python tests
dotnet build .\tests\WAR.Tests.csproj -c Release
dotnet .\tests\bin\Release\net8.0-windows\win-x64\WAR.Tests.dll
python .\tests\test_ipc\test_ipc_client.py
```

## Quick Commands

```powershell
WAR.exe --version
WAR.exe --status
WAR.exe --compat "C:\path\to\app.apk"
WAR.exe --profile ultra_lightweight   # ultra_lightweight | balanced | compatibility
WAR.exe --perf
WAR.exe --diagnostics
WAR.exe --inspect "C:\path\to\game.xapk"
WAR.exe --aurora                      # or launch store.exe
WAR.exe --sync-apps
WAR.exe --registry
WAR.exe --stop-runtime
WAR.exe --repair                      # or import scripts\register_war_associations.reg
WAR.exe --unregister
```

## Documentation

- [WAR Native Runtime (WNR — Experimental)](docs/WNR_NATIVE_RUNTIME.md)
- [WAR-ACL (Android OS Compatibility Layer)](docs/WAR_ACL.md)
- [Compatibility Guide](docs/COMPATIBILITY.md)
- [Architecture](docs/ARCHITECTURE.md)
- [Installation](docs/INSTALLATION.md)
- [Runtime & Tinydroid Audit](docs/RUNTIME.md)
- [Aurora Store Integration](docs/AURORA_STORE.md)
- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Security Policy](SECURITY.md)
- [Contributing](CONTRIBUTING.md)
- [Changelog](CHANGELOG.md)
- [Third-Party Notices](THIRD_PARTY_NOTICES.md)

## License

Original WAR code is licensed under the [MIT License](LICENSE).
Tinydroid (PolyForm Noncommercial License 1.0.0), Aurora Store (GPLv3), and
other third-party software remain under their own licenses; see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
