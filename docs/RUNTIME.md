# Runtime Integration & Limitations

WAR defines a runtime-agnostic interface (`runtime/adapters/IAndroidRuntime.cs`)
and ships `TinydroidRuntimeAdapter` as its primary adapter.

For the complete source-verified technical audit of `zhinea/tinydroid`
(v0.11.5), see [TINYDROID_AUDIT.md](../runtime/documentation/TINYDROID_AUDIT.md).

## Key Compatibility Facts

- **Android Version:** Android 11 (API 30). Apps declaring `minSdkVersion > 30`
  are rejected cleanly during validation.
- **CPU Architecture:** Native libraries must include `arm64-v8a`. Pure
  DEX/Java/Kotlin apps with no `lib/*.so` entries also work. Apps shipping only
  `armeabi-v7a`, `x86`, or `x86_64` libraries are rejected with a clear error.
- **Graphics:** Normal apps use Tinydroid's lightweight CPU renderer. Games can
  offload OpenGL ES to the host GPU when OpenGL 4.3 / OpenGL ES 3 is supported.
  Heavy 3D games may stutter on integrated GPUs or CPU rendering.
- **Single Window Limitation:** Tinydroid exposes a single Android display
  window and executes one foreground app at a time. Individual native Windows
  windows per Android app are **not** supported by Tinydroid, so WAR does not
  simulate them.
- **One Instance per Computer:** Tinydroid enforces a computer-wide single
  instance lock (`Global\Tinydroid`). WAR detects and reuses an already-running
  instance instead of starting duplicates.
- **Unsupported Features:** Google Play Services / Play Store, Play Integrity
  (`libpairipcore.so`), camera, microphone, Bluetooth, NFC, sensors, root, and
  JDWP debugging.
- **Telemetry:** WAR passes `--no-stats` to Tinydroid by default (configurable via
  `DisableTelemetry` in `%LOCALAPPDATA%\WAR\config.json`).

## Split APKs & Bundles

- `TinydroidRuntimeAdapter.InstallSplitAPK` supports atomic multi-APK sessions
  via ADB (`install-create`, `install-write`, `install-commit`,
  `install-abandon`).
- `.xapk` and `.apks` archive double-click extraction is **not** implemented in
  WAR Core directly; pass extracted `.apk` files or drop archives directly into
  the Tinydroid window.

## Key Mapping & Hardware Access

### Key Mapping (Native Tinydroid Engine)
- **Live visual editor:** Press **`Ctrl+Shift+F9`** inside any running game to
  open Tinydroid's built-in click-to-map overlay (tap, swipe, stick, key remap).
- **WAR presets & CLI:** Writes validated files directly to
  `<dataDir>\data\system\keys\<package>` (exact format from `core/src/keymap.rs`):
  ```powershell
  WAR.exe --keymap com.mojang.minecraftpe --preset minecraft
  WAR.exe --keymap com.mojang.minecraftpe --show
  WAR.exe --keymap com.mojang.minecraftpe --tap SPACE 0.89 0.78
  WAR.exe --keymap com.mojang.minecraftpe --clear
  ```
- Available presets: `minecraft`, `wasd`, `shooter`.

### Hardware Access Controls (`WAR.exe --hardware`)
Configure real host hardware features supported by Tinydroid and save to
`%LOCALAPPDATA%\WAR\config.json`:
```powershell
WAR.exe --hardware --gl auto --game on --no-pack on --share "$env:USERPROFILE\Documents"
```
- **Supported:** Host CPU (all cores in game mode), OpenGL ES GPU offload
  (requires host OpenGL 4.3 / GLES 3; CPU fallback otherwise), audio output,
  keyboard/mouse/key mapping, network, and shared PC folder (`/sdcard/Computer`).
- **Unsupported by Tinydroid (not faked):** Camera, microphone, Bluetooth, GPS,
  accelerometer/gyroscope, NFC, USB, and telephony.

## Configuration (`%LOCALAPPDATA%\WAR\config.json`)

```json
{
  "RuntimeId": "tinydroid",
  "TinydroidPath": null,
  "TinydroidDataPath": null,
  "AdbPort": 5555,
  "MemoryBudgetMb": 0,
  "GlMode": "auto",
  "DisableTelemetry": true,
  "EnableNetwork": true,
  "AutoLaunchAfterInstall": true,
  "InstallTimeoutSeconds": 180,
  "RuntimeStartTimeoutSeconds": 45
}
```
