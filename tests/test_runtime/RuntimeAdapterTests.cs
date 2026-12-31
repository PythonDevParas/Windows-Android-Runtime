using WAR.Core;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Tests.Runtime;

internal static class RuntimeAdapterTests
{
    public static async Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-runtime-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        try
        {
            // 1. Missing runtime detection
            var missingCfg = new WarConfig { TinydroidPath = Path.Combine(tempDir, "nonexistent") };
            var missingAdapter = new TinydroidRuntimeAdapter(missingCfg, logger);
            var detMissing = missingAdapter.DetectRuntime();
            TestRunner.AssertTrue(!detMissing.Found, "Missing runtime must not be detected");
            Console.WriteLine("  OK: Missing runtime detected accurately");

            // 2. Host compatibility checks (1 GB warning, VM rejection, ARM64 & API 30 rules)
            var lowRamHost = new HostSystemInfo(
                1024UL * 1024 * 1024, 180UL * 1024 * 1024, 1024UL * 1024 * 1024,
                2, 10, 0, 22621, true, false, false, null);
            var compatLow = missingAdapter.CheckCompatibility(lowRamHost);
            TestRunner.AssertTrue(compatLow.IsCompatible, "1 GB bare-metal Win11 should warn, not hard-block");
            TestRunner.AssertTrue(compatLow.Warnings.Count > 0, "1 GB RAM should produce warning");

            var vmHost = lowRamHost with { IsGuestVm = true, EnvironmentDetail = "VirtualBox" };
            TestRunner.AssertTrue(!missingAdapter.CheckCompatibility(vmHost).IsCompatible, "VM host must be rejected for Tinydroid");

            var x86Apk = new ApkMetadata("a.apk", "a.apk", 100, "aa", "org.x86.app", "X86", "1.0", 1, 21, 30, ".Main", null, ["x86_64"], [], false, true, true, true, null);
            TestRunner.AssertTrue(!missingAdapter.CheckCompatibility(lowRamHost, x86Apk).IsCompatible, "x86_64-only APK must be rejected");

            var api33Apk = x86Apk with { SupportedAbis = ["arm64-v8a"], MinSdkVersion = 33 };
            TestRunner.AssertTrue(!missingAdapter.CheckCompatibility(lowRamHost, api33Apk).IsCompatible, "minSdk 33 APK must be rejected");

            var bareSplitBase = x86Apk with { SupportedAbis = [], HasNativeLibs = false, IsSplitRequired = true, RequiredSplitTypes = "base__abi" };
            var bareSplitCompat = missingAdapter.CheckCompatibility(lowRamHost, bareSplitBase);
            TestRunner.AssertTrue(!bareSplitCompat.IsCompatible && bareSplitCompat.Errors.Any(e => e.Contains("arm64-v8a")), "Split base missing ABI split must be rejected");
            Console.WriteLine("  OK: Compatibility checks (RAM warning, VM, ABI, API level, missing ABI split)");

            // 3. Real native Win32 C helper probe
            var liveHost = NativeBridge.GetHostSystemInfo(tempDir);
            TestRunner.AssertTrue(liveHost.TotalRamBytes > 0 && liveHost.LogicalCpuCount > 0, "Live C helper returned valid host info");
            Console.WriteLine($"  OK: C11 helper live host query ({liveHost.TotalRamMb:0} MB RAM, {liveHost.LogicalCpuCount} CPUs, Win {liveHost.OsMajorVersion}.{liveHost.OsBuildNumber})");

            // 4. Native C++ AdbClient against real loopback ADB wire protocol server
            await using var server = new AdbProtocolTestServer();
            var cfg = new WarConfig { AdbPort = server.Port, TinydroidPath = Path.Combine(tempDir, "fake-td") };
            var adapter = new TinydroidRuntimeAdapter(cfg, logger);

            var conn = await adapter.ConnectADB();
            TestRunner.AssertTrue(conn.Success, $"ConnectADB failed: {conn.DiagnosticDetail}");
            Console.WriteLine("  OK: C++ ADB CNXN handshake over loopback");

            // Streaming APK install with real byte progress (96 KiB -> 3 chunks)
            var apkFile = Path.Combine(tempDir, "stream.apk");
            File.WriteAllBytes(apkFile, new byte[96 * 1024]);
            var reported = new List<int?>();
            var inst = await adapter.InstallAPK(apkFile, true, new SyncProgress(reported.Add));
            TestRunner.AssertTrue(inst.Success, $"InstallAPK failed: {inst.DiagnosticDetail}");
            TestRunner.AssertEqual(96 * 1024, server.LastReceivedBytes, "Exact streamed byte count");
            TestRunner.AssertTrue(reported.Any(p => p.HasValue && p.Value > 0 && p.Value < 100), "Real intermediate byte progress reported");
            TestRunner.AssertEqual<int?>(null, reported.Last(), "Switched to indeterminate (null) after upload completion");
            Console.WriteLine($"  OK: Streaming APK install (progress ticks: {string.Join(",", reported.Select(x => x?.ToString() ?? "null"))})");

            // Split APK session install
            var splitA = Path.Combine(tempDir, "base.apk");
            var splitB = Path.Combine(tempDir, "config.arm64.apk");
            File.WriteAllBytes(splitA, new byte[40 * 1024]);
            File.WriteAllBytes(splitB, new byte[20 * 1024]);
            var splitRes = await adapter.InstallSplitAPK([splitA, splitB], true);
            TestRunner.AssertTrue(splitRes.Success, $"InstallSplitAPK failed: {splitRes.DiagnosticDetail}");
            Console.WriteLine("  OK: Split APK session install (create/write/commit)");

            // List, metadata, launch, uninstall
            var list = await adapter.GetInstalledApplications();
            TestRunner.AssertTrue(list.Success && list.Value!.Any(a => a.PackageName == "org.war.test"), "Installed app listed");

            var meta = await adapter.GetApplicationMetadata("org.war.test");
            TestRunner.AssertTrue(meta.Success && meta.Value!.LaunchActivity == "org.war.test.MainActivity", "Metadata & launch activity resolved");

            var launch = await adapter.LaunchApplication("org.war.test", meta.Value!.LaunchActivity);
            TestRunner.AssertTrue(launch.Success && server.LastLaunchedComponent == "org.war.test/org.war.test.MainActivity", "Launch activity invoked");

            // Stale explicit launch activity falls back to package manager's resolved activity
            server.FailComponent = "org.war.test/org.war.test.StaleSplash";
            var fallbackLaunch = await adapter.LaunchApplication("org.war.test", "org.war.test.StaleSplash");
            TestRunner.AssertTrue(fallbackLaunch.Success && server.LastLaunchedComponent == "org.war.test/org.war.test.MainActivity", "Stale activity retried with resolved launcher activity");
            server.FailComponent = null;

            var uninstall = await adapter.UninstallApplication("org.war.test");
            TestRunner.AssertTrue(uninstall.Success, "Uninstall succeeded");

            // Package conflict error classification
            server.NextInstallResult = "Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match]\n";
            var conflict = await adapter.InstallAPK(apkFile, true);
            TestRunner.AssertTrue(!conflict.Success && conflict.ErrorCode == "PACKAGE_CONFLICT", "Signing mismatch mapped to PACKAGE_CONFLICT");

            Console.WriteLine("  OK: List, metadata, launch, uninstall, and conflict error mapping");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class SyncProgress(Action<int?> handler) : IProgress<int?>
    {
        public void Report(int? value) => handler(value);
    }
}
