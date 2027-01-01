# Changelog

All notable changes to Win-Android Runtime (WAR) are documented in this file.

## [1.0.6] - 2027-01-01 — WAR 1.0.6 — Keymapping Fixes & APK Icon

Developer: **Paras Tech Industries**

### Fixed & Improved
- **Keymapping fixes (`KeymapManager.cs`, `AiKeymapManager.cs`, `war_window.c`, `Program.cs`):**
  - `KeymapManager.AppendBinding` now validates bindings and replaces any existing entry sharing a trigger key (previously duplicate keys were appended and shadowed forever because TinyDroid's `core/src/keymap.rs` stops at the first matching entry).
  - Both `KeymapManager` and `AiKeymapManager` now write clean Unix LF (`\n`, UTF-8 without BOM) with atomic `.tmp` + `.bak` backup, matching TinyDroid's `Keymap.java`.
  - `KeymapManager.TryParseKeyCode` now parses numeric Android keycodes first (so `"3"`/`"4"` stay reserved Home/Back instead of matching digit keys; added `DIGIT0..DIGIT9`, `NUM0..NUM9`, arrow aliases, and `PAD_*` gamepad codes), and added `TryParseTargetKeyCode` rejecting gamepad target codes `800..820` on `--key <FROM> <TO>`.
  - `AiKeymapManager.ResolveTargetPackageName` now ranks packages by the newest timestamp across both `data-app-*.ram` (updated on launch/exit) and `data-app-*.txt` (written on install), so pressing `F1` targets the most recently active app instead of only the most recently installed app.
  - Added `--hotkey-only` mode in `war-window.exe` and started it inside `WAR.exe --android` so `F1` AI keymapping works even when apps are launched from the Android home screen (without overriding the home window title/icon).
  - Added a 20s timeout cap on text-only AI fallback requests and clearer guidance when a slow/text-only model (e.g. `Cognixx-pro`) rejects `image_url` or times out.
  - Updated `tests/test_compatibility/AiKeymapTests.cs` to cover all of the above.
- **Icons & file associations:**
  - Updated `WAR.exe`'s embedded application icon to `icon/APK.ico`.
  - Updated Windows file associations (`FileAssociationManager.cs`, `scripts/register_war_associations.reg`, and `scripts/build.ps1`) so `.apk`, `.xapk`, `.apks`, and `.apkm` files display `icon\APK.ico`.

## [1.0.5] - 2027-01-01 — WAR 1.0.5 — Modern Installer & Custom Icons

Developer: **Paras Tech Industries**

### Added & Improved
- **Modern `WAR installer` progress window (real APK name & icon):**
  - Redesigned `src/WAR.Installer/progress_window.py` into a compact Windows 11-style rounded card layout (`#FFFFFF` card on `#F3F5F9`, `Segoe UI` typography, `56×56` rounded icon tile, slim pill progress bar with right-aligned `%`, color-coded compatibility/warning pill, and polished `Cancel`/`Close` button). Title remains `WAR installer`.
  - Added `AppIntegrationManager.ExtractPreviewIcon(...)` (validates PNG/JPEG/WebP/ICO magic bytes up to 4 MB), `IpcStatusMessage.IconPath`, and `compat_status`/`icon_path` passthrough in `ipc_client.py`.
  - `InstallManager.cs` now extracts and sends the APK's real app name and real icon immediately after package load so both the installer tile and window/taskbar icon show the actual app (falling back to a clean monogram for XML-only adaptive icons instead of WAR's icon).
  - Requests the `256×256` frame first when loading multi-size `.ico` files so downscaled icons render sharply.
- **Renamed EXEs & updated custom icons:**
  - `WAR.exe` → `icon\WAR.ico`
  - `WAR-Updater.exe` (renamed from `WAR updater.exe`) → `icon\WAR-Updater.ico`
  - `WAR-Uninstaller.exe` → `icon\WAR-Uninstaller.ico` (both embedded EXE icon and runtime window icon)
  - `WAR-FPS-Booster.exe` (renamed from `WAR FPS Booster.exe`) → `icon\WAR-FPS-Booster.ico`
  - Updated `installer/WAR-Setup.iss`, `scripts/build.ps1`, `Program.cs` (`--info` / `--test`), `war_updater.c`, and `war_fps_booster.c` references accordingly, and updated `icon/installer-app.ico`.
  - Updated `tests/test_ipc/IpcTests.cs` to verify `compat_status`, `app_name`, and `icon_path` over the real C# ↔ Python named pipe.

## [1.0.4] - 2027-01-01 — WAR 1.0.4 — FPS Booster & F1 AI Keymapping

Developer: **Paras Tech Industries**

### Added & Improved
- **Standalone `WAR FPS Booster.exe` & `--fps-boost` CLI:**
  - Lightweight native C11 Win32 launcher (zero background residency) that displays real `tinydroid.log` frame-timing bottlenecks, GPU/GLES3 offload status, free RAM, active Windows power plan, and top RAM-consuming processes, then offers one-click legitimate optimization.
  - New `WAR.Core.FpsBooster` engine configures real OpenGL 4.3+ GPU vs. CPU fallback, `--game`, `--no-pack`, `--fps 60`, unlimited memory budget, optional `--565`, resolution presets (`default`, `balanced` `360x640@160` = `-30.6%` pixels, `ultra` `288x512@128` = `-55.6%` pixels), opt-in Windows High Performance power plan switching (`powercfg`), stale temp cleanup, and live priority updates.
  - Added `WarConfig.ProcessPriority` (`normal | above_normal | high`, never `RealTime`), preserved in `WAR-ACL` launch config and applied on `StartRuntime()` only.
  - Added `WAR FPS Booster.exe` to `--info`, `--test`, `scripts/build.ps1`, and Start Menu (`WAR Apps\WAR FPS Booster`).
  - Added `tests/test_compatibility/FpsBoosterTests.cs`.
- **F1 AI Keymapping (`--ai-keymap` & `--ai-keymap-config`):**
  - Pressing `F1` while the Tinydroid window is focused captures a screenshot and asks the user-configured OpenAI-compatible endpoint to generate validated TinyDroid keybindings (with `.bak` backup and atomic write).
  - API keys are encrypted per-user with Windows DPAPI (`CryptProtectData`); never stored in plaintext or logged.
  - Includes pure-C# BGRA-to-PNG encoding, strict numeric-first Android keycode validation (rejecting Home/Back/F1, duplicates, out-of-range coordinates, and invalid commands), and honest text-only fallback detection when an endpoint rejects `image_url`.
  - Added `tests/test_compatibility/AiKeymapTests.cs`.

### Known Limitations
- **Video playback inside TinyDroid v0.11.5:** Built-in codecs support only H.264/H.265 video (no VP9, AV1, VP8, xHE-AAC, MKV/WebM in `MediaPlayer`, hardware decode, or Widevine DRM). Prime Video, YouTube, and many browser streams require desktop Windows browsers or FFmpeg-based Android players (VLC/mpv-android) for local non-DRM files.
- **Older GPUs (e.g., Intel HD Graphics 2000 / OpenGL 3.1):** TinyDroid requires OpenGL 4.3+ / `WGL_ARB_create_context` for hardware GLES 3 offload; otherwise CPU software rendering limits 3D game FPS.

## [1.0.3] - 2027-01-01 — WAR 1.0.3 — Split Bundles & Store/microG Clarity

Developer: **Paras Tech Industries**

### Added & Improved
- **Standalone `WAR updater.exe`:** Lightweight native C11 Win32 launcher (no background residency, no extra runtime) that checks the GitHub Pages update endpoint via `WAR.exe --update --check`, displays available updates in a native Windows dialog, and runs `WAR.exe --update --apply` (generating and launching `%USERPROFILE%\.war.update\update.bat` while preserving installed Android apps) before exiting cleanly so no files are locked. Added to `dist\WAR\` and the Start Menu (`WAR Apps\WAR Updater`).
- **Upgraded Split APK / XAPK / APKS Installer:**
  - Detects standalone APKs vs. split-base APKs vs. orphan split parts (`base.apk` redirect / clear missing-`base.apk` error).
  - Classifies `base`, `architecture`, `language`, `density`, and `feature/asset` splits for both APKPure `.xapk` (including `manifest.json` cross-check) and bundletool `.apks` layouts.
  - Emits real extraction byte progress (`Extracting split bundle (XX%)`) inside `WAR installer` (heading updated to `Checking package`, window title remains `WAR installer`) and guarantees temp-directory cleanup on success, error, or cancellation.
  - Strictly blocks incomplete split bundles (`MISSING_NATIVE_SPLIT` / `INCOMPLETE_SPLIT_BUNDLE`) listing every missing split type or file before starting the runtime.
  - Extends ARM64 ELF dependency inspection across all selected split APKs and maps `INSTALL_FAILED_MISSING_SPLIT`.
  - Enriches `WAR.exe --inspect` output with `is_standalone`, `is_split_base`, `is_incomplete`, `split_summary`, `split_parts`, and `missing_required_splits`.
- **Multi-extension Windows file associations:** `WAR.exe --register`, `--repair`, and `--unregister` (plus `register_apk.ps1` / `unregister_apk.ps1` and setup task descriptions) now handle `.apk`, `.xapk`, `.apks`, and `.apkm`.
- **Hidden background compatibility packages & Aurora Store clarity (Option A):**
  - Keeps **Aurora Store** (`store.exe` / `com.aurora.store`) as WAR's sole built-in visible app store.
  - Excludes `com.android.vending` (FakeStore), `com.google.android.gms`, `com.google.android.gsf`, and `org.microg.gms` from Desktop/Start Menu shortcuts, `AppRegistry` sync, and `--launch` while keeping `WAR-Uninstaller.exe` able to remove manually installed copies.
  - Documents honestly in `CompatibilityEngine`, `DiagnosticsEngine`, and `AuroraManager` why TinyDroid v0.11.5 cannot run microG (`FAKE_PACKAGE_SIGNATURE`, persistent cross-app Binder IPC, and `/system/priv-app`).

## [1.0.2] - 2026-12-31 — WAR 1.0.2 — Compatibility, WAR-ACL, WNR & Auto-Updater

Developer: **Paras Tech Industries**

Published release combining all upgrades below plus new CLI commands and
GitHub Pages auto-updater:

### Added
- **`--info` (and `--info --json`):** Displays WAR version, paths, active runtime,
  registered apps count, performance profile, host RAM/CPU, graphics probe, and
  companion tool status.
- **`--v` / `--version` (and `-v`):** Prints concise version string.
- **`--android`:** Starts/reuses the Android runtime directly, connects loopback
  ADB, stops stale app branders, and brings the Android home window to front.
- **`--test`:** Runs an on-demand non-destructive self-test verifying
  `Android.engine`, companion EXEs, `WAR.Native.C.dll`, `GraphicsProbe`,
  `WAR-ACL`, `WNR`, SQLite `registry.db`, storage write access, optional ADB
  loopback, and update endpoint configuration.
- **`--update` + GitHub Pages endpoint (`index.html`):**
  - Hosts a human-readable update page with an embedded JSON manifest
    (`<script type="application/json" id="war-updates">`).
  - `WAR.exe --update` compares current version against the endpoint, lists
    newer releases, and writes `%USERPROFILE%\.war.update\update.bat` to
    download the verified `.zip` (SHA-256 checked via PowerShell), extract to
    staging, wait for `WAR.exe` to exit, and apply via `robocopy /E /XD storage`
    so **installed Android apps and user data are never removed**.
  - Supports `--check`, `--apply`, `--dry-run`, `--to <version>`, and `--url <https>`.
- Automated tests: `tests/test_updater/UpdateManagerTests.cs`.

*(Includes all features developed in the 1.1.0/1.2.0 entries below: WAR Compatibility
Engine, Performance Engine, Diagnostics, WAR-ACL, GraphicsProbe, experimental
WNR probes/ISO verifier, Aurora Store split-APK Desktop shortcuts, and
`store.exe` build fix.)*

## [1.2.0] - 2026-12-31 — WAR 1.2 — Native Android Runtime Experiment

Developer: **Paras Tech Industries**

### Added
- **WAR Native Runtime (`WNR`, Experimental — separate from WAR Windows Runtime):**
  - Native C++20 module `src/WAR.Native/WnrProbe.{h,cpp}` linked into
    `WAR.Native.dll` (`-liphlpapi -lwinmm`): real CPU brand/vendor/`x86_64-v2`
    probe, `GetFirmwareType` (`UEFI`/`BIOS`), read-only Secure Boot state check,
    `EnumDisplayDevicesW` GPU adapter list, fixed + removable USB volume scan,
    network adapters (`GetAdaptersAddresses`), audio output devices
    (`waveOutGetDevCapsW`), and ISO 9660 (`CD001`) + El Torito + streaming
    cancellable BCrypt SHA-256 ISO verification (`war_wnr_verify_iso`).
  - Managed coordinator `src/WAR.Core/NativeRuntimeManager.cs` with OS
    comparison matrix (**Bliss OS** dual GPLv3/commercial recommended primary
    target for SSE4.2+ personal testing; **Android-x86 9.0-r2** legacy fallback;
    **Brunch**, **PrimeOS**, **Phoenix OS**, **FydeOS** evaluated honestly),
    hardware compatibility guidance (Intel Crocus/Iris, AMD radeonsi, NVIDIA
    nouveau caveat, 4 GB RAM preferred), and JSON/TXT diagnostic reports.
  - Safe read-only USB inspection/guide script `scripts/prepare_wnr_usb.ps1`
    (defaults to `-DryRun`, never modifies disks or partitions).
  - CLI commands: `--runtimes`, `--wnr-status`, `--wnr-hw`, `--wnr-catalog`,
    `--wnr-verify-iso <file.iso> [--sha256 <hex>]`, and
    `--wnr-diagnostics [<file.iso>]`.
  - Automated tests in `tests/test_wnr/WnrTests.cs` (live hardware probe,
    synthetic ISO9660+El Torito+SHA-256 verifier, OS catalog, honest flags,
    diagnostic report).
  - Documentation: `docs/WNR_NATIVE_RUNTIME.md`, updated `README.md`,
    `CHANGELOG.md`, `SECURITY.md`, and `WAR-Setup.iss` (`WAR 1.2.0 installer.exe`).

### Preserved
- Full **WAR Windows Runtime** (`WAR.exe`, `WAR-ACL`, `CompatibilityEngine`,
  `PerformanceEngine`, `DiagnosticsEngine`, `store.exe` / Aurora Store,
  `WAR-Uninstaller.exe`, `WAR installer`, split bundles, shortcuts).

### Known Limitations (Honest Disclosure)
- Physical bare-metal boot tests (cold boot, restart/shutdown, native APK
  install/launch, native GPU/audio/network, HDD memory stability) are **NOT
  TESTED** from inside Windows and require manual Live USB testing.
- No third-party OS ISOs are bundled; mainstream Bliss OS public ISOs are
  currently paused (older SourceForge 14/15/16 are unmaintained archives), and
  Android-x86 upstream is dormant.
- Native Android-x86 execution does not guarantee Google Play Integrity or
  anti-cheat game access, and WAR never spoofs hardware or bypasses security.

## [1.1.0] - 2026-12-31 — WAR 1.1 — Compatibility & Stability Update

### Added
- **WAR Android OS Compatibility Layer (`WAR-ACL`):**
  - Native C++20 module `src/WAR.Native/AclLayer.{h,cpp}` (`war_acl_probe_system`,
    `war_acl_resolve_graphics_policy`): real CPUID SIMD features, display
    resolution/DPI/refresh rate, `GetRawInputDeviceList` counts, host locale &
    timezone, read-only `build.prop` parsing, and graphics fallback policy.
  - Managed coordinator `src/WAR.Core/AndroidCompatLayer.cs` with `--acl`,
    `--acl-config` (global & per-app display/DPI/GL/FPS preferences in
    `%LOCALAPPDATA%\WAR\acl_device.json`, strictly separate from hardware
    identity), live read-only ADB `getprop` inspection, explicit anti-cheat
    safety boundary invariants, and diagnostic report integration.
  - Added heavy-game/3D-engine low-RAM warning heuristic in
    `CompatibilityEngine`.
  - Added `tests/test_compatibility/AclTests.cs` and `docs/WAR_ACL.md`.
- **WAR Compatibility Engine (`src/WAR.Core/CompatibilityEngine.cs`):**
  - **Android API inspection:** Reads `image\system\build.prop`, enumerates
    `system\lib64\*.so`, and checks `PackageInstaller.apk` presence honestly.
  - **ARM64 ELF64 inspection:** Parses `lib/arm64-v8a/*.so` ELF64 headers and
    `DT_NEEDED` dynamic dependencies inside APKs to flag non-AArch64 binaries or
    missing `.so` references before launch.
  - **System call & translation log audit:** Scans `tinydroid.log` for
    unimplemented syscalls (mapped against verified Linux `asm-generic/unistd.h`
    names such as `271 = process_vm_writev`, `278 = getrandom`), ARM64 signal
    events, `UnsatisfiedLinkError` / `dlopen failed`, software GL fallbacks,
    `PackageParser` warnings, and crash markers (`exit_group`, `SIGSEGV`, etc.).
  - **Graphics Probe (`src/WAR.Native/GraphicsProbe.{h,cpp}`):** One-shot Win32
    OpenGL / `WGL_ARB_create_context` / dynamic Vulkan ICD probe with CPU
    rendering fallback recommendations.
  - **Google Services detection:** Detects GMS / Play Store / GSF in the runtime
    and GMS / Firebase / Play Integrity (`libpairipcore.so`) references in APKs
    without spoofing Play Integrity or Google identity.
  - **Application compatibility classification:** Outputs `Compatible`,
    `Partially compatible`, `Unsupported`, or `Compatibility unknown` (`--compat`).
  - **Transparent anti-cheat warning system:** Warns users before install and
    before launch when known anti-cheat or integrity libraries/packages are
    detected. WAR never disguises itself or bypasses anti-cheat checks.
- **Performance Engine (`src/WAR.Core/PerformanceEngine.cs`):**
  - Native C11 CPU architecture (`war_c_get_cpu_arch`), `GetSystemTimes` CPU
    delta (`war_c_sample_cpu_times`), and `K32GetProcessMemoryInfo` runtime RAM
    monitoring (`war_c_get_process_memory_bytes`).
  - Three configurable profiles (`--profile`): **Ultra Lightweight**,
    **Balanced**, and **Compatibility**, plus on-demand `--perf` snapshots and
    stale temp folder cleanup on `--stop-runtime`.
- **WAR Diagnostics (`src/WAR.Core/DiagnosticsEngine.cs`):**
  - `--diagnostics [<apk|bundle>]` writes secret-redacted JSON + TXT diagnostic
    reports to `%LOCALAPPDATA%\WAR\logs\`.
- **New Automated Test Suite:** `tests/test_compatibility/CompatibilityEngineTests.cs`
  covering GraphicsProbe, native perf helpers, `build.prop`, `tinydroid.log`,
  ELF64 `DT_NEEDED`, GMS/Play Integrity, anti-cheat transparency, all 4
  compatibility statuses, performance profiles, and diagnostic secret redaction.
- **Documentation:** Added `docs/COMPATIBILITY.md` and updated `README.md`,
  `ARCHITECTURE.md`, `INSTALLATION.md`, `RUNTIME.md`, and `TROUBLESHOOTING.md`.

### Changed
- `AxmlParser` now also parses `<uses-feature>` (`name`, `glEsVersion`,
  `required`), `<uses-library>`, and `<meta-data>` keys.
- `WAR installer` (`src/WAR.Installer/progress_window.py`) now uses exact title
  `WAR installer`, shows a compact compatibility status line, and stops the
  progress marquee cleanly on `failed` / `cancelled`.
- `war-window.exe` now supports `--stop` and `--close`, uses
  `SendMessageTimeoutW` (prevents hanging if Android stalls), tracks the owning
  PID, re-applies icons if reset, and falls back to `WAR.exe`'s icon if an
  app `.ico` fails to load.
- Updated `src/WAR.Native/CMakeLists.txt` and `src/WAR.Native.C/CMakeLists.txt`
  to include `GraphicsProbe`, `war-window`, and `store`.
- Version bumped to `1.1.0` (`WAR 1.1.0 installer.exe`) and updated
  `installer/WAR-Setup.iss` `AppURL` to the actual GitHub repository.

### Fixed
- **Aurora Store Desktop & Start Menu shortcuts:** Split-APK installs from
  Aurora Store (`data-app-<pkg>.txt` / `.png` / `data\app\<pkg>\`) are now
  discovered by `AppRegistry` and `WAR-Uninstaller`, receive converted `.ico`
  icons and Desktop + Start Menu shortcuts, preserve Aurora Store's `--aurora`
  flag, and auto-sync during active Aurora Store sessions via a scoped
  `FileSystemWatcher` (`Local\WAR.StoreSyncWatcher`, exits when Tinydroid
  closes).
- Fixed `AppRegistry.cs` referencing `AuroraManager.PackageId` directly, which
  broke standalone `WAR.Uninstaller` compilation (now uses
  `AppRegistry.AuroraStorePackageId`).

### Known Limitations
- Embedded `Android.engine` uses prebuilt Tinydroid v0.11.5 (PolyForm
  Noncommercial License 1.0.0); WAR cannot patch Tinydroid's internal ARM64 JIT,
  kernel syscalls (e.g., `process_vm_writev` / `#271`), or single-window model.
- No Google Play Services, Play Store, or Play Integrity certification.
- Anti-cheat games (e.g., Free Fire MAX) may detect Tinydroid and suspend
  accounts. WAR does not bypass or spoof anti-cheat checks.
- On 1 GB RAM PCs or GPUs lacking OpenGL 4.3 / `WGL_ARB_create_context`, heavy
  3D apps will run slowly under CPU fallback or fail due to memory limits.

## [1.0.0] - 2026-12-30

### Added
- **C11 Native Helpers (`src/WAR.Native.C/`):** Host RAM/CPU/OS/disk queries,
  container/Wine/guest-VM detection, canonical path validation, named-mutex
  probes, monotonic tick, and owner-ACL temporary directory creation, plus
  `war-window.exe` and standalone `store.exe` launcher.
- **C++20 Native Runtime Bridge (`src/WAR.Native/`):** Safe `CreateProcessW`
  spawning, process lifecycle, buffered/cancellable ZIP/APK preflight with
  BCrypt SHA-256, APK Signature Scheme v2/v3 verifier, `winsqlite3` app
  registry, WinHTTP Aurora Store backend, and direct loopback WinSock2 ADB
  client with split-APK session support.
- **C# / .NET 8 WAR Core (`src/WAR.Core/`):** `AxmlParser`, `APKHandler`,
  `SplitBundleHandler` (`.xapk`/`.apks`/`.apkm`), HKCU `.apk` file association,
  Named Pipe `IPCServer`, `InstallManager`, `AuroraManager`, `AppRegistry`,
  Desktop + Start Menu shortcut integration, and `Program.cs` CLI.
- **WAR-Uninstaller (`src/WAR.Uninstaller/`):** Standalone WinForms uninstaller.
- **Python + PySide6 Progress Window (`src/WAR.Installer/`):** Minimal progress
  window only, packaged via PyInstaller.
- **Packaging, Scripts & Docs:** `scripts/build.ps1`, `register_war_associations.reg`,
  `installer/WAR-Setup.iss`, MIT license, and documentation.
