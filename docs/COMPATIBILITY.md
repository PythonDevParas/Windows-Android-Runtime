# WAR 1.1 Compatibility Guide

WAR 1.1 introduces the **WAR Compatibility Engine** (`WAR.exe --compat`) to
provide honest, evidence-based compatibility reporting before installing or
launching Android apps on Windows.

## Compatibility Classifications

| Status | Meaning |
|---|---|
| `Compatible` | Meets baseline Windows, Android 11 (API 30), ARM64/pure-DEX, graphics, and dependency checks with no known blockers or warnings. |
| `Partially compatible` | Expected to install, but has one or more caveats (e.g., optional Google Play Services references, legacy GPU software rendering fallback, missing camera/Bluetooth/GPS, ELF `.so` dependency warning, or anti-cheat notice). |
| `Unsupported` | Blocked by a hard requirement (e.g., VM/container/Wine host, 32-bit OS, `minSdkVersion > 30`, non-ARM64-only native libs, or split base APK missing its `arm64-v8a` split). |
| `Compatibility unknown` | Runtime files are missing or the APK could not be validated. |

## What the Compatibility Engine Checks

1. **Android API (`build.prop` & `system/lib64`):**
   - Verifies Tinydroid's Android 11 (API 30), `ro.build.type` (`userdebug` /
     `test-keys`), available `system/lib64/*.so` libraries (NDK/GLES/Vulkan/audio),
     and whether AOSP `PackageInstaller.apk` is present.
2. **ARM64 Native Libraries (ELF64 `DT_NEEDED`):**
   - Reads ELF64 headers of `lib/arm64-v8a/*.so` inside the APK to confirm
     `EM_AARCH64` (183) and checks `DT_NEEDED` entries against bundled `.so`
     files and system libraries.
3. **System Call & Translation Audit (`tinydroid.log`):**
   - Counts `syscall <N> is not implemented` entries (mapping verified Linux
     arm64 numbers like `271 = process_vm_writev`, `278 = getrandom`),
     ARM64 signal redirects, `UnsatisfiedLinkError` / `dlopen failed` errors,
     and crash markers (`exit_group`, `SIGSEGV`, `SIGABRT`).
   - Because Tinydroid v0.11.5 is a prebuilt binary, WAR diagnoses and reports
     missing syscalls transparently without claiming to patch Tinydroid's kernel.
4. **Graphics (OpenGL ES & Vulkan Probe):**
   - Probes host OpenGL version, `WGL_ARB_create_context` (required by Tinydroid
     for OpenGL ES 3 GPU offload), software GL indicators, and Vulkan ICD
     availability via `vulkan-1.dll`.
   - Older GPUs lacking OpenGL 4.3 / `WGL_ARB_create_context` fall back to CPU
     software rendering (`--gl cpu`), which is slower for 3D games.
5. **Google Services & Play Integrity:**
   - Checks whether `com.google.android.gms`, `com.android.vending`, or
     `com.google.android.gsf` exist in the runtime and whether the APK references
     GMS, Firebase, Billing, or Play Integrity (`libpairipcore.so`).
   - WAR does **not** bundle, fake, or spoof Google Play Services or Play
     Integrity.
6. **Anti-Cheat & Protected Applications (Transparent Handling):**
   - WAR **never** hides itself, spoofs device fingerprints/hardware IDs, or
     bypasses anti-cheat or security systems.
   - When an app or native library matches known anti-cheat/integrity indicators
     (e.g., `libanogs.so`, `libtersafe.so`, `libpairipcore.so`, Free Fire /
     Free Fire MAX, PUBG/BGMI, COD Mobile), WAR displays a clear warning before
     install and asks for confirmation before launch.
   - **Important:** Online competitive games with strict anti-cheat frequently
     ban or suspend accounts run inside uncertified `userdebug` / ARM64
     translation runtimes (for example, Free Fire MAX issues 30-day
     `"Using a modifier"` suspensions on Tinydroid). Use a certified Android
     device or official platform for those games.

## Low-Spec Hardware & Performance Profiles

Use `WAR.exe --profile <name>` to tune memory and runtime behavior:

| Profile | Best For | Memory Budget | Packing | Game Mode | Target FPS | GL Mode | Safe Writes |
|---|---|---|---|---|---|---|---|
| `ultra_lightweight` | 1–2 GB RAM, dual-core, HDD | 50 MB (≤2 GB) or 15% (256–512 MB) | On | Off | 30 | `cpu` on legacy GPU, else `auto` | Off |
| `balanced` (default) | 2–8 GB RAM PCs | 50 MB (<2 GB) or 25% (512–4096 MB) | On | Auto | 60 | `auto` | Off |
| `compatibility` | Heavy apps, troubleshooting | Unlimited (`--no-pack`) | Off | On | 60 | `cpu` on legacy GPU, else `auto` | On |

Inspect live host CPU/RAM and runtime memory at any time (one-shot, no daemon):

```powershell
WAR.exe --perf
```

## Generating a Diagnostic Report

```powershell
WAR.exe --diagnostics
WAR.exe --diagnostics "C:\path\to\app.apk"
```

Saves both JSON and plain-text reports under `%LOCALAPPDATA%\WAR\logs\` with
Windows version, CPU architecture, RAM, graphics probe results, Android API
level, `tinydroid.log` syscall/ARM64/crash summary, and recent WAR warnings.
Passwords, API keys, tokens, cookies, and `Bearer` headers are automatically
redacted.
