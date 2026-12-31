# Security Policy

## Threat Model

WAR processes untrusted `.apk` files downloaded from the internet and communicates
between three local processes (`WAR.exe`, `WAR.Native.dll`, and `WAR.Installer`).

### Mitigations Implemented

- **No shell execution:** Process launches use explicit `CreateProcessW`
  (`WAR.Native`) or `ProcessStartInfo.ArgumentList` (`WAR.Core`).
- **Path validation:** Rejects control characters, raw `\\.\` device paths, and
  alternate data streams before inspecting an APK.
- **ZIP/APK preflight checks:** Rejects path-traversal entries (`../`, absolute
  paths, drive prefixes), missing `AndroidManifest.xml`, and oversized archives
  before parsing metadata or streaming to the runtime.
- **No APK execution during inspection:** Metadata extraction reads binary XML
  (`AXML`) and `resources.arsc` statically with strict bounds checks.
- **Loopback-only ADB client:** `AdbClient.cpp` hardcodes `INADDR_LOOPBACK`
  (`127.0.0.1`) and never opens network listeners or connects to remote hosts.
  Uses `abb_exec:` where supported to bypass the guest shell entirely.
- **Local-only IPC:** Windows Named Pipes are secured with a `PipeSecurity` ACL
  allowing only the current user SID and `SYSTEM`. Malformed or oversized JSON
  messages are dropped.
- **No silent privilege escalation:** WAR requests `asInvoker` and writes `.apk`
  associations only under `HKCU`.
- **No security bypasses:** WAR never modifies Windows Defender settings or
  silently grants dangerous Android permissions.
- **Telemetry off by default for runtime:** WAR passes `--no-stats` when launching
  Tinydroid by default.

## Known Limitations

- Tinydroid is a compatibility layer, **not a hardened security sandbox**. Do not
  install untrusted malware APKs expecting VM-grade isolation.
- Tinydroid's local ADB port (`127.0.0.1:5555`) does not request RSA authentication
  (any process running as any user on the same machine could connect to localhost
  port `5555` while Tinydroid is running).

## Reporting a Vulnerability

Please report security issues privately via a GitHub Security Advisory (or to the
repository maintainers listed in your fork) rather than opening a public issue.
Include reproduction steps, affected WAR version, and Windows version.
