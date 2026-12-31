# Tinydroid Source Inspection Audit

- **Official Repository:** https://github.com/zhinea/tinydroid
- **Inspected Release / Commit State:** `main` branch and release `v0.11.5` (published 2026-12-29)
- **Audit Purpose:** Verify actual capabilities, CLI flags, ADB wire protocol, limitations, and licensing directly from upstream source code before integrating `TinydroidRuntimeAdapter`.

## 1. Windows Support (`host/src/main.rs`, `host/src/win/one.rs`, `host/win/README.txt`)

- **Supported OS:** 64-bit Windows 10 (1803) or newer on bare-metal hardware.
- **No VM / Container / Wine:** `host/src/win/real.rs` explicitly checks Wine (`wine_get_version`), Windows containers (`SYSTEM\CurrentControlSet\Control\ContainerType`), RSMB firmware strings, and CPUID hypervisor leaves (`0x40000000`). Inside a VM, container, or Wine, Tinydroid refuses to start and exits with code `3` (`TAKEN`).
- **Single Instance per Computer:** `host/src/win/one.rs` acquires the `Global\Tinydroid` named mutex plus a byte-range lock on `shell32.dll`. Starting a second instance brings the existing window forward (or hands files over via `WM_COPYDATA`) and exits with code `3`.
- **Layout:** Release ZIP contains `tinydroid-v<version>.exe`, `image/` (AOSP 11 system image), and creates `storage/` next to the executable (falling back to `%LOCALAPPDATA%\Tinydroid` if the folder is not writable). Logs are written to `storage\tinydroid.log`.
- **Single Display / One App at a Time:** Tinydroid renders into one host window and hosts one foreground Android app at a time. Per-app independent native Windows windows are **not** supported.

## 2. Actual CLI Flags (`host/src/main.rs` lines 192–349)

| Flag | Verified Behavior |
|---|---|
| `--adb [PORT]` | Enables loopback ADB server on `PORT` (defaults to `5555`). On Windows windowed mode, ADB port `5555` is enabled automatically unless `--no-adb` is passed (`main.rs:322`). |
| `--no-adb` | Disables the built-in ADB TCP listener. |
| `--app FILE` / positional `FILE.apk` | **Lends** the APK for the current run only (`tinydroid.lent`), NOT permanent installation. Archives (`.xapk`, `.apks`, `.apkm`, `.apk+`, `.zip`) are unpacked and installed persistently. |
| `--no-stats` / `--no-telemetry` | Disables daily telemetry/crash reporting for that run. |
| `--budget MB` | Memory budget threshold (default `50` MB) above which cold pages are packed/released. |
| `--no-pack` | Disables memory compression. |
| `--no-jit` | Interprets ARM64 native code instead of translating to x86-64. |
| `--gl gpu\|cpu\|auto` | Selects OpenGL ES renderer (host GPU requires OpenGL 4.3 or OpenGL ES 3; CPU fallback otherwise). |
| `--game` / `--no-game` | Forces game mode on or off. |
| `--offline` / `--net` | Disables or enables app network access (windowed mode defaults to network enabled unless `--offline`). |
| `--sys DIR` / `--data DIR` | Overrides `image/` and `storage/` paths. |
| `--size WxH`, `--dpi N`, `--fps N`, `--565` | Configures virtual display dimensions, DPI, frame rate, or 16-bit color mode. |
| `--safe-writes` | Flushes app caches/writes synchronously to disk. |
| `--log 2..7` | Controls log verbosity. |

> **Important:** Permanent single-APK installation uses ADB (`cmd package install -r -S <size>` / `adb install -r`), NOT positional `tinydroid.exe app.apk`.

## 3. ADB Connectivity & Wire Protocol (`host/src/adb.rs`, `core/src/adb/mod.rs`, `core/src/adb/droid.rs`)

- **Listener:** Binds strictly to `127.0.0.1:<port>` (loopback only). No RSA `AUTH` challenge is requested.
- **Framing:** Standard 24-byte little-endian header `[cmd, arg0, arg1, data_len, crc32, ~cmd]`.
  - Protocol version: `0x01000001` (checksum `0` allowed for post-`CNXN` frames).
  - Max incoming packet payload (`MAX`): `65536` bytes (64 KiB).
- **Advertised Features:** `shell_v2,cmd,stat_v2,ls_v2,fixed_push_mkdir,fixed_push_symlink_timestamp,abb_exec`.
- **`abb_exec:` Service (`core/src/adb/mod.rs:403`):** Passes `\0`-separated arguments directly to `cmds::run` with `"cmd"` prepended, bypassing the guest shell completely (no quoting bugs or shell injection).
- **Single APK Install (`core/src/adb/droid.rs:546-587`):**
  - `abb_exec:package\0install\0-r\0-S\0<size>` reads raw APK bytes from stdin up to `<size>` and invokes `pm install-file`. Returns `Success` or `Failure [...]`.
- **Split APK Install (`core/src/adb/droid.rs:590-614`):**
  - Supports `install-create`, `install-write -S <size> <id> <name>`, `install-commit <id>`, and `install-abandon <id>`.
- **Packages & Launching (`core/src/adb/droid.rs:107-112`):**
  - `abb_exec:package\0list\0packages\0-f`
  - `abb_exec:package\0path\0<pkg>`
  - `abb_exec:package\0resolve-activity\0--brief\0<pkg>`
  - `abb_exec:package\0uninstall\0<pkg>`
  - `abb_exec:activity\0start\0-n\0<pkg>/<activity>`
- **JDWP Debugging:** Not supported (`Tinydroid has no debugger (JDWP)`).
- **Automation Restriction:** `input`, `monkey`, `uiautomator`, and `run-as` are allowed only for `android:debuggable="true"` apps.

## 4. Graphics Support

- Custom CPU-based 2D and OpenGL ES 1.1–3.0 software renderer avoids heavyweight driver memory overhead for normal apps.
- In game mode, OpenGL ES can offload to the host GPU if the driver supports OpenGL 4.3 or OpenGL ES 3.
- If a GPU driver crashes Tinydroid, subsequent runs fall back to the CPU renderer automatically.
- Heavy 3D games may stutter on integrated graphics or CPU rendering. ASTC textures require GPU support.
- WebView relies on an external Chrome/Chromium binary on the host (~240 MB extra RAM while open).

## 5. ARM64 & Architecture Compatibility

- Targets **Android 11 (API 30)**.
- Includes an ARM64 (`arm64-v8a`) interpreter and dynamic x86-64 JIT translator (`core/src/a64/`).
- Apps with **no native libraries** (pure DEX/Java/Kotlin) work across architectures.
- Apps containing native libraries (`lib/*.so`) **must provide `arm64-v8a`**. 32-bit-only (`armeabi-v7a`, `x86`) and `x86_64`-only native libraries are **unsupported**.

## 6. Unsupported / Unavailable Features

- No Google Play Services, Google Play Store, SafetyNet, or Play Integrity. Apps protected by `libpairipcore.so` do not start.
- No root access.
- No camera, microphone, GPS/location, sensors, Bluetooth, NFC, USB, or telephony.
- No independent native Windows window per Android app (single Android display).
- No simultaneous multi-app background execution.
- No `.xapk` / `.apks` extraction built into WAR Core directly (Tinydroid's own window handles `.xapk`/`.apks` drag-and-drop; WAR explicitly supports standard `.apk` and split APK sets passed directly to `InstallSplitAPK`).

## 7. Licensing (`LICENSE` & `README.md`)

- **License (v0.11.4+):** **PolyForm Noncommercial License 1.0.0** (`https://polyformproject.org/licenses/noncommercial/1.0.0`).
- **Required Notice:**
  - `Copyright The Tinydroid Authors (https://github.com/zhinea/tinydroid)`
  - `Tinydroid is free for noncommercial use. Business use needs a paid license: fadla@biome.id`
- **Redistribution Constraint:** Incorporating Tinydroid as part of another product or using it inside a company requires a paid commercial license from the author (`fadla@biome.id`). Therefore, **WAR does NOT bundle or silently download Tinydroid**.
- **Patents:** Contains H.264, H.265, and AAC decoders; distributors must independently evaluate patent licensing.
