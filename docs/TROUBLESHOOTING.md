# Troubleshooting (WAR 1.1.0)

Start by generating a diagnostic report (secrets are redacted automatically):

```powershell
WAR.exe --diagnostics
WAR.exe --diagnostics "C:\path\to\app.apk"
```

Reports and logs are saved in `%LOCALAPPDATA%\WAR\logs\`. Tinydroid writes its
runtime log to `<install>\Android.engine\storage\tinydroid.log`.

## Common Issues

### "Embedded Android runtime check failed"
Ensure `Android.engine\tinydroid.exe` and `Android.engine\image\system\` exist
next to `WAR.exe`, or reinstall using `WAR 1.1.0 installer.exe`.

### "Missing arm64-v8a split APK" (`MISSING_NATIVE_SPLIT`)
The `.apk` you opened is only the base of a split bundle and has no `lib/*.so`
libraries. Install the complete `.xapk`/`.apks`/`.apkm` bundle, or place all
matching `split_config.*.apk` files in the same folder before opening the base APK.

### "Tinydroid refuses to run inside a virtual machine / container"
Upstream Tinydroid enforces bare-metal execution and exits with code `3` inside
VMs (VMware, VirtualBox, cloud VMs, Hyper-V guests), containers, or Wine.

### Game says "Using a modifier" or bans account (e.g. Free Fire MAX)
WAR runs an uncertified AOSP 11 (`userdebug`) ARM64-on-x86 translation runtime
without Google Play Services or Play Integrity. Strict anti-cheat systems flag
that environment automatically. WAR does **not** disguise itself or bypass
anti-cheat checks — play those games on a certified Android phone or official
platform instead.

### App installed from Aurora Store did not get a Desktop shortcut
In WAR 1.1.0, `store.exe` / `WAR.exe --aurora` runs a scoped watcher that
automatically creates Desktop and Start Menu shortcuts (with `.ico` icons) for
both single-APK and split-APK installs. To sync older installs manually:

```powershell
WAR.exe --sync-apps
```

### Slow 3D performance or software rendering fallback
Run `WAR.exe --compat` to check your GPU probe. If your driver lacks OpenGL 4.3
or `WGL_ARB_create_context`, Tinydroid uses CPU software rendering. Try
`WAR.exe --profile ultra_lightweight` (for 1–2 GB RAM PCs) or update your Windows
graphics driver.

### Low RAM / crashes on 1 GB RAM PC
Run `WAR.exe --profile ultra_lightweight`, close background programs, and keep
Windows pagefile enabled. Not every Android game fits inside 1 GB RAM.

### Double-clicking `.apk` / `.xapk` does not open WAR
Run `WAR.exe --repair` (or import `scripts\register_war_associations.reg`). On
Windows 11, confirm the default handler under **Settings → Apps → Default apps**.
