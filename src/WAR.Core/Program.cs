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

    private const int AttachParentProcess = -1;
    private const uint MbIconError = 0x00000010;
    private const uint MbIconInfo = 0x00000040;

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
            ShowInfo("WAR runs automatically when you double-click an .apk file.\n\nUse 'WAR.exe --help' from a terminal for setup and diagnostic options.");
            return 0;
        }

        // Parse CLI commands cleanly (no arbitrary shell execution).
        var first = args[0];
        switch (first.ToLowerInvariant())
        {
            case "--help":
            case "-h":
                WriteConsole(GetHelpText());
                return 0;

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
                            apk = bundle.EffectiveApk,
                            included_splits = bundle.IncludedSplits,
                            skipped_splits = bundle.SkippedSplits,
                            obb_files = bundle.ObbFiles.Select(o => $"{o.PackageName}/{o.FileName}").ToArray()
                        }, new JsonSerializerOptions { WriteIndented = true }));
                        return bundle.EffectiveApk.IsValid ? 0 : 1;
                    }
                }
                var meta = apkHandler.InspectApk(args[1]);
                WriteConsole(JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
                return meta.IsValid ? 0 : 1;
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
                var res = await runtimeManager.ActiveRuntime.StopRuntime();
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

    private static string GetHelpText() =>
        """
        Win-Android Runtime (WAR) - Lightweight Windows APK Installer

        Usage:
          WAR.exe <file.apk|file.xapk|file.apks|file.apkm> [--no-launch] [--headless]
          WAR.exe --launch <package.name>
          WAR.exe --package <package.name>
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

    private static void WriteConsole(string text)
    {
        try
        {
            if (Console.IsOutputRedirected)
            {
                Console.Out.WriteLine(text);
                return;
            }
            AttachConsole(AttachParentProcess);
            Console.Out.WriteLine(text);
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
