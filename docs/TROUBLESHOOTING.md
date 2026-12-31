# Troubleshooting

Logs are saved to `%LOCALAPPDATA%\WAR\logs\war.log` (auto-rotated at 2 MB).
Tinydroid writes its own log to `<runtime>\storage\tinydroid.log` (or
`%LOCALAPPDATA%\Tinydroid\tinydroid.log`).

## Common Errors

### "Tinydroid runtime is not installed"
Run `scripts\install_runtime.ps1` (after reviewing Tinydroid's license) or place
the unpacked official Tinydroid Windows release in
`%LOCALAPPDATA%\WAR\runtime\tinydroid` so that both `tinydroid*.exe` and
`image\system\` exist.

### "Tinydroid refuses to run inside a virtual machine / container"
Upstream Tinydroid enforces bare-metal execution (`host/src/win/real.rs`) and
exits with code `3` inside VMs (VMware, VirtualBox, cloud VMs, Hyper-V guests),
containers, or Wine. Run WAR on a physical Windows 10/11 PC.

### "Unsupported Android architecture"
The APK ships native `.so` libraries without `arm64-v8a` (e.g., `armeabi-v7a`
or `x86` only). Obtain an `arm64-v8a` build or universal APK.

### "Requires a newer Android API level"
Tinydroid implements Android 11 (API 30). Apps with `minSdkVersion >= 31` cannot
install on it.

### "An app with the same package name is already installed with a different signing key"
Uninstall the existing copy first:
```powershell
WAR.exe --uninstall-app com.example.app
```

### "Low system RAM" warning or app crashes on 1 GB PC
WAR itself uses minimal memory and exits when idle, but Android apps vary wildly.
Close browser tabs/background apps, ensure a Windows pagefile is enabled, and
prefer lightweight apps on 1–2 GB RAM PCs.

### Double-clicking `.apk` does not open WAR
Run:
```powershell
WAR.exe --repair
```
On Windows 11, also verify **Settings → Apps → Default apps → .apk** is set to
**Win-Android Runtime (WAR)**.

### WAR Installer window did not appear
Ensure Python 3 and `PySide6-Essentials` are installed:
```powershell
python -m pip install -r src\WAR.Installer\requirements.txt
```
Check `%LOCALAPPDATA%\WAR\logs\war.log` for `ProcessManager` messages.

### App crashes with `libpairipcore.so` or missing Google Play Services
Tinydroid has no Google Play Services and does not bypass Google Play Integrity
checks. Apps requiring them cannot run.
