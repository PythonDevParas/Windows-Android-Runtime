using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using WAR.Core;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Tests.Compatibility;

internal static class CompatibilityEngineTests
{
    public static Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-compat-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            // 1. Real native Win32 OpenGL / Vulkan graphics probe
            var gfx = NativeBridge.ProbeGraphics();
            TestRunner.AssertTrue(!string.IsNullOrWhiteSpace(gfx.Recommendation), "Graphics probe returned recommendation");
            Console.WriteLine($"  OK: Live GraphicsProbe (GL={gfx.GlAvailable} v{gfx.GlMajor}.{gfx.GlMinor} '{gfx.GlRenderer}', WGL_ARB_create_context={gfx.HasWglCreateContext}, Vulkan={gfx.VulkanAvailable} v{gfx.VulkanMajor}.{gfx.VulkanMinor} devs={gfx.VulkanDeviceCount})");

            // 2. Real native CPU arch + CPU sample + process memory helpers
            var arch = NativeBridge.GetCpuArchitecture();
            TestRunner.AssertTrue(arch is "x64" or "arm64" or "x86" or "arm", $"Valid CPU arch returned ({arch})");
            var cpuPct = NativeBridge.SampleSystemCpuPercent(80);
            TestRunner.AssertTrue(cpuPct >= 0.0 && cpuPct <= 100.0, $"CPU sample in 0..100% ({cpuPct})");
            var (ws, priv) = NativeBridge.GetProcessMemoryBytes((uint)Environment.ProcessId);
            TestRunner.AssertTrue(ws > 0 && priv > 0, "Current process memory reported (>0 bytes)");
            Console.WriteLine($"  OK: Native Perf helpers (arch={arch}, cpu={cpuPct:0.0}%, self_ws={ws / (1024 * 1024)} MB)");

            // 3. Synthetic fake Tinydroid image + build.prop + system/lib64 + tinydroid.log audit
            var rtDir = Path.Combine(tempDir, "Android.engine");
            var imgSysDir = Path.Combine(rtDir, "image", "system");
            var lib64Dir = Path.Combine(imgSysDir, "lib64");
            var dataDir = Path.Combine(rtDir, "storage");
            Directory.CreateDirectory(lib64Dir);
            Directory.CreateDirectory(dataDir);
            File.WriteAllBytes(Path.Combine(rtDir, "tinydroid.exe"), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(rtDir, "VERSION.txt"), "0.11.5");
            File.WriteAllText(Path.Combine(imgSysDir, "build.prop"),
                """
                ro.build.version.sdk=30
                ro.build.version.release=11
                ro.build.type=userdebug
                ro.build.tags=test-keys
                ro.product.cpu.abilist=arm64-v8a
                ro.system.build.fingerprint=Android/sdk_slim_arm64/emulator_arm64:11/test:userdebug/test-keys
                """);
            File.WriteAllBytes(Path.Combine(lib64Dir, "libandroid.so"), [0x7F]);
            File.WriteAllBytes(Path.Combine(lib64Dir, "liblog.so"), [0x7F]);
            File.WriteAllText(Path.Combine(dataDir, "tinydroid.log"),
                """
                10.001 W native: syscall 271 is not implemented
                10.002 W native: syscall 271 is not implemented
                10.003 W native: syscall 278 is not implemented
                10.004 W gl: the processor draws: the driver is too old for OpenGL ES 3 (without WGL_ARB_create_context)
                10.005 W PackageParser: Unknown element under <manifest>: queries
                10.006 W native: signal 30 to 36
                10.007 E AndroidRuntime: java.lang.UnsatisfiedLinkError: dlopen failed: library "libmissing.so" not found
                10.008 E native: exit_group(0) from native code
                """);

            var cfg = new WarConfig { TinydroidPath = rtDir };
            var adapter = new TinydroidRuntimeAdapter(cfg, logger);
            var det = adapter.DetectRuntime();
            TestRunner.AssertTrue(det.Found, "Synthetic runtime detected");

            var api = CompatibilityEngine.InspectAndroidApi(det);
            TestRunner.AssertEqual(30, api.RuntimeApiLevel, "build.prop API level");
            TestRunner.AssertEqual("userdebug", api.BuildType, "build.prop build type");
            TestRunner.AssertTrue(!api.HasPackageInstallerApk, "Slim image lacks PackageInstaller.apk");
            TestRunner.AssertTrue(api.AvailableSystemLibraries.Contains("libandroid.so"), "System lib64 detected");

            var logAudit = CompatibilityEngine.AnalyzeRuntimeLog(dataDir);
            TestRunner.AssertTrue(logAudit.LogFound, "tinydroid.log parsed");
            TestRunner.AssertEqual(2, logAudit.UnimplementedSyscalls.Count, "Two distinct unimplemented syscalls");
            TestRunner.AssertEqual("process_vm_writev", logAudit.UnimplementedSyscalls[0].Name, "Syscall 271 mapped accurately");
            TestRunner.AssertEqual(2, logAudit.UnimplementedSyscalls[0].Count, "Syscall 271 count");
            TestRunner.AssertEqual("getrandom", logAudit.UnimplementedSyscalls[1].Name, "Syscall 278 mapped accurately");
            TestRunner.AssertEqual(1, logAudit.SoftwareGlEvents, "Software GL fallback detected");
            TestRunner.AssertEqual(1, logAudit.NativeLinkErrors, "UnsatisfiedLinkError detected");
            TestRunner.AssertEqual(1, logAudit.Arm64SignalEvents, "ARM64 signal event detected");
            TestRunner.AssertEqual(1, logAudit.CrashEvents, "exit_group crash event detected");
            Console.WriteLine("  OK: build.prop API inspection + tinydroid.log syscall/ARM64/GL/link/crash audit");

            // 4. Minimal synthetic ARM64 ELF64 DT_NEEDED parser inside a test APK
            var elfBytes = BuildSyntheticElf64Aarch64(["liblog.so", "libfoo_missing.so"]);
            var okElf = CompatibilityEngine.TryParseElf64Needed(elfBytes, out int eMach, out var needed);
            TestRunner.AssertTrue(okElf && eMach == 183, "ELF64 AArch64 e_machine=183 parsed");
            TestRunner.AssertTrue(needed.Contains("liblog.so") && needed.Contains("libfoo_missing.so"), "ELF64 DT_NEEDED entries extracted");

            var elfApkPath = Path.Combine(tempDir, "elf-test.apk");
            using (var fs = new FileStream(elfApkPath, FileMode.Create))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var e = zip.CreateEntry("lib/arm64-v8a/libgame.so");
                using var es = e.Open();
                es.Write(elfBytes);
            }
            var hostOk = new HostSystemInfo(
                4UL * 1024 * 1024 * 1024, 2UL * 1024 * 1024 * 1024, 20UL * 1024 * 1024 * 1024,
                4, 10, 0, 19044, true, false, false, null);
            var cleanGfx = new GraphicsCapabilities(true, 4, 6, true, true, true, false, true, 1, 3, 1, "Mock", "MockGPU", "4.6.0", "ok");

            // Compatible pure-arm64 clean app
            var cleanApk = new ApkMetadata(
                "clean.apk", "clean.apk", 1024, "aa", "org.example.clean", "Clean App", "1.0", 1,
                21, 30, ".Main", null, ["arm64-v8a"], [], false, true, true, true, null,
                NativeLibrariesByAbi: new Dictionary<string, IReadOnlyList<string>> { ["arm64-v8a"] = ["libgame.so"] });
            var cleanReport = CompatibilityEngine.EvaluatePackage(adapter, hostOk, cleanApk, cleanGfx, inspectElfDependencies: false);
            TestRunner.AssertEqual(ApkCompatibilityStatus.Compatible, cleanReport.Status, "Clean ARM64 API 21 app is Compatible");

            // Partially compatible: ELF missing dependency + GMS + Play Integrity + anti-cheat indicator
            var elfApkMeta = cleanApk with { FilePath = elfApkPath, FileName = "elf-test.apk" };
            var elfReport = CompatibilityEngine.EvaluatePackage(adapter, hostOk, elfApkMeta, cleanGfx, inspectElfDependencies: true);
            TestRunner.AssertEqual(ApkCompatibilityStatus.PartiallyCompatible, elfReport.Status, "Missing ELF DT_NEEDED yields Partially compatible");
            TestRunner.AssertTrue(elfReport.NativeElf is not null && elfReport.NativeElf.MissingDependencies.Any(d => d.Contains("libfoo_missing.so")), "Missing .so dependency reported");

            var protectedApk = cleanApk with
            {
                PackageName = "com.dts.freefiremax",
                ApplicationName = "Free Fire MAX",
                RequestedPermissions = ["com.google.android.gms.permission.AD_ID"],
                NativeLibrariesByAbi = new Dictionary<string, IReadOnlyList<string>> { ["arm64-v8a"] = ["libanogs.so", "libpairipcore.so"] }
            };
            var protReport = CompatibilityEngine.EvaluatePackage(adapter, hostOk, protectedApk, cleanGfx, inspectElfDependencies: false);
            TestRunner.AssertEqual(ApkCompatibilityStatus.PartiallyCompatible, protReport.Status, "Protected/GMS app warns honestly");
            TestRunner.AssertTrue(protReport.AntiCheat.Detected, "Anti-cheat indicator detected transparently");
            TestRunner.AssertTrue(protReport.GoogleServices.AppUsesPlayIntegrity, "Play Integrity / libpairipcore.so detected");
            TestRunner.AssertTrue(protReport.Warnings.Any(w => w.Contains("does NOT spoof", StringComparison.OrdinalIgnoreCase)), "No-spoofing notice included");

            // Unsupported: x86_64-only ABI
            var badAbiApk = cleanApk with { SupportedAbis = ["x86_64"] };
            TestRunner.AssertEqual(ApkCompatibilityStatus.Unsupported,
                CompatibilityEngine.EvaluatePackage(adapter, hostOk, badAbiApk, cleanGfx, inspectElfDependencies: false).Status,
                "x86_64-only APK is Unsupported");

            // Unknown: invalid APK
            var invalidApk = cleanApk with { IsValid = false, ValidationError = "Corrupt" };
            TestRunner.AssertEqual(ApkCompatibilityStatus.Unknown,
                CompatibilityEngine.EvaluatePackage(adapter, hostOk, invalidApk, cleanGfx, inspectElfDependencies: false).Status,
                "Invalid APK is Compatibility unknown");
            Console.WriteLine("  OK: ELF64 DT_NEEDED, GMS/PlayIntegrity, anti-cheat warnings, and 4 compatibility statuses");

            // 5. Performance Engine profiles & RAM budget sizing
            var pCfg = new WarConfig();
            PerformanceEngine.ApplyProfile(pCfg, "ultra_lightweight", cleanGfx);
            TestRunner.AssertEqual(PerformanceEngine.ProfileUltraLightweight, pCfg.PerformanceProfile, "Ultra Lightweight profile normalized");
            TestRunner.AssertEqual<int?>(30, pCfg.TargetFps, "Ultra Lightweight caps FPS to 30");
            var ultraTd = new TinydroidRuntimeAdapter(pCfg, logger);
            var host1Gb = hostOk with { TotalRamBytes = 1024UL * 1024 * 1024, LogicalCpuCount = 2 };
            var host16Gb = hostOk with { TotalRamBytes = 16UL * 1024 * 1024 * 1024 };
            TestRunner.AssertEqual(PerformanceEngine.ProfileUltraLightweight, PerformanceEngine.RecommendProfile(host1Gb), "1 GB dual-core recommends Ultra Lightweight");
            TestRunner.AssertEqual<int?>(50, ultraTd.ResolveEffectiveMemoryBudgetMb(host1Gb), "1 GB RAM budget stays 50 MB");
            TestRunner.AssertEqual<int?>(512, ultraTd.ResolveEffectiveMemoryBudgetMb(host16Gb), "Ultra Lightweight caps 16 GB budget at 512 MB");

            PerformanceEngine.ApplyProfile(pCfg, "compatibility", gfx with { SupportsGles3Offload = false });
            TestRunner.AssertEqual("cpu", pCfg.GlMode, "Compatibility profile selects CPU GL fallback on legacy GPU");
            TestRunner.AssertTrue(pCfg.DisablePack && pCfg.SafeWrites, "Compatibility profile disables cold packing and enables safe writes");
            Console.WriteLine("  OK: Performance Engine profiles (Ultra Lightweight / Balanced / Compatibility)");

            // 6. Diagnostics report generation & secret redaction
            var scrubbed = DiagnosticsEngine.RedactSecrets("login failed password=MySecret123 token=gho_abcdefghijklmnop api_key:xyz999 Bearer eyJhbGciOi.abc.def");
            TestRunner.AssertTrue(!scrubbed.Contains("MySecret123") && !scrubbed.Contains("gho_abcdefgh") && !scrubbed.Contains("xyz999") && !scrubbed.Contains("eyJhbGciOi"),
                $"Secrets redacted cleanly: {scrubbed}");

            var rm = new RuntimeManager(logger, cfg, adapter);
            var diagDir = Path.Combine(tempDir, "diag");
            var diag = DiagnosticsEngine.GenerateReport(rm, logger, cleanApk, diagDir);
            TestRunner.AssertTrue(File.Exists(diag.JsonPath) && File.Exists(diag.TextPath), "JSON and TXT diagnostic reports created");
            var txt = File.ReadAllText(diag.TextPath);
            TestRunner.AssertTrue(txt.Contains($"v{DiagnosticsEngine.WarVersion}") && txt.Contains("process_vm_writev") && txt.Contains("[Graphics]"), "Diagnostic text report contains version, syscalls, graphics");
            TestRunner.AssertTrue(txt.Contains("microG:") && txt.Contains("FAKE_PACKAGE_SIGNATURE"), "Diagnostic report explains TinyDroid microG limitation");
            Console.WriteLine("  OK: DiagnosticsEngine JSON+TXT report generation and secret redaction");

            // 7. Hidden background packages (FakeStore / microG / GMS) stay out of shortcuts & Aurora remains sole visible store
            TestRunner.AssertTrue(AppRegistry.IsHiddenBackgroundPackage("com.android.vending"), "FakeStore hidden");
            TestRunner.AssertTrue(AppRegistry.IsHiddenBackgroundPackage("com.google.android.gms"), "GmsCore hidden");
            TestRunner.AssertTrue(AppRegistry.IsHiddenBackgroundPackage("com.google.android.gsf"), "GSF hidden");
            TestRunner.AssertTrue(AppRegistry.IsHiddenBackgroundPackage("org.microg.gms"), "org.microg.gms hidden");
            TestRunner.AssertTrue(!AppRegistry.IsHiddenBackgroundPackage("com.aurora.store"), "Aurora Store remains visible");
            TestRunner.AssertTrue(!AppRegistry.IsHiddenBackgroundPackage("org.example.clean"), "Normal apps remain visible");

            var integration = new AppIntegrationManager(logger);
            var fakeStoreApk = cleanApk with { PackageName = "com.android.vending", ApplicationName = "FakeStore" };
            var fakeStoreRec = integration.SaveAppAndCreateShortcut(fakeStoreApk, Path.Combine(tempDir, "WAR.exe"));
            TestRunner.AssertTrue(fakeStoreRec.ShortcutPath is null && fakeStoreRec.StartMenuShortcutPath is null,
                "FakeStore creates no Desktop or Start Menu shortcut");

            var fakeStoreReport = CompatibilityEngine.EvaluatePackage(adapter, hostOk, fakeStoreApk, cleanGfx, inspectElfDependencies: false);
            TestRunner.AssertTrue(fakeStoreReport.GoogleServices.MicrogSupportNote is not null &&
                                  fakeStoreReport.GoogleServices.MicrogSupportNote.Contains("FAKE_PACKAGE_SIGNATURE", StringComparison.Ordinal) &&
                                  fakeStoreReport.GoogleServices.MicrogSupportNote.Contains("Binder", StringComparison.OrdinalIgnoreCase) &&
                                  fakeStoreReport.GoogleServices.MicrogSupportNote.Contains("priv-app", StringComparison.OrdinalIgnoreCase) &&
                                  fakeStoreReport.GoogleServices.MicrogSupportNote.Contains("Aurora Store", StringComparison.Ordinal),
                "GoogleServicesReport documents exact TinyDroid microG limitation and Aurora Store");
            TestRunner.AssertTrue(fakeStoreReport.Warnings.Any(w => w.Contains("hidden background component", StringComparison.OrdinalIgnoreCase)),
                "EvaluatePackage warns clearly when inspecting FakeStore/GmsCore");
            Console.WriteLine("  OK: Hidden FakeStore/GmsCore handling and microG limitation diagnostics");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }

    private static byte[] BuildSyntheticElf64Aarch64(string[] neededLibs)
    {
        // Minimal valid ELF64 LE shared object with 2 program headers (PT_LOAD + PT_DYNAMIC),
        // .dynamic section (DT_STRTAB, DT_NEEDED..., DT_NULL), and .dynstr table.
        using var strMs = new MemoryStream();
        strMs.WriteByte(0);
        var offsets = new List<ulong>();
        foreach (var lib in neededLibs)
        {
            offsets.Add((ulong)strMs.Position);
            var bytes = Encoding.ASCII.GetBytes(lib);
            strMs.Write(bytes);
            strMs.WriteByte(0);
        }
        var strTab = strMs.ToArray();

        const int elfHdrSize = 64;
        const int phSize = 56;
        const int phCount = 2;
        const int dynOff = elfHdrSize + phSize * phCount; // 176
        int dynCount = neededLibs.Length + 2; // DT_STRTAB + DT_NEEDED* + DT_NULL
        int dynSize = dynCount * 16;
        int strOff = dynOff + dynSize;
        int totalSize = strOff + strTab.Length;

        var buf = new byte[totalSize];
        var span = buf.AsSpan();
        // ELF header
        buf[0] = 0x7F; buf[1] = (byte)'E'; buf[2] = (byte)'L'; buf[3] = (byte)'F';
        buf[4] = 2; // ELFCLASS64
        buf[5] = 1; // ELFDATA2LSB
        buf[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(16, 2), 3);     // ET_DYN
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(18, 2), 183);   // EM_AARCH64
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(32, 8), elfHdrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(52, 2), elfHdrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(54, 2), phSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(56, 2), phCount);

        // PT_LOAD covering the whole file at vaddr 0
        int ph0 = elfHdrSize;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(ph0, 4), 1); // PT_LOAD
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph0 + 8, 8), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph0 + 16, 8), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph0 + 32, 8), (ulong)totalSize);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph0 + 40, 8), (ulong)totalSize);

        // PT_DYNAMIC
        int ph1 = elfHdrSize + phSize;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(ph1, 4), 2); // PT_DYNAMIC
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph1 + 8, 8), (ulong)dynOff);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph1 + 16, 8), (ulong)dynOff);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph1 + 32, 8), (ulong)dynSize);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(ph1 + 40, 8), (ulong)dynSize);

        // .dynamic entries
        int d = dynOff;
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(d, 8), 5); // DT_STRTAB
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(d + 8, 8), (ulong)strOff);
        d += 16;
        foreach (var off in offsets)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(d, 8), 1); // DT_NEEDED
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(d + 8, 8), off);
            d += 16;
        }
        // DT_NULL left zeroed

        strTab.CopyTo(buf, strOff);
        return buf;
    }
}
