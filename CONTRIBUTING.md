# Contributing to Win-Android Runtime (WAR)

Thank you for helping improve WAR!

## Development Guidelines

1. **No fake implementations:** Never stub runtime success, fabricate installation
   percentages, or invent undocumented runtime CLI commands.
2. **Keep runtime logic isolated:** All runtime-specific code belongs in an
   `IAndroidRuntime` implementation under `runtime/adapters/`.
3. **Keep WAR lightweight:**
   - Do not add Electron as a required dependency or background process.
   - Keep `src/WAR.Installer/` minimal — it must only display installation
     progress and exit immediately afterward.
   - Avoid continuous polling or permanent background services.
4. **Security first:** Treat every APK and IPC message as untrusted input. Use
   argument-safe process creation (never shell interpolation) and local-only
   user-SID-restricted IPC.
5. **Respect licenses:** Never commit third-party binaries or proprietary Google
   components. Tinydroid uses PolyForm Noncommercial License 1.0.0 and must not
   be bundled into the repository or installer.

## Building & Testing

```powershell
# Compile all layers
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# Run unit and integration tests
$dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }
& $dotnet test .\tests\WAR.Tests.csproj

# Run Python installer IPC & validation tests
python -m pytest .\tests\test_ipc\test_ipc_client.py
```

## Submitting Changes

- Keep PRs focused and small.
- Describe how you tested the change on Windows (and specify whether you tested
  against a live Tinydroid binary or the protocol test harness).
- Never include copyrighted APKs or personal logs in pull requests.
