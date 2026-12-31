# Changelog

All notable changes to Win-Android Runtime (WAR) are documented in this file.

## [1.0.0] - 2026-12-30

### Added
- **C11 Native Helpers (`src/WAR.Native.C/`):** Host RAM/CPU/OS/disk queries,
  container/Wine/guest-VM detection, canonical path validation, named-mutex
  probes, monotonic tick, and owner-ACL temporary directory creation.
- **C++20 Native Runtime Bridge (`src/WAR.Native/`):** Safe `CreateProcessW`
  spawning, process discovery/activation/shutdown, ZIP/APK preflight verification
  with BCrypt SHA-256 hashing, and a direct loopback-only WinSock2 ADB client
  supporting `abb_exec:`, streaming APK installation with real byte progress,
  split APK sessions (`install-create`/`write`/`commit`/`abandon`), and
  cancellation.
- **C# / .NET 8 WAR Core (`src/WAR.Core/`):**
  - Bounds-checked `AxmlParser` and `APKHandler` for static APK inspection.
  - Per-user HKCU `.apk` file association manager with consent flag, repair, and
    clean uninstallation.
  - User-SID-restricted Named Pipe `IPCServer` with newline-delimited JSON.
  - `InstallManager` queue orchestration, low-memory warnings, truthful progress
    reporting, safe cancellation, and auto-launch.
  - `Program.cs` CLI (`<apk>`, `--register`, `--repair`, `--unregister`,
    `--status`, `--inspect`, `--list-apps`, `--uninstall-app`, `--stop-runtime`).
- **Tinydroid Runtime Adapter (`runtime/adapters/`):**
  - `IAndroidRuntime` interface and `TinydroidRuntimeAdapter` verified against
    `zhinea/tinydroid` v0.11.5 source code.
  - Full source inspection audit in `runtime/documentation/TINYDROID_AUDIT.md`.
- **Python + PySide6 Progress Window (`src/WAR.Installer/`):**
  - Minimal `WAR Installer` window with zero animations, zero dashboard,
    indeterminate fallback when progress is `null`, determinate `0..100%` only
    for real transfer bytes, safe Cancel button, and auto-close on success.
- **Packaging, Scripts & Docs:**
  - `scripts/build.ps1`, `scripts/install_runtime.ps1` (opt-in with SHA-256
    checksum and PolyForm license notice), `scripts/register_apk.ps1`,
    `scripts/unregister_apk.ps1`.
  - `installer/WAR-Setup.iss` (Inno Setup 6 script; does not bundle Tinydroid).
  - Full MIT license, `THIRD_PARTY_NOTICES.md`, `ARCHITECTURE.md`,
    `INSTALLATION.md`, `RUNTIME.md`, and `TROUBLESHOOTING.md`.
