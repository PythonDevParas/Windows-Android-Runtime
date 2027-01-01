using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

public sealed record AndroidApiReport(
    int RuntimeApiLevel,
    string AndroidRelease,
    string BuildType,
    string BuildTags,
    string CpuAbiList,
    string BuildFingerprint,
    bool HasPackageInstallerApk,
    IReadOnlyList<string> AvailableSystemLibraries,
    IReadOnlyList<string> Notes);

public sealed record SyscallAuditEntry(
    int Number,
    string Name,
    int Count);

public sealed record RuntimeLogAudit(
    bool LogFound,
    string? LogPath,
    IReadOnlyList<SyscallAuditEntry> UnimplementedSyscalls,
    int Arm64SignalEvents,
    int NativeLinkErrors,
    int SoftwareGlEvents,
    int PackageParserWarnings,
    int CrashEvents,
    IReadOnlyList<string> SampleErrors);

public sealed record NativeElfAudit(
    IReadOnlyList<string> InspectedLibraries,
    IReadOnlyList<string> NonArm64Libraries,
    IReadOnlyList<string> MissingDependencies,
    IReadOnlyList<string> Notes);

public sealed record GoogleServicesReport(
    bool RuntimeHasPlayServices,
    bool RuntimeHasPlayStore,
    bool RuntimeHasGsf,
    bool AppUsesGoogleServices,
    bool AppUsesPlayIntegrity,
    IReadOnlyList<string> DetectedDependencies,
    string Summary,
    string? MicrogSupportNote = null);

public sealed record AntiCheatNotice(
    bool Detected,
    IReadOnlyList<string> MatchedIndicators,
    string WarningMessage);

public sealed record CompatibilityReport(
    string Status,
    string Summary,
    string? PackageName,
    string? ApplicationName,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Recommendations,
    HostSystemInfo Host,
    GraphicsCapabilities Graphics,
    AndroidApiReport AndroidApi,
    GoogleServicesReport GoogleServices,
    NativeElfAudit? NativeElf,
    AntiCheatNotice AntiCheat,
    RuntimeLogAudit? RuntimeLogs);

/// <summary>
/// WAR Compatibility Engine (v1.1):
/// Inspects host capabilities, Android runtime APIs, ARM64 ELF dependencies,
/// unimplemented syscalls reported by Tinydroid, graphics (OpenGL/Vulkan),
/// Google Services availability, and transparent anti-cheat incompatibility
/// indicators. Never spoofs device identity or bypasses security checks.
/// </summary>
public static class CompatibilityEngine
{
    public const string TinydroidMicrogLimitationNote =
        "microG (GmsCore / FakeStore) cannot run on TinyDroid v0.11.5: TinyDroid lacks OS-level signature spoofing " +
        "(FAKE_PACKAGE_SIGNATURE), persistent cross-app Binder IPC (single-app/single-process runtime), and " +
        "/system/priv-app support. Aurora Store (store.exe) is WAR's sole built-in visible app store.";

    private const int EmAarch64 = 183;
    private const ulong DtNull = 0;
    private const ulong DtNeeded = 1;
    private const ulong DtStrTab = 5;
    private const uint PtLoad = 1;
    private const uint PtDynamic = 2;
    private const int MaxElfReadBytes = 32 * 1024 * 1024;
    private const int MaxElfFilesInspected = 40;

    // Verified Linux include/uapi/asm-generic/unistd.h (arm64) syscall numbers.
    private static readonly Dictionary<int, string> VerifiedArm64Syscalls = new()
    {
        [270] = "process_vm_readv",
        [271] = "process_vm_writev",
        [272] = "kcmp",
        [276] = "renameat2",
        [277] = "seccomp",
        [278] = "getrandom",
        [279] = "memfd_create",
        [280] = "bpf",
        [281] = "execveat",
        [285] = "copy_file_range",
        [286] = "preadv2",
        [289] = "pkey_alloc",
        [290] = "pkey_free",
        [291] = "statx",
        [293] = "rseq",
        [434] = "pidfd_open",
        [435] = "clone3",
        [436] = "close_range",
    };

    private static readonly HashSet<string> KnownAntiCheatLibraries = new(StringComparer.OrdinalIgnoreCase)
    {
        "libanogs.so",
        "libtersafe.so",
        "libtersafe2.so",
        "libxhunter1.so",
        "libpairipcore.so",
        "libGGP.so",
    };

    private static readonly string[] KnownAntiCheatPackagePrefixes =
    [
        "com.dts.freefiremax",
        "com.dts.freefireth",
        "com.garena.game.ffi",
        "com.tencent.ig",
        "com.pubg.imobile",
        "com.activision.callofduty.shooter",
        "com.epicgames.fortnite",
        "com.supercell.brawlstars",
    ];

    private static readonly Regex SyscallRegex =
        new(@"syscall\s+(\d+)\s+is\s+not\s+implemented", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static CompatibilityReport EvaluateEnvironment(
        IAndroidRuntime runtime,
        HostSystemInfo host,
        GraphicsCapabilities? graphics = null,
        bool includeLogAudit = true)
    {
        graphics ??= NativeBridge.ProbeGraphics();
        var det = runtime.DetectRuntime();
        var api = InspectAndroidApi(det);
        var gms = InspectGoogleServices(det, apk: null);
        var logAudit = includeLogAudit ? AnalyzeRuntimeLog(det.DataDirectoryPath) : null;

        var blockers = new List<string>();
        var warnings = new List<string>();
        var recs = new List<string>();

        var baseCompat = runtime.CheckCompatibility(host, apk: null);
        blockers.AddRange(baseCompat.Errors);
        warnings.AddRange(baseCompat.Warnings);

        if (!det.Found)
        {
            blockers.Add(det.ErrorMessage ?? "Embedded Android runtime (Android.engine) was not found.");
        }
        if (!graphics.SupportsGles3Offload)
        {
            warnings.Add(graphics.Recommendation);
            recs.Add("Use '--gl cpu' (or Balanced/Ultra Lightweight profile) on legacy GPUs without OpenGL 4.3 / WGL_ARB_create_context.");
        }
        if (host.TotalRamMb < 1536)
        {
            recs.Add("Use 'WAR.exe --profile ultra_lightweight' on low-RAM systems (1 GB target; heavy 3D games may still fail).");
        }
        if (logAudit is not null && logAudit.UnimplementedSyscalls.Count > 0)
        {
            var top = string.Join(", ", logAudit.UnimplementedSyscalls.Take(5).Select(s => $"{s.Name} ({s.Number}) x{s.Count}"));
            warnings.Add($"Unimplemented runtime syscalls observed in tinydroid.log: {top}.");
        }

        string status = !det.Found
            ? ApkCompatibilityStatus.Unknown
            : (blockers.Count > 0
                ? ApkCompatibilityStatus.Unsupported
                : (warnings.Count > 0 ? ApkCompatibilityStatus.PartiallyCompatible : ApkCompatibilityStatus.Compatible));

        string summary = status switch
        {
            ApkCompatibilityStatus.Compatible => "Host and Android runtime satisfy baseline compatibility requirements.",
            ApkCompatibilityStatus.PartiallyCompatible => "Runtime is usable with limitations noted below.",
            ApkCompatibilityStatus.Unsupported => blockers[0],
            _ => "Runtime files are missing; compatibility cannot be confirmed."
        };

        return new CompatibilityReport(
            Status: status,
            Summary: summary,
            PackageName: null,
            ApplicationName: null,
            Blockers: blockers,
            Warnings: warnings,
            Recommendations: recs,
            Host: host,
            Graphics: graphics,
            AndroidApi: api,
            GoogleServices: gms,
            NativeElf: null,
            AntiCheat: new AntiCheatNotice(false, [], string.Empty),
            RuntimeLogs: logAudit);
    }

    public static CompatibilityReport EvaluatePackage(
        IAndroidRuntime runtime,
        HostSystemInfo host,
        ApkMetadata apk,
        GraphicsCapabilities? graphics = null,
        bool inspectElfDependencies = true,
        bool includeLogAudit = false,
        IReadOnlyList<string>? allApkPaths = null)
    {
        graphics ??= NativeBridge.ProbeGraphics();
        var det = runtime.DetectRuntime();
        var api = InspectAndroidApi(det);
        var gms = InspectGoogleServices(det, apk);
        var antiCheat = DetectAntiCheatIndicators(apk);
        var logAudit = includeLogAudit ? AnalyzeRuntimeLog(det.DataDirectoryPath) : null;

        var blockers = new List<string>();
        var warnings = new List<string>();
        var recs = new List<string>();

        if (!apk.IsValid)
        {
            return new CompatibilityReport(
                Status: ApkCompatibilityStatus.Unknown,
                Summary: apk.ValidationError ?? "APK could not be validated.",
                PackageName: apk.PackageName,
                ApplicationName: apk.ApplicationName,
                Blockers: [apk.ValidationError ?? "Invalid APK file."],
                Warnings: [],
                Recommendations: ["Provide a valid, uncorrupted .apk, .xapk, .apks, or .apkm package."],
                Host: host,
                Graphics: graphics,
                AndroidApi: api,
                GoogleServices: gms,
                NativeElf: null,
                AntiCheat: antiCheat,
                RuntimeLogs: logAudit);
        }

        // Reuse adapter's authoritative hard checks (OS, VM, minSdk, ARM64 ABI, missing split).
        var baseCompat = runtime.CheckCompatibility(host, apk);
        blockers.AddRange(baseCompat.Errors);
        warnings.AddRange(baseCompat.Warnings);

        // Graphics feature checks (Module D).
        var glesStr = apk.FormatGlEsVersion();
        if (apk.RequiredGlEsVersion.HasValue)
        {
            int glesMajor = (apk.RequiredGlEsVersion.Value >> 16) & 0xFFFF;
            if (glesMajor >= 3 && !graphics.SupportsGles3Offload)
            {
                warnings.Add($"App declares OpenGL ES {glesStr}, but this PC lacks OpenGL 4.3 / WGL_ARB_create_context. CPU software fallback will run slowly.");
                recs.Add("3D performance may be limited on this GPU. Try '--profile compatibility' or update your Windows GPU driver if available.");
            }
        }
        if (apk.RequiredFeatures?.Any(f => f.Contains("vulkan", StringComparison.OrdinalIgnoreCase)) == true &&
            !graphics.VulkanAvailable)
        {
            warnings.Add("App declares a required Vulkan feature, but no Vulkan ICD device was detected on this PC.");
        }

        // Hardware features unavailable on Tinydroid.
        if (apk.RequiredFeatures is not null)
        {
            foreach (var f in apk.RequiredFeatures)
            {
                if (f.Contains("camera", StringComparison.OrdinalIgnoreCase) && !f.Contains("any", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"App marks '{f}' as required, which Tinydroid does not provide.");
                else if (f.Contains("telephony", StringComparison.OrdinalIgnoreCase) || f.Contains("nfc", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"App marks '{f}' as required, which Tinydroid does not support.");
            }
        }

        // Google Services & microG compatibility transparency (Module E).
        if (AppRegistry.IsHiddenBackgroundPackage(apk.PackageName))
        {
            warnings.Add(
                $"'{apk.PackageName}' is treated as a hidden background component (no Desktop/Start Menu shortcut will be created). " +
                TinydroidMicrogLimitationNote);
        }
        if (gms.AppUsesPlayIntegrity)
        {
            warnings.Add("App references Google Play Integrity / SafetyNet (or libpairipcore.so). WAR does NOT spoof Play Integrity or device certification; the app may refuse to run.");
        }
        else if (gms.AppUsesGoogleServices && !gms.RuntimeHasPlayServices)
        {
            warnings.Add("App references Google Play Services / Play Store, which are not installed in Tinydroid. microG (GmsCore/FakeStore) cannot supply Play Services on TinyDroid v0.11.5 (no FAKE_PACKAGE_SIGNATURE, Binder IPC, or /system/priv-app). Online login, push notifications, or in-app billing may fail.");
        }

        // Anti-cheat transparency (Section 3).
        if (antiCheat.Detected)
        {
            warnings.Add(antiCheat.WarningMessage);
            recs.Add("Do NOT run protected anti-cheat games in uncertified third-party runtimes if you want to avoid account suspensions.");
        }

        // RAM requirement heuristic for heavy packages / game engines.
        bool isHeavyEngine = apk.NativeLibrariesByAbi is not null &&
                             apk.NativeLibrariesByAbi.Values.Any(list =>
                                 list.Any(n => n.Equals("libil2cpp.so", StringComparison.OrdinalIgnoreCase) ||
                                               n.Equals("libUE4.so", StringComparison.OrdinalIgnoreCase) ||
                                               n.Equals("libUnreal.so", StringComparison.OrdinalIgnoreCase) ||
                                               n.Equals("libunity.so", StringComparison.OrdinalIgnoreCase)));
        if ((apk.FileSizeBytes >= 150L * 1024 * 1024 || isHeavyEngine) && host.AvailableRamMb < 900)
        {
            warnings.Add($"Heavy app/game detected ({apk.FileSizeBytes / (1024.0 * 1024.0):0} MB{(isHeavyEngine ? ", 3D engine native lib" : "")}) while only {host.AvailableRamMb:0} MB RAM is free. Expect slow loading or out-of-memory failures.");
            recs.Add("Close other programs or switch to 'WAR.exe --profile ultra_lightweight' before launching.");
        }

        // Native ARM64 ELF dependency inspection (Module B).
        NativeElfAudit? elfAudit = null;
        if (inspectElfDependencies &&
            apk.SupportedAbis.Contains("arm64-v8a", StringComparer.OrdinalIgnoreCase))
        {
            var pathsToScan = (allApkPaths is { Count: > 0 } ? allApkPaths : [apk.FilePath])
                .Where(File.Exists)
                .ToArray();
            if (pathsToScan.Length > 0)
            {
                elfAudit = InspectApkArm64Elf(apk, api.AvailableSystemLibraries, pathsToScan);
                if (elfAudit.NonArm64Libraries.Count > 0)
                {
                    warnings.Add($"Found non-AArch64 ELF file(s) under lib/arm64-v8a: {string.Join(", ", elfAudit.NonArm64Libraries.Take(5))}.");
                }
                if (elfAudit.MissingDependencies.Count > 0)
                {
                    warnings.Add($"ARM64 native library dependency check flagged missing .so reference(s): {string.Join(", ", elfAudit.MissingDependencies.Take(8))}.");
                }
            }
        }

        // Honest classification (never claim Compatible without sufficient evidence).
        string status;
        if (!det.Found)
        {
            status = ApkCompatibilityStatus.Unknown;
        }
        else if (blockers.Count > 0)
        {
            status = ApkCompatibilityStatus.Unsupported;
        }
        else if (warnings.Count > 0 || !apk.MinSdkVersion.HasValue)
        {
            status = ApkCompatibilityStatus.PartiallyCompatible;
        }
        else
        {
            status = ApkCompatibilityStatus.Compatible;
        }

        var distinctWarnings = warnings.Distinct(StringComparer.Ordinal).ToArray();
        var distinctRecs = recs.Distinct(StringComparer.Ordinal).ToArray();

        string summary = status switch
        {
            ApkCompatibilityStatus.Compatible =>
                $"'{apk.ApplicationName}' meets baseline Android 11 (API 30) / ARM64 / host requirements.",
            ApkCompatibilityStatus.PartiallyCompatible =>
                $"'{apk.ApplicationName}' may run with caveats ({distinctWarnings.Length} notice{(distinctWarnings.Length == 1 ? "" : "s")}).",
            ApkCompatibilityStatus.Unsupported => blockers[0],
            _ => "Runtime is missing or APK metadata is incomplete; compatibility is unknown."
        };

        return new CompatibilityReport(
            Status: status,
            Summary: summary,
            PackageName: apk.PackageName,
            ApplicationName: apk.ApplicationName,
            Blockers: blockers.Distinct(StringComparer.Ordinal).ToArray(),
            Warnings: distinctWarnings,
            Recommendations: distinctRecs,
            Host: host,
            Graphics: graphics,
            AndroidApi: api,
            GoogleServices: gms,
            NativeElf: elfAudit,
            AntiCheat: antiCheat,
            RuntimeLogs: logAudit);
    }

    /// <summary>
    /// Fast pre-launch anti-cheat / protected-app check using saved package ID and
    /// on-disk runtime metadata (no full APK re-hashing on every shortcut launch).
    /// </summary>
    public static AntiCheatNotice CheckPackageAntiCheatForLaunch(string packageName, string? runtimeDataDir = null)
    {
        var indicators = new List<string>();
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            foreach (var prefix in KnownAntiCheatPackagePrefixes)
            {
                if (packageName.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    packageName.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                {
                    indicators.Add($"package:{packageName}");
                    break;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(runtimeDataDir))
        {
            try
            {
                var appDir = Path.Combine(runtimeDataDir, "data", "app", packageName);
                var apkFile = Path.Combine(runtimeDataDir, "data", "app", $"{packageName}.apk");
                IEnumerable<string> apks = Directory.Exists(appDir)
                    ? Directory.GetFiles(appDir, "*.apk", SearchOption.TopDirectoryOnly)
                    : (File.Exists(apkFile) ? [apkFile] : []);

                foreach (var candidate in apks.Take(4))
                {
                    using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                    foreach (var entry in zip.Entries)
                    {
                        var name = Path.GetFileName(entry.FullName);
                        if (KnownAntiCheatLibraries.Contains(name))
                        {
                            var tag = $"native:{name}";
                            if (!indicators.Contains(tag, StringComparer.OrdinalIgnoreCase))
                                indicators.Add(tag);
                        }
                    }
                }
            }
            catch
            {
                // Pre-launch check must never crash launch when a file is locked.
            }
        }

        return BuildAntiCheatNotice(indicators);
    }

    public static AntiCheatNotice DetectAntiCheatIndicators(ApkMetadata apk)
    {
        var indicators = new List<string>();
        if (!string.IsNullOrWhiteSpace(apk.PackageName))
        {
            foreach (var prefix in KnownAntiCheatPackagePrefixes)
            {
                if (apk.PackageName.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    apk.PackageName.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
                {
                    indicators.Add($"package:{apk.PackageName}");
                    break;
                }
            }
        }

        if (apk.NativeLibrariesByAbi is not null)
        {
            foreach (var libs in apk.NativeLibrariesByAbi.Values)
            {
                foreach (var lib in libs)
                {
                    if (KnownAntiCheatLibraries.Contains(lib))
                    {
                        var tag = $"native:{lib}";
                        if (!indicators.Contains(tag, StringComparer.OrdinalIgnoreCase))
                            indicators.Add(tag);
                    }
                }
            }
        }

        return BuildAntiCheatNotice(indicators);
    }

    private static AntiCheatNotice BuildAntiCheatNotice(List<string> indicators)
    {
        if (indicators.Count == 0)
            return new AntiCheatNotice(false, [], string.Empty);

        return new AntiCheatNotice(
            Detected: true,
            MatchedIndicators: indicators,
            WarningMessage:
                "This app appears to use anti-cheat, integrity, or protected-runtime enforcement " +
                $"({string.Join(", ", indicators)}). WAR does NOT hide itself, spoof device identity, " +
                "or bypass anti-cheat checks — launching it in Tinydroid may fail or result in an account ban.");
    }

    public static AndroidApiReport InspectAndroidApi(RuntimeDetectionResult det)
    {
        int apiLevel = TinydroidRuntimeAdapter.AndroidApiLevel;
        string release = "11";
        string buildType = "unknown";
        string buildTags = "unknown";
        string abiList = TinydroidRuntimeAdapter.RequiredNativeAbi;
        string fingerprint = "unknown";
        bool hasPkgInstaller = false;
        var libs = new List<string>();
        var notes = new List<string>();

        if (det.Found && !string.IsNullOrWhiteSpace(det.SystemImagePath))
        {
            var propPath = Path.Combine(det.SystemImagePath, "system", "build.prop");
            if (File.Exists(propPath))
            {
                try
                {
                    foreach (var raw in File.ReadLines(propPath))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith('#')) continue;
                        var eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        var key = line[..eq].Trim();
                        var val = line[(eq + 1)..].Trim();
                        switch (key)
                        {
                            case "ro.build.version.sdk":
                                if (int.TryParse(val, out var sdk)) apiLevel = sdk;
                                break;
                            case "ro.build.version.release":
                                release = val;
                                break;
                            case "ro.build.type":
                                buildType = val;
                                break;
                            case "ro.build.tags":
                                buildTags = val;
                                break;
                            case "ro.product.cpu.abilist":
                                abiList = val;
                                break;
                            case "ro.system.build.fingerprint":
                                fingerprint = val;
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    notes.Add($"Could not read build.prop: {ex.Message}");
                }
            }
            else
            {
                notes.Add("system/build.prop not found in runtime image.");
            }

            var lib64Dir = Path.Combine(det.SystemImagePath, "system", "lib64");
            if (Directory.Exists(lib64Dir))
            {
                try
                {
                    libs.AddRange(Directory.GetFiles(lib64Dir, "*.so", SearchOption.TopDirectoryOnly)
                        .Select(Path.GetFileName)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Cast<string>()
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                }
                catch { }
            }

            foreach (var appRoot in new[]
                     {
                         Path.Combine(det.SystemImagePath, "system", "app"),
                         Path.Combine(det.SystemImagePath, "system", "priv-app")
                     })
            {
                if (!Directory.Exists(appRoot)) continue;
                try
                {
                    if (Directory.EnumerateFileSystemEntries(appRoot, "*PackageInstaller*", SearchOption.AllDirectories).Any())
                        hasPkgInstaller = true;
                }
                catch { }
            }

            if (!hasPkgInstaller)
                notes.Add("Slim Tinydroid image does not include AOSP PackageInstaller.apk; WAR uses ADB pm commands instead.");
            if (buildType.Equals("userdebug", StringComparison.OrdinalIgnoreCase))
                notes.Add("Runtime system image reports build type 'userdebug' / 'test-keys' (standard AOSP emulator/test image, uncertified).");
        }
        else
        {
            notes.Add("Runtime system image not found.");
        }

        return new AndroidApiReport(apiLevel, release, buildType, buildTags, abiList, fingerprint, hasPkgInstaller, libs, notes);
    }

    public static GoogleServicesReport InspectGoogleServices(RuntimeDetectionResult det, ApkMetadata? apk)
    {
        bool hasGms = HasInstalledPackage(det, "com.google.android.gms");
        bool hasPlayStore = HasInstalledPackage(det, "com.android.vending");
        bool hasGsf = HasInstalledPackage(det, "com.google.android.gsf");

        var deps = new List<string>();
        bool appUsesGms = false;
        bool appUsesIntegrity = false;

        if (apk is not null)
        {
            foreach (var p in apk.RequestedPermissions)
            {
                if (p.StartsWith("com.google.android.gms.", StringComparison.Ordinal) ||
                    p.StartsWith("com.google.android.c2dm.", StringComparison.Ordinal) ||
                    p.StartsWith("com.android.vending.BILLING", StringComparison.Ordinal))
                {
                    appUsesGms = true;
                    deps.Add($"perm:{p}");
                }
            }
            if (apk.UsesLibraries is not null)
            {
                foreach (var lib in apk.UsesLibraries)
                {
                    if (lib.Contains("google", StringComparison.OrdinalIgnoreCase))
                    {
                        appUsesGms = true;
                        deps.Add($"uses-library:{lib}");
                    }
                }
            }
            if (apk.MetaDataKeys is not null)
            {
                foreach (var key in apk.MetaDataKeys)
                {
                    if (key.StartsWith("com.google.android.gms.", StringComparison.Ordinal) ||
                        key.StartsWith("com.google.android.play.", StringComparison.Ordinal) ||
                        key.StartsWith("firebase_", StringComparison.OrdinalIgnoreCase))
                    {
                        appUsesGms = true;
                        deps.Add($"meta:{key}");
                        if (key.Contains("integrity", StringComparison.OrdinalIgnoreCase) ||
                            key.Contains("safetynet", StringComparison.OrdinalIgnoreCase))
                        {
                            appUsesIntegrity = true;
                        }
                    }
                }
            }
            if (apk.NativeLibrariesByAbi is not null &&
                apk.NativeLibrariesByAbi.Values.Any(list => list.Any(n => n.Equals("libpairipcore.so", StringComparison.OrdinalIgnoreCase))))
            {
                appUsesIntegrity = true;
                deps.Add("native:libpairipcore.so");
            }
        }

        string summary;
        if (hasGms && hasPlayStore)
            summary = "Google Play Services and Play Store packages were detected in the runtime.";
        else if (appUsesIntegrity)
            summary = "Google Play Integrity / pairipcore detected. Tinydroid does not include certified Google Play Services, and WAR does not spoof Play Integrity.";
        else if (appUsesGms)
            summary = "App references Google Play Services, which are absent from Tinydroid. Features requiring GMS/Play Store may not work.";
        else
            summary = "Google Play Services and Play Store are not installed in Tinydroid.";

        return new GoogleServicesReport(
            hasGms,
            hasPlayStore,
            hasGsf,
            appUsesGms,
            appUsesIntegrity,
            deps.Distinct(StringComparer.Ordinal).Take(20).ToArray(),
            summary,
            TinydroidMicrogLimitationNote);
    }

    public static RuntimeLogAudit AnalyzeRuntimeLog(string? dataDirectoryPath, int maxTailLines = 1500)
    {
        if (string.IsNullOrWhiteSpace(dataDirectoryPath))
            return new RuntimeLogAudit(false, null, [], 0, 0, 0, 0, 0, []);

        var logPath = Path.Combine(dataDirectoryPath, "tinydroid.log");
        if (!File.Exists(logPath))
            return new RuntimeLogAudit(false, logPath, [], 0, 0, 0, 0, 0, []);

        var syscalls = new Dictionary<int, int>();
        int armSignals = 0, linkErrs = 0, softGl = 0, parserWarns = 0, crashes = 0;
        var sampleErrors = new List<string>();

        try
        {
            var lines = ReadTailLines(logPath, maxTailLines);
            foreach (var line in lines)
            {
                var sm = SyscallRegex.Match(line);
                if (sm.Success && int.TryParse(sm.Groups[1].Value, out var num))
                {
                    syscalls[num] = syscalls.TryGetValue(num, out var c) ? c + 1 : 1;
                }
                if (line.Contains("native: signal", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Svc, pc", StringComparison.OrdinalIgnoreCase))
                {
                    armSignals++;
                }
                if (line.Contains("UnsatisfiedLinkError", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("dlopen failed", StringComparison.OrdinalIgnoreCase))
                {
                    linkErrs++;
                    AddSample(sampleErrors, line);
                }
                if (line.Contains("gl: the processor draws", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("without WGL_ARB_create_context", StringComparison.OrdinalIgnoreCase))
                {
                    softGl++;
                }
                if (line.Contains("PackageParser: Unknown element", StringComparison.OrdinalIgnoreCase))
                {
                    parserWarns++;
                }
                if (line.Contains("exit_group(", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("FATAL EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("SIGSEGV", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("SIGABRT", StringComparison.OrdinalIgnoreCase))
                {
                    crashes++;
                    AddSample(sampleErrors, line);
                }
            }
        }
        catch (Exception ex)
        {
            AddSample(sampleErrors, $"Could not read tinydroid.log: {ex.Message}");
        }

        var entries = syscalls
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .Select(kv => new SyscallAuditEntry(
                kv.Key,
                VerifiedArm64Syscalls.TryGetValue(kv.Key, out var n) ? n : $"syscall_{kv.Key}",
                kv.Value))
            .ToArray();

        return new RuntimeLogAudit(true, logPath, entries, armSignals, linkErrs, softGl, parserWarns, crashes, sampleErrors);
    }

    public static NativeElfAudit InspectApkArm64Elf(
        ApkMetadata apk,
        IReadOnlyList<string> systemLib64Names,
        IReadOnlyList<string>? apkPaths = null)
    {
        var inspected = new List<string>();
        var nonArm64 = new List<string>();
        var missingDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();

        var bundled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (apk.NativeLibrariesByAbi is not null &&
            apk.NativeLibrariesByAbi.TryGetValue("arm64-v8a", out var list))
        {
            foreach (var n in list) bundled.Add(n);
        }

        var available = new HashSet<string>(systemLib64Names, StringComparer.OrdinalIgnoreCase);
        // Core NDK/bionic libs exposed by Tinydroid even if loaded internally without separate files on disk.
        foreach (var builtin in new[]
                 {
                     "libc.so", "libm.so", "libdl.so", "libdl_android.so", "libstdc++.so",
                     "liblog.so", "libz.so", "libandroid.so", "libEGL.so", "libGLESv1_CM.so",
                     "libGLESv2.so", "libGLESv3.so", "libvulkan.so", "libOpenSLES.so",
                     "libjnigraphics.so", "libmediandk.so", "libnativewindow.so",
                     "libaaudio.so", "libbinder_ndk.so", "libcamera2ndk.so", "libOpenMAXAL.so",
                     "libc++.so", "libsync.so"
                 })
        {
            available.Add(builtin);
        }

        try
        {
            var targets = (apkPaths is { Count: > 0 } ? apkPaths : [apk.FilePath])
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            int inspectedBudget = MaxElfFilesInspected;
            foreach (var targetPath in targets)
            {
                if (inspectedBudget <= 0) break;
                using var fs = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

                var armEntries = zip.Entries
                    .Where(e =>
                    {
                        var norm = e.FullName.Replace('\\', '/');
                        return norm.StartsWith("lib/arm64-v8a/", StringComparison.Ordinal) &&
                               norm.EndsWith(".so", StringComparison.OrdinalIgnoreCase);
                    })
                    .Take(inspectedBudget)
                    .ToList();

                foreach (var entry in armEntries)
                {
                    var libName = Path.GetFileName(entry.FullName);
                    if (entry.Length < 64 || entry.Length > MaxElfReadBytes)
                    {
                        notes.Add($"Skipped ELF inspection for '{libName}' ({entry.Length} bytes).");
                        continue;
                    }

                    using var s = entry.Open();
                    using var ms = new MemoryStream((int)Math.Min(entry.Length, 1024 * 1024));
                    var buf = new byte[32768];
                    int total = 0, read;
                    while ((read = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += read;
                        if (total > MaxElfReadBytes) break;
                        ms.Write(buf, 0, read);
                    }
                    if (total > MaxElfReadBytes) continue;

                    inspected.Add(libName);
                    inspectedBudget--;
                    var data = ms.ToArray();
                    if (!TryParseElf64Needed(data, out int eMachine, out var needed))
                    {
                        nonArm64.Add($"{libName} (invalid ELF64)");
                        continue;
                    }
                    if (eMachine != EmAarch64)
                    {
                        nonArm64.Add($"{libName} (e_machine={eMachine})");
                        continue;
                    }
                    foreach (var dep in needed)
                    {
                        if (!bundled.Contains(dep) && !available.Contains(dep))
                        {
                            missingDeps.Add($"{libName} -> {dep}");
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            notes.Add($"ELF inspection incomplete: {ex.Message}");
        }

        return new NativeElfAudit(
            inspected,
            nonArm64,
            missingDeps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            notes);
    }

    public static bool TryParseElf64Needed(ReadOnlySpan<byte> data, out int eMachine, out List<string> needed)
    {
        eMachine = 0;
        needed = [];
        if (data.Length < 64) return false;
        // ELF magic + 64-bit (2) + little-endian (1)
        if (data[0] != 0x7F || data[1] != 'E' || data[2] != 'L' || data[3] != 'F') return false;
        if (data[4] != 2 || data[5] != 1) return false;

        eMachine = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
        ulong phoff = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(32, 8));
        ushort phentsize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(54, 2));
        ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(56, 2));
        if (phentsize < 56 || phnum == 0 || phoff + (ulong)phentsize * phnum > (ulong)data.Length)
            return true; // valid ELF64 header, no readable program headers

        var loads = new List<(ulong VAddr, ulong FileOff, ulong FileSize)>();
        ulong dynOff = 0, dynSize = 0;

        for (int i = 0; i < phnum; i++)
        {
            int off = (int)(phoff + (ulong)i * phentsize);
            uint pType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(off, 4));
            ulong pOffset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off + 8, 8));
            ulong pVaddr = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off + 16, 8));
            ulong pFilesz = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(off + 32, 8));
            if (pType == PtLoad)
                loads.Add((pVaddr, pOffset, pFilesz));
            else if (pType == PtDynamic)
            {
                dynOff = pOffset;
                dynSize = pFilesz;
            }
        }

        if (dynOff == 0 || dynSize < 16 || dynOff + dynSize > (ulong)data.Length)
            return true;

        var neededOffsets = new List<ulong>();
        ulong strTabVaddr = 0;
        for (ulong off = dynOff; off + 16 <= dynOff + dynSize; off += 16)
        {
            ulong tag = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)off, 8));
            ulong val = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice((int)off + 8, 8));
            if (tag == DtNull) break;
            if (tag == DtNeeded) neededOffsets.Add(val);
            else if (tag == DtStrTab) strTabVaddr = val;
        }

        if (strTabVaddr == 0 || neededOffsets.Count == 0) return true;

        // Translate virtual address of DT_STRTAB to file offset via PT_LOAD.
        ulong strTabFileOff = 0;
        bool foundLoad = false;
        foreach (var seg in loads)
        {
            if (strTabVaddr >= seg.VAddr && strTabVaddr < seg.VAddr + seg.FileSize)
            {
                strTabFileOff = seg.FileOff + (strTabVaddr - seg.VAddr);
                foundLoad = true;
                break;
            }
        }
        if (!foundLoad || strTabFileOff >= (ulong)data.Length) return true;

        foreach (var rel in neededOffsets)
        {
            ulong pos = strTabFileOff + rel;
            if (pos >= (ulong)data.Length) continue;
            int end = (int)pos;
            while (end < data.Length && data[end] != 0 && end - (int)pos < 256) end++;
            var name = Encoding.ASCII.GetString(data.Slice((int)pos, end - (int)pos));
            if (!string.IsNullOrWhiteSpace(name) && !needed.Contains(name, StringComparer.Ordinal))
                needed.Add(name);
        }

        return true;
    }

    private static bool HasInstalledPackage(RuntimeDetectionResult det, string packageId)
    {
        if (!string.IsNullOrWhiteSpace(det.SystemImagePath))
        {
            foreach (var sub in new[] { "app", "priv-app" })
            {
                var dir = Path.Combine(det.SystemImagePath, "system", sub);
                if (!Directory.Exists(dir)) continue;
                try
                {
                    if (Directory.EnumerateFileSystemEntries(dir, $"*{packageId}*", SearchOption.AllDirectories).Any())
                        return true;
                }
                catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(det.DataDirectoryPath))
        {
            if (File.Exists(Path.Combine(det.DataDirectoryPath, "data", "app", $"{packageId}.apk")) ||
                Directory.Exists(Path.Combine(det.DataDirectoryPath, "data", "app", packageId)) ||
                File.Exists(Path.Combine(det.DataDirectoryPath, "data", "system", "apps", $"data-app-{packageId}.apk.txt")) ||
                File.Exists(Path.Combine(det.DataDirectoryPath, "data", "system", "apps", $"data-app-{packageId}.txt")))
            {
                return true;
            }
        }
        return false;
    }

    private static List<string> ReadTailLines(string path, int maxLines)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long maxBytes = 512 * 1024;
        if (fs.Length > maxBytes)
            fs.Seek(fs.Length - maxBytes, SeekOrigin.Begin);
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var queue = new Queue<string>(Math.Min(maxLines, 256));
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (queue.Count >= maxLines) queue.Dequeue();
            queue.Enqueue(line);
        }
        return queue.ToList();
    }

    private static void AddSample(List<string> list, string line)
    {
        if (list.Count >= 12) return;
        var clean = DiagnosticsEngine.RedactSecrets(line.Trim());
        if (clean.Length > 260) clean = clean[..260] + "...";
        if (!list.Contains(clean, StringComparer.Ordinal))
            list.Add(clean);
    }
}
