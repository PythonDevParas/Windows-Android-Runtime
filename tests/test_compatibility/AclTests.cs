using WAR.Core;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Tests.Compatibility;

internal static class AclTests
{
    public static Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-acl-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            // 1. Synthetic Tinydroid build.prop + storage directories
            var rtDir = Path.Combine(tempDir, "Android.engine");
            var sysDir = Path.Combine(rtDir, "image", "system");
            var dataDir = Path.Combine(rtDir, "storage");
            Directory.CreateDirectory(sysDir);
            Directory.CreateDirectory(Path.Combine(dataDir, "storage", "emulated", "0", "Android", "obb"));
            Directory.CreateDirectory(Path.Combine(dataDir, "data", "system", "keys"));
            File.WriteAllBytes(Path.Combine(rtDir, "tinydroid.exe"), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(rtDir, "VERSION.txt"), "0.11.5");
            File.WriteAllText(Path.Combine(sysDir, "build.prop"),
                """
                ro.build.version.sdk=30
                ro.build.version.release=11
                ro.build.id=RSR1.210722.013.A7
                ro.build.type=userdebug
                ro.build.tags=test-keys
                ro.product.cpu.abilist=arm64-v8a
                ro.system.build.fingerprint=Android/sdk_slim_arm64/emulator_arm64:11/RSR1/test:userdebug/test-keys
                """);

            // 2. Real native C++20 WAR-ACL probe
            var cfg = new WarConfig { TinydroidPath = rtDir };
            var adapter = new TinydroidRuntimeAdapter(cfg, logger);
            var snap = AndroidCompatLayer.CaptureSnapshot(adapter, cfg, logger, queryLiveRuntime: false);

            TestRunner.AssertEqual(AndroidCompatLayer.LayerVersion, snap.LayerVersion, "WAR-ACL version");
            TestRunner.AssertTrue(snap.SystemInfo.BuildPropVerified, "Native build.prop verified");
            TestRunner.AssertEqual(30, snap.SystemInfo.AndroidApiLevel, "Native ACL parsed API 30");
            TestRunner.AssertEqual("userdebug", snap.SystemInfo.BuildType, "Native ACL kept honest build type");
            TestRunner.AssertTrue(snap.SystemInfo.ScreenWidth > 0 && snap.SystemInfo.ScreenHeight > 0 && snap.SystemInfo.DisplayDpi >= 48,
                "Real display resolution and DPI queried");
            TestRunner.AssertTrue(snap.Hardware.LogicalCpus > 0 && snap.Hardware.TotalRamMb > 0, "Real CPU & RAM queried");
            TestRunner.AssertTrue(!string.IsNullOrWhiteSpace(snap.SystemInfo.Locale), "Real host locale queried");
            TestRunner.AssertTrue(snap.ApiCapabilities.StorageRootReady && snap.ApiCapabilities.ObbDirectoryReady && snap.ApiCapabilities.KeymapDirectoryReady,
                "Storage/OBB/keymap directories verified");
            Console.WriteLine($"  OK: Live native WAR-ACL probe ({snap.SystemInfo.ScreenWidth}x{snap.SystemInfo.ScreenHeight}@{snap.SystemInfo.DisplayDpi}dpi, {snap.Hardware.CpuArchitecture}, SIMD=[{string.Join(",", snap.Hardware.CpuSimdFeatures)}], kbd={snap.Hardware.KeyboardDevices}, mouse={snap.Hardware.MouseDevices})");

            // 3. Anti-cheat boundary invariants (must NEVER spoof or hide virtualization)
            var b = snap.AntiCheatBoundary;
            TestRunner.AssertTrue(b.IsVirtualized, "Must disclose virtualization");
            TestRunner.AssertTrue(!b.SpoofsHardwareIdentity && !b.ModifiesGameExecutables && !b.InterceptsAntiCheat && !b.InjectsCode && !b.DisablesSecurity,
                "Anti-cheat safety boundary invariants enforced");
            Console.WriteLine("  OK: Anti-cheat safety boundary invariants verified");

            // 4. Native C++20 graphics policy resolver
            var legacyGfx = new GraphicsCapabilities(true, 1, 1, false, false, false, true, false, 0, 0, 0, "MS", "GDI Generic", "1.1.0", "cpu");
            var (legacyMode, legacyFps, _) = NativeBridge.ResolveAclGraphicsPolicy(legacyGfx, 4UL * 1024 * 1024 * 1024, "auto");
            TestRunner.AssertEqual("cpu", legacyMode, "Legacy GL resolves to CPU fallback");
            TestRunner.AssertEqual(30, legacyFps, "Legacy CPU fallback recommends 30 FPS");

            var modernGfx = new GraphicsCapabilities(true, 4, 6, true, true, true, false, true, 1, 3, 1, "GPU", "ModernGPU", "4.6.0", "gpu");
            var (modMode, modFps, _) = NativeBridge.ResolveAclGraphicsPolicy(modernGfx, 8UL * 1024 * 1024 * 1024, "gpu");
            TestRunner.AssertEqual("gpu", modMode, "OpenGL 4.6 + WGL_ARB_create_context keeps gpu mode");
            TestRunner.AssertEqual(60, modFps, "8 GB modern GPU recommends 60 FPS");
            Console.WriteLine("  OK: Native C++20 graphics policy resolver (legacy CPU fallback vs GL 4.6 GPU)");

            // 5. Device configuration preferences (global + per-app, does not mutate baseConfig)
            var baseCfg = new WarConfig { GlMode = "auto", TargetFps = null };
            var devCfg = new AclDeviceConfig
            {
                DisplaySize = "1280x720",
                DisplayDpi = 240,
                Locale = "en-IN",
                Timezone = "IST",
                PerAppOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["com.example.game"] = new AclAppOverride { DisplaySize = "960x540", GlMode = "cpu", TargetFps = 45 }
                }
            };
            var eff = AndroidCompatLayer.ApplyDeviceConfigForLaunch(baseCfg, devCfg, modernGfx, 8UL * 1024 * 1024 * 1024, "com.example.game");
            TestRunner.AssertEqual("960x540", eff.DisplaySize, "Per-app DisplaySize applied");
            TestRunner.AssertEqual<int?>(240, eff.DisplayDpi, "Global DisplayDpi inherited");
            TestRunner.AssertEqual("cpu", eff.GlMode, "Per-app GL override applied");
            TestRunner.AssertEqual<int?>(45, eff.TargetFps, "Per-app FPS override applied");
            TestRunner.AssertEqual("auto", baseCfg.GlMode, "Base WarConfig not mutated");
            Console.WriteLine("  OK: WAR-ACL device config & per-app overrides (non-mutating)");

            // 6. Heavy-app low-RAM heuristic warning
            var lowFreeHost = new HostSystemInfo(
                2UL * 1024 * 1024 * 1024, 512UL * 1024 * 1024, 10UL * 1024 * 1024 * 1024,
                2, 10, 0, 19044, true, false, false, null);
            var heavyApk = new ApkMetadata(
                "heavy.apk", "heavy.apk", 220L * 1024 * 1024, "aa", "org.example.heavy3d", "Heavy 3D", "1.0", 1,
                21, 30, ".Main", null, ["arm64-v8a"], [], false, true, true, true, null,
                NativeLibrariesByAbi: new Dictionary<string, IReadOnlyList<string>> { ["arm64-v8a"] = ["libil2cpp.so"] });
            var heavyReport = CompatibilityEngine.EvaluatePackage(adapter, lowFreeHost, heavyApk, modernGfx, inspectElfDependencies: false);
            TestRunner.AssertTrue(heavyReport.Warnings.Any(w => w.Contains("Heavy app/game", StringComparison.OrdinalIgnoreCase)),
                "Heavy game on low free RAM emits honest RAM warning");
            Console.WriteLine("  OK: Heavy-game low-RAM heuristic warning");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }
}
