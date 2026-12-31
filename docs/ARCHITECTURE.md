# WAR 1.1 Architecture

WAR uses a lean, hybrid modular architecture with **no permanent background
daemon**, **no dashboard**, and **no Electron requirement**.

```
Windows Explorer (double-click .apk / .xapk / .apks / .apkm)
        │
        ▼
WAR.exe (C# / .NET 8 — WAR.Core v1.1.0)
  ├── AndroidCompatLayer     ──► WAR-ACL (System Info, API, Hardware, GL Policy,
  │                              Device Config, Anti-Cheat Safety Boundary)
  ├── CompatibilityEngine    ──► API/build.prop, ARM64 ELF64 DT_NEEDED,
  │                              syscall log audit, GMS/Play Integrity,
  │                              transparent anti-cheat warnings
  ├── PerformanceEngine      ──► Ultra Lightweight / Balanced / Compatibility
  │                              profiles, CPU/RAM snapshot, temp cleanup
  ├── DiagnosticsEngine      ──► Secret-redacted JSON + TXT reports in logs\
  ├── AuroraManager          ──► Official Aurora Store download + v2/v3 pin check
  ├── AppRegistry            ──► SQLite (winsqlite3) + scoped store sync watcher
  ├── P/Invoke ──► WAR.Native.C.dll (C11)
  │                 • RAM / CPU / arch / OS / disk / process-memory queries
  │                 • Container / Wine / VM pre-check
  │                 • Path validation, mutex probes, owner-ACL temp dirs
  ├── P/Invoke ──► WAR.Native.dll (C++20)
  │                 • ZIP/APK preflight + BCrypt SHA-256 (buffered + cancellable)
  │                 • GraphicsProbe (OpenGL / WGL_ARB_create_context / Vulkan)
  │                 • APK v2/v3 signature verifier, WinHTTP Aurora backend
  │                 • winsqlite3 registry wrapper
  │                 • Safe CreateProcessW & loopback WinSock2 ADB client
  ├── Adapter  ──► TinydroidRuntimeAdapter : IAndroidRuntime
  │                 • Uses embedded .\Android.engine\ or external Tinydroid
  │                 • Enforces ARM64 / API 30 / single-instance rules
  ├── Helpers  ──► war-window.exe (C11 title/icon brander, --hide/--stop/--close)
  │                 store.exe (C11 launcher for WAR.exe --aurora)
  │                 WAR-Uninstaller.exe (standalone WinForms uninstaller)
  └── Named Pipe (user-SID ACL, JSON) ◄──► WAR installer (Python + PySide6)
                                             • Progress bar (real % or indeterminate)
                                             • Compact compatibility status / warning
                                             • Stopped bar on failure/cancel
                                             • Closes immediately after completion
```

## Process Lifecycle

1. **Idle:** `0` WAR processes running, `0` MB RAM consumed by WAR.
2. **APK/Bundle Double-Click:** Explorer invokes `"WAR.exe" "C:\path\app.apk"`.
3. **Queue Lock:** `%LOCALAPPDATA%\WAR\install.lock` coordinates rapid clicks.
4. **Progress Window:** `WAR.exe` creates `\\.\pipe\WAR.IPC.<pid>.<guid>` and
   launches `WARInstaller.exe` (or `WAR.Installer/main.py` via `pythonw.exe`).
5. **Preflight & Compatibility:** `APKBridge` validates ZIP integrity & SHA-256
   with live progress and instant cancel; `SplitBundleHandler` handles `.xapk`,
   `.apks`, `.apkm`, and sibling split APKs; `AxmlParser` extracts manifest,
   `<uses-feature>`, `<uses-library>`, and `<meta-data>` keys;
   `CompatibilityEngine` runs host, GPU (`GraphicsProbe`), API, ELF64, GMS, and
   transparent anti-cheat checks.
6. **Runtime Reuse or Start:** `TinydroidRuntimeAdapter` applies the active
   Performance Engine profile budget/flags and launches (or reuses) Tinydroid.
7. **Install, Register & Launch:** `AdbClient.cpp` streams single APKs or atomic
   split-APK sessions over `127.0.0.1:5555` with real byte progress;
   `AppIntegrationManager` extracts `.ico` icons and creates Desktop + Start
   Menu shortcuts; `AppRegistry` updates `apps\registry.db`; `war-window.exe`
   applies the app title/icon with timeout-safe Win32 messages.
8. **Store Session Sync:** When opened via `store.exe` or `WAR.exe --aurora`,
   a scoped `FileSystemWatcher` watches `data\system\apps` for both single-APK
   (`data-app-<pkg>.apk.txt`) and split-APK (`data-app-<pkg>.txt`) installs,
   creates Desktop + Start Menu shortcuts with converted `.ico` icons, and exits
   as soon as Tinydroid closes.
9. **Cleanup:** `WAR installer` closes automatically on success or stops its
   progress bar and stays open on failure/cancel. `WAR.exe --stop-runtime` stops
   `war-window.exe`, requests graceful Tinydroid shutdown, and removes stale
   temp folders.

## IPC Protocol

Newline-delimited UTF-8 JSON over `\\.\pipe\WAR.IPC.*`:

Core → Installer:
```json
{
  "operation": "install",
  "file": "app.apk",
  "status": "installing",
  "progress": 60,
  "message": "Installing package...",
  "compat_status": "Partially compatible",
  "warning": "Optional compatibility notice",
  "can_cancel": true
}
```
When percentage progress is unavailable, `"progress"` is `null`.
