# Runtime Integration & Limitations (WAR 1.1.0)

WAR defines a runtime-agnostic interface (`runtime/adapters/IAndroidRuntime.cs`)
and ships `TinydroidRuntimeAdapter` as its primary adapter.

For the full source-verified audit of `zhinea/tinydroid` (v0.11.5), see
[TINYDROID_AUDIT.md](../runtime/documentation/TINYDROID_AUDIT.md). For app
compatibility checks and profiles, see [COMPATIBILITY.md](COMPATIBILITY.md).

## Key Facts

- **Android Version:** Android 11 (API 30), `sdk_slim_arm64-userdebug` / `test-keys`.
- **CPU Architecture:** `arm64-v8a` for native `.so` libraries (pure DEX/Java/Kotlin
  apps without `lib/*.so` also work). Non-ARM64-only apps are rejected cleanly.
- **Split APKs & Bundles:** `.xapk`, `.apks`, `.apkm`, and sibling split APKs
  (`split_config.arm64_v8a.apk`) are extracted, filtered for `arm64-v8a`,
  installed atomically via ADB sessions, and have OBB files copied into
  `storage\emulated\0\Android\obb\<pkg>\`.
- **Graphics:** OpenGL ES 3 GPU offload requires host OpenGL 4.3+ with
  `WGL_ARB_create_context` (checked automatically by `GraphicsProbe`). Older GPUs
  fall back to CPU software rendering (`--gl cpu`).
- **Single Window Model:** Tinydroid exposes one Android display window at a time;
  `war-window.exe` brands the title and icon safely using `SendMessageTimeoutW`
  and cleans up on `--stop-runtime`.
- **Unsupported Features (not faked):** Google Play Services / Play Store, Play
  Integrity (`libpairipcore.so`), AOSP `PackageInstaller.apk`, camera, microphone,
  Bluetooth, NFC, GPS/sensors, root, and JDWP debugging.
- **Anti-Cheat:** WAR never disguises Tinydroid or spoofs hardware fingerprints.
  Strict anti-cheat games may reject or suspend accounts on Tinydroid.

## Key Mapping & Hardware Controls

```powershell
# Key mapping (or press Ctrl+Shift+F9 in-game)
WAR.exe --keymap com.mojang.minecraftpe --preset minecraft
WAR.exe --keymap com.mojang.minecraftpe --show

# Performance profile (ultra_lightweight | balanced | compatibility)
WAR.exe --profile ultra_lightweight
WAR.exe --perf

# Fine-grained hardware flags
WAR.exe --hardware --gl auto --game on --no-pack on --share "$env:USERPROFILE\Documents"
```

## Configuration (`%LOCALAPPDATA%\WAR\config.json`)

```json
{
  "RuntimeId": "tinydroid",
  "TinydroidPath": null,
  "TinydroidDataPath": null,
  "AdbPort": 5555,
  "MemoryBudgetMb": 0,
  "PerformanceProfile": "balanced",
  "GlMode": "auto",
  "GameMode": "auto",
  "DisableTelemetry": true,
  "EnableNetwork": true,
  "AutoLaunchAfterInstall": true,
  "InstallTimeoutSeconds": 180,
  "RuntimeStartTimeoutSeconds": 45
}
```
