# WAR Android OS Compatibility Layer (WAR-ACL)

`WAR-ACL` (`v1.1.0`) is WAR's modular, lazy-initialized C++20 + C# compatibility
layer positioned between **WAR Core** and the active Android runtime
(**Tinydroid v0.11.5**):

```text
Windows Host
  ↓
WAR Core Runtime (WAR.exe)
  ↓
WAR-ACL (AclLayer.cpp + AndroidCompatLayer.cs)
  ↓
Android Runtime / Tinydroid (Android.engine)
  ↓
Android Applications
```

WAR-ACL improves consistency, hardware/graphics reporting, device preference
management, diagnostics, and compatibility warnings — with **zero background
daemons**, **zero continuous hardware polling**, and **zero device spoofing**.

## Core Modules

| Module | Implementation | What It Does |
|---|---|---|
| **A. System Information** | `src/WAR.Native/AclLayer.cpp` (`war_acl_probe_system`) | Reads actual `image\system\build.prop` (API level, Android version, build ID/type/tags, ABI list, fingerprint), real host display size/DPI/refresh rate, RAM/disk, locale, and timezone. |
| **B. API Compatibility** | `src/WAR.Core/AndroidCompatLayer.cs` | Queries read-only documented `getprop` properties over loopback ADB when running, validates `/sdcard`, `/sdcard/Android/obb`, and `/data/system/keys`, reports `system/lib64` count, `PackageInstaller.apk` absence, and known runtime limits. |
| **C. Hardware Capabilities** | `AclLayer.cpp` + `GraphicsProbe.cpp` | Detects real CPUID SIMD features (`SSE4.2`, `POPCNT`, `AES-NI`, `AVX`, `AVX2`, `FMA`), OpenGL version / `WGL_ARB_create_context`, Vulkan ICD availability, RAM, display, and raw input devices (`GetRawInputDeviceList`). Never invents unsupported hardware (camera/mic/Bluetooth/GPS/sensors/NFC). |
| **D. Graphics Policy** | `AclLayer.cpp` (`war_acl_resolve_graphics_policy`) | Selects `gpu` / `auto` / `cpu` mode and recommended FPS (`30` vs `60`) based on actual OpenGL/Vulkan probe results and host RAM. |
| **E. Device Configuration** | `%LOCALAPPDATA%\WAR\acl_device.json` | Stores user display size, DPI, locale, timezone, input flags, and per-app GL/FPS/size/DPI overrides — strictly separate from hardware identity and Android build properties. |

## Commands

```powershell
# Inspect full WAR-ACL snapshot (System Info, API, Hardware, GL Policy, Boundary)
WAR.exe --acl
WAR.exe --acl com.mojang.minecraftpe

# View or update device preferences (applied in memory at launch; never spoofs hardware)
WAR.exe --acl-config
WAR.exe --acl-config --size 1280x720 --dpi 240 --locale en-IN
WAR.exe --acl-config --app-gl com.example.game cpu --app-fps com.example.game 30
WAR.exe --acl-config --reset

# Generate full diagnostic report (includes WAR-ACL snapshot, secrets redacted)
WAR.exe --diagnostics
```

## Anti-Cheat & Security Boundary

WAR-ACL explicitly enforces and reports:

- `IsVirtualized = true`
- `SpoofsHardwareIdentity = false`
- `ModifiesGameExecutables = false`
- `InterceptsAntiCheat = false`
- `InjectsCode = false`
- `DisablesSecurity = false`

Apps that reject virtualized or `userdebug` Android runtimes (such as strict
anti-cheat online games) receive transparent compatibility warnings rather than
spoofing or evasion.

## Honest Runtime Limits

Tinydroid v0.11.5 is a prebuilt binary, so WAR-ACL cannot patch Tinydroid's
internal kernel syscalls (e.g. `process_vm_writev` / `#271`), add Google Play
Services / Play Integrity, provide AOSP `PackageInstaller.apk`, add 32-bit
`armeabi-v7a` / `x86` execution, or expose multiple simultaneous Android windows.
