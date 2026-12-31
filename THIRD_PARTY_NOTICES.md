# Third-Party Notices

Win-Android Runtime (WAR) original source code is licensed under the MIT License
(see `LICENSE`). Third-party software, runtimes, and tools referenced by or used
alongside WAR remain under their own respective licenses.

## Tinydroid (External Runtime — NOT Bundled)

- Repository: https://github.com/zhinea/tinydroid
- License (v0.11.4 and newer, inspected at v0.11.5): **PolyForm Noncommercial License 1.0.0**
  - URL: https://polyformproject.org/licenses/noncommercial/1.0.0
  - Required Notice from upstream `LICENSE`:
    > Copyright The Tinydroid Authors (https://github.com/zhinea/tinydroid)
    > Tinydroid is free for noncommercial use. Business use needs a paid license: fadla@biome.id
  - Upstream README also notes an additional permission for solo individual
    developers testing their own apps; companies and products incorporating
    Tinydroid require a paid commercial license from the Tinydroid author.
- **Source Repository vs. Portable Release Installer:** The WAR git source
  repository does **not** commit or distribute Tinydroid binaries. Portable
  noncommercial release installers (such as `WAR 1.1.0 installer.exe`) may
  embed the unmodified Tinydroid v0.11.5 runtime inside `Android.engine\` with
  `LICENSE.txt`, `NOTICE.txt`, and `image\NOTICE.txt` preserved intact.
  Users building from source install Tinydroid separately (or via
  `scripts/install_runtime.ps1` after reviewing and accepting Tinydroid's
  license). Commercial use or commercial redistribution requires a paid license
  from `fadla@biome.id`.
- **Codec Patent Notice:** Upstream Tinydroid documentation notes that Tinydroid
  includes H.264, H.265, and AAC decoders, which may be subject to third-party
  patents in some jurisdictions.
- **No Google Play Services:** WAR does not include, obtain, or redistribute any
  proprietary Google Play Store or Google Play Services components.

## Aurora Store (Optional External Android App — NOT Bundled)

- Official Project: https://gitlab.com/AuroraOSS/AuroraStore
- Official Website: https://auroraoss.com/
- License: **GNU General Public License v3.0 (GPLv3)**
- Official Release Signing Certificate SHA-256:
  `4C:62:61:57:AD:02:BD:A3:40:1A:72:63:55:5F:68:A7:96:63:FC:3E:13:A4:D4:36:9A:12:57:09:41:AA:28:0F`
- **WAR does NOT bundle Aurora Store binaries or create a fake storefront UI.**
  When the user runs `WAR.exe --aurora` (or clicks the optional **Aurora Store**
  Start Menu launcher), WAR downloads the official release directly over HTTPS
  from `auroraoss.com` (resolved via the official GitLab API), verifies its
  APK Signature Scheme v2/v3 cryptographic signature and content digest against
  the pinned certificate fingerprint above, and installs it into the Android
  runtime.

## Build and Runtime Dependencies

- **PySide6-Essentials (Qt for Python)** — LGPLv3 / GPLv2 / GPLv3
  - Used strictly for the lightweight `WAR Installer` progress window (`src/WAR.Installer/`).
  - https://doc.qt.io/qtforpython-6/
- **.NET 8 Runtime / SDK** — MIT License
  - Used for `WAR.Core` (`WAR.exe`).
  - https://github.com/dotnet/runtime
- **MinGW-w64 / WinLibs UCRT Runtime** (when built with GCC/G++) — MinGW-w64 License / ZPL / Public Domain / GCC Runtime Library Exception
  - https://www.mingw-w64.org/
- **Inno Setup 6** (build-time packaging tool for `WAR-Setup.exe`) — Inno Setup License
  - https://jrsoftware.org/isinfo.php
- **Android Debug Bridge (ADB) Protocol Reference** — Apache License 2.0 (protocol interoperability only; `WAR.Native` implements a clean-room WinSock2 client for loopback communication with compatible runtimes).

## Trademarks

Android is a trademark of Google LLC. Windows is a trademark of Microsoft Corporation.
Win-Android Runtime (WAR) is an independent open-source project and is not affiliated
with Google LLC, Microsoft Corporation, or the Tinydroid authors.
