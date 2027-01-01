using WAR.Core;
using WAR.Core.Models;

namespace WAR.Tests.Compatibility;

internal static class FpsBoosterTests
{
    public static Task RunAllAsync()
    {
        // 1. Legacy GPU (no OpenGL ES 3 offload) chooses cpu mode + balanced resolution + above_normal priority
        var legacyGfx = new GraphicsCapabilities(
            GlAvailable: true, GlMajor: 1, GlMinor: 1,
            HasWglCreateContext: false, HasWglCreateContextProfile: false,
            SupportsGles3Offload: false, IsSoftwareGl: true,
            VulkanAvailable: false, VulkanMajor: 0, VulkanMinor: 0, VulkanDeviceCount: 0,
            GlVendor: "Microsoft Corporation", GlRenderer: "GDI Generic", GlVersion: "1.1.0",
            Recommendation: "Use CPU rendering");

        var cfg = new WarConfig();
        var dev = new AclDeviceConfig();
        var desc = FpsBooster.ApplyBoost(cfg, dev, legacyGfx, "balanced", "above_normal", enableRgb565: false);
        TestRunner.AssertEqual("cpu", cfg.GlMode, "Legacy GL selects cpu mode");
        TestRunner.AssertEqual("on", cfg.GameMode, "Game mode enabled");
        TestRunner.AssertTrue(cfg.DisablePack, "--no-pack enabled");
        TestRunner.AssertEqual(60, cfg.TargetFps, "Target FPS set to 60");
        TestRunner.AssertEqual(0, cfg.MemoryBudgetMb, "Memory budget unlimited");
        TestRunner.AssertEqual("above_normal", cfg.ProcessPriority, "Priority set to above_normal");
        TestRunner.AssertEqual("360x640", dev.DisplaySize, "Balanced portrait size");
        TestRunner.AssertEqual(160, dev.DisplayDpi, "Balanced DPI");
        TestRunner.AssertTrue(desc.Contains("640x360"), "Balanced description mentions 640x360");
        Console.WriteLine("  OK: Legacy GL boost settings (cpu, --game, --no-pack, 60 FPS, 360x640@160)");

        // 2. Modern OpenGL 4.6 GPU selects gpu mode + ultra preset
        var modernGfx = new GraphicsCapabilities(
            GlAvailable: true, GlMajor: 4, GlMinor: 6,
            HasWglCreateContext: true, HasWglCreateContextProfile: true,
            SupportsGles3Offload: true, IsSoftwareGl: false,
            VulkanAvailable: true, VulkanMajor: 1, VulkanMinor: 3, VulkanDeviceCount: 1,
            GlVendor: "TestVendor", GlRenderer: "Test GPU", GlVersion: "4.6.0",
            Recommendation: "Use GPU offload");

        FpsBooster.ApplyBoost(cfg, dev, modernGfx, "ultra", "high", enableRgb565: true);
        TestRunner.AssertEqual("gpu", cfg.GlMode, "Modern GL selects gpu mode");
        TestRunner.AssertEqual("288x512", dev.DisplaySize, "Ultra portrait size");
        TestRunner.AssertEqual(128, dev.DisplayDpi, "Ultra DPI");
        TestRunner.AssertEqual("high", cfg.ProcessPriority, "Priority set to high");
        TestRunner.AssertTrue(cfg.Rgb565, "RGB565 opt-in honored");
        Console.WriteLine("  OK: Modern GL boost + ultra preset (288x512@128)");

        // 3. Process priority normalizer never allows RealTime
        TestRunner.AssertEqual("normal", FpsBooster.NormalizePriority("realtime"), "RealTime blocked -> normal");
        TestRunner.AssertEqual("normal", FpsBooster.NormalizePriority("RealTime"), "RealTime case-insensitive blocked -> normal");
        TestRunner.AssertEqual("above_normal", FpsBooster.NormalizePriority("AboveNormal"), "AboveNormal normalized");
        TestRunner.AssertEqual("high", FpsBooster.NormalizePriority("HIGH"), "High normalized");
        Console.WriteLine("  OK: Priority normalizer blocks RealTime");

        // 4. RestoreDefaults resets all modified fields
        FpsBooster.RestoreDefaults(cfg, dev);
        TestRunner.AssertEqual("auto", cfg.GlMode, "GL restored to auto");
        TestRunner.AssertEqual("auto", cfg.GameMode, "GameMode restored to auto");
        TestRunner.AssertTrue(!cfg.DisablePack && !cfg.Rgb565, "DisablePack and Rgb565 restored");
        TestRunner.AssertEqual<int?>(null, cfg.TargetFps, "TargetFps restored to null");
        TestRunner.AssertEqual("normal", cfg.ProcessPriority, "Priority restored to normal");
        TestRunner.AssertEqual<string?>(null, dev.DisplaySize, "DisplaySize restored to null");
        TestRunner.AssertEqual<int?>(null, dev.DisplayDpi, "DisplayDpi restored to null");
        Console.WriteLine("  OK: RestoreDefaults resets config and acl_device settings");

        // 5. AndroidCompatLayer.ApplyDeviceConfigForLaunch preserves ProcessPriority
        cfg.ProcessPriority = "above_normal";
        var effective = AndroidCompatLayer.ApplyDeviceConfigForLaunch(cfg, dev, legacyGfx, 4096UL * 1024 * 1024);
        TestRunner.AssertEqual("above_normal", effective.ProcessPriority, "WAR-ACL preserves ProcessPriority");
        Console.WriteLine("  OK: WAR-ACL preserves ProcessPriority in ephemeral launch config");

        // 6. Bottleneck analyzer parses realistic tinydroid.log lines
        var tempDir = Path.Combine(Path.GetTempPath(), "war-fpsboost-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var logFile = Path.Combine(tempDir, "tinydroid.log");

            // Case A: CPU OpenGL bottleneck + maximized window copy spike
            File.WriteAllText(logFile,
                "12:00:01.000 8.5 frames per second, 117.6 ms per frame: ARM 25.0 ms, OpenGL 83.5 ms, drawing 4.2 ms, Java 3.0 ms; screen 768x432 in a window of 1600x900, copied 1x in 9.5 ms\n");
            var glRep = FpsBooster.AnalyzeLastFrameBottleneck(tempDir);
            TestRunner.AssertTrue(glRep.Found, "GL bottleneck parsed");
            TestRunner.AssertTrue(glRep.PrimaryBottleneck.Contains("OpenGL"), "OpenGL identified as primary bottleneck");
            TestRunner.AssertTrue(glRep.Suggestions.Any(s => s.Contains("maximize", StringComparison.OrdinalIgnoreCase)), "Window maximize warning emitted");

            // Case B: ARM CPU bottleneck
            File.WriteAllText(logFile,
                "12:00:02.000 19.2 frames per second, 52.1 ms per frame: ARM 144.8 ms, OpenGL 11.4 ms, drawing 10.0 ms, Java 4.0 ms; screen 640x360 in a window of 640x360, copied 1x in 0.8 ms\n");
            var armRep = FpsBooster.AnalyzeLastFrameBottleneck(tempDir);
            TestRunner.AssertTrue(armRep.Found && armRep.PrimaryBottleneck.Contains("ARM64"), "ARM64 identified as primary bottleneck");

            // Case C: Healthy 30 FPS
            File.WriteAllText(logFile,
                "12:00:03.000 30.0 frames per second, 33.3 ms per frame: ARM 12.1 ms, OpenGL 0.8 ms, drawing 4.5 ms, Java 2.0 ms; screen 640x360 in a window of 640x360, copied 1x in 0.6 ms\n");
            var okRep = FpsBooster.AnalyzeLastFrameBottleneck(tempDir);
            TestRunner.AssertTrue(okRep.Found && okRep.PrimaryBottleneck.Contains("Balanced"), "Healthy 30 FPS identified");
            Console.WriteLine("  OK: tinydroid.log frame bottleneck analyzer (OpenGL / window copy / ARM64 / healthy)");

            // 7. Top memory processes returns non-empty sorted list
            var procs = FpsBooster.GetTopMemoryProcesses(5);
            TestRunner.AssertTrue(procs.Count > 0, "At least one process returned");
            for (int i = 1; i < procs.Count; i++)
            {
                TestRunner.AssertTrue(procs[i - 1].WorkingSetMb >= procs[i].WorkingSetMb, "Process list sorted descending by RAM");
            }
            Console.WriteLine($"  OK: Top RAM process snapshot ({procs.Count} entries, top={procs[0].Name} {procs[0].WorkingSetMb:0.0} MB)");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        return Task.CompletedTask;
    }
}
