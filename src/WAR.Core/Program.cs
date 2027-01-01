using System.Runtime.InteropServices;
using System.Text.Json;
using WAR.Core.Models;

namespace WAR.Core;

internal static class Program
{
    private const string QueuePipeName = "WAR.Queue.Control";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private static bool _consoleAttached;
    private static bool _consoleBindAttempted;

    private const int AttachParentProcess = -1;
    private const uint MbIconError = 0x00000010;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbIconInfo = 0x00000040;
    private const uint MbYesNo = 0x00000004;
    private const uint MbDefButton2 = 0x00000100;
    private const int IdYes = 6;

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        using var logger = new Logger();
        var runtimeManager = new RuntimeManager(logger);
        var apkHandler = new APKHandler(logger);
        var processManager = new ProcessManager(logger);
        var appIntegration = new AppIntegrationManager(logger);
        var installManager = new InstallManager(runtimeManager, apkHandler, logger, appIntegration);

        if (args.Length == 0)
        {
            // No dashboard / main UI by design. Show concise status guidance.
            ShowInfo("WAR runs automatically when you double-click an .apk, .xapk, .apks, or .apkm file.\n\nUse 'WAR.exe --help' from a terminal for setup and diagnostic options.");
            return 0;
        }

        // Parse CLI commands cleanly (no arbitrary shell execution).
        var first = args[0];
        if (first.StartsWith("-", StringComparison.Ordinal))
        {
            EnsureConsoleBound();
        }
        switch (first.ToLowerInvariant())
        {
            case "--help":
            case "-h":
                WriteConsole(GetHelpText());
                return 0;

            case "--version":
            case "--v":
            case "-v":
                WriteConsole($"WAR v{DiagnosticsEngine.WarVersion} ({DiagnosticsEngine.ReleaseTitle}) — Paras Tech Industries");
                return 0;

            case "--info":
                return HandleInfoCommand(runtimeManager, logger, args);

            case "--android":
                return await HandleAndroidCommandAsync(runtimeManager, appIntegration, logger);

            case "--test":
                return HandleSelfTestCommand(runtimeManager, logger);

            case "--update":
                return await HandleUpdateCommandAsync(args, logger);

            case "--runtimes":
            {
                var winStatus = runtimeManager.GetStatus();
                var wnrHw = NativeRuntimeManager.AssessHardware();
                WriteConsole(JsonSerializer.Serialize(new
                {
                    war_version = DiagnosticsEngine.WarVersion,
                    developer = "Paras Tech Industries",
                    runtimes = new object[]
                    {
                        new
                        {
                            id = "war-windows-runtime",
                            name = "A. WAR Windows Runtime",
                            architecture = "Windows Host -> WAR Core -> WAR-ACL -> Tinydroid -> Android Apps",
                            status = winStatus.Detected ? "ready" : "runtime_missing",
                            runtime_version = winStatus.Version,
                            recommended_for = "Lightweight Windows-integrated APK/bundle installs (no reboot required)."
                        },
                        new
                        {
                            id = "war-native-runtime",
                            name = "B. WAR Native Runtime (WNR — Experimental)",
                            architecture = NativeRuntimeManager.ArchitectureFlow,
                            status = "experimental_bare_metal_external_os",
                            bundled_os = false,
                            recommended_os = wnrHw.RecommendedOsId,
                            physical_boot_tested = false,
                            recommended_for = "Evaluating a genuine user-supplied Android-x86/Bliss OS boot via USB or manual dual-boot."
                        }
                    }
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--wnr-status":
            {
                var hw = NativeRuntimeManager.AssessHardware();
                WriteConsole(JsonSerializer.Serialize(new
                {
                    architecture = NativeRuntimeManager.ArchitectureName,
                    experimental = true,
                    bundled_os = false,
                    modifies_partitions_automatically = false,
                    spoofs_hardware_identity = false,
                    boot_tested_on_physical_hardware = false,
                    recommended_os = hw.RecommendedOsId,
                    reason = hw.RecommendedOsReason,
                    summary = hw.CompatibilitySummary,
                    warnings = hw.Warnings
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--wnr-hw":
            {
                var hw = NativeRuntimeManager.AssessHardware();
                WriteConsole(JsonSerializer.Serialize(hw, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--wnr-catalog":
            {
                WriteConsole(JsonSerializer.Serialize(new
                {
                    note = "WAR does NOT bundle third-party OS ISOs. Review each project's license before downloading.",
                    candidates = NativeRuntimeManager.GetOsCatalog()
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--wnr-verify-iso":
            {
                if (args.Length < 2)
                {
                    WriteConsole("Usage: WAR.exe --wnr-verify-iso <file.iso> [--sha256 <hex>]");
                    return 2;
                }
                string? expected = null;
                for (int i = 2; i < args.Length - 1; i++)
                {
                    if (args[i].Equals("--sha256", StringComparison.OrdinalIgnoreCase))
                        expected = args[i + 1];
                }
                var res = NativeRuntimeManager.VerifyIsoImage(args[1], expected);
                WriteConsole(JsonSerializer.Serialize(res, new JsonSerializerOptions { WriteIndented = true }));
                return res.Valid ? 0 : 1;
            }

            case "--wnr-diagnostics":
            {
                string? isoPath = args.Length >= 2 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
                string? expected = null;
                for (int i = 1; i < args.Length - 1; i++)
                {
                    if (args[i].Equals("--sha256", StringComparison.OrdinalIgnoreCase))
                        expected = args[i + 1];
                }
                var diag = NativeRuntimeManager.GenerateDiagnosticReport(logger, isoPath, expected);
                WriteConsole(JsonSerializer.Serialize(new
                {
                    war_version = DiagnosticsEngine.WarVersion,
                    json_report = diag.JsonPath,
                    text_report = diag.TextPath,
                    recommended_os = diag.Hardware.RecommendedOsId,
                    physical_boot_tested = diag.Hardware.BootTestedOnPhysicalHardware
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--acl":
            {
                var pkg = args.Length >= 2 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
                var snap = AndroidCompatLayer.CaptureSnapshot(
                    runtimeManager.ActiveRuntime, runtimeManager.Config, logger, queryLiveRuntime: true, packageName: pkg);
                WriteConsole(JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--acl-config":
                return HandleAclConfigCommand(args, logger);

            case "--compat":
            {
                if (args.Length < 2)
                {
                    var envReport = CompatibilityEngine.EvaluateEnvironment(
                        runtimeManager.ActiveRuntime, runtimeManager.QueryHostInfo());
                    WriteConsole(JsonSerializer.Serialize(envReport, new JsonSerializerOptions { WriteIndented = true }));
                    return envReport.Status == ApkCompatibilityStatus.Unsupported ? 1 : 0;
                }
                if (SplitBundleHandler.IsBundleExtension(args[1]))
                {
                    var (bundle, err) = SplitBundleHandler.PrepareForInstall(args[1], apkHandler, logger);
                    using (bundle)
                    {
                        if (bundle is null)
                        {
                            WriteConsole(JsonSerializer.Serialize(new { status = ApkCompatibilityStatus.Unknown, error = err }, new JsonSerializerOptions { WriteIndented = true }));
                            return 1;
                        }
                        var report = CompatibilityEngine.EvaluatePackage(
                            runtimeManager.ActiveRuntime, runtimeManager.QueryHostInfo(), bundle.EffectiveApk, includeLogAudit: true, allApkPaths: bundle.ApkPaths);
                        WriteConsole(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                        return report.Status == ApkCompatibilityStatus.Unsupported ? 1 : 0;
                    }
                }
                var apkMeta = apkHandler.InspectApk(args[1]);
                var apkReport = CompatibilityEngine.EvaluatePackage(
                    runtimeManager.ActiveRuntime, runtimeManager.QueryHostInfo(), apkMeta, includeLogAudit: true);
                WriteConsole(JsonSerializer.Serialize(apkReport, new JsonSerializerOptions { WriteIndented = true }));
                return apkReport.Status == ApkCompatibilityStatus.Unsupported ? 1 : 0;
            }

            case "--profile":
            {
                if (args.Length >= 2)
                {
                    var gfx = NativeBridge.ProbeGraphics();
                    PerformanceEngine.ApplyProfile(runtimeManager.Config, args[1], gfx);
                    RuntimeManager.SaveConfig(runtimeManager.Config);
                    logger.Info("PerformanceEngine",
                        $"Switched performance profile to '{PerformanceEngine.DisplayName(runtimeManager.Config.PerformanceProfile)}'.");
                }
                var snap = PerformanceEngine.CaptureSnapshot(runtimeManager, sampleCpu: false);
                WriteConsole(JsonSerializer.Serialize(new
                {
                    active_profile = snap.ActiveProfile,
                    active_display_name = PerformanceEngine.DisplayName(snap.ActiveProfile),
                    recommended_profile = snap.RecommendedProfile,
                    effective_memory_budget_mb = snap.EffectiveMemoryBudgetMb,
                    gl_mode = runtimeManager.Config.GlMode,
                    game_mode = runtimeManager.Config.GameMode,
                    target_fps = runtimeManager.Config.TargetFps,
                    disable_pack = runtimeManager.Config.DisablePack,
                    safe_writes = runtimeManager.Config.SafeWrites,
                    available_profiles = new[]
                    {
                        PerformanceEngine.ProfileUltraLightweight,
                        PerformanceEngine.ProfileBalanced,
                        PerformanceEngine.ProfileCompatibility
                    }
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--perf":
            {
                var snap = PerformanceEngine.CaptureSnapshot(runtimeManager, sampleCpu: true);
                WriteConsole(JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--diagnostics":
            {
                ApkMetadata? diagApk = null;
                PreparedInstallPackage? diagBundle = null;
                try
                {
                    if (args.Length >= 2)
                    {
                        if (SplitBundleHandler.IsBundleExtension(args[1]))
                        {
                            (diagBundle, _) = SplitBundleHandler.PrepareForInstall(args[1], apkHandler, logger);
                            diagApk = diagBundle?.EffectiveApk;
                        }
                        else
                        {
                            diagApk = apkHandler.InspectApk(args[1]);
                        }
                    }
                    var result = DiagnosticsEngine.GenerateReport(runtimeManager, logger, diagApk);
                    WriteConsole(JsonSerializer.Serialize(new
                    {
                        war_version = DiagnosticsEngine.WarVersion,
                        json_report = result.JsonPath,
                        text_report = result.TextPath,
                        compatibility_status = result.Payload.Compatibility.Status,
                        summary = result.Payload.Compatibility.Summary
                    }, new JsonSerializerOptions { WriteIndented = true }));
                    return 0;
                }
                finally
                {
                    diagBundle?.Dispose();
                }
            }

            case "--register":
            {
                var setDefault = args.Any(a => a.Equals("--default", StringComparison.OrdinalIgnoreCase));
                var consent = args.Any(a => a.Equals("--consent", StringComparison.OrdinalIgnoreCase));
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                var res = FileAssociationManager.RegisterApkAssociation(exe, setAsDefaultWithConsent: setDefault && consent);
                WriteConsole(res.UserMessage ?? (res.Success ? "Registered." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--repair":
            {
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                var res = FileAssociationManager.RepairApkAssociation(exe);
                WriteConsole(res.UserMessage ?? (res.Success ? "Repaired." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--unregister":
            {
                var res = FileAssociationManager.UnregisterApkAssociation();
                WriteConsole(res.UserMessage ?? (res.Success ? "Removed." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--status":
            {
                var status = runtimeManager.GetStatus();
                var host = runtimeManager.QueryHostInfo();
                var assoc = FileAssociationManager.GetCurrentHandlerCommand();
                var obj = new
                {
                    runtime = status,
                    host = new
                    {
                        total_ram_mb = Math.Round(host.TotalRamMb, 1),
                        available_ram_mb = Math.Round(host.AvailableRamMb, 1),
                        logical_cpus = host.LogicalCpuCount,
                        os = $"{host.OsMajorVersion}.{host.OsMinorVersion}.{host.OsBuildNumber}",
                        is_64bit = host.Is64BitOs,
                        is_container_or_wine = host.IsContainerOrWine,
                        is_guest_vm = host.IsGuestVm,
                        env_detail = host.EnvironmentDetail
                    },
                    apk_handler = assoc,
                    log_path = logger.LogPath
                };
                WriteConsole(JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }));
                return status.Detected ? 0 : 2;
            }

            case "--inspect":
            {
                if (args.Length < 2)
                {
                    WriteConsole("Usage: WAR.exe --inspect <file.apk|file.xapk|file.apks|file.apkm>");
                    return 2;
                }
                if (SplitBundleHandler.IsBundleExtension(args[1]))
                {
                    var (bundle, err) = SplitBundleHandler.PrepareForInstall(args[1], apkHandler, logger);
                    using (bundle)
                    {
                        if (bundle is null)
                        {
                            WriteConsole(JsonSerializer.Serialize(new { valid = false, error = err }, new JsonSerializerOptions { WriteIndented = true }));
                            return 1;
                        }
                        WriteConsole(JsonSerializer.Serialize(new
                        {
                            valid = bundle.EffectiveApk.IsValid,
                            is_bundle = bundle.IsBundle,
                            is_standalone = bundle.IsStandaloneApk,
                            is_split_base = bundle.EffectiveApk.IsSplitBase,
                            is_incomplete = bundle.IsIncomplete,
                            split_summary = bundle.FormatSplitSummary(),
                            manifest_package_name = bundle.ManifestPackageName,
                            apk = bundle.EffectiveApk,
                            split_parts = bundle.SplitParts.Select(p => new
                            {
                                file = p.FileName,
                                split_name = p.SplitName,
                                kind = p.Kind.ToString(),
                                qualifier = p.Qualifier,
                                included = p.Included,
                                reason = p.Reason
                            }).ToArray(),
                            included_splits = bundle.IncludedSplits,
                            skipped_splits = bundle.SkippedSplits,
                            missing_required_splits = bundle.MissingRequiredSplits,
                            obb_files = bundle.ObbFiles.Select(o => $"{o.PackageName}/{o.FileName}").ToArray()
                        }, new JsonSerializerOptions { WriteIndented = true }));
                        return bundle.EffectiveApk.IsValid && !bundle.IsIncomplete ? 0 : 1;
                    }
                }
                var (singlePkg, singleErr) = SplitBundleHandler.PrepareForInstall(args[1], apkHandler, logger);
                using (singlePkg)
                {
                    if (singlePkg is null)
                    {
                        var meta = apkHandler.InspectApk(args[1]);
                        WriteConsole(JsonSerializer.Serialize(new
                        {
                            valid = false,
                            error = singleErr ?? meta.ValidationError,
                            apk = meta
                        }, new JsonSerializerOptions { WriteIndented = true }));
                        return 1;
                    }
                    WriteConsole(JsonSerializer.Serialize(new
                    {
                        valid = singlePkg.EffectiveApk.IsValid,
                        is_bundle = singlePkg.IsBundle,
                        is_standalone = singlePkg.IsStandaloneApk,
                        is_split_base = singlePkg.EffectiveApk.IsSplitBase,
                        is_incomplete = singlePkg.IsIncomplete,
                        split_summary = singlePkg.FormatSplitSummary(),
                        apk = singlePkg.EffectiveApk,
                        split_parts = singlePkg.SplitParts.Select(p => new
                        {
                            file = p.FileName,
                            split_name = p.SplitName,
                            kind = p.Kind.ToString(),
                            qualifier = p.Qualifier,
                            included = p.Included,
                            reason = p.Reason
                        }).ToArray(),
                        included_splits = singlePkg.IncludedSplits,
                        skipped_splits = singlePkg.SkippedSplits,
                        missing_required_splits = singlePkg.MissingRequiredSplits
                    }, new JsonSerializerOptions { WriteIndented = true }));
                    return singlePkg.EffectiveApk.IsValid && !singlePkg.IsIncomplete ? 0 : 1;
                }
            }

            case "--list-apps":
            {
                var res = await runtimeManager.ActiveRuntime.GetInstalledApplications();
                if (!res.Success || res.Value is null)
                {
                    WriteConsole($"Error: {res.UserMessage}");
                    return 1;
                }
                foreach (var app in res.Value) WriteConsole(app.PackageName);
                return 0;
            }

            case "--uninstall-app":
            {
                if (args.Length < 2)
                {
                    WriteConsole("Usage: WAR.exe --uninstall-app <package.name>");
                    return 2;
                }
                var res = await runtimeManager.ActiveRuntime.UninstallApplication(args[1]);
                if (res.Success)
                {
                    appIntegration.RemoveAppIntegration(args[1]);
                    AppRegistry.Remove(args[1]);
                }
                WriteConsole(res.UserMessage ?? (res.Success ? "Uninstalled." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--launch":
            case "--package":
            {
                if (args.Length < 2)
                {
                    WriteConsole($"Usage: WAR.exe {first} <package.name>");
                    return 2;
                }
                var pkg = args[1];
                if (AppRegistry.IsHiddenBackgroundPackage(pkg))
                {
                    var hiddenMsg =
                        $"Package '{pkg}' is a hidden background compatibility component and has no launcher entry.\n\n" +
                        "Aurora Store (store.exe / 'WAR.exe --aurora') is WAR's only built-in visible app store. " +
                        "Note: TinyDroid v0.11.5 cannot run microG (GmsCore/FakeStore) because it lacks signature spoofing, Binder IPC, and /system/priv-app support.";
                    logger.Warn("Program", hiddenMsg);
                    ShowInfo(hiddenMsg);
                    return 2;
                }
                var runtimeDet = runtimeManager.ActiveRuntime.DetectRuntime();
                if (!runtimeDet.Found)
                {
                    var missingMsg = runtimeDet.ErrorMessage ??
                        "Embedded Android runtime check failed: missing '.\\Android.engine\\tinydroid.exe' or '.\\Android.engine\\image\\system\\'.";
                    logger.Error("Program", missingMsg);
                    ShowError(missingMsg);
                    return 1;
                }
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                var saved = AppIntegrationManager.LoadAppRecord(pkg);
                if (saved is not null)
                {
                    saved = appIntegration.EnsureStartMenuShortcut(saved, exe);
                }
                var title = saved?.ApplicationName ?? pkg;
                var antiCheat = CompatibilityEngine.CheckPackageAntiCheatForLaunch(pkg, runtimeDet.DataDirectoryPath);
                if (antiCheat.Detected)
                {
                    logger.Warn("CompatibilityEngine", $"Pre-launch anti-cheat notice for '{pkg}': {antiCheat.WarningMessage}");
                    var choice = MessageBoxW(
                        IntPtr.Zero,
                        $"{title} ({pkg})\n\n{antiCheat.WarningMessage}\n\nContinue launching anyway?",
                        "WAR Compatibility Warning",
                        MbIconWarning | MbYesNo | MbDefButton2);
                    if (choice != IdYes)
                    {
                        logger.Info("Program", $"User cancelled launch of '{pkg}' after compatibility warning.");
                        return 2;
                    }
                }
                if (runtimeManager.ActiveRuntime is WAR.Runtime.Adapters.TinydroidRuntimeAdapter tdLaunch)
                {
                    var hostInfo = runtimeManager.QueryHostInfo();
                    var gfxInfo = NativeBridge.ProbeGraphics();
                    var devCfg = AndroidCompatLayer.LoadDeviceConfig(logger);
                    var effCfg = AndroidCompatLayer.ApplyDeviceConfigForLaunch(
                        runtimeManager.Config, devCfg, gfxInfo, hostInfo.TotalRamBytes, pkg);
                    tdLaunch.SetEphemeralLaunchConfig(effCfg);
                }
                var startRes = await runtimeManager.ActiveRuntime.StartRuntime();
                if (!startRes.Success)
                {
                    ShowError(startRes.UserMessage ?? "Failed to start Android runtime.");
                    return 1;
                }
                var connRes = await runtimeManager.ActiveRuntime.ConnectADB();
                if (!connRes.Success)
                {
                    ShowError(connRes.UserMessage ?? "Failed to connect to Android runtime.");
                    return 1;
                }
                appIntegration.LaunchWindowBrander(title, saved?.IconPath, initialWaitSeconds: 30);
                var launchRes = await runtimeManager.ActiveRuntime.LaunchApplication(pkg, saved?.LaunchActivity);
                if (!launchRes.Success)
                {
                    ShowError(launchRes.UserMessage ?? $"Failed to launch {title}.");
                    return 1;
                }
                if (string.Equals(pkg, AuroraManager.PackageId, StringComparison.OrdinalIgnoreCase))
                {
                    await AppRegistry.WatchAndSyncWhileRuntimeRunsAsync(runtimeManager.ActiveRuntime, appIntegration, exe, logger);
                }
                return 0;
            }

            case "--sync-shortcuts":
            {
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                var count = appIntegration.SyncAllStartMenuShortcuts(exe);
                WriteConsole(count > 0
                    ? $"Added {count} Start Menu shortcut(s) under '{AppIntegrationManager.GetStartMenuAppsDirectory()}'."
                    : $"Start Menu shortcuts are already up to date ('{AppIntegrationManager.GetStartMenuAppsDirectory()}').");
                return 0;
            }

            case "--aurora":
            case "--aurora-update":
            {
                bool forceUpdate = first.Equals("--aurora-update", StringComparison.OrdinalIgnoreCase);
                bool headlessAurora = args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase));
                bool noLaunchAurora = args.Any(a => a.Equals("--no-launch", StringComparison.OrdinalIgnoreCase));
                var auroraManager = new AuroraManager(runtimeManager, apkHandler, appIntegration, logger);

                var pipeName = $"WAR.IPC.{Environment.ProcessId}.{Guid.NewGuid():N}"[..36];
                await using var auroraIpc = new IPCServer(pipeName, logger);
                using var auroraCts = new CancellationTokenSource();
                auroraIpc.CancelRequested += () =>
                {
                    auroraCts.Cancel();
                    NativeBridge.war_aurora_request_cancel();
                    NativeBridge.war_apk_preflight_request_cancel();
                    NativeBridge.war_adb_request_cancel();
                };
                auroraIpc.Start();

                System.Diagnostics.Process? auroraUi = null;
                if (!headlessAurora)
                {
                    auroraUi = processManager.LaunchInstallerWindow(pipeName, "Aurora Store");
                    if (auroraUi is not null)
                    {
                        await auroraIpc.WaitForClientAsync(TimeSpan.FromSeconds(6));
                    }
                }

                var auroraRes = await auroraManager.EnsureInstalledAndLaunchAsync(
                    forceUpdate: forceUpdate,
                    launchAfter: !noLaunchAurora,
                    reportStatus: async msg =>
                    {
                        if (headlessAurora) WriteConsole(JsonSerializer.Serialize(msg));
                        await auroraIpc.SendStatusAsync(msg);
                    },
                    cancellationToken: auroraCts.Token);

                if (auroraUi is not null)
                {
                    if (auroraRes.Success || auroraRes.IsCancelled)
                        ProcessManager.TryCloseProcessGracefully(auroraUi, timeoutMs: 3000);
                    else
                    {
                        auroraUi.WaitForExit();
                        auroraUi.Dispose();
                    }
                }
                else if (!auroraRes.Success && !auroraRes.IsCancelled && !headlessAurora)
                {
                    ShowError(auroraRes.UserMessage ?? "Aurora Store setup failed.");
                }
                if (auroraRes.Success && !headlessAurora && !noLaunchAurora)
                {
                    var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                    await AppRegistry.WatchAndSyncWhileRuntimeRunsAsync(
                        runtimeManager.ActiveRuntime, appIntegration, exe, logger, auroraCts.Token);
                }
                return auroraRes.Success ? 0 : (auroraRes.IsCancelled ? 2 : 1);
            }

            case "--aurora-status":
            {
                var auroraManager = new AuroraManager(runtimeManager, apkHandler, appIntegration, logger);
                bool offline = args.Any(a => a.Equals("--offline", StringComparison.OrdinalIgnoreCase));
                var st = auroraManager.GetStatus(checkRemoteUpdate: !offline);
                WriteConsole(JsonSerializer.Serialize(st, new JsonSerializerOptions { WriteIndented = true }));
                return st.RuntimeDetected ? 0 : 2;
            }

            case "--sync-apps":
            {
                var exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WAR.exe");
                var report = await AppRegistry.SyncWithRuntimeAsync(runtimeManager.ActiveRuntime, appIntegration, exe, logger);
                WriteConsole(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--registry":
            {
                AppRegistry.EnsureInitialized();
                var entries = AppRegistry.ListAll();
                WriteConsole(JsonSerializer.Serialize(new
                {
                    database_path = AppRegistry.GetDatabasePath(),
                    count = entries.Count,
                    apps = entries
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            case "--stop-runtime":
            {
                appIntegration.StopWindowBrander();
                var res = await runtimeManager.ActiveRuntime.StopRuntime();
                PerformanceEngine.CleanupStaleTempDirs(TimeSpan.FromHours(1), logger);
                WriteConsole(res.UserMessage ?? (res.Success ? "Stopped." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--keymap":
                return HandleKeymapCommand(args, runtimeManager);

            case "--hardware":
                return HandleHardwareCommand(args, runtimeManager);

            default:
                break;
        }

        // Default workflow: APK file path passed by Explorer double-click or CLI.
        bool noLaunch = false;
        bool headless = false;
        var apkArgs = new List<string>();
        foreach (var a in args)
        {
            if (a.Equals("--no-launch", StringComparison.OrdinalIgnoreCase)) noLaunch = true;
            else if (a.Equals("--headless", StringComparison.OrdinalIgnoreCase)) headless = true;
            else if (!a.StartsWith("--", StringComparison.Ordinal)) apkArgs.Add(a);
        }

        if (apkArgs.Count == 0)
        {
            WriteConsole(GetHelpText());
            return 2;
        }

        // Async-safe single installation coordinator lock (thread-agnostic OS handle;
        // automatically released by Windows even if the process terminates unexpectedly).
        using var queueLock = TryAcquireInstallLock();
        if (queueLock is null)
        {
            logger.Info("Program", "Another WAR installation is active; queuing APK path via local IPC.");
            bool queued = false;
            foreach (var p in apkArgs)
            {
                queued |= await IPCServer.TrySendCommandToExistingPipeAsync(
                    QueuePipeName,
                    new IpcClientCommand { Operation = "queue", Action = "enqueue", ApkPath = p },
                    timeoutMs: 3000);
            }
            if (!queued)
            {
                ShowError("Another WAR installation is currently in progress. Please wait for it to finish and try again.");
                return 3;
            }
            return 0;
        }

        foreach (var p in apkArgs) installManager.Enqueue(p);

        var ipcPipeName = $"WAR.IPC.{Environment.ProcessId}.{Guid.NewGuid():N}"[..36];
        await using var uiIpc = new IPCServer(ipcPipeName, logger);
        await using var queueIpc = new IPCServer(QueuePipeName, logger);
        using var installCts = new CancellationTokenSource();

        uiIpc.CancelRequested += () =>
        {
            logger.Info("Program", "Cancel requested by user.");
            installCts.Cancel();
            NativeBridge.war_apk_preflight_request_cancel();
            NativeBridge.war_aurora_request_cancel();
            NativeBridge.war_adb_request_cancel();
        };
        queueIpc.EnqueueApkRequested += path =>
        {
            logger.Info("Program", $"Queued follow-up APK: {Path.GetFileName(path)}");
            installManager.Enqueue(path);
        };

        uiIpc.Start();
        queueIpc.Start();

        System.Diagnostics.Process? uiProcess = null;
        if (!headless)
        {
            uiProcess = processManager.LaunchInstallerWindow(ipcPipeName, Path.GetFileName(apkArgs[0]));
            if (uiProcess is not null)
            {
                await uiIpc.WaitForClientAsync(TimeSpan.FromSeconds(6));
            }
        }

        OperationResult lastResult = OperationResult.Ok();
        while (installManager.TryDequeue(out var currentApk) && currentApk is not null)
        {
            if (installCts.IsCancellationRequested) break;

            lastResult = await installManager.InstallAndLaunchAsync(
                currentApk,
                autoLaunch: !noLaunch && runtimeManager.Config.AutoLaunchAfterInstall,
                reportStatus: async msg =>
                {
                    if (headless)
                    {
                        WriteConsole(JsonSerializer.Serialize(msg));
                    }
                    await uiIpc.SendStatusAsync(msg);
                },
                cancellationToken: installCts.Token);
        }

        if (uiProcess is not null)
        {
            if (lastResult.Success || lastResult.IsCancelled)
            {
                // Allow WAR Installer auto-close timer to finish gracefully.
                ProcessManager.TryCloseProcessGracefully(uiProcess, timeoutMs: 3000);
            }
            else
            {
                // Wait for the user to dismiss the error dialog instead of killing it.
                uiProcess.WaitForExit();
                uiProcess.Dispose();
            }
        }
        else if (!lastResult.Success && !lastResult.IsCancelled && !headless)
        {
            ShowError(lastResult.UserMessage ?? "APK installation failed. Check the WAR log for details.");
        }

        return lastResult.Success ? 0 : (lastResult.IsCancelled ? 2 : 1);
    }

    private static FileStream? TryAcquireInstallLock()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WAR");
            Directory.CreateDirectory(dir);
            var lockPath = Path.Combine(dir, "install.lock");
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int HandleKeymapCommand(string[] args, RuntimeManager runtimeManager)
    {
        if (args.Length < 2)
        {
            WriteConsole("Usage: WAR.exe --keymap <package.name> [--preset minecraft|wasd|shooter | --show | --clear | --off | --tap KEY x y | --swipe KEY x1 y1 x2 y2 | --stick U L D R cx cy r | --key FROM TO]");
            return 2;
        }
        var pkg = args[1];
        var det = runtimeManager.ActiveRuntime.DetectRuntime();
        if (!det.Found || string.IsNullOrWhiteSpace(det.DataDirectoryPath))
        {
            WriteConsole("Error: Tinydroid runtime data directory was not found.");
            return 1;
        }

        var action = args.Length >= 3 ? args[2].ToLowerInvariant() : "--show";
        switch (action)
        {
            case "--show":
                WriteConsole(KeymapManager.ReadKeymapText(det.DataDirectoryPath, pkg));
                return 0;

            case "--clear":
            {
                var res = KeymapManager.ClearKeymap(det.DataDirectoryPath, pkg);
                WriteConsole(res.UserMessage ?? (res.Success ? "Cleared." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--off":
            {
                var res = KeymapManager.DisableKeymap(det.DataDirectoryPath, pkg);
                WriteConsole(res.UserMessage ?? (res.Success ? "Disabled." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--preset":
            {
                if (args.Length < 4)
                {
                    WriteConsole("Usage: WAR.exe --keymap <package.name> --preset <minecraft|wasd|shooter>");
                    return 2;
                }
                var res = KeymapManager.ApplyPreset(det.DataDirectoryPath, pkg, args[3]);
                WriteConsole(res.UserMessage ?? (res.Success ? "Applied." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--tap":
            {
                if (args.Length < 6 ||
                    !KeymapManager.TryParseKeyCode(args[3], out var k) ||
                    !KeymapManager.TryParseCoord(args[4], out var x) ||
                    !KeymapManager.TryParseCoord(args[5], out var y))
                {
                    WriteConsole("Usage: WAR.exe --keymap <pkg> --tap <KEY> <x 0..1> <y 0..1>");
                    return 2;
                }
                var line = FormattableString.Invariant($"tap {k} {x:0.###} {y:0.###}");
                var res = KeymapManager.AppendBinding(det.DataDirectoryPath, pkg, line);
                WriteConsole(res.UserMessage ?? (res.Success ? "Added." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--swipe":
            {
                if (args.Length < 8 ||
                    !KeymapManager.TryParseKeyCode(args[3], out var k) ||
                    !KeymapManager.TryParseCoord(args[4], out var x1) ||
                    !KeymapManager.TryParseCoord(args[5], out var y1) ||
                    !KeymapManager.TryParseCoord(args[6], out var x2) ||
                    !KeymapManager.TryParseCoord(args[7], out var y2))
                {
                    WriteConsole("Usage: WAR.exe --keymap <pkg> --swipe <KEY> <x1> <y1> <x2> <y2>");
                    return 2;
                }
                var line = FormattableString.Invariant($"swipe {k} {x1:0.###} {y1:0.###} {x2:0.###} {y2:0.###}");
                var res = KeymapManager.AppendBinding(det.DataDirectoryPath, pkg, line);
                WriteConsole(res.UserMessage ?? (res.Success ? "Added." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--stick":
            {
                if (args.Length < 10 ||
                    !KeymapManager.TryParseKeyCode(args[3], out var ku) ||
                    !KeymapManager.TryParseKeyCode(args[4], out var kl) ||
                    !KeymapManager.TryParseKeyCode(args[5], out var kd) ||
                    !KeymapManager.TryParseKeyCode(args[6], out var kr) ||
                    !KeymapManager.TryParseCoord(args[7], out var cx) ||
                    !KeymapManager.TryParseCoord(args[8], out var cy) ||
                    !KeymapManager.TryParseCoord(args[9], out var r))
                {
                    WriteConsole("Usage: WAR.exe --keymap <pkg> --stick <UP> <LEFT> <DOWN> <RIGHT> <cx> <cy> <radius>");
                    return 2;
                }
                var line = FormattableString.Invariant($"stick {ku} {kl} {kd} {kr} {cx:0.###} {cy:0.###} {r:0.###}");
                var res = KeymapManager.AppendBinding(det.DataDirectoryPath, pkg, line);
                WriteConsole(res.UserMessage ?? (res.Success ? "Added." : "Failed."));
                return res.Success ? 0 : 1;
            }

            case "--key":
            {
                if (args.Length < 5 ||
                    !KeymapManager.TryParseKeyCode(args[3], out var kf) ||
                    !KeymapManager.TryParseKeyCode(args[4], out var kt))
                {
                    WriteConsole("Usage: WAR.exe --keymap <pkg> --key <FROM> <TO>");
                    return 2;
                }
                var res = KeymapManager.AppendBinding(det.DataDirectoryPath, pkg, $"key {kf} {kt}");
                WriteConsole(res.UserMessage ?? (res.Success ? "Added." : "Failed."));
                return res.Success ? 0 : 1;
            }

            default:
                WriteConsole($"Unknown keymap option '{action}'.");
                return 2;
        }
    }

    private static int HandleHardwareCommand(string[] args, RuntimeManager runtimeManager)
    {
        var cfg = runtimeManager.Config;
        bool changed = false;

        for (int i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            string? Next() => (i + 1 < args.Length) ? args[++i] : null;

            switch (flag)
            {
                case "--gl":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v is not ("auto" or "gpu" or "cpu")) { WriteConsole("Error: --gl must be auto, gpu, or cpu."); return 2; }
                    cfg.GlMode = v;
                    changed = true;
                    break;
                }
                case "--game":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v is not ("auto" or "on" or "off")) { WriteConsole("Error: --game must be auto, on, or off."); return 2; }
                    cfg.GameMode = v;
                    changed = true;
                    break;
                }
                case "--share":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) { WriteConsole("Error: --share requires a folder path or 'none'."); return 2; }
                    if (v.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.SharedFolderPath = null;
                    }
                    else
                    {
                        var full = Path.GetFullPath(v);
                        if (!Directory.Exists(full)) { WriteConsole($"Error: Folder not found: {full}"); return 2; }
                        cfg.SharedFolderPath = full;
                    }
                    changed = true;
                    break;
                }
                case "--size":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) { WriteConsole("Error: --size requires WxH or 'auto'."); return 2; }
                    cfg.DisplaySize = v.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : v;
                    changed = true;
                    break;
                }
                case "--fps":
                {
                    var v = Next();
                    if (v is not null && v.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        cfg.TargetFps = null;
                    else if (int.TryParse(v, out var fps) && fps is >= 15 and <= 240)
                        cfg.TargetFps = fps;
                    else { WriteConsole("Error: --fps must be 15..240 or 'auto'."); return 2; }
                    changed = true;
                    break;
                }
                case "--net":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v is not ("on" or "off")) { WriteConsole("Error: --net must be on or off."); return 2; }
                    cfg.EnableNetwork = v == "on";
                    changed = true;
                    break;
                }
                case "--no-pack":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v is not ("on" or "off")) { WriteConsole("Error: --no-pack must be on or off."); return 2; }
                    cfg.DisablePack = v == "on";
                    changed = true;
                    break;
                }
                case "--budget":
                {
                    var v = Next();
                    if (v is not null && v.Equals("auto", StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.MemoryBudgetMb = 0;
                        changed = true;
                    }
                    else if (int.TryParse(v, out var mb) && mb is >= 24 and <= 16384)
                    {
                        cfg.MemoryBudgetMb = mb;
                        changed = true;
                    }
                    else
                    {
                        WriteConsole("Error: --budget must be 24..16384 (MB) or 'auto'.");
                        return 2;
                    }
                    break;
                }
                case "--565":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v is not ("on" or "off")) { WriteConsole("Error: --565 must be on or off."); return 2; }
                    cfg.Rgb565 = v == "on";
                    changed = true;
                    break;
                }
                case "--preset":
                {
                    var v = Next()?.ToLowerInvariant();
                    if (v == "performance")
                    {
                        cfg.GameMode = "on";
                        cfg.DisablePack = true;
                        cfg.MemoryBudgetMb = 0; // auto / no --budget cap when packing is disabled
                        cfg.Rgb565 = false; // 32-bit color required by GLES games like Minecraft
                        cfg.TargetFps = 30;
                        cfg.DisplaySize = null;
                        cfg.DisplayDpi = null;
                        changed = true;
                    }
                    else if (v == "balanced")
                    {
                        cfg.GameMode = "auto";
                        cfg.DisablePack = false;
                        cfg.MemoryBudgetMb = 0; // auto-sized from host RAM
                        cfg.Rgb565 = false;
                        cfg.TargetFps = 60;
                        cfg.DisplaySize = null;
                        cfg.DisplayDpi = null;
                        changed = true;
                    }
                    else
                    {
                        WriteConsole("Error: --preset must be performance or balanced.");
                        return 2;
                    }
                    break;
                }
                default:
                    WriteConsole($"Unknown hardware flag '{flag}'.");
                    return 2;
            }
        }

        if (changed)
        {
            RuntimeManager.SaveConfig(cfg);
            WriteConsole("Saved hardware configuration to " + RuntimeManager.GetConfigPath() + " (restart running app/runtime to apply).");
        }

        var host = runtimeManager.QueryHostInfo();
        int? effectiveBudget = runtimeManager.ActiveRuntime is WAR.Runtime.Adapters.TinydroidRuntimeAdapter td
            ? td.ResolveEffectiveMemoryBudgetMb(host)
            : (cfg.MemoryBudgetMb >= 24 ? cfg.MemoryBudgetMb : null);
        var report = new
        {
            config_path = RuntimeManager.GetConfigPath(),
            active_settings = new
            {
                gl_mode = cfg.GlMode,
                game_mode = cfg.GameMode,
                shared_folder_pc_to_android = cfg.SharedFolderPath,
                shared_folder_android_mount = cfg.SharedFolderPath is null ? null : "/sdcard/Computer",
                display_size = cfg.DisplaySize ?? "auto",
                target_fps = cfg.TargetFps?.ToString() ?? "default",
                rgb565_16bit_color = cfg.Rgb565,
                memory_budget_mb = cfg.MemoryBudgetMb >= 24 ? cfg.MemoryBudgetMb.ToString() : "auto",
                effective_memory_budget_mb = effectiveBudget?.ToString() ?? "unlimited (packing disabled)",
                disable_memory_packing = cfg.DisablePack,
                network_enabled = cfg.EnableNetwork
            },
            host_resources = new
            {
                total_ram_mb = Math.Round(host.TotalRamMb, 1),
                available_ram_mb = Math.Round(host.AvailableRamMb, 1),
                logical_cpus = host.LogicalCpuCount
            },
            supported_hardware = new[]
            {
                "CPU (all cores in game mode)",
                "GPU OpenGL ES offload (requires host OpenGL 4.3 or GLES 3; CPU fallback otherwise)",
                "Audio output",
                "Keyboard, mouse, and game key mapping (Ctrl+Shift+F9 editor + --keymap presets)",
                "Shared host folder (/sdcard/Computer via --share)",
                "Network access (--net / --offline)"
            },
            unsupported_by_tinydroid = new[]
            {
                "Camera",
                "Microphone",
                "Bluetooth",
                "GPS / location sensors",
                "Accelerometer / gyroscope",
                "NFC / USB / telephony"
            }
        };
        WriteConsole(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int HandleAclConfigCommand(string[] args, Logger logger)
    {
        var cfg = AndroidCompatLayer.LoadDeviceConfig(logger);
        bool changed = false;

        for (int i = 1; i < args.Length; i++)
        {
            var flag = args[i].ToLowerInvariant();
            string? Next() => (i + 1 < args.Length) ? args[++i] : null;

            switch (flag)
            {
                case "--reset":
                    cfg = new AclDeviceConfig();
                    changed = true;
                    break;

                case "--size":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) { WriteConsole("Error: --size requires WxH or 'auto'."); return 2; }
                    cfg.DisplaySize = v.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : v;
                    changed = true;
                    break;
                }

                case "--dpi":
                {
                    var v = Next();
                    if (v is not null && v.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        cfg.DisplayDpi = null;
                    else if (int.TryParse(v, out var dpi) && dpi is >= 120 and <= 640)
                        cfg.DisplayDpi = dpi;
                    else { WriteConsole("Error: --dpi must be 120..640 or 'auto'."); return 2; }
                    changed = true;
                    break;
                }

                case "--locale":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) { WriteConsole("Error: --locale requires e.g. en-US or 'auto'."); return 2; }
                    cfg.Locale = v.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : v;
                    changed = true;
                    break;
                }

                case "--tz":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) { WriteConsole("Error: --tz requires timezone name or 'auto'."); return 2; }
                    cfg.Timezone = v.Equals("auto", StringComparison.OrdinalIgnoreCase) ? null : v;
                    changed = true;
                    break;
                }

                case "--app-gl":
                {
                    var pkg = Next();
                    var mode = Next()?.ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(pkg) || mode is not ("auto" or "gpu" or "cpu"))
                    {
                        WriteConsole("Error: --app-gl requires <package> <auto|gpu|cpu>.");
                        return 2;
                    }
                    if (!cfg.PerAppOverrides.TryGetValue(pkg, out var ov)) cfg.PerAppOverrides[pkg] = ov = new AclAppOverride();
                    ov.GlMode = mode;
                    changed = true;
                    break;
                }

                case "--app-fps":
                {
                    var pkg = Next();
                    var fpsRaw = Next();
                    if (string.IsNullOrWhiteSpace(pkg) || string.IsNullOrWhiteSpace(fpsRaw))
                    {
                        WriteConsole("Error: --app-fps requires <package> <15..240|auto>.");
                        return 2;
                    }
                    if (!cfg.PerAppOverrides.TryGetValue(pkg, out var ov)) cfg.PerAppOverrides[pkg] = ov = new AclAppOverride();
                    if (fpsRaw.Equals("auto", StringComparison.OrdinalIgnoreCase)) ov.TargetFps = null;
                    else if (int.TryParse(fpsRaw, out var fps) && fps is >= 15 and <= 240) ov.TargetFps = fps;
                    else { WriteConsole("Error: --app-fps must be 15..240 or 'auto'."); return 2; }
                    changed = true;
                    break;
                }

                default:
                    WriteConsole($"Unknown --acl-config flag '{flag}'.");
                    return 2;
            }
        }

        if (changed)
        {
            AndroidCompatLayer.SaveDeviceConfig(cfg);
            WriteConsole($"Saved WAR-ACL device configuration to {AndroidCompatLayer.GetDeviceConfigPath()}");
        }

        WriteConsole(JsonSerializer.Serialize(new
        {
            config_path = AndroidCompatLayer.GetDeviceConfigPath(),
            note = "Display/locale/timezone preferences are kept strictly separate from real hardware identity.",
            device_config = cfg
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int HandleInfoCommand(RuntimeManager runtimeManager, Logger logger, string[] args)
    {
        bool asJson = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        var st = runtimeManager.GetStatus();
        var perf = PerformanceEngine.CaptureSnapshot(runtimeManager, sampleCpu: false);
        var gfx = NativeBridge.ProbeGraphics();
        var baseDir = AppContext.BaseDirectory;
        var tools = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["WAR.exe"] = File.Exists(Path.Combine(baseDir, "WAR.exe")),
            ["store.exe"] = File.Exists(Path.Combine(baseDir, "store.exe")),
            ["WAR updater.exe"] = File.Exists(Path.Combine(baseDir, "WAR updater.exe")),
            ["WAR-Uninstaller.exe"] = File.Exists(Path.Combine(baseDir, "WAR-Uninstaller.exe")),
            ["war-window.exe"] = File.Exists(Path.Combine(baseDir, "war-window.exe")),
            ["installer/WARInstaller.exe"] = File.Exists(Path.Combine(baseDir, "installer", "WARInstaller.exe")),
            ["Android.engine/tinydroid.exe"] = st.Detected
        };
        AppRegistry.EnsureInitialized();
        var appCount = AppRegistry.ListAll().Count;

        if (asJson)
        {
            WriteConsole(JsonSerializer.Serialize(new
            {
                name = "Win-Android Runtime (WAR)",
                version = DiagnosticsEngine.WarVersion,
                release_title = DiagnosticsEngine.ReleaseTitle,
                developer = "Paras Tech Industries",
                repository = "https://github.com/PythonDevParas/Windows-Android-Runtime",
                update_endpoint = UpdateManager.DefaultEndpointUrl,
                install_dir = baseDir,
                data_dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR"),
                runtime = st,
                registered_apps = appCount,
                host = perf,
                graphics = gfx,
                components = tools,
                log_path = logger.LogPath
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        var lines = new List<string>
        {
            "==========================================================",
            $"  Win-Android Runtime (WAR) v{DiagnosticsEngine.WarVersion}",
            $"  {DiagnosticsEngine.ReleaseTitle}",
            "  Developer : Paras Tech Industries",
            "  Repo      : https://github.com/PythonDevParas/Windows-Android-Runtime",
            $"  Updates   : {UpdateManager.DefaultEndpointUrl}",
            "==========================================================",
            $"  Install Dir    : {baseDir}",
            $"  User Data Dir  : {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR")}",
            $"  Runtime Engine : {st.RuntimeId} v{st.Version ?? "unknown"} (detected={st.Detected}, running={st.IsRunning})",
            $"  Android API    : API 30 / Android 11 (arm64-v8a)",
            $"  Storage Dir    : {st.DataDirectoryPath ?? "not found"}",
            $"  Installed Apps : {appCount} registered in SQLite registry.db",
            $"  Perf Profile   : {PerformanceEngine.DisplayName(perf.ActiveProfile)} (budget={(perf.EffectiveMemoryBudgetMb?.ToString() ?? "unlimited")} MB)",
            $"  Host CPU/RAM   : {perf.CpuArchitecture}, {perf.LogicalCpuCount} core(s), {perf.AvailableRamMb:0} MB free / {perf.TotalRamMb:0} MB total",
            $"  Graphics       : {(gfx.GlAvailable ? $"{gfx.GlRenderer} (GL {gfx.GlMajor}.{gfx.GlMinor}, GLES3 offload={gfx.SupportsGles3Offload})" : "unavailable")}",
            $"  Components     : {string.Join(", ", tools.Select(kv => $"{kv.Key}={(kv.Value ? "OK" : "MISSING")}"))}",
            $"  Log File       : {logger.LogPath}",
            "",
            "  Commands: --info | --v | --android | --test | --update | --compat | --acl | --wnr-hw | --help"
        };
        WriteConsole(string.Join(Environment.NewLine, lines));
        return 0;
    }

    private static async Task<int> HandleAndroidCommandAsync(
        RuntimeManager runtimeManager,
        AppIntegrationManager appIntegration,
        Logger logger)
    {
        var runtime = runtimeManager.ActiveRuntime;
        var det = runtime.DetectRuntime();
        if (!det.Found)
        {
            var msg = det.ErrorMessage ?? "Embedded Android runtime (Android.engine\\tinydroid.exe) was not found.";
            logger.Error("Program", msg);
            WriteConsole($"ERROR: {msg}");
            return 1;
        }

        if (runtime is WAR.Runtime.Adapters.TinydroidRuntimeAdapter td)
        {
            var host = runtimeManager.QueryHostInfo();
            var gfx = NativeBridge.ProbeGraphics();
            var devCfg = AndroidCompatLayer.LoadDeviceConfig(logger);
            var effCfg = AndroidCompatLayer.ApplyDeviceConfigForLaunch(
                runtimeManager.Config, devCfg, gfx, host.TotalRamBytes);
            td.SetEphemeralLaunchConfig(effCfg);
        }

        // Stop any stale app-specific window brander so the Android home screen shows cleanly.
        appIntegration.StopWindowBrander();
        var startRes = await runtime.StartRuntime();
        if (!startRes.Success)
        {
            WriteConsole($"ERROR: {startRes.UserMessage ?? "Failed to start Android runtime."}");
            return 1;
        }

        var connRes = await runtime.ConnectADB();
        var st = runtime.GetRuntimeStatus();
        if (st.ProcessId.HasValue)
        {
            NativeBridge.ActivateWindow(st.ProcessId.Value);
        }

        WriteConsole(
            $"Android runtime is running (Tinydroid v{st.Version ?? "unknown"}, API 30 / Android 11, arm64-v8a, " +
            $"PID={st.ProcessId?.ToString() ?? "?"}, ADB={(connRes.Success ? $"127.0.0.1:{st.AdbPort} ready" : "pending")}).");
        return 0;
    }

    private static int HandleSelfTestCommand(RuntimeManager runtimeManager, Logger logger)
    {
        int passed = 0, failed = 0, warned = 0;
        void Pass(string name, string detail) { passed++; WriteConsole($"  [PASS] {name}: {detail}"); }
        void Warn(string name, string detail) { warned++; WriteConsole($"  [WARN] {name}: {detail}"); }
        void Fail(string name, string detail) { failed++; WriteConsole($"  [FAIL] {name}: {detail}"); }

        WriteConsole($"WAR v{DiagnosticsEngine.WarVersion} Self-Test");
        WriteConsole(new string('-', 56));

        var baseDir = AppContext.BaseDirectory;
        var st = runtimeManager.GetStatus();
        if (st.Detected) Pass("Android.engine", $"Found Tinydroid v{st.Version ?? "unknown"} at {st.ExecutablePath}");
        else Fail("Android.engine", "Missing Android.engine\\tinydroid.exe or image\\system\\");

        foreach (var rel in new[] { "store.exe", "WAR updater.exe", "WAR-Uninstaller.exe", "war-window.exe", Path.Combine("installer", "WARInstaller.exe") })
        {
            var full = Path.Combine(baseDir, rel);
            if (File.Exists(full)) Pass(rel, $"{new FileInfo(full).Length} bytes");
            else Warn(rel, "Missing from install folder");
        }

        try
        {
            var host = runtimeManager.QueryHostInfo();
            var arch = NativeBridge.GetCpuArchitecture();
            var cpu = NativeBridge.SampleSystemCpuPercent(80);
            var (ws, _) = NativeBridge.GetProcessMemoryBytes((uint)Environment.ProcessId);
            if (host.TotalRamBytes > 0 && host.LogicalCpuCount > 0 && ws > 0)
                Pass("WAR.Native.C.dll", $"{arch}, {host.LogicalCpuCount} cores, {host.TotalRamMb:0} MB RAM, CPU={cpu:0.0}%, self={ws / (1024 * 1024)} MB");
            else
                Fail("WAR.Native.C.dll", "Returned invalid host metrics");
        }
        catch (Exception ex) { Fail("WAR.Native.C.dll", ex.Message); }

        try
        {
            var gfx = NativeBridge.ProbeGraphics();
            if (!string.IsNullOrWhiteSpace(gfx.Recommendation))
                Pass("GraphicsProbe", $"GL={gfx.GlAvailable} v{gfx.GlMajor}.{gfx.GlMinor} '{gfx.GlRenderer}', GLES3_offload={gfx.SupportsGles3Offload}, Vulkan={gfx.VulkanAvailable}");
            else
                Fail("GraphicsProbe", "Empty probe result");
        }
        catch (Exception ex) { Fail("GraphicsProbe", ex.Message); }

        try
        {
            var acl = AndroidCompatLayer.CaptureSnapshot(runtimeManager.ActiveRuntime, runtimeManager.Config, logger, queryLiveRuntime: false);
            if (acl.AntiCheatBoundary.IsVirtualized && !acl.AntiCheatBoundary.SpoofsHardwareIdentity)
                Pass("WAR-ACL", $"API {acl.SystemInfo.AndroidApiLevel}, {acl.SystemInfo.ScreenWidth}x{acl.SystemInfo.ScreenHeight}@{acl.SystemInfo.DisplayDpi}dpi, SIMD=[{string.Join(",", acl.Hardware.CpuSimdFeatures)}]");
            else
                Fail("WAR-ACL", "Invalid anti-cheat boundary flags");
        }
        catch (Exception ex) { Fail("WAR-ACL", ex.Message); }

        try
        {
            var wnr = NativeRuntimeManager.AssessHardware();
            if (!string.IsNullOrWhiteSpace(wnr.CpuBrand) && wnr.FixedVolumes.Count > 0)
                Pass("WNR Probe", $"{wnr.CpuBrand}, {wnr.FirmwareMode}, x86_64-v2={wnr.SupportsX86_64V2}, rec={wnr.RecommendedOsId}");
            else
                Fail("WNR Probe", "Incomplete hardware probe");
        }
        catch (Exception ex) { Fail("WNR Probe", ex.Message); }

        if (AppRegistry.EnsureInitialized())
            Pass("SQLite Registry", $"{AppRegistry.ListAll().Count} app(s) in {AppRegistry.GetDatabasePath()}");
        else
            Fail("SQLite Registry", "Failed to initialize winsqlite3 database");

        try
        {
            var tmpDir = NativeBridge.CreateSecureTempDir("selftest");
            if (!string.IsNullOrWhiteSpace(tmpDir) && Directory.Exists(tmpDir))
            {
                Directory.Delete(tmpDir, recursive: true);
                Pass("Storage Write", "Secure temp dir create/delete succeeded");
            }
            else
            {
                Fail("Storage Write", "Could not create temp directory");
            }
        }
        catch (Exception ex) { Fail("Storage Write", ex.Message); }

        if (st.IsRunning)
        {
            var (rc, _, abb) = NativeBridge.ProbeAdb(runtimeManager.Config.AdbPort, 800);
            if (rc == 0) Pass("ADB Loopback", $"Connected on 127.0.0.1:{runtimeManager.Config.AdbPort} (abb_exec={abb})");
            else Warn("ADB Loopback", $"Runtime is running but ADB returned rc={rc}");
        }
        else
        {
            Pass("ADB Loopback", "Skipped (runtime is idle — run WAR.exe --android to boot)");
        }

        if (UpdateManager.IsTrustedHttpsEndpoint(UpdateManager.DefaultEndpointUrl))
            Pass("Update Endpoint", UpdateManager.DefaultEndpointUrl);
        else
            Fail("Update Endpoint", "Invalid endpoint URL");

        WriteConsole(new string('-', 56));
        WriteConsole($"Summary: {passed} passed, {warned} warning(s), {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static async Task<int> HandleUpdateCommandAsync(string[] args, Logger logger)
    {
        bool checkOnly = args.Any(a => a.Equals("--check", StringComparison.OrdinalIgnoreCase));
        bool applyYes = args.Any(a => a.Equals("--apply", StringComparison.OrdinalIgnoreCase) || a.Equals("--yes", StringComparison.OrdinalIgnoreCase) || a.Equals("-y", StringComparison.OrdinalIgnoreCase));
        bool dryRun = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
        string? endpoint = null;
        string? targetVer = null;

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--url", StringComparison.OrdinalIgnoreCase)) endpoint = args[i + 1];
            else if (args[i].Equals("--to", StringComparison.OrdinalIgnoreCase)) targetVer = args[i + 1];
        }

        WriteConsole($"WAR Updater — Current version: v{DiagnosticsEngine.WarVersion}");
        WriteConsole($"Checking endpoint: {endpoint ?? UpdateManager.DefaultEndpointUrl}");

        var res = await UpdateManager.CheckForUpdatesAsync(endpoint, DiagnosticsEngine.WarVersion);
        if (!res.Success)
        {
            logger.Warn("UpdateManager", res.ErrorMessage ?? "Update check failed.");
            WriteConsole($"ERROR: {res.ErrorMessage}");
            return 1;
        }

        WriteConsole($"Latest published version: v{res.LatestVersion ?? "unknown"}");
        if (res.NewerReleases.Count == 0)
        {
            WriteConsole($"You are already up to date (WAR v{res.CurrentVersion}).");
            return 0;
        }

        WriteConsole("");
        WriteConsole("Newer update(s) available:");
        for (int i = 0; i < res.NewerReleases.Count; i++)
        {
            var r = res.NewerReleases[i];
            WriteConsole($"  [{i + 1}] v{r.Version} — {r.Title} ({r.ReleasedAt})");
            if (!string.IsNullOrWhiteSpace(r.Notes))
                WriteConsole($"      {r.Notes}");
            WriteConsole($"      ZIP: {r.ZipUrl}");
        }

        if (checkOnly) return 0;

        WarReleaseEntry? chosen = null;
        if (!string.IsNullOrWhiteSpace(targetVer))
        {
            chosen = res.NewerReleases.FirstOrDefault(r =>
                string.Equals(r.Version.TrimStart('v', 'V'), targetVer.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase));
            if (chosen is null)
            {
                WriteConsole($"ERROR: Requested newer version '{targetVer}' was not found in the update list.");
                return 2;
            }
        }
        else
        {
            chosen = res.NewerReleases[0];
        }

        if (!applyYes && !dryRun)
        {
            if (!_consoleAttached && Console.IsInputRedirected)
            {
                WriteConsole("Run 'WAR.exe --update --apply' to generate and run %USERPROFILE%\\.war.update\\update.bat (installed apps are preserved).");
                return 0;
            }
            WriteConsole("");
            Console.Write($"Download and install WAR v{chosen.Version} now? Installed apps will be kept. [y/N]: ");
            Console.Out.Flush();
            var answer = Console.ReadLine()?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                WriteConsole("Update cancelled.");
                return 0;
            }
        }

        var installDir = Path.GetFullPath(AppContext.BaseDirectory);
        var batPath = UpdateManager.GenerateUpdateBatchFile(chosen, installDir);
        logger.Info("UpdateManager", $"Generated update script '{batPath}' for WAR v{chosen.Version} -> '{installDir}'.");
        WriteConsole($"Generated update script: {batPath}");

        if (dryRun)
        {
            WriteConsole("Dry-run complete: update.bat was created but not executed.");
            return 0;
        }

        if (!UpdateManager.LaunchUpdateBatch(batPath))
        {
            WriteConsole($"ERROR: Could not start '{batPath}'. You can run it manually.");
            return 1;
        }

        WriteConsole("Updater launched in a new window. Closing WAR.exe so files can update safely...");
        return 0;
    }

    private static string GetHelpText() =>
        """
        Win-Android Runtime (WAR) 1.0.3 - Paras Tech Industries

        Usage:
          WAR.exe <file.apk|file.xapk|file.apks|file.apkm> [--no-launch] [--headless]
          WAR.exe --launch <package.name>
          WAR.exe --package <package.name>
          WAR.exe --info [--json]
          WAR.exe --v | --version
          WAR.exe --android
          WAR.exe --test
          WAR.exe --update [--check] [--apply] [--dry-run] [--to <version>] [--url <https-url>]
          WAR.exe --runtimes
          WAR.exe --wnr-status
          WAR.exe --wnr-hw
          WAR.exe --wnr-catalog
          WAR.exe --wnr-verify-iso <file.iso> [--sha256 <hex>]
          WAR.exe --wnr-diagnostics [<file.iso>] [--sha256 <hex>]
          WAR.exe --acl [<package.name>]
          WAR.exe --acl-config [--size WxH|auto] [--dpi N|auto] [--locale xx-YY|auto] [--tz <name>|auto] [--app-gl <pkg> auto|gpu|cpu] [--app-fps <pkg> <N|auto>] [--reset]
          WAR.exe --compat [<file.apk|file.xapk|file.apks|file.apkm>]
          WAR.exe --profile [ultra_lightweight|balanced|compatibility]
          WAR.exe --perf
          WAR.exe --diagnostics [<file.apk|file.xapk|file.apks|file.apkm>]
          WAR.exe --aurora [--headless] [--no-launch]
          WAR.exe --aurora-status [--offline]
          WAR.exe --aurora-update [--headless] [--no-launch]
          WAR.exe --sync-apps
          WAR.exe --registry
          WAR.exe --sync-shortcuts
          WAR.exe --keymap <package.name> [--preset minecraft|wasd|shooter | --show | --clear | --off | --tap | --swipe | --stick | --key]
          WAR.exe --hardware [--preset performance|balanced] [--budget <MB|auto>] [--gl auto|gpu|cpu] [--game auto|on|off] [--share <dir|none>] [--size <WxH|auto>] [--fps <N|auto>] [--565 on|off] [--net on|off] [--no-pack on|off]
          WAR.exe --register [--default --consent]
          WAR.exe --repair
          WAR.exe --unregister
          WAR.exe --status
          WAR.exe --inspect <file.apk|file.xapk|file.apks|file.apkm>
          WAR.exe --list-apps
          WAR.exe --uninstall-app <package.name>
          WAR.exe --stop-runtime
          WAR.exe --help
        """;

    private static void EnsureConsoleBound()
    {
        if (_consoleBindAttempted) return;
        _consoleBindAttempted = true;

        try
        {
            if (Console.IsOutputRedirected) return;
            if (!AttachConsole(AttachParentProcess)) return;

            var conOut = CreateFileW("CONOUT$", GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (!conOut.IsInvalid)
            {
                var outStream = new FileStream(conOut, FileAccess.Write);
                var writer = new StreamWriter(outStream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(writer);
                Console.SetError(writer);
            }

            if (!Console.IsInputRedirected)
            {
                var conIn = CreateFileW("CONIN$", GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (!conIn.IsInvalid)
                {
                    var inStream = new FileStream(conIn, FileAccess.Read);
                    Console.SetIn(new StreamReader(inStream, System.Text.Encoding.UTF8));
                }
            }
            _consoleAttached = true;
        }
        catch
        {
        }
    }

    private static void WriteConsole(string text)
    {
        try
        {
            EnsureConsoleBound();
            Console.Out.WriteLine(text);
            Console.Out.Flush();
        }
        catch
        {
        }
    }

    private static void ShowError(string message) =>
        MessageBoxW(IntPtr.Zero, message, "WAR Installer", MbIconError);

    private static void ShowInfo(string message) =>
        MessageBoxW(IntPtr.Zero, message, "Win-Android Runtime (WAR)", MbIconInfo);
}
