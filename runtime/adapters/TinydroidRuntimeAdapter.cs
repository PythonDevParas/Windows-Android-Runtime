using System.Text.RegularExpressions;
using WAR.Core;
using WAR.Core.Models;

namespace WAR.Runtime.Adapters;

/// <summary>
/// Runtime adapter for zhinea/tinydroid (Android 11 / API 30 compatibility layer).
/// All Tinydroid-specific paths, CLI flags, single-instance checks, compatibility
/// constraints, and ADB package-manager commands are isolated in this class.
///
/// Verified against zhinea/tinydroid main / v0.11.5 (see runtime/documentation/TINYDROID_AUDIT.md).
/// Tinydroid is NOT bundled due to its PolyForm Noncommercial License 1.0.0.
/// </summary>
public sealed class TinydroidRuntimeAdapter : IAndroidRuntime
{
    public const string GlobalMutexName = @"Global\Tinydroid";
    public const int AndroidApiLevel = 30; // Android 11
    public const string RequiredNativeAbi = "arm64-v8a";

    private static readonly Regex SafePackageRegex = new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);
    private static readonly Regex SafeActivityRegex = new(@"^[A-Za-z0-9_.$]+$", RegexOptions.Compiled);
    private static readonly Regex ExeVersionRegex = new(@"tinydroid[-_]v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly WarConfig _config;
    private readonly Logger _logger;
    private WarConfig? _ephemeralLaunchConfig;
    private bool _supportsAbbExec;
    private bool _adbConnected;
    private uint? _lastPid;
    private string? _detectedBanner;

    public string RuntimeId => "tinydroid";
    public string DisplayName => "Tinydroid (Android 11 compatibility layer)";

    public TinydroidRuntimeAdapter(WarConfig config, Logger logger)
    {
        _config = config;
        _logger = logger;
    }

    public RuntimeDetectionResult DetectRuntime()
    {
        var candidates = new List<string>();
        bool explicitPathConfigured = !string.IsNullOrWhiteSpace(_config.TinydroidPath);
        var baseDir = AppContext.BaseDirectory;
        var embeddedEngineDir = Path.GetFullPath(Path.Combine(baseDir, "Android.engine"));
        var parentEmbeddedEngineDir = Path.GetFullPath(Path.Combine(baseDir, "..", "Android.engine"));

        if (explicitPathConfigured)
        {
            candidates.Add(_config.TinydroidPath!);
        }
        else
        {
            // Prefer the embedded self-contained Android.engine folder next to WAR.exe.
            candidates.Add(embeddedEngineDir);
            candidates.Add(parentEmbeddedEngineDir);

            var envPath = Environment.GetEnvironmentVariable("TINYDROID_PATH");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                candidates.Add(envPath);
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(localAppData, "WAR", "runtime", "tinydroid"));
            candidates.Add(Path.Combine(localAppData, "Tinydroid"));
            candidates.Add(Path.Combine(baseDir, "runtime", "tinydroid"));
            candidates.Add(Path.Combine(baseDir, "..", "runtime", "tinydroid"));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                bool isEmbeddedCandidate =
                    string.Equals(full, embeddedEngineDir, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(full, parentEmbeddedEngineDir, StringComparison.OrdinalIgnoreCase);

                string? exePath = null;
                string? rootDir = null;

                if (File.Exists(full) && full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    exePath = full;
                    rootDir = Path.GetDirectoryName(full);
                }
                else if (Directory.Exists(full))
                {
                    rootDir = full;
                    var exactExe = Path.Combine(full, "tinydroid.exe");
                    if (File.Exists(exactExe))
                    {
                        exePath = exactExe;
                    }
                    else
                    {
                        var exes = Directory.GetFiles(full, "tinydroid*.exe", SearchOption.TopDirectoryOnly)
                            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        if (exes.Length > 0) exePath = exes[0];
                    }

                    if (exePath is null && isEmbeddedCandidate)
                    {
                        return new RuntimeDetectionResult(
                            Found: false,
                            ExecutablePath: null,
                            SystemImagePath: null,
                            DataDirectoryPath: ResolveDataDir(rootDir),
                            Version: null,
                            ErrorMessage: $"Embedded Android runtime check failed: missing '.\\Android.engine\\tinydroid.exe' in '{full}'. Restore the Android.engine folder or reinstall WAR.");
                    }
                }

                if (exePath is null || rootDir is null) continue;

                var imageDir = Path.Combine(rootDir, "image");
                var sysDir = Path.Combine(imageDir, "system");
                if (!Directory.Exists(sysDir))
                {
                    var label = isEmbeddedCandidate
                        ? $"Embedded Android runtime check failed: found '{Path.GetFileName(exePath)}' in '{rootDir}', but required '.\\Android.engine\\image\\system\\' folder is missing."
                        : "Tinydroid executable was found, but the required 'image\\system' folder is missing next to it.";
                    return new RuntimeDetectionResult(
                        Found: false,
                        ExecutablePath: exePath,
                        SystemImagePath: null,
                        DataDirectoryPath: ResolveDataDir(rootDir),
                        Version: ParseVersionFromExeName(exePath),
                        ErrorMessage: label);
                }

                return new RuntimeDetectionResult(
                    Found: true,
                    ExecutablePath: exePath,
                    SystemImagePath: imageDir,
                    DataDirectoryPath: ResolveDataDir(rootDir),
                    Version: ParseVersionFromExeName(exePath),
                    ErrorMessage: null);
            }
            catch (Exception ex)
            {
                _logger.Warn("TinydroidAdapter", $"Skipping candidate path '{candidate}': {ex.Message}");
            }
        }

        return new RuntimeDetectionResult(
            Found: false,
            ExecutablePath: null,
            SystemImagePath: null,
            DataDirectoryPath: null,
            Version: null,
            ErrorMessage: "Embedded Android runtime was not found. Ensure '.\\Android.engine\\tinydroid.exe' and '.\\Android.engine\\image\\system\\' exist next to WAR.exe (or run scripts\\install_runtime.ps1).");
    }

    public string? GetRuntimeVersion()
    {
        var det = DetectRuntime();
        return det.Version;
    }

    public CompatibilityResult CheckCompatibility(HostSystemInfo host, ApkMetadata? apk = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (!host.Is64BitOs)
            errors.Add("Tinydroid requires 64-bit Windows 10 (build 17134 / 1803) or Windows 11.");

        if (host.OsMajorVersion < 10 || (host.OsMajorVersion == 10 && host.OsBuildNumber < 17134))
            errors.Add($"Windows 10 build 17134 (1803) or newer is required (detected {host.OsMajorVersion}.{host.OsMinorVersion}.{host.OsBuildNumber}).");

        if (host.IsContainerOrWine)
            errors.Add($"Tinydroid refuses to run inside a container or Wine ({host.EnvironmentDetail ?? "restricted environment"}).");

        if (host.IsGuestVm)
            errors.Add($"Tinydroid refuses to run inside a virtual machine ({host.EnvironmentDetail ?? "hypervisor detected"}).");

        // Low-resource warnings (never claim every app runs on 1 GB RAM).
        if (host.TotalRamMb < 1536)
        {
            warnings.Add($"Low system RAM ({host.TotalRamMb:0} MB total). Simple Android apps may work, but heavy apps or games may fail to start.");
        }
        if (host.AvailableRamMb < 250)
        {
            warnings.Add($"Only {host.AvailableRamMb:0} MB of RAM is currently free. Close unused apps if installation or startup fails.");
        }
        if (host.AvailableDiskBytes > 0 && host.AvailableDiskMb < 200)
        {
            warnings.Add($"Low free disk space ({host.AvailableDiskMb:0} MB free). Installation may fail if storage fills up.");
        }

        if (apk is not null)
        {
            if (!apk.IsValid)
            {
                errors.Add(apk.ValidationError ?? "Invalid APK file.");
            }
            else
            {
                if (apk.MinSdkVersion.HasValue && apk.MinSdkVersion.Value > AndroidApiLevel)
                {
                    errors.Add($"This app requires Android API {apk.MinSdkVersion.Value}, but Tinydroid implements Android 11 (API {AndroidApiLevel}).");
                }

                if (apk.SupportedAbis.Count > 0 &&
                    !apk.SupportedAbis.Contains(RequiredNativeAbi, StringComparer.OrdinalIgnoreCase))
                {
                    var found = string.Join(", ", apk.SupportedAbis);
                    errors.Add($"This app only provides native libraries for [{found}], but Tinydroid requires {RequiredNativeAbi}.");
                }
                else if (apk.RequiresAbiSplit && apk.SupportedAbis.Count == 0)
                {
                    errors.Add(
                        $"This APK ({apk.FileName}) is only the base of a split bundle and contains no native libraries (lib/*.so). " +
                        $"Missing {RequiredNativeAbi} split APK (e.g. split_config.arm64_v8a.apk). " +
                        "Install the complete .xapk/.apks bundle or place all split APK files in the same folder.");
                }
                else if (apk.IsSplitRequired && apk.SupportedAbis.Count == 0)
                {
                    warnings.Add("This APK looks like the base of a split bundle without native libraries (lib/*.so). Missing split APKs (e.g. config.arm64_v8a.apk) can cause UnsatisfiedLinkError crashes.");
                }

                if (apk.RequestedPermissions.Any(p => p.StartsWith("com.google.android.gms.", StringComparison.Ordinal)))
                {
                    warnings.Add("This app references Google Play Services, which Tinydroid does not include. Some features may not work.");
                }

                if (apk.RequestedPermissions.Contains("android.permission.CAMERA", StringComparer.Ordinal))
                {
                    warnings.Add("This app requests camera access, which Tinydroid does not support.");
                }

                if (apk.RequestedPermissions.Contains("android.permission.BLUETOOTH", StringComparer.Ordinal) ||
                    apk.RequestedPermissions.Contains("android.permission.BLUETOOTH_CONNECT", StringComparer.Ordinal))
                {
                    warnings.Add("This app requests Bluetooth access, which Tinydroid does not support.");
                }
            }
        }

        return new CompatibilityResult(errors.Count == 0, errors, warnings);
    }

    public bool IsRuntimeRunning()
    {
        var det = DetectRuntime();
        if (det.Found && det.ExecutablePath is not null)
        {
            var (count, pid) = NativeBridge.FindRunningProcesses(det.ExecutablePath);
            if (count > 0)
            {
                _lastPid = pid;
                return true;
            }
        }

        // Check Tinydroid's verified single-instance mutex (even if launched from another folder).
        var (mutexExists, _) = NativeBridge.CheckNamedMutex(GlobalMutexName);
        if (mutexExists) return true;

        // Probe loopback ADB only if already bound.
        var (rc, _, _) = NativeBridge.ProbeAdb(_config.AdbPort, 300);
        return rc == 0;
    }

    public async Task<OperationResult> StartRuntime(CancellationToken cancellationToken = default)
    {
        var det = DetectRuntime();
        if (!det.Found || det.ExecutablePath is null)
        {
            return OperationResult.Fail(
                "RUNTIME_MISSING",
                det.ErrorMessage ?? "Tinydroid runtime was not found.");
        }

        // Reuse already-running instance (Tinydroid enforces one instance per computer).
        if (IsRuntimeRunning())
        {
            _logger.Info("TinydroidAdapter", "Reusing existing Tinydroid runtime instance.");
            if (_lastPid.HasValue) NativeBridge.ActivateWindow(_lastPid.Value);
            return OperationResult.Ok("Android runtime is already running.");
        }

        var args = BuildLaunchArguments(det);
        var workDir = Path.GetDirectoryName(det.ExecutablePath);
        _logger.Info("TinydroidAdapter", $"Starting '{det.ExecutablePath}' with args: {string.Join(" ", args)}");

        var (spawnErr, pid) = NativeBridge.SpawnProcess(det.ExecutablePath, args, workDir);
        if (spawnErr != 0)
        {
            return OperationResult.Fail(
                "RUNTIME_START_FAILED",
                "Failed to start the Tinydroid runtime executable.",
                $"CreateProcessW error {spawnErr}");
        }
        _lastPid = pid;
        TryApplyConfiguredPriority(pid);

        // Wait until ADB responds or process exits early (e.g. exit code 3 in VM/container).
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(10, _config.RuntimeStartTimeoutSeconds));
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (adbRc, banner, abb) = NativeBridge.ProbeAdb(_config.AdbPort, 600);
            if (adbRc == 0)
            {
                _adbConnected = true;
                _detectedBanner = banner;
                _supportsAbbExec = abb;
                _logger.Info("TinydroidAdapter", $"Tinydroid ADB ready on 127.0.0.1:{_config.AdbPort} (abb_exec={abb}).");
                return OperationResult.Ok("Android runtime started.");
            }

            var (runningCount, _) = NativeBridge.FindRunningProcesses(det.ExecutablePath);
            if (runningCount == 0 && !NativeBridge.CheckNamedMutex(GlobalMutexName).Exists)
            {
                return OperationResult.Fail(
                    "RUNTIME_EXITED_EARLY",
                    "Tinydroid stopped while starting. Check storage\\tinydroid.log for details (Tinydroid does not start inside VMs or containers).",
                    $"Process PID {pid} exited before ADB port {_config.AdbPort} became ready.");
            }

            await Task.Delay(350, cancellationToken);
        }

        return OperationResult.Fail(
            "RUNTIME_START_TIMEOUT",
            "Tinydroid took too long to become ready for ADB connections.",
            $"Timed out after {_config.RuntimeStartTimeoutSeconds}s waiting for 127.0.0.1:{_config.AdbPort}.");
    }

    public Task<OperationResult> StopRuntime(CancellationToken cancellationToken = default)
    {
        var det = DetectRuntime();
        if (!det.Found || det.ExecutablePath is null)
        {
            return Task.FromResult(OperationResult.Fail("RUNTIME_MISSING", "Tinydroid runtime is not installed."));
        }

        var (count, pid) = NativeBridge.FindRunningProcesses(det.ExecutablePath);
        if (count == 0 || pid == 0)
        {
            _adbConnected = false;
            _lastPid = null;
            return Task.FromResult(OperationResult.Ok("Android runtime is not running."));
        }

        var rc = NativeBridge.StopProcess(pid, 6000, forceKill: false);
        if (rc != 0)
        {
            return Task.FromResult(OperationResult.Fail(
                "RUNTIME_STOP_FAILED",
                "Tinydroid did not close gracefully. Close the Tinydroid window manually.",
                $"StopProcess error {rc}"));
        }

        _adbConnected = false;
        _lastPid = null;
        return Task.FromResult(OperationResult.Ok("Android runtime stopped."));
    }

    public Task<OperationResult> ConnectADB(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (rc, banner, abb) = NativeBridge.ProbeAdb(_config.AdbPort, 3000);
        if (rc != 0)
        {
            _adbConnected = false;
            return Task.FromResult(OperationResult.Fail(
                "ADB_CONNECT_FAILED",
                $"Could not connect to Tinydroid on localhost:{_config.AdbPort}.",
                $"WinSock/ADB error {rc}"));
        }

        _adbConnected = true;
        _detectedBanner = banner;
        _supportsAbbExec = abb;
        return Task.FromResult(OperationResult.Ok("Connected to runtime.", banner));
    }

    public async Task<OperationResult> InstallAPK(
        string apkPath,
        bool replaceExisting,
        IProgress<int?>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(apkPath))
        {
            return OperationResult.Fail("APK_MISSING", "The APK file could not be found.");
        }

        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success) return conn;
        }

        NativeBridge.war_adb_reset_cancel();
        using var reg = cancellationToken.Register(NativeBridge.war_adb_request_cancel);

        int lastReportedPct = -1;
        Action<ulong, ulong> cb = (sent, total) =>
        {
            if (total == 0) return;
            if (sent >= total)
            {
                // Switch to indeterminate while the package manager verifies/commits.
                if (lastReportedPct != -2)
                {
                    lastReportedPct = -2;
                    progress?.Report(null);
                }
                return;
            }
            var pct = (int)Math.Clamp((sent * 100UL) / total, 0UL, 99UL);
            if (pct != lastReportedPct)
            {
                lastReportedPct = pct;
                progress?.Report(pct);
            }
        };

        var timeoutMs = ComputeTransferTimeoutMs([apkPath], Math.Max(30, _config.InstallTimeoutSeconds) * 1000);
        var (rc, output) = await Task.Run(
            () => NativeBridge.InstallApkOverAdb(_config.AdbPort, apkPath, replaceExisting, timeoutMs, cb),
            CancellationToken.None);

        if (cancellationToken.IsCancellationRequested || rc == 1223 /* ERROR_CANCELLED */)
        {
            return OperationResult.Cancelled();
        }

        return ParseInstallOutput(rc, output);
    }

    public async Task<OperationResult> InstallSplitAPK(
        IReadOnlyList<string> apkPaths,
        bool replaceExisting,
        IProgress<int?>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (apkPaths.Count == 0)
        {
            return OperationResult.Fail("APK_MISSING", "No split APK files were provided.");
        }

        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success) return conn;
        }

        NativeBridge.war_adb_reset_cancel();
        using var reg = cancellationToken.Register(NativeBridge.war_adb_request_cancel);

        int lastPct = -1;
        Action<ulong, ulong> cb = (sent, total) =>
        {
            if (total == 0) return;
            if (sent >= total)
            {
                if (lastPct != -2)
                {
                    lastPct = -2;
                    progress?.Report(null);
                }
                return;
            }
            var pct = (int)Math.Clamp((sent * 100UL) / total, 0UL, 99UL);
            if (pct != lastPct)
            {
                lastPct = pct;
                progress?.Report(pct);
            }
        };

        var timeoutMs = ComputeTransferTimeoutMs(apkPaths, Math.Max(60, _config.InstallTimeoutSeconds) * 1000);
        var (rc, output) = await Task.Run(
            () => NativeBridge.InstallSplitApksOverAdb(_config.AdbPort, apkPaths, replaceExisting, timeoutMs, cb),
            CancellationToken.None);

        if (cancellationToken.IsCancellationRequested || rc == 1223)
        {
            return OperationResult.Cancelled();
        }

        return ParseInstallOutput(rc, output);
    }

    public async Task<OperationResult> LaunchApplication(
        string packageName,
        string? launchActivity = null,
        CancellationToken cancellationToken = default)
    {
        if (!SafePackageRegex.IsMatch(packageName))
        {
            return OperationResult.Fail("INVALID_PACKAGE", "The APK package name is invalid.");
        }

        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success) return conn;
        }

        var activity = launchActivity;
        bool usedResolved = false;
        if (string.IsNullOrWhiteSpace(activity))
        {
            var resolved = await ResolveLaunchActivityAsync(packageName);
            if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.Value))
            {
                return OperationResult.Fail(
                    "NO_LAUNCH_ACTIVITY",
                    "The application was installed, but no launchable activity could be determined.",
                    resolved.DiagnosticDetail ?? resolved.UserMessage);
            }
            activity = resolved.Value;
            usedResolved = true;
        }

        if (!SafeActivityRegex.IsMatch(activity))
        {
            return OperationResult.Fail("INVALID_ACTIVITY", "The launch activity name contains unsafe characters.");
        }

        var attempt = await TryStartActivityAsync(packageName, activity, cancellationToken);
        if (attempt.Success || usedResolved)
        {
            return attempt;
        }

        // Caller passed an explicit activity (e.g. from static AXML or cached app.json) that failed;
        // ask the runtime package manager for the real enabled launcher activity and retry once.
        var fallback = await ResolveLaunchActivityAsync(packageName);
        if (!fallback.Success || string.IsNullOrWhiteSpace(fallback.Value) ||
            !SafeActivityRegex.IsMatch(fallback.Value) ||
            string.Equals(fallback.Value, activity, StringComparison.Ordinal))
        {
            return attempt;
        }

        _logger.Warn("TinydroidAdapter",
            $"Launch with '{activity}' failed for {packageName}; retrying with resolved activity '{fallback.Value}'.");
        return await TryStartActivityAsync(packageName, fallback.Value, cancellationToken);
    }

    private async Task<OperationResult> TryStartActivityAsync(
        string packageName,
        string activity,
        CancellationToken cancellationToken)
    {
        var component = !activity.StartsWith('.') && !activity.Contains('.')
            ? $"{packageName}/.{activity}"
            : $"{packageName}/{activity}";

        var spec = _supportsAbbExec
            ? $"abb_exec:activity\0start\0-n\0{component}"
            : $"exec:am start -n {component}";

        var (rc, output) = await Task.Run(() => NativeBridge.ExecAdb(_config.AdbPort, spec, 15000), cancellationToken);

        // Tinydroid spawns a new host process when switching apps; that can cleanly close non-follow streams.
        if (rc != 0 && output.Length == 0)
        {
            // Verify runtime is still alive before deciding success/failure.
            if (IsRuntimeRunning())
            {
                _logger.Warn("TinydroidAdapter", $"Launch stream closed during app switch (rc={rc}); runtime remains active.");
                if (_lastPid.HasValue) NativeBridge.ActivateWindow(_lastPid.Value);
                return OperationResult.Ok($"Launched {packageName}.", "Stream closed during runtime app process switch.");
            }
            return OperationResult.Fail(
                "LAUNCH_FAILED",
                "Failed to launch the Android application (runtime disconnected).",
                $"ADB error {rc}");
        }

        if (output.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Exception", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Fail(
                "LAUNCH_FAILED",
                "The runtime reported an error while launching the application.",
                output.Trim());
        }

        if (_lastPid.HasValue) NativeBridge.ActivateWindow(_lastPid.Value);
        return OperationResult.Ok($"Launched {packageName}.", output.Trim());
    }

    public async Task<OperationResult> UninstallApplication(
        string packageName,
        CancellationToken cancellationToken = default)
    {
        if (!SafePackageRegex.IsMatch(packageName))
        {
            return OperationResult.Fail("INVALID_PACKAGE", "Invalid Android package name.");
        }
        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success) return conn;
        }

        var spec = _supportsAbbExec
            ? $"abb_exec:package\0uninstall\0{packageName}"
            : $"exec:pm uninstall {packageName}";
        var (rc, output) = await Task.Run(() => NativeBridge.ExecAdb(_config.AdbPort, spec, 20000), cancellationToken);
        if (rc != 0)
            return OperationResult.Fail("UNINSTALL_FAILED", "Failed to communicate with the runtime.", $"ADB error {rc}");
        if (!output.Contains("Success", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("UNINSTALL_FAILED", "The application could not be uninstalled.", output.Trim());
        return OperationResult.Ok($"Uninstalled {packageName}.");
    }

    public async Task<OperationResult<IReadOnlyList<InstalledAppInfo>>> GetInstalledApplications(
        CancellationToken cancellationToken = default)
    {
        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success)
                return OperationResult<IReadOnlyList<InstalledAppInfo>>.Fail(conn.ErrorCode ?? "ADB_CONNECT_FAILED", conn.UserMessage ?? "ADB unavailable.");
        }

        var spec = _supportsAbbExec
            ? "abb_exec:package\0list\0packages\0-f"
            : "exec:pm list packages -f";
        var (rc, output) = await Task.Run(() => NativeBridge.ExecAdb(_config.AdbPort, spec, 15000), cancellationToken);
        if (rc != 0)
        {
            return OperationResult<IReadOnlyList<InstalledAppInfo>>.Fail("LIST_FAILED", "Could not query installed packages.", $"ADB error {rc}");
        }

        var apps = new List<InstalledAppInfo>();
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rawLine.StartsWith("package:", StringComparison.Ordinal)) continue;
            var rest = rawLine["package:".Length..];
            var eq = rest.LastIndexOf('=');
            if (eq > 0 && eq < rest.Length - 1)
            {
                apps.Add(new InstalledAppInfo(rest[(eq + 1)..], rest[..eq], null));
            }
            else if (rest.Length > 0)
            {
                apps.Add(new InstalledAppInfo(rest, null, null));
            }
        }

        return OperationResult<IReadOnlyList<InstalledAppInfo>>.Ok(apps);
    }

    public async Task<OperationResult<InstalledAppInfo>> GetApplicationMetadata(
        string packageName,
        CancellationToken cancellationToken = default)
    {
        if (!SafePackageRegex.IsMatch(packageName))
            return OperationResult<InstalledAppInfo>.Fail("INVALID_PACKAGE", "Invalid Android package name.");

        if (!_adbConnected)
        {
            var conn = await ConnectADB(cancellationToken);
            if (!conn.Success)
                return OperationResult<InstalledAppInfo>.Fail(conn.ErrorCode ?? "ADB_CONNECT_FAILED", conn.UserMessage ?? "ADB unavailable.");
        }

        var pathSpec = _supportsAbbExec
            ? $"abb_exec:package\0path\0{packageName}"
            : $"exec:pm path {packageName}";
        var (rc, output) = await Task.Run(() => NativeBridge.ExecAdb(_config.AdbPort, pathSpec, 10000), cancellationToken);
        if (rc != 0)
            return OperationResult<InstalledAppInfo>.Fail("METADATA_FAILED", "Could not query package metadata.", $"ADB error {rc}");

        var apkPath = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("package:", StringComparison.Ordinal))?["package:".Length..];
        if (string.IsNullOrWhiteSpace(apkPath))
        {
            return OperationResult<InstalledAppInfo>.Fail("NOT_INSTALLED", $"Package '{packageName}' is not installed.");
        }

        var activity = await ResolveLaunchActivityAsync(packageName);
        return OperationResult<InstalledAppInfo>.Ok(
            new InstalledAppInfo(packageName, apkPath, activity.Success ? activity.Value : null));
    }

    public RuntimeStatusSnapshot GetRuntimeStatus()
    {
        var det = DetectRuntime();
        var running = IsRuntimeRunning();
        return new RuntimeStatusSnapshot(
            RuntimeId: RuntimeId,
            DisplayName: DisplayName,
            Detected: det.Found,
            IsRunning: running,
            AdbConnected: _adbConnected,
            ProcessId: running ? _lastPid : null,
            AdbPort: _config.AdbPort,
            Version: det.Version,
            ExecutablePath: det.ExecutablePath,
            DataDirectoryPath: det.DataDirectoryPath,
            SupportsSplitApk: true,
            SupportsPerAppWindows: false,
            DisplayNote: "Tinydroid exposes a single Android display window and executes one foreground app at a time.");
    }

    /// <summary>
    /// Computes the effective Tinydroid --budget value in MB.
    /// Returns null when packing is disabled in auto mode so Tinydroid is not
    /// capped to a 50 MB cold-page threshold on PCs with ample RAM.
    /// </summary>
    public int? ResolveEffectiveMemoryBudgetMb(HostSystemInfo? host = null)
    {
        if (_config.MemoryBudgetMb >= 24)
            return _config.MemoryBudgetMb;

        if (_config.DisablePack)
            return null;

        host ??= TryQueryHostInfo();
        var profile = (_config.PerformanceProfile ?? "balanced").Trim().ToLowerInvariant();
        bool isUltra = profile is "ultra_lightweight" or "ultra" or "light" or "lightweight";

        if (host is null || host.TotalRamMb < 2048)
            return 50;

        if (isUltra)
        {
            // Keep memory footprint tight (15% of RAM, clamped 256..512 MB) for low-spec / HDD PCs.
            return Math.Clamp((int)(host.TotalRamMb * 0.15), 256, 512);
        }

        // Balanced default: allocate 25% of host RAM (clamped 512 MB .. 4096 MB) on 2 GB+ systems.
        return Math.Clamp((int)(host.TotalRamMb / 4.0), 512, 4096);
    }

    private static HostSystemInfo? TryQueryHostInfo()
    {
        try
        {
            var probe = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return NativeBridge.GetHostSystemInfo(probe);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Applies a per-launch effective config (from WAR-ACL device preferences / graphics
    /// policy / per-app overrides) strictly in memory without overwriting config.json.
    /// </summary>
    public void SetEphemeralLaunchConfig(WarConfig? effectiveConfig) =>
        _ephemeralLaunchConfig = effectiveConfig;

    private void TryApplyConfiguredPriority(uint pid)
    {
        var cfg = _ephemeralLaunchConfig ?? _config;
        var mode = (cfg.ProcessPriority ?? "normal").Trim().ToLowerInvariant();
        if (mode is not ("above_normal" or "high")) return;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            proc.PriorityClass = mode == "high"
                ? System.Diagnostics.ProcessPriorityClass.High
                : System.Diagnostics.ProcessPriorityClass.AboveNormal;
            _logger.Info("TinydroidAdapter", $"Applied process priority '{proc.PriorityClass}' to tinydroid.exe PID {pid}.");
        }
        catch (Exception ex)
        {
            _logger.Warn("TinydroidAdapter", $"Could not set priority '{mode}' on PID {pid}: {ex.Message}");
        }
    }

    private List<string> BuildLaunchArguments(RuntimeDetectionResult det)
    {
        var cfg = _ephemeralLaunchConfig ?? _config;
        // Only pass flags verified in zhinea/tinydroid host/src/main.rs.
        var args = new List<string>
        {
            "--adb",
            cfg.AdbPort.ToString()
        };

        if (cfg.DisableTelemetry) args.Add("--no-stats");
        if (!cfg.EnableNetwork) args.Add("--offline");
        var effectiveBudget = ResolveEffectiveMemoryBudgetMb();
        if (effectiveBudget.HasValue)
        {
            args.Add("--budget");
            args.Add(effectiveBudget.Value.ToString());
        }
        if (cfg.GlMode is "gpu" or "cpu" or "auto")
        {
            args.Add("--gl");
            args.Add(cfg.GlMode);
        }
        if (cfg.GameMode == "on") args.Add("--game");
        else if (cfg.GameMode == "off") args.Add("--no-game");
        if (cfg.DisablePack) args.Add("--no-pack");
        if (cfg.Rgb565) args.Add("--565");
        if (cfg.SafeWrites) args.Add("--safe-writes");
        if (cfg.TargetFps is > 0 and <= 240)
        {
            args.Add("--fps");
            args.Add(cfg.TargetFps.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(cfg.DisplaySize) &&
            Regex.IsMatch(cfg.DisplaySize, @"^\d{3,4}x\d{3,4}$"))
        {
            args.Add("--size");
            args.Add(cfg.DisplaySize);
        }
        if (cfg.DisplayDpi is >= 120 and <= 640)
        {
            args.Add("--dpi");
            args.Add(cfg.DisplayDpi.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(cfg.SharedFolderPath) &&
            Directory.Exists(cfg.SharedFolderPath))
        {
            args.Add("--share");
            args.Add(Path.GetFullPath(cfg.SharedFolderPath));
        }
        if (!string.IsNullOrWhiteSpace(det.SystemImagePath))
        {
            args.Add("--sys");
            args.Add(det.SystemImagePath);
        }
        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath))
        {
            args.Add("--data");
            args.Add(det.DataDirectoryPath);
        }

        return args;
    }

    private async Task<OperationResult<string>> ResolveLaunchActivityAsync(string packageName)
    {
        var spec = _supportsAbbExec
            ? $"abb_exec:package\0resolve-activity\0--brief\0{packageName}"
            : $"exec:cmd package resolve-activity --brief {packageName}";
        var (rc, output) = await Task.Run(() => NativeBridge.ExecAdb(_config.AdbPort, spec, 10000));
        if (rc != 0)
            return OperationResult<string>.Fail("RESOLVE_FAILED", "Could not resolve launch activity.", $"ADB error {rc}");

        // Format: priority line followed by "package/activity"
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines.Reverse())
        {
            if (line.Contains('/'))
            {
                var parts = line.Split('/', 2);
                if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    return OperationResult<string>.Ok(parts[1]);
            }
        }
        return OperationResult<string>.Fail("NO_LAUNCH_ACTIVITY", "No launchable activity found.", output.Trim());
    }

    private static OperationResult ParseInstallOutput(int transportRc, string output)
    {
        var trimmed = output.Trim();
        if (transportRc != 0)
        {
            return OperationResult.Fail(
                "INSTALL_TRANSPORT_FAILED",
                "Installation failed while transferring the APK to the Android runtime.",
                $"ADB transport error {transportRc}: {trimmed}");
        }

        if (trimmed.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Ok("Application installed successfully.", trimmed);
        }

        if (trimmed.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("PACKAGE_CONFLICT", "An app with the same package name is already installed with a different signing key.", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("VERSION_DOWNGRADE", "A newer version of this application is already installed.", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_NO_MATCHING_ABIS", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("UNSUPPORTED_ABI", "The application requires an unsupported Android CPU architecture (Tinydroid requires arm64-v8a).", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_OLDER_SDK", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("UNSUPPORTED_API", "The application requires a newer Android API level than Tinydroid provides (Android 11 / API 30).", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("INSUFFICIENT_STORAGE", "Not enough disk space to install this application.", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_MISSING_SPLIT", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("INCOMPLETE_SPLIT_BUNDLE", "The split APK bundle is incomplete. One or more required split APK files are missing.", trimmed);
        if (trimmed.Contains("INSTALL_FAILED_INVALID_APK", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("INSTALL_PARSE_FAILED", StringComparison.OrdinalIgnoreCase))
            return OperationResult.Fail("INVALID_APK", "The Android package manager rejected this APK as invalid.", trimmed);

        return OperationResult.Fail(
            "INSTALL_FAILED",
            "The Android runtime failed to install this APK. Check the WAR log for details.",
            trimmed);
    }

    private string ResolveDataDir(string runtimeRoot)
    {
        if (!string.IsNullOrWhiteSpace(_config.TinydroidDataPath))
            return Path.GetFullPath(_config.TinydroidDataPath);

        var portableStorage = Path.Combine(runtimeRoot, "storage");
        try
        {
            Directory.CreateDirectory(portableStorage);
            var probe = Path.Combine(portableStorage, ".war_write_test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return portableStorage;
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Tinydroid");
        }
    }

    private static int ComputeTransferTimeoutMs(IReadOnlyList<string> paths, int configuredTimeoutMs)
    {
        try
        {
            long totalBytes = 0;
            foreach (var p in paths)
            {
                if (File.Exists(p)) totalBytes += new FileInfo(p).Length;
            }
            // Allow at least 2 seconds per MB (capped at 15 minutes) so large games/bundles never time out.
            long sizeScaledMs = (totalBytes / (1024L * 1024L)) * 2000L;
            return (int)Math.Clamp(Math.Max(configuredTimeoutMs, sizeScaledMs), configuredTimeoutMs, 15L * 60L * 1000L);
        }
        catch
        {
            return configuredTimeoutMs;
        }
    }

    private static string? ParseVersionFromExeName(string exePath)
    {
        var name = Path.GetFileName(exePath);
        var m = ExeVersionRegex.Match(name);
        if (m.Success) return m.Groups[1].Value;

        try
        {
            var dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var versionFile = Path.Combine(dir, "VERSION.txt");
                if (File.Exists(versionFile))
                {
                    var text = File.ReadAllText(versionFile).Trim();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        catch
        {
        }
        return null;
    }
}
