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
