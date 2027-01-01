using System.IO.Compression;
using WAR.Core;
using WAR.Core.Models;
using WAR.Runtime.Adapters;
using WAR.Tests.ApkValidation;
using WAR.Tests.Runtime;

namespace WAR.Tests.Installation;

internal static class InstallManagerTests
{
    public static async Task RunAllAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "war-install-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        using var logger = new Logger(Path.Combine(tempDir, "logs"));

        // Create a dummy runtime directory structure solely so DetectRuntime() finds a path for the ADB test harness.
        var fakeRtDir = Path.Combine(tempDir, "td");
        Directory.CreateDirectory(Path.Combine(fakeRtDir, "image", "system"));
        File.WriteAllBytes(Path.Combine(fakeRtDir, "tinydroid-v0.11.5.exe"), [0x4D, 0x5A]);

        try
        {
            await using var server = new AdbProtocolTestServer();
            var cfg = new WarConfig { AdbPort = server.Port, TinydroidPath = fakeRtDir };
            var adapter = new TestWrappingTinydroidAdapter(cfg, logger, server.Port);
            var rm = new RuntimeManager(logger, cfg, adapter);
            var handler = new APKHandler(logger);
            var manager = new InstallManager(rm, handler, logger);

            var validApk = Path.Combine(tempDir, "game.apk");
            ApkValidationTests.WriteSyntheticApk(
                validApk,
                "org.war.test",
                "Test Game",
                "1.2.3",
                12,
                24,
                30,
                ".MainActivity",
                ["arm64-v8a"],
                ["android.permission.INTERNET"],
                false,
                [("classes.dex", new byte[64 * 1024])]);

            // 1. Full valid install + launch
            var statuses = new List<string>();
            var res = await manager.InstallAndLaunchAsync(validApk, true, msg =>
            {
                statuses.Add(msg.Status);
                return Task.CompletedTask;
            }, CancellationToken.None);

            TestRunner.AssertTrue(res.Success, $"InstallAndLaunch failed: {res.UserMessage} | {res.DiagnosticDetail}");
            TestRunner.AssertTrue(statuses.Contains("starting") && statuses.Contains("checking") &&
                                  statuses.Contains("installing") && statuses.Contains("launching") &&
                                  statuses.Contains("completed"), "All lifecycle statuses emitted");
            Console.WriteLine("  OK: Full install + launch lifecycle");

            // 2. Invalid APK rejected before runtime start
            var badApk = Path.Combine(tempDir, "bad.apk");
            File.WriteAllText(badApk, "invalid");
            var badRes = await manager.InstallAndLaunchAsync(badApk, true, _ => Task.CompletedTask, CancellationToken.None);
            TestRunner.AssertTrue(!badRes.Success && badRes.ErrorCode == "INVALID_APK", "Bad APK rejected cleanly");
            Console.WriteLine("  OK: Invalid APK handled without starting runtime");

            // 2b. Split-base APK missing arm64-v8a split rejected before install
            var bareBaseApk = Path.Combine(tempDir, "ffi-like-base.apk");
            ApkValidationTests.WriteSyntheticApk(bareBaseApk, "org.war.missing", "Missing Split", "1.0", 1, 21, 30, ".Main",
                [], [], false, [("classes.dex", [1, 2, 3])], requiredSplitTypes: "base__abi");
            var splitMissRes = await manager.InstallAndLaunchAsync(bareBaseApk, true, _ => Task.CompletedTask, CancellationToken.None);
            TestRunner.AssertTrue(!splitMissRes.Success && splitMissRes.ErrorCode == "MISSING_NATIVE_SPLIT",
                $"Expected MISSING_NATIVE_SPLIT, got {splitMissRes.ErrorCode}: {splitMissRes.UserMessage}");
            Console.WriteLine("  OK: Bare split-base APK rejected with MISSING_NATIVE_SPLIT");

            // 2c. Complete .xapk split bundle installs atomically via install-create / install-write / install-commit
            var xapkSrc = Path.Combine(tempDir, "xapk-e2e-src");
            Directory.CreateDirectory(xapkSrc);
            var eBase = Path.Combine(xapkSrc, "base.apk");
            var eArm64 = Path.Combine(xapkSrc, "config.arm64_v8a.apk");
            var eEn = Path.Combine(xapkSrc, "config.en.apk");
            var eXhdpi = Path.Combine(xapkSrc, "config.xhdpi.apk");
            ApkValidationTests.WriteSyntheticApk(eBase, "org.war.test", "Split Test", "1.0", 1, 24, 30, ".MainActivity",
                [], [], false, [("classes.dex", new byte[32 * 1024])], requiredSplitTypes: "base__abi,base__density,base__language");
            ApkValidationTests.WriteSyntheticApk(eArm64, "org.war.test", "Split Test", "1.0", 1, 24, 30, "",
                [], [], false, [("lib/arm64-v8a/libsplit.so", [0x7F, (byte)'E', (byte)'L', (byte)'F'])], splitName: "config.arm64_v8a");
            ApkValidationTests.WriteSyntheticApk(eEn, "org.war.test", "Split Test", "1.0", 1, 24, 30, "",
                [], [], false, [("resources.arsc", [1, 2, 3])], splitName: "config.en");
            ApkValidationTests.WriteSyntheticApk(eXhdpi, "org.war.test", "Split Test", "1.0", 1, 24, 30, "",
                [], [], false, [("resources.arsc", [4, 5, 6])], splitName: "config.xhdpi");
            var fullXapk = Path.Combine(tempDir, "full.xapk");
            using (var z = System.IO.Compression.ZipFile.Open(fullXapk, System.IO.Compression.ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(eBase, "base.apk");
                z.CreateEntryFromFile(eArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(eEn, "config.en.apk");
                z.CreateEntryFromFile(eXhdpi, "config.xhdpi.apk");
            }
            lock (server.SeenServices) server.SeenServices.Clear();
            server.SeedPackage("org.war.test", "/data/app/org.war.test/base.apk");
            var xapkMessages = new List<string>();
            var xapkRes = await manager.InstallAndLaunchAsync(fullXapk, false, msg =>
            {
                xapkMessages.Add(msg.Message);
                return Task.CompletedTask;
            }, CancellationToken.None);
            TestRunner.AssertTrue(xapkRes.Success, $"XAPK install failed: {xapkRes.UserMessage} | {xapkRes.DiagnosticDetail}");
            lock (server.SeenServices)
            {
                TestRunner.AssertTrue(server.SeenServices.Any(s => s.Contains("install-create")), "Session install-create used");
                TestRunner.AssertEqual(4, server.SeenServices.Count(s => s.Contains("install-write")), "All 4 split APKs written to session");
                TestRunner.AssertTrue(server.SeenServices.Any(s => s.Contains("install-commit")), "Session install-commit used");
            }
            TestRunner.AssertTrue(xapkMessages.Any(m => m.Contains("Extracting split bundle", StringComparison.OrdinalIgnoreCase)),
                "Extraction progress message emitted");
            Console.WriteLine("  OK: End-to-end .xapk atomic multi-APK session install");

            // 2d. Incomplete .xapk missing required density split blocked with INCOMPLETE_SPLIT_BUNDLE
            var incXapk = Path.Combine(tempDir, "missing-density.xapk");
            using (var z = System.IO.Compression.ZipFile.Open(incXapk, System.IO.Compression.ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(eBase, "base.apk");
                z.CreateEntryFromFile(eArm64, "config.arm64_v8a.apk");
                z.CreateEntryFromFile(eEn, "config.en.apk");
            }
            var incRes = await manager.InstallAndLaunchAsync(incXapk, false, _ => Task.CompletedTask, CancellationToken.None);
            TestRunner.AssertTrue(!incRes.Success && incRes.ErrorCode == "INCOMPLETE_SPLIT_BUNDLE" &&
                                  incRes.UserMessage!.Contains("density", StringComparison.OrdinalIgnoreCase),
                $"Expected INCOMPLETE_SPLIT_BUNDLE naming density, got {incRes.ErrorCode}: {incRes.UserMessage}");
            Console.WriteLine("  OK: Incomplete .xapk missing density split blocked cleanly");

            // 2e. Incomplete .xapk missing base.apk blocked with INCOMPLETE_SPLIT_BUNDLE
            var noBaseBundle = Path.Combine(tempDir, "no-base.xapk");
            using (var z = System.IO.Compression.ZipFile.Open(noBaseBundle, System.IO.Compression.ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(eArm64, "config.arm64_v8a.apk");
            }
            var noBaseRes = await manager.InstallAndLaunchAsync(noBaseBundle, false, _ => Task.CompletedTask, CancellationToken.None);
            TestRunner.AssertTrue(!noBaseRes.Success && noBaseRes.ErrorCode == "INCOMPLETE_SPLIT_BUNDLE" &&
                                  noBaseRes.UserMessage!.Contains("base.apk", StringComparison.OrdinalIgnoreCase),
                $"Expected INCOMPLETE_SPLIT_BUNDLE naming base.apk, got {noBaseRes.ErrorCode}: {noBaseRes.UserMessage}");
            Console.WriteLine("  OK: Incomplete .xapk missing base.apk blocked cleanly");

            // 3. Safe cancellation mid-transfer (use incompressible bytes so ZIP stays > 256 KB)
            server.UploadChunkDelayMs = 150;
            var incompressible = new byte[256 * 1024];
            new Random(42).NextBytes(incompressible);
            var bigApk = Path.Combine(tempDir, "big.apk");
            ApkValidationTests.WriteSyntheticApk(
                bigApk,
                "org.war.big",
                "Big App",
                "1.0",
                1,
                24,
                30,
                ".Main",
                ["arm64-v8a"],
                [],
                false,
                [("classes.dex", incompressible)]);

            using var cts = new CancellationTokenSource();
            var cancelStatuses = new List<string>();
            var cancelTask = manager.InstallAndLaunchAsync(bigApk, true, msg =>
            {
                cancelStatuses.Add(msg.Status);
                return Task.CompletedTask;
            }, cts.Token);
            await Task.Delay(120);
            cts.Cancel();
            var cancelRes = await cancelTask;
            TestRunner.AssertTrue(cancelRes.IsCancelled, "Mid-upload cancel returned IsCancelled");
            server.UploadChunkDelayMs = 0;
            Console.WriteLine("  OK: Safe cancellation mid-upload");

            // 4. Runtime disconnect/crash mid-upload
            server.SimulateDropMidUpload = true;
            var crashRes = await manager.InstallAndLaunchAsync(bigApk, true, _ => Task.CompletedTask, CancellationToken.None);
            TestRunner.AssertTrue(!crashRes.Success, "Dropped connection reported as failure");
            server.SimulateDropMidUpload = false;
            Console.WriteLine("  OK: Runtime crash/disconnect handled cleanly");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Wraps the real TinydroidRuntimeAdapter while substituting only the host
    /// bare-metal check so tests can execute inside any CI/dev environment.
    /// </summary>
    private sealed class TestWrappingTinydroidAdapter(WarConfig cfg, Logger logger, int port) : IAndroidRuntime
    {
        private readonly TinydroidRuntimeAdapter _inner = new(cfg, logger);

        public string RuntimeId => _inner.RuntimeId;
        public string DisplayName => _inner.DisplayName;
        public RuntimeDetectionResult DetectRuntime() => _inner.DetectRuntime();
        public string? GetRuntimeVersion() => _inner.GetRuntimeVersion();
        public CompatibilityResult CheckCompatibility(HostSystemInfo host, ApkMetadata? apk = null) =>
            _inner.CheckCompatibility(host with { IsGuestVm = false, IsContainerOrWine = false }, apk);
        public Task<OperationResult> StartRuntime(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Ok($"Test ADB server running on {port}."));
        public Task<OperationResult> StopRuntime(CancellationToken cancellationToken = default) =>
            Task.FromResult(OperationResult.Ok());
        public bool IsRuntimeRunning() => true;
        public Task<OperationResult> ConnectADB(CancellationToken cancellationToken = default) =>
            _inner.ConnectADB(cancellationToken);
        public Task<OperationResult> InstallAPK(string apkPath, bool replaceExisting, IProgress<int?>? progress = null, CancellationToken cancellationToken = default) =>
            _inner.InstallAPK(apkPath, replaceExisting, progress, cancellationToken);
        public Task<OperationResult> InstallSplitAPK(IReadOnlyList<string> apkPaths, bool replaceExisting, IProgress<int?>? progress = null, CancellationToken cancellationToken = default) =>
            _inner.InstallSplitAPK(apkPaths, replaceExisting, progress, cancellationToken);
        public Task<OperationResult> LaunchApplication(string packageName, string? launchActivity = null, CancellationToken cancellationToken = default) =>
            _inner.LaunchApplication(packageName, launchActivity, cancellationToken);
        public Task<OperationResult> UninstallApplication(string packageName, CancellationToken cancellationToken = default) =>
            _inner.UninstallApplication(packageName, cancellationToken);
        public Task<OperationResult<IReadOnlyList<InstalledAppInfo>>> GetInstalledApplications(CancellationToken cancellationToken = default) =>
            _inner.GetInstalledApplications(cancellationToken);
        public Task<OperationResult<InstalledAppInfo>> GetApplicationMetadata(string packageName, CancellationToken cancellationToken = default) =>
            _inner.GetApplicationMetadata(packageName, cancellationToken);
        public RuntimeStatusSnapshot GetRuntimeStatus() => _inner.GetRuntimeStatus();
    }
}
