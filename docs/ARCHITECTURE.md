# WAR Architecture

WAR uses a lean, hybrid four-component architecture with **no permanent
background daemon**, **no dashboard**, and **no Electron requirement**.

```
Windows Explorer (double-click app.apk)
        │
        ▼
WAR.exe (C# / .NET 8 — WAR.Core)
  ├── P/Invoke ──► WAR.Native.C.dll (C11)
  │                 • RAM / CPU / OS / disk queries
  │                 • Container / Wine / VM pre-check
  │                 • Path validation & mutex probes
  ├── P/Invoke ──► WAR.Native.dll (C++20)
  │                 • ZIP/APK preflight + BCrypt SHA-256
  │                 • Safe CreateProcessW & process lifecycle
  │                 • Loopback WinSock2 ADB client (abb_exec / streaming upload)
  ├── Adapter  ──► TinydroidRuntimeAdapter : IAndroidRuntime
  │                 • Detects & launches external Tinydroid binary
  │                 • Enforces ARM64 / API 30 / single-instance rules
  └── Named Pipe (user-SID ACL, JSON) ◄──► WAR Installer (Python + PySide6)
                                             • Progress bar (real % or indeterminate)
                                             • Cancel button
                                             • Closes immediately after completion
```

## Process Lifecycle

1. **Idle:** `0` WAR processes running, `0` MB RAM consumed by WAR.
2. **APK Double-Click:** Explorer invokes `"WAR.exe" "C:\full\path\app.apk"`.
3. **Queue Lock:** An async-safe OS file lock (`%LOCALAPPDATA%\WAR\install.lock`,
   opened with `FileShare.None`) ensures rapid double-clicks enqueue onto the
   active coordinator instead of spawning duplicate runtimes.
4. **Progress Window:** `WAR.exe` creates a user-SID-scoped named pipe
   `\\.\pipe\WAR.IPC.<pid>.<guid>` and launches `WAR.Installer/main.py` via
   `pythonw.exe` (or bundled `WARInstaller.exe` if packaged).
5. **Validation:** `WAR.Native.dll` validates ZIP headers/EOCD, rejects path
   traversal and zip bombs, and computes SHA-256. `AxmlParser` extracts package
   name, label, version, SDK levels, ABIs, permissions, and launch activity.
6. **Runtime Reuse or Start:** `TinydroidRuntimeAdapter` checks running process
   paths and `Global\Tinydroid` mutex before launching Tinydroid with verified
   flags (`--adb 5555 --no-stats --budget 50 --gl auto`).
7. **Install & Launch:** `AdbClient.cpp` connects to `127.0.0.1:5555`, streams
   the APK via `abb_exec:package\0install\0-r\0-S\0<size>` in 32 KiB chunks with
   truthful byte-level progress (`progress: 0..99`), switches to `progress: null`
   during package-manager commit, resolves launch activity, and runs
   `abb_exec:activity\0start\0-n\0<pkg>/<activity>`.
8. **Cleanup:** On success, `WAR Installer` closes automatically after ~1.2 s
   and `WAR.exe` exits cleanly. On failure, `WAR Installer` stays open with the
   user-friendly error until dismissed. The Tinydroid window remains open with
   the running Android app.

## IPC Protocol

Newline-delimited UTF-8 JSON over `\\.\pipe\WAR.IPC.*`:

Core → Installer:
```json
{
  "operation": "install",
  "file": "game.apk",
  "status": "installing",
  "progress": 60,
  "message": "Installing package...",
  "can_cancel": true
}
```
When percentage progress is unavailable (validation, runtime startup, package
commit, launching), `"progress"` is explicitly `null` and the UI switches to an
indeterminate progress bar.

Installer → Core:
```json
{
  "operation": "install",
  "action": "cancel"
}
```
