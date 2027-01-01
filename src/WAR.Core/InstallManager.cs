using System.Collections.Concurrent;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Orchestrates the complete APK double-click workflow:
/// validate -> inspect -> check compatibility & RAM -> start/reuse runtime ->
/// connect ADB -> install with truthful progress -> resolve & launch -> close UI.
/// </summary>
public sealed class InstallManager
{
    private readonly RuntimeManager _runtimeManager;
    private readonly APKHandler _apkHandler;
    private readonly Logger _logger;
    private readonly AppIntegrationManager? _appIntegration;
    private readonly ConcurrentQueue<string> _queue = new();

    public InstallManager(
        RuntimeManager runtimeManager,
        APKHandler apkHandler,
        Logger logger,
        AppIntegrationManager? appIntegration = null)
    {
        _runtimeManager = runtimeManager;
        _apkHandler = apkHandler;
        _logger = logger;
        _appIntegration = appIntegration;
    }

    public void Enqueue(string apkPath) => _queue.Enqueue(apkPath);

    public bool TryDequeue(out string? apkPath) => _queue.TryDequeue(out apkPath);

    public async Task<OperationResult> InstallAndLaunchAsync(
        string apkPath,
        bool autoLaunch,
        Func<IpcStatusMessage, Task> reportStatus,
        CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(apkPath ?? string.Empty);
        var runtime = _runtimeManager.ActiveRuntime;
        string? warningBanner = null;
        string? previewIconPath = null;
        PreparedInstallPackage? prepared = null;

        try
        {
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = fileName,
                Status = "starting",
                Progress = null,
                Message = "Starting WAR...",
                CanCancel = true
            });

            cancellationToken.ThrowIfCancellationRequested();

            // 1. Inspect and validate untrusted APK (or extract split bundle / discover sibling splits).
            var isBundle = SplitBundleHandler.IsBundleExtension(apkPath);
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = fileName,
                Status = "checking",
                Progress = null,
                Message = isBundle
                    ? "Extracting and validating split bundle..."
                    : "Validating APK integrity and metadata...",
                CanCancel = true
            });

            // Run preflight & SHA-256 hashing asynchronously with live progress and instant cancel.
            NativeBridge.war_apk_preflight_reset_cancel();
            using var preflightCancelReg = cancellationToken.Register(NativeBridge.war_apk_preflight_request_cancel);

            int lastHashPct = -1;
            Action<ulong, ulong> hashProgress = (done, total) =>
            {
                if (total == 0) return;
                int pct = (int)Math.Clamp((done * 100UL) / total, 0UL, 99UL);
                if (pct != lastHashPct)
                {
                    lastHashPct = pct;
                    _ = reportStatus(new IpcStatusMessage
                    {
                        Operation = "install",
                        File = fileName,
                        Status = "checking",
                        Progress = pct,
                        Message = $"Validating APK integrity ({pct}%)...",
                        CanCancel = true
                    });
                }
            };

            int lastExtractPct = -1;
            Action<ulong, ulong, string> extractProgress = (done, total, entryName) =>
            {
                if (total == 0) return;
                int pct = (int)Math.Clamp((done * 100UL) / total, 0UL, 99UL);
                if (pct != lastExtractPct)
                {
                    lastExtractPct = pct;
                    _ = reportStatus(new IpcStatusMessage
                    {
                        Operation = "install",
                        File = fileName,
                        Status = "checking",
                        Progress = pct,
                        Message = $"Extracting split bundle ({pct}%): {entryName}",
                        CanCancel = true
                    });
                }
            };

            string? prepError;
            (prepared, prepError) = await Task.Run(
                () => SplitBundleHandler.PrepareForInstall(
                    apkPath!,
                    _apkHandler,
                    _logger,
                    onHashProgress: hashProgress,
                    onExtractProgress: extractProgress,
                    cancellationToken: cancellationToken),
                CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            if (prepared is null)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                var errCode = prepError is not null &&
                              (prepError.Contains("missing base.apk", StringComparison.OrdinalIgnoreCase) ||
                               prepError.Contains("split APK part", StringComparison.OrdinalIgnoreCase) ||
                               prepError.Contains("missing split", StringComparison.OrdinalIgnoreCase))
                    ? "INCOMPLETE_SPLIT_BUNDLE"
                    : "INVALID_APK";
                return await FailAndReport(
                    reportStatus,
                    fileName,
                    errCode,
                    prepError ?? "Invalid APK file.",
                    prepError);
            }

            var apk = prepared.EffectiveApk;
            var previewIconDir = NativeBridge.CreateSecureTempDir("icon");
            if (!string.IsNullOrWhiteSpace(previewIconDir))
            {
                previewIconPath = AppIntegrationManager.ExtractPreviewIcon(apk.FilePath, apk.IconEntryPath, previewIconDir);
            }
            // Show the real APK app name and icon immediately after loading the package.
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = previewIconPath,
                Status = "checking",
                Progress = null,
                Message = $"Checking compatibility for {apk.ApplicationName}...",
                CanCancel = true
            });
            var splitSummary = prepared.FormatSplitSummary();
            _logger.Info("InstallManager",
                $"Inspected '{apk.FileName}': pkg={apk.PackageName}, app='{apk.ApplicationName}', " +
                $"ver={apk.VersionName} ({apk.VersionCode}), minSdk={apk.MinSdkVersion?.ToString() ?? "?"}, " +
                $"abis=[{string.Join(",", apk.SupportedAbis)}], size={apk.FileSizeBytes}B, " +
                $"layout='{splitSummary}', standalone={prepared.IsStandaloneApk}, " +
                $"splits={prepared.IncludedSplits.Count}, missing={prepared.MissingRequiredSplits.Count}, obbs={prepared.ObbFiles.Count}, " +
                $"sha256={apk.Sha256Hex[..Math.Min(12, apk.Sha256Hex.Length)]}...");
            SplitBundleHandler.LogSelectedAbiDetails(_logger, apk);

            // Never attempt to install an incomplete split bundle.
            if (prepared.IsIncomplete)
            {
                bool missingAbi = apk.RequiresAbiSplit && apk.SupportedAbis.Count == 0;
                var errCode = missingAbi ? "MISSING_NATIVE_SPLIT" : "INCOMPLETE_SPLIT_BUNDLE";
                var missingList = string.Join("; ", prepared.MissingRequiredSplits);
                var userMsg = missingAbi && prepared.MissingRequiredSplits.Count == 1
                    ? $"This APK ({apk.FileName}) is only the base of a split bundle and contains no native libraries (lib/*.so). Missing {missingList}. Install the complete .xapk/.apks bundle or place all split APK files in the same folder."
                    : $"Incomplete split bundle for {apk.ApplicationName} ({apk.PackageName}). Missing required split(s): {missingList}. Install the complete .xapk/.apks bundle or place all split APK files in the same folder.";
                return await FailAndReport(
                    reportStatus,
                    fileName,
                    errCode,
                    userMsg,
                    $"missing=[{missingList}] | requiredSplitTypes='{apk.RequiredSplitTypes ?? ""}'",
                    warningBanner,
                    apk.ApplicationName,
                    ApkCompatibilityStatus.Unsupported,
                    previewIconPath);
            }

            // 2. Detect runtime.
            var detection = runtime.DetectRuntime();
            if (!detection.Found)
            {
                return await FailAndReport(
                    reportStatus,
                    fileName,
                    "RUNTIME_MISSING",
                    detection.ErrorMessage ?? "Android runtime is not installed.",
                    detection.ErrorMessage);
            }

            // 3. Run WAR Compatibility Engine (host + graphics + Android API + ELF + Google Services + anti-cheat transparency).
            var host = _runtimeManager.QueryHostInfo();
            var graphics = NativeBridge.ProbeGraphics();
            var compatReport = CompatibilityEngine.EvaluatePackage(
                runtime, host, apk, graphics,
                inspectElfDependencies: true,
                includeLogAudit: false,
                allApkPaths: prepared.ApkPaths);

            _logger.Info("CompatibilityEngine",
                $"Status for '{apk.PackageName}': {compatReport.Status} — {compatReport.Summary} " +
                $"(GL={graphics.GlVersion}, GLES3_offload={graphics.SupportsGles3Offload}, Vulkan={graphics.VulkanAvailable}, " +
                $"GMS_req={compatReport.GoogleServices.AppUsesGoogleServices}, AntiCheat={compatReport.AntiCheat.Detected}).");

            if (compatReport.Warnings.Count > 0)
            {
                // Prefer anti-cheat or Play Integrity notice first so users always see critical warnings.
                warningBanner = compatReport.AntiCheat.Detected
                    ? compatReport.AntiCheat.WarningMessage
                    : compatReport.Warnings[0];
                foreach (var w in compatReport.Warnings) _logger.Warn("CompatibilityEngine", w);
            }
            if (compatReport.Status == ApkCompatibilityStatus.Unsupported || compatReport.Blockers.Count > 0)
            {
                var firstErr = compatReport.Blockers[0];
                var tdLog = string.IsNullOrWhiteSpace(detection.DataDirectoryPath)
                    ? string.Empty
                    : $" | runtime_log={Path.Combine(detection.DataDirectoryPath, "tinydroid.log")}";
                return await FailAndReport(
                    reportStatus,
                    fileName,
                    apk.RequiresAbiSplit && apk.SupportedAbis.Count == 0 ? "MISSING_NATIVE_SPLIT" : "INCOMPATIBLE",
                    firstErr,
                    string.Join(" | ", compatReport.Blockers) + tdLog,
                    warningBanner,
                    apk.ApplicationName,
                    compatReport.Status,
                    previewIconPath);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Apply WAR-ACL device preferences & real graphics fallback policy strictly in memory.
            if (runtime is WAR.Runtime.Adapters.TinydroidRuntimeAdapter tdAdapter)
            {
                var devCfg = AndroidCompatLayer.LoadDeviceConfig(_logger);
                var effCfg = AndroidCompatLayer.ApplyDeviceConfigForLaunch(
                    _runtimeManager.Config, devCfg, graphics, host.TotalRamBytes, apk.PackageName);
                tdAdapter.SetEphemeralLaunchConfig(effCfg);
            }

            // 4. Start runtime if stopped (reuses existing instance otherwise).
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = previewIconPath,
                Status = "starting_runtime",
                Progress = null,
                Message = runtime.IsRuntimeRunning()
                    ? "Using running Android runtime..."
                    : "Starting Android runtime...",
                Warning = warningBanner,
                CompatStatus = compatReport.Status,
                CanCancel = true
            });

            var startResult = await runtime.StartRuntime(cancellationToken);
            if (!startResult.Success)
            {
                return await FailAndReport(
                    reportStatus,
                    apk.FileName,
                    startResult.ErrorCode ?? "RUNTIME_START_FAILED",
                    startResult.UserMessage ?? "Failed to start Android runtime.",
                    startResult.DiagnosticDetail,
                    warningBanner,
                    apk.ApplicationName,
                    iconPath: previewIconPath);
            }

            // Keep raw runtime window minimized while WAR Installer displays progress.
            _appIntegration?.MinimizeRuntimeWindow();

            cancellationToken.ThrowIfCancellationRequested();

            // 5. Connect loopback ADB.
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = previewIconPath,
                Status = "connecting",
                Progress = null,
                Message = "Connecting to runtime...",
                Warning = warningBanner,
                CanCancel = true
            });

            var connectResult = await runtime.ConnectADB(cancellationToken);
            if (!connectResult.Success)
            {
                return await FailAndReport(
                    reportStatus,
                    apk.FileName,
                    connectResult.ErrorCode ?? "ADB_CONNECT_FAILED",
                    connectResult.UserMessage ?? "Could not connect to runtime ADB endpoint.",
                    connectResult.DiagnosticDetail,
                    warningBanner,
                    apk.ApplicationName,
                    iconPath: previewIconPath);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 6. Check if already installed (update vs fresh install message).
            var existing = await runtime.GetApplicationMetadata(apk.PackageName, cancellationToken);
            bool isUpdate = existing.Success && existing.Value is not null;

            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = previewIconPath,
                Status = "installing",
                Progress = null,
                Message = prepared.IsSplitInstall
                    ? (isUpdate ? $"Updating {apk.ApplicationName} ({splitSummary})..." : $"Installing {apk.ApplicationName} ({splitSummary})...")
                    : (isUpdate ? $"Updating {apk.ApplicationName}..." : $"Installing {apk.ApplicationName}..."),
                Warning = warningBanner,
                CanCancel = true
            });

            // Synchronous callback wrapper preserves ordering without flooding the pipe.
            int? lastSent = int.MinValue;
            var progress = new Progress<int?>(pct =>
            {
                if (pct == lastSent) return;
                lastSent = pct;
                _ = reportStatus(new IpcStatusMessage
                {
                    Operation = "install",
                    File = apk.FileName,
                    AppName = apk.ApplicationName,
                    IconPath = previewIconPath,
                    Status = "installing",
                    Progress = pct,
                    Message = pct is null
                        ? "Finalizing package installation..."
                        : (prepared.IsSplitInstall
                            ? (isUpdate ? "Updating split package..." : "Installing split package...")
                            : (isUpdate ? "Updating package..." : "Installing package...")),
                    Warning = warningBanner,
                    CanCancel = pct is not null
                });
            });

            var installResult = prepared.IsSplitInstall
                ? await runtime.InstallSplitAPK(
                    prepared.ApkPaths,
                    replaceExisting: true,
                    progress: progress,
                    cancellationToken: cancellationToken)
                : await runtime.InstallAPK(
                    apk.FilePath,
                    replaceExisting: true,
                    progress: progress,
                    cancellationToken: cancellationToken);

            if (installResult.IsCancelled)
            {
                await reportStatus(new IpcStatusMessage
                {
                    Operation = "install",
                    File = apk.FileName,
                    AppName = apk.ApplicationName,
                    IconPath = previewIconPath,
                    Status = "cancelled",
                    Progress = null,
                    Message = "Installation cancelled.",
                    CanCancel = false
                });
                return installResult;
            }

            if (!installResult.Success)
            {
                return await FailAndReport(
                    reportStatus,
                    apk.FileName,
                    installResult.ErrorCode ?? "INSTALL_FAILED",
                    installResult.UserMessage ?? "APK installation failed.",
                    installResult.DiagnosticDetail,
                    warningBanner,
                    apk.ApplicationName,
                    iconPath: previewIconPath);
            }

            // 7. Confirm registered package metadata, save icon, and create Desktop & Start Menu shortcuts.
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = previewIconPath,
                Status = "registering",
                Progress = null,
                Message = "Registering application and creating shortcuts...",
                Warning = warningBanner,
                CanCancel = false
            });

            var registered = await runtime.GetApplicationMetadata(apk.PackageName, cancellationToken);
            // Prefer Android package manager's resolved launcher activity over static AXML parsing
            // (handles disabled activities and activity-alias entries reliably for games).
            var resolvedActivity = registered.Value?.LaunchActivity ?? apk.LaunchActivity;

            if (prepared.ObbFiles.Count > 0)
            {
                var copied = SplitBundleHandler.CopyObbFilesIfAny(prepared, detection.DataDirectoryPath, _logger);
                _logger.Info("InstallManager", $"Copied {copied}/{prepared.ObbFiles.Count} OBB file(s) for '{apk.PackageName}'.");
            }

            bool isHiddenPackage = AppRegistry.IsHiddenBackgroundPackage(apk.PackageName);
            SavedAppRecord? savedRecord = null;
            if (isHiddenPackage)
            {
                _logger.Info("InstallManager",
                    $"Skipping Desktop/Start Menu shortcuts and app registry entry for hidden background package '{apk.PackageName}'.");
            }
            else
            {
                if (_appIntegration is not null)
                {
                    var warExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                    savedRecord = _appIntegration.SaveAppAndCreateShortcut(
                        apk with { LaunchActivity = resolvedActivity },
                        warExe);
                }
                AppRegistry.UpsertFromInstall(
                    apk,
                    savedRecord?.IconPath,
                    resolvedActivity,
                    prepared.IsBundle ? "local_bundle" : "local_apk");
            }

            // 8. Launch in branded app window (real live runtime window with app title & icon).
            if (autoLaunch && !isHiddenPackage)
            {
                await reportStatus(new IpcStatusMessage
                {
                    Operation = "install",
                    File = apk.FileName,
                    AppName = apk.ApplicationName,
                    IconPath = savedRecord?.IconPath ?? previewIconPath,
                    Status = "launching",
                    Progress = null,
                    Message = $"Launching {apk.ApplicationName}...",
                    Warning = warningBanner,
                    CanCancel = false
                });

                _appIntegration?.LaunchWindowBrander(apk.ApplicationName, savedRecord?.IconPath, initialWaitSeconds: 30, packageName: apk.PackageName);

                var launchResult = await runtime.LaunchApplication(apk.PackageName, resolvedActivity, cancellationToken);
                if (!launchResult.Success)
                {
                    _logger.Warn("InstallManager",
                        $"Installed '{apk.PackageName}' but launch failed: {launchResult.UserMessage} | {launchResult.DiagnosticDetail}");
                    return await FailAndReport(
                        reportStatus,
                        apk.FileName,
                        launchResult.ErrorCode ?? "LAUNCH_FAILED",
                        $"Installed {apk.ApplicationName}, but failed to launch it: {launchResult.UserMessage}",
                        launchResult.DiagnosticDetail,
                        warningBanner,
                        apk.ApplicationName,
                        iconPath: savedRecord?.IconPath ?? previewIconPath);
                }
            }

            _logger.Info("InstallManager", $"Completed install+launch workflow for '{apk.PackageName}'.");
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = apk.FileName,
                AppName = apk.ApplicationName,
                IconPath = savedRecord?.IconPath ?? previewIconPath,
                Status = "completed",
                Progress = 100,
                Message = isHiddenPackage
                    ? $"{apk.ApplicationName} installed (hidden background package; no shortcut created)."
                    : (autoLaunch ? $"{apk.ApplicationName} is running." : $"{apk.ApplicationName} installed."),
                Warning = warningBanner,
                CompatStatus = compatReport.Status,
                CanCancel = false
            });

            return OperationResult.Ok($"{apk.ApplicationName} installed successfully.");
        }
        catch (OperationCanceledException)
        {
            _logger.Info("InstallManager", $"Installation cancelled for '{fileName}'.");
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = fileName,
                Status = "cancelled",
                Progress = null,
                Message = "Installation cancelled.",
                CanCancel = false
            });
            return OperationResult.Cancelled();
        }
        catch (Exception ex)
        {
            _logger.Error("InstallManager", $"Unexpected error during installation of '{fileName}'", ex);
            return await FailAndReport(
                reportStatus,
                fileName,
                "UNEXPECTED_ERROR",
                "An unexpected error occurred during installation. Diagnostic details were saved to the WAR log.",
                ex.ToString(),
                warningBanner);
        }
        finally
        {
            prepared?.Dispose();
        }
    }

    private async Task<OperationResult> FailAndReport(
        Func<IpcStatusMessage, Task> reportStatus,
        string fileName,
        string errorCode,
        string userMessage,
        string? diagnosticDetail = null,
        string? warning = null,
        string? appName = null,
        string? compatStatus = null,
        string? iconPath = null)
    {
        _logger.Error("InstallManager", $"[{errorCode}] {userMessage}" +
            (string.IsNullOrEmpty(diagnosticDetail) ? "" : $" | {diagnosticDetail}"));

        await reportStatus(new IpcStatusMessage
        {
            Operation = "install",
            File = fileName,
            AppName = appName,
            IconPath = iconPath,
            Status = "failed",
            Progress = null,
            Message = userMessage,
            ErrorCode = errorCode,
            Warning = warning,
            CompatStatus = compatStatus,
            CanCancel = false
        });

        return OperationResult.Fail(errorCode, userMessage, diagnosticDetail);
    }
}
