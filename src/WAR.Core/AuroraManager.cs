using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

public sealed record AuroraStatusReport(
    bool RuntimeDetected,
    bool RuntimeRunning,
    bool AuroraInstalled,
    string? InstalledVersion,
    string? LatestOfficialVersion,
    bool UpdateAvailable,
    string PinnedCertSha256,
    string CompatibilityNote,
    string? Error);

/// <summary>
/// Integrates the genuine official open-source Aurora Store Android app
/// (https://gitlab.com/AuroraOSS/AuroraStore, https://auroraoss.com/) into WAR
/// without bundling it or creating a fake storefront UI.
///
/// Downloads strictly over HTTPS from official AuroraOSS hosts, verifies the
/// APK Signature Scheme v2/v3 cryptographic signature and content digest against
/// the pinned official AuroraOSS certificate fingerprint, installs via the active
/// Android runtime, registers in SQLite (registry.db), and launches the real UI.
/// </summary>
public sealed class AuroraManager
{
    public const string PackageId = "com.aurora.store";
    public const string DefaultActivity = "com.aurora.store.ComposeActivity";
    public const string OfficialWebsite = "https://auroraoss.com/";
    public const string OfficialRepo = "https://gitlab.com/AuroraOSS/AuroraStore";

    public const string RuntimeCompatibilityNote =
        "Aurora Store (minSdk 23, arm64-v8a, no Google Play Services required) is WAR's sole built-in visible app store and is compatible with TinyDroid's Android 11 runtime. " +
        "microG (GmsCore / FakeStore) is NOT bundled because TinyDroid v0.11.5 lacks OS-level signature spoofing (FAKE_PACKAGE_SIGNATURE), persistent cross-app Binder IPC, and /system/priv-app support. " +
        "Note: TinyDroid v0.11.5 ships a slim image (system/app/home.apk only, without AOSP PackageInstaller.apk), so in-app PackageInstaller " +
        "prompts depend on TinyDroid's built-in pm. Run 'WAR.exe --sync-apps' after installing apps to register them and create Windows shortcuts.";

    private readonly RuntimeManager _runtimeManager;
    private readonly APKHandler _apkHandler;
    private readonly AppIntegrationManager _appIntegration;
    private readonly Logger _logger;

    public AuroraManager(
        RuntimeManager runtimeManager,
        APKHandler apkHandler,
        AppIntegrationManager appIntegration,
        Logger logger)
    {
        _runtimeManager = runtimeManager;
        _apkHandler = apkHandler;
        _appIntegration = appIntegration;
        _logger = logger;
    }

    public AuroraStatusReport GetStatus(bool checkRemoteUpdate = true)
    {
        var det = _runtimeManager.ActiveRuntime.DetectRuntime();
        var running = _runtimeManager.ActiveRuntime.IsRuntimeRunning();
        var installedVersion = DetectInstalledVersion(det.DataDirectoryPath);
        bool installed = installedVersion is not null;

        string? latest = null;
        string? err = null;
        if (checkRemoteUpdate)
        {
            var rel = NativeBridge.FetchLatestAuroraRelease();
            if (rel.ErrorCode == 0 && !string.IsNullOrWhiteSpace(rel.Version))
            {
                latest = rel.Version;
            }
            else
            {
                err = rel.ErrorMessage;
            }
        }

        bool updateAvail = installed &&
                           !string.IsNullOrWhiteSpace(latest) &&
                           !string.Equals(installedVersion, latest, StringComparison.OrdinalIgnoreCase);

        return new AuroraStatusReport(
            RuntimeDetected: det.Found,
            RuntimeRunning: running,
            AuroraInstalled: installed,
            InstalledVersion: installedVersion,
            LatestOfficialVersion: latest,
            UpdateAvailable: updateAvail,
            PinnedCertSha256: NativeBridge.GetPinnedAuroraCertSha256(),
            CompatibilityNote: RuntimeCompatibilityNote,
            Error: err);
    }

    public async Task<OperationResult> EnsureInstalledAndLaunchAsync(
        bool forceUpdate,
        bool launchAfter,
        Func<IpcStatusMessage, Task> reportStatus,
        CancellationToken cancellationToken)
    {
        var runtime = _runtimeManager.ActiveRuntime;
        var det = runtime.DetectRuntime();
        if (!det.Found)
        {
            var msg = det.ErrorMessage ?? "Embedded Android runtime (Android.engine\\tinydroid.exe) is missing.";
            await ReportFail(reportStatus, "RUNTIME_MISSING", msg);
            return OperationResult.Fail("RUNTIME_MISSING", msg);
        }

        var warExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
        string? installedVersion = DetectInstalledVersion(det.DataDirectoryPath);
        bool needInstall = installedVersion is null || forceUpdate;

        if (needInstall)
        {
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = "Aurora Store",
                Status = "checking",
                Progress = null,
                Message = forceUpdate
                    ? "Checking official Aurora Store updates..."
                    : "Fetching official Aurora Store release...",
                CanCancel = true
            });

            NativeBridge.war_aurora_reset_cancel();
            NativeBridge.war_apk_preflight_reset_cancel();
            using var cancelReg = cancellationToken.Register(() =>
            {
                NativeBridge.war_aurora_request_cancel();
                NativeBridge.war_apk_preflight_request_cancel();
                NativeBridge.war_adb_request_cancel();
            });

            var rel = await Task.Run(NativeBridge.FetchLatestAuroraRelease, cancellationToken);
            if (rel.ErrorCode != 0 || string.IsNullOrWhiteSpace(rel.DownloadUrl))
            {
                var msg = string.IsNullOrWhiteSpace(rel.ErrorMessage)
                    ? "Could not contact official Aurora Store servers (network unavailable)."
                    : rel.ErrorMessage;
                await ReportFail(reportStatus, "NETWORK_ERROR", msg);
                return OperationResult.Fail("NETWORK_ERROR", msg);
            }

            if (forceUpdate && installedVersion is not null &&
                string.Equals(installedVersion, rel.Version, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Info("AuroraManager", $"Aurora Store is already up to date (v{installedVersion}).");
                if (!launchAfter)
                {
                    await reportStatus(new IpcStatusMessage
                    {
                        Operation = "install",
                        File = "Aurora Store",
                        Status = "completed",
                        Progress = 100,
                        Message = $"Aurora Store v{installedVersion} is already up to date.",
                        CanCancel = false
                    });
                    return OperationResult.Ok($"Aurora Store v{installedVersion} is already up to date.");
                }
                needInstall = false;
            }

            if (needInstall)
            {
                var tempDir = NativeBridge.CreateSecureTempDir("aurora");
                if (string.IsNullOrWhiteSpace(tempDir))
                {
                    var msg = "Could not create a secure temporary folder for Aurora Store download.";
                    await ReportFail(reportStatus, "STORAGE_ERROR", msg);
                    return OperationResult.Fail("STORAGE_ERROR", msg);
                }

                try
                {
                    var apkPath = Path.Combine(tempDir, $"AuroraStore-{rel.Version}.apk");
                    _logger.Info("AuroraManager", $"Downloading official Aurora Store v{rel.Version} from {rel.DownloadUrl}");

                    int lastPct = -1;
                    var dlRes = await Task.Run(() =>
                        NativeBridge.DownloadAuroraApk(rel.DownloadUrl, apkPath, (got, total) =>
                        {
                            if (total == 0) return;
                            int pct = (int)Math.Clamp((got * 100UL) / total, 0UL, 99UL);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                _ = reportStatus(new IpcStatusMessage
                                {
                                    Operation = "install",
                                    File = $"AuroraStore-{rel.Version}.apk",
                                    AppName = "Aurora Store",
                                    Status = "checking",
                                    Progress = pct,
                                    Message = $"Downloading official Aurora Store v{rel.Version}...",
                                    CanCancel = true
                                });
                            }
                        }), CancellationToken.None);

                    if (cancellationToken.IsCancellationRequested || dlRes.ErrorCode == 1223)
                    {
                        await reportStatus(new IpcStatusMessage
                        {
                            Operation = "install",
                            File = "Aurora Store",
                            Status = "cancelled",
                            Progress = null,
                            Message = "Aurora Store setup cancelled.",
                            CanCancel = false
                        });
                        return OperationResult.Cancelled();
                    }

                    if (dlRes.ErrorCode != 0)
                    {
                        var msg = string.IsNullOrWhiteSpace(dlRes.ErrorMessage)
                            ? "Failed to download official Aurora Store."
                            : dlRes.ErrorMessage;
                        await ReportFail(reportStatus, "DOWNLOAD_FAILED", msg);
                        return OperationResult.Fail("DOWNLOAD_FAILED", msg);
                    }

                    // Mandatory cryptographic APK Signature Scheme v2/v3 verification against pinned AuroraOSS cert.
                    await reportStatus(new IpcStatusMessage
                    {
                        Operation = "install",
                        File = $"AuroraStore-{rel.Version}.apk",
                        AppName = "Aurora Store",
                        Status = "checking",
                        Progress = null,
                        Message = "Verifying Aurora Store official signature...",
                        CanCancel = true
                    });

                    var pinned = NativeBridge.GetPinnedAuroraCertSha256();
                    var sigRes = await Task.Run(() => NativeBridge.VerifyApkV2Signature(apkPath, pinned), cancellationToken);
                    if (sigRes.ErrorCode != 0)
                    {
                        var msg = string.IsNullOrWhiteSpace(sigRes.ErrorMessage)
                            ? "Aurora Store APK signature verification failed. Installation aborted for security."
                            : sigRes.ErrorMessage;
                        _logger.Error("AuroraManager", $"Signature check failed: {msg} (got={sigRes.CertSha256Hex}, expected={pinned})");
                        await ReportFail(reportStatus, "INVALID_SIGNATURE", msg);
                        return OperationResult.Fail("INVALID_SIGNATURE", msg, $"got={sigRes.CertSha256Hex}");
                    }
                    _logger.Info("AuroraManager", $"Verified official AuroraOSS v2/v3 signature: {sigRes.CertSha256Hex}");

                    var meta = _apkHandler.InspectApk(apkPath);
                    if (!meta.IsValid || !string.Equals(meta.PackageName, PackageId, StringComparison.Ordinal))
                    {
                        var msg = meta.ValidationError ?? "Downloaded package is not the genuine Aurora Store APK.";
                        await ReportFail(reportStatus, "INVALID_APK", msg);
                        return OperationResult.Fail("INVALID_APK", msg);
                    }

                    await reportStatus(new IpcStatusMessage
                    {
                        Operation = "install",
                        File = meta.FileName,
                        AppName = "Aurora Store",
                        Status = "starting_runtime",
                        Progress = null,
                        Message = "Starting Android runtime...",
                        CanCancel = true
                    });

                    var startRes = await runtime.StartRuntime(cancellationToken);
                    if (!startRes.Success)
                    {
                        await ReportFail(reportStatus, startRes.ErrorCode ?? "RUNTIME_START_FAILED",
                            startRes.UserMessage ?? "Failed to start Android runtime.");
                        return startRes;
                    }

                    var connRes = await runtime.ConnectADB(cancellationToken);
                    if (!connRes.Success)
                    {
                        await ReportFail(reportStatus, connRes.ErrorCode ?? "ADB_CONNECT_FAILED",
                            connRes.UserMessage ?? "Failed to connect to Android runtime.");
                        return connRes;
                    }

                    var installRes = await runtime.InstallAPK(
                        apkPath,
                        replaceExisting: true,
                        progress: new Progress<int?>(pct =>
                        {
                            _ = reportStatus(new IpcStatusMessage
                            {
                                Operation = "install",
                                File = meta.FileName,
                                AppName = "Aurora Store",
                                Status = "installing",
                                Progress = pct,
                                Message = pct is null ? "Finalizing Aurora Store installation..." : "Installing Aurora Store...",
                                CanCancel = pct is not null
                            });
                        }),
                        cancellationToken: cancellationToken);

                    if (!installRes.Success)
                    {
                        await ReportFail(reportStatus, installRes.ErrorCode ?? "INSTALL_FAILED",
                            installRes.UserMessage ?? "Failed to install Aurora Store.");
                        return installRes;
                    }

                    var saved = _appIntegration.SaveAppAndCreateShortcut(meta, warExe, launchArgsOverride: "--aurora");
                    AppRegistry.UpsertFromInstall(meta, saved.IconPath, meta.LaunchActivity ?? DefaultActivity, "aurora_official");
                    _logger.Info("AuroraManager", $"Installed official Aurora Store v{meta.VersionName}.");
                }
                finally
                {
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }
            }
        }

        if (launchAfter)
        {
            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = "Aurora Store",
                AppName = "Aurora Store",
                Status = "starting_runtime",
                Progress = null,
                Message = "Starting Android runtime...",
                CanCancel = false
            });

            var startRes = await runtime.StartRuntime(cancellationToken);
            if (!startRes.Success)
            {
                await ReportFail(reportStatus, startRes.ErrorCode ?? "RUNTIME_START_FAILED",
                    startRes.UserMessage ?? "Failed to start Android runtime.");
                return startRes;
            }
            var connRes = await runtime.ConnectADB(cancellationToken);
            if (!connRes.Success)
            {
                await ReportFail(reportStatus, connRes.ErrorCode ?? "ADB_CONNECT_FAILED",
                    connRes.UserMessage ?? "Failed to connect to Android runtime.");
                return connRes;
            }

            await reportStatus(new IpcStatusMessage
            {
                Operation = "install",
                File = "Aurora Store",
                AppName = "Aurora Store",
                Status = "launching",
                Progress = null,
                Message = "Opening Aurora Store...",
                CanCancel = false
            });

            var saved = AppIntegrationManager.LoadAppRecord(PackageId);
            _appIntegration.LaunchWindowBrander("Aurora Store", saved?.IconPath, initialWaitSeconds: 30);
            var launchRes = await runtime.LaunchApplication(PackageId, saved?.LaunchActivity ?? DefaultActivity, cancellationToken);
            if (!launchRes.Success)
            {
                await ReportFail(reportStatus, launchRes.ErrorCode ?? "LAUNCH_FAILED",
                    launchRes.UserMessage ?? "Failed to launch Aurora Store.");
                return launchRes;
            }
        }

        await reportStatus(new IpcStatusMessage
        {
            Operation = "install",
            File = "Aurora Store",
            AppName = "Aurora Store",
            Status = "completed",
            Progress = 100,
            Message = launchAfter ? "Aurora Store is running." : "Aurora Store is up to date.",
            CanCancel = false
        });
        return OperationResult.Ok("Aurora Store ready.");
    }

    private static string? DetectInstalledVersion(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return null;
        try
        {
            var metaFile = Path.Combine(dataDir, "data", "system", "apps", $"data-app-{PackageId}.apk.txt");
            if (File.Exists(metaFile))
            {
                var lines = File.ReadAllLines(metaFile);
                if (lines.Length >= 5 && !string.IsNullOrWhiteSpace(lines[4]))
                    return lines[4].Trim();
                return "installed";
            }
            var apkFile = Path.Combine(dataDir, "data", "app", $"{PackageId}.apk");
            if (File.Exists(apkFile)) return "installed";
        }
        catch
        {
        }
        return null;
    }

    private async Task ReportFail(Func<IpcStatusMessage, Task> reportStatus, string code, string message)
    {
        _logger.Error("AuroraManager", $"[{code}] {message}");
        await reportStatus(new IpcStatusMessage
        {
            Operation = "install",
            File = "Aurora Store",
            AppName = "Aurora Store",
            Status = "failed",
            Progress = null,
            Message = message,
            ErrorCode = code,
            CanCancel = false
        });
    }
}
