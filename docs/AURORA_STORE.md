# Aurora Store Integration & Runtime Compatibility Audit

WAR optionally integrates the **genuine official open-source Aurora Store**
(`com.aurora.store`, https://gitlab.com/AuroraOSS/AuroraStore,
https://auroraoss.com/, GPLv3) without bundling it, replacing WAR's architecture,
or creating a fake web/browser storefront.

## Runtime Compatibility Audit (Section 14)

Verified directly against `Android.engine\image\system\build.prop` and official
`AuroraStore-4.8.6.apk` (`auroraoss.com`):

| Check | Tinydroid v0.11.5 | Aurora Store 4.8.6 (78) | Status |
|---|---|---|---|
| Android API | Android 11 (API 30) | `minSdkVersion 23` | Compatible |
| CPU Architecture | `arm64-v8a` only | `arm64-v8a`, `armeabi-v7a`, `x86`, `x86_64` (`libandroidx.graphics.path.so`) | Compatible |
| Google Play Services | Not included | Not required | Compatible |
| Launch Activity | `abb_exec:activity start` | `com.aurora.store.ComposeActivity` | Compatible |
| Network | Enabled by default | HTTPS (anonymous or supported account login) | Compatible |
| APK Signature | N/A | APK Signature Scheme v2 cert SHA-256 `4C626157AD02BDA3401A7263555F68A79663FC3E13A4D4369A12570941AA280F` | Verified in C++ |
| `PackageInstaller.apk` | Slim image (`system/app/home.apk` only; no standalone AOSP `PackageInstaller.apk`) | Requests `REQUEST_INSTALL_PACKAGES` (uses `PackageInstaller` session or Shizuku/Dhizuku) | **Limitation noted below** |

> **Honest limitation:** Because Tinydroid v0.11.5 does not ship a standalone
> AOSP `PackageInstaller.apk` (nor Shizuku/Dhizuku), in-app installation prompts
> inside Aurora Store depend on Tinydroid's built-in `pm` layer. If an app
> downloaded through Aurora Store does not finish installing automatically inside
> Tinydroid, install the downloaded `.apk` / `.xapk` / `.apks` via `WAR.exe`
> directly (and run `WAR.exe --sync-apps` afterward). A future `IAndroidRuntime`
> adapter targeting a full AOSP 11+ runtime (with AOSP `PackageInstaller`) can
> remove this limitation without changing `AuroraManager`.

## Architecture Mapping

To stay lean and reuse WAR's existing native DLL and Windows integration layers:

| Module | File | Role |
|---|---|---|
| C++20 Signature Verifier | `src/WAR.Native/ApkSignatureVerifier.cpp` | Real APK Sig v2/v3 RSA/ECDSA + 1 MiB chunked SHA-256 digest + pinned cert verification (BCrypt + Crypt32) |
| C++20 SQLite Registry | `src/WAR.Native/AppRegistryDb.cpp` | `%LOCALAPPDATA%\WAR\apps\registry.db` via built-in `winsqlite3.dll` (zero bloat, parameterized SQL) |
| C++20 Aurora Backend | `src/WAR.Native/AuroraBackend.cpp` | Official-only HTTPS GitLab API check & WinHTTP downloader with TLS validation, redirect host allowlist, progress & cancel |
| Managed Orchestrator | `src/WAR.Core/AuroraManager.cs` | First-time setup, signature-gated install, update check, real Android UI launch via `WAR Installer` progress bar |
| Managed Registry Sync | `src/WAR.Core/AppRegistry.cs` | Syncs `registry.db` with live `pm list packages` + `storage\data\system\apps\*.txt`, restores missing shortcuts |
| Uninstaller | `src/WAR.Uninstaller/` | Removes app data, cache, OBB, APK, `registry.db` entry, Desktop & Start Menu shortcuts |

## Usage

```powershell
# Launch Aurora Store (first run downloads from auroraoss.com, verifies v2 signature, installs, and opens)
WAR.exe --aurora

# Check installed version, official latest version, and compatibility notes
WAR.exe --aurora-status
WAR.exe --aurora-status --offline

# Update Aurora Store safely (preserves app data inside Android.engine\storage)
WAR.exe --aurora-update

# Sync SQLite registry.db with installed apps and restore missing Start Menu shortcuts
WAR.exe --sync-apps

# View SQLite registry entries
WAR.exe --registry

# Launch any registered app by package ID (alias for --launch)
WAR.exe --package com.mojang.minecraftpe
```

## Security Guarantees

- Official sources only (`gitlab.com/AuroraOSS/AuroraStore` API and `auroraoss.com` HTTPS downloads); redirects to any other host are blocked.
- Never bypasses signature verification: both the **cryptographic v2/v3 signature** and **chunked APK content digest** are verified against the pinned official AuroraOSS certificate SHA-256 before installation.
- Never stores account passwords in plaintext or collects user credentials.
- Never installs Aurora Store or user apps silently in the background; no permanent background daemon runs.
- Preserves Aurora Store's app data under `Android.engine\storage\data\user\0\com.aurora.store\`.
