using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

public sealed record AclSystemInfo(
    int AndroidApiLevel,
    string AndroidVersion,
    string BuildId,
    string BuildType,
    string BuildTags,
    string BuildFingerprint,
    string CpuArchitecture,
    string CpuVendor,
    IReadOnlyList<string> SupportedInstructionSets,
    double TotalRamMb,
    double AvailableRamMb,
    double FreeStorageMb,
    int ScreenWidth,
    int ScreenHeight,
    int DisplayDpi,
    int RefreshHz,
    string Locale,
    string Timezone,
    int TimezoneUtcOffsetMinutes,
    bool BuildPropVerified);

public sealed record AclApiCapabilities(
    bool LiveRuntimeQueried,
    IReadOnlyDictionary<string, string> SystemProperties,
    bool StorageRootReady,
    bool ObbDirectoryReady,
    bool KeymapDirectoryReady,
    bool HasPackageInstallerApk,
    int SystemNativeLibraryCount,
    IReadOnlyList<string> SupportedInterfaces,
    IReadOnlyList<string> MissingOrLimitedInterfaces);

public sealed record AclHardwareCapabilities(
    uint LogicalCpus,
    string CpuArchitecture,
    IReadOnlyList<string> CpuSimdFeatures,
    GraphicsCapabilities Graphics,
    double TotalRamMb,
    double AvailableRamMb,
    int DisplayWidth,
    int DisplayHeight,
    int DisplayDpi,
    int RefreshHz,
    int KeyboardDevices,
    int MouseDevices,
    int HidDevices,
    IReadOnlyList<string> UnsupportedHardware);

public sealed record AclGraphicsPolicy(
    string RequestedMode,
    string SelectedGlMode,
    int RecommendedFps,
    string Reason,
    string FrameSyncNote,
    string TextureMemoryNote);

public sealed class AclAppOverride
{
    public string? GlMode { get; set; }
    public int? TargetFps { get; set; }
    public string? DisplaySize { get; set; }
    public int? DisplayDpi { get; set; }
}

/// <summary>
/// User-configurable device presentation preferences (display/locale/timezone/input/per-app).
/// Strictly separated from actual hardware identity and Android build properties.
/// </summary>
public sealed class AclDeviceConfig
{
    public string? DisplaySize { get; set; } = null;      // null = auto (e.g. "1280x720")
    public int? DisplayDpi { get; set; } = null;          // null = auto (120..640)
    public string? Locale { get; set; } = null;           // null = host locale (metadata preference only)
    public string? Timezone { get; set; } = null;         // null = host timezone (metadata preference only)
    public bool EnableKeyboard { get; set; } = true;
    public bool EnableMouse { get; set; } = true;
    public bool EnableKeymap { get; set; } = true;
    public Dictionary<string, AclAppOverride> PerAppOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record AclAntiCheatBoundary(
    bool IsVirtualized,
    bool SpoofsHardwareIdentity,
    bool ModifiesGameExecutables,
    bool InterceptsAntiCheat,
    bool InjectsCode,
    bool DisablesSecurity,
    string Statement);

public sealed record WarAclSnapshot(
    string LayerVersion,
    string ArchitectureFlow,
    AclSystemInfo SystemInfo,
    AclApiCapabilities ApiCapabilities,
    AclHardwareCapabilities Hardware,
    AclGraphicsPolicy GraphicsPolicy,
    AclDeviceConfig DeviceConfig,
    IReadOnlyDictionary<string, string> RuntimeEnvironmentSummary,
    AclAntiCheatBoundary AntiCheatBoundary);

/// <summary>
/// WAR Android OS Compatibility Layer (WAR-ACL, v1.1.0).
/// Sits lazily between WAR Core and the active Android runtime (Tinydroid) to
/// provide consistent, accurate Android system information, hardware capabilities,
/// graphics policy, device preferences, and live API checks — without ever
/// spoofing physical hardware or intercepting anti-cheat systems.
/// </summary>
public static class AndroidCompatLayer
{
    public const string LayerVersion = "1.0.5";
    public const string ArchitectureFlow =
        "Windows Host -> WAR Core Runtime -> WAR-ACL -> Android Runtime (Tinydroid) -> Android Applications";

    private static readonly Regex DisplaySizeRegex = new(@"^\d{3,4}x\d{3,4}$", RegexOptions.Compiled);

    public static string GetDeviceConfigPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WAR",
            "acl_device.json");

    public static AclDeviceConfig LoadDeviceConfig(Logger? logger = null)
    {
        var path = GetDeviceConfigPath();
        try
        {
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<AclDeviceConfig>(File.ReadAllText(path));
                if (cfg is not null)
                {
                    cfg.PerAppOverrides ??= new(StringComparer.OrdinalIgnoreCase);
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            logger?.Warn("WAR-ACL", $"Could not read '{path}', using defaults: {ex.Message}");
        }
        return new AclDeviceConfig();
    }

    public static void SaveDeviceConfig(AclDeviceConfig config)
    {
        var path = GetDeviceConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    /// <summary>
    /// Applies user display/density/graphics preferences from acl_device.json onto
    /// a cloned runtime config for launch (does not modify build.prop or hardware identity).
    /// </summary>
    public static WarConfig ApplyDeviceConfigForLaunch(
        WarConfig baseConfig,
        AclDeviceConfig deviceConfig,
        GraphicsCapabilities graphics,
        ulong totalRamBytes,
        string? packageName = null)
    {
        var effective = new WarConfig
        {
            RuntimeId = baseConfig.RuntimeId,
            TinydroidPath = baseConfig.TinydroidPath,
            TinydroidDataPath = baseConfig.TinydroidDataPath,
            AdbPort = baseConfig.AdbPort,
            MemoryBudgetMb = baseConfig.MemoryBudgetMb,
            GlMode = baseConfig.GlMode,
            GameMode = baseConfig.GameMode,
            SharedFolderPath = baseConfig.SharedFolderPath,
            DisplaySize = baseConfig.DisplaySize,
            DisplayDpi = baseConfig.DisplayDpi,
            TargetFps = baseConfig.TargetFps,
            DisablePack = baseConfig.DisablePack,
            Rgb565 = baseConfig.Rgb565,
            SafeWrites = baseConfig.SafeWrites,
            DisableTelemetry = baseConfig.DisableTelemetry,
            EnableNetwork = baseConfig.EnableNetwork,
            AutoLaunchAfterInstall = baseConfig.AutoLaunchAfterInstall,
            InstallTimeoutCheckEnabled = baseConfig.InstallTimeoutCheckEnabled,
            InstallTimeoutSeconds = baseConfig.InstallTimeoutSeconds,
            RuntimeStartTimeoutSeconds = baseConfig.RuntimeStartTimeoutSeconds,
            PerformanceProfile = baseConfig.PerformanceProfile,
            ProcessPriority = baseConfig.ProcessPriority
        };

        if (!string.IsNullOrWhiteSpace(deviceConfig.DisplaySize) &&
            DisplaySizeRegex.IsMatch(deviceConfig.DisplaySize))
        {
            effective.DisplaySize = deviceConfig.DisplaySize;
        }
        if (deviceConfig.DisplayDpi is >= 120 and <= 640)
        {
            effective.DisplayDpi = deviceConfig.DisplayDpi;
        }

        string requestedGl = effective.GlMode;
        if (!string.IsNullOrWhiteSpace(packageName) &&
            deviceConfig.PerAppOverrides.TryGetValue(packageName, out var ov))
        {
            if (!string.IsNullOrWhiteSpace(ov.DisplaySize) && DisplaySizeRegex.IsMatch(ov.DisplaySize))
                effective.DisplaySize = ov.DisplaySize;
            if (ov.DisplayDpi is >= 120 and <= 640)
                effective.DisplayDpi = ov.DisplayDpi;
            if (ov.GlMode is "auto" or "gpu" or "cpu")
                requestedGl = ov.GlMode;
            if (ov.TargetFps is >= 15 and <= 240)
                effective.TargetFps = ov.TargetFps;
        }

        var (mode, recFps, _) = NativeBridge.ResolveAclGraphicsPolicy(graphics, totalRamBytes, requestedGl);
        effective.GlMode = mode;
        if (!effective.TargetFps.HasValue)
        {
            effective.TargetFps = recFps;
        }

        return effective;
    }

    public static unsafe WarAclSnapshot CaptureSnapshot(
        IAndroidRuntime runtime,
        WarConfig config,
        Logger? logger = null,
        bool queryLiveRuntime = true,
        string? packageName = null)
    {
        var det = runtime.DetectRuntime();
        var buildPropPath = !string.IsNullOrWhiteSpace(det.SystemImagePath)
            ? Path.Combine(det.SystemImagePath, "system", "build.prop")
            : null;
        var diskProbe = det.DataDirectoryPath
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var (_, raw) = NativeBridge.ProbeAclSystem(buildPropPath, diskProbe);
        var graphics = NativeBridge.ProbeGraphics();
        var deviceConfig = LoadDeviceConfig(logger);

        var simd = new List<string>();
        if (raw.HasSse42 != 0) simd.Add("SSE4.2");
        if (raw.HasPopcnt != 0) simd.Add("POPCNT");
        if (raw.HasAes != 0) simd.Add("AES-NI");
        if (raw.HasAvx != 0) simd.Add("AVX");
        if (raw.HasAvx2 != 0) simd.Add("AVX2");
        if (raw.HasFma != 0) simd.Add("FMA");

        var abiList = Marshal.PtrToStringUTF8((IntPtr)raw.AndroidAbiList);
        if (string.IsNullOrWhiteSpace(abiList)) abiList = TinydroidRuntimeAdapter.RequiredNativeAbi;

        var androidVer = Marshal.PtrToStringUTF8((IntPtr)raw.AndroidRelease);
        if (string.IsNullOrWhiteSpace(androidVer)) androidVer = "11";

        var sysInfo = new AclSystemInfo(
            AndroidApiLevel: raw.AndroidApiLevel > 0 ? (int)raw.AndroidApiLevel : TinydroidRuntimeAdapter.AndroidApiLevel,
            AndroidVersion: androidVer,
            BuildId: Marshal.PtrToStringUTF8((IntPtr)raw.AndroidBuildId) ?? string.Empty,
            BuildType: Marshal.PtrToStringUTF8((IntPtr)raw.AndroidBuildType) ?? "unknown",
            BuildTags: Marshal.PtrToStringUTF8((IntPtr)raw.AndroidBuildTags) ?? "unknown",
            BuildFingerprint: Marshal.PtrToStringUTF8((IntPtr)raw.AndroidFingerprint) ?? string.Empty,
            CpuArchitecture: Marshal.PtrToStringUTF8((IntPtr)raw.CpuArch) ?? "unknown",
            CpuVendor: Marshal.PtrToStringUTF8((IntPtr)raw.CpuVendor) ?? "unknown",
            SupportedInstructionSets: abiList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            TotalRamMb: Math.Round(raw.TotalRamBytes / (1024.0 * 1024.0), 1),
            AvailableRamMb: Math.Round(raw.AvailableRamBytes / (1024.0 * 1024.0), 1),
            FreeStorageMb: Math.Round(raw.FreeDiskBytes / (1024.0 * 1024.0), 1),
            ScreenWidth: (int)raw.ScreenWidth,
            ScreenHeight: (int)raw.ScreenHeight,
            DisplayDpi: (int)raw.DisplayDpi,
            RefreshHz: (int)raw.RefreshHz,
            Locale: Marshal.PtrToStringUTF8((IntPtr)raw.Locale) ?? "en-US",
            Timezone: Marshal.PtrToStringUTF8((IntPtr)raw.TimezoneName) ?? string.Empty,
            TimezoneUtcOffsetMinutes: raw.TimezoneUtcOffsetMinutes,
            BuildPropVerified: raw.BuildPropFound != 0);

        var requestedGl = config.GlMode;
        if (!string.IsNullOrWhiteSpace(packageName) &&
            deviceConfig.PerAppOverrides.TryGetValue(packageName, out var ov) &&
            ov.GlMode is "auto" or "gpu" or "cpu")
        {
            requestedGl = ov.GlMode;
        }
        var (selGl, recFps, glReason) = NativeBridge.ResolveAclGraphicsPolicy(graphics, raw.TotalRamBytes, requestedGl);

        var gfxPolicy = new AclGraphicsPolicy(
            RequestedMode: requestedGl,
            SelectedGlMode: selGl,
            RecommendedFps: recFps,
            Reason: glReason,
            FrameSyncNote: selGl == "cpu"
                ? "Software rendering paces frames on CPU; cap FPS at 30 on low-spec/dual-core PCs."
                : "Frame pacing synchronized with Tinydroid window and host monitor refresh rate.",
            TextureMemoryNote: raw.TotalRamBytes <= 2048UL * 1024 * 1024
                ? "Low host RAM (<=2 GB): cold-page packing stays active to bound texture/heap memory."
                : "Host RAM allows standard texture allocation within configured performance profile.");

        var hw = new AclHardwareCapabilities(
            LogicalCpus: raw.LogicalCpus,
            CpuArchitecture: sysInfo.CpuArchitecture,
            CpuSimdFeatures: simd,
            Graphics: graphics,
            TotalRamMb: sysInfo.TotalRamMb,
            AvailableRamMb: sysInfo.AvailableRamMb,
            DisplayWidth: sysInfo.ScreenWidth,
            DisplayHeight: sysInfo.ScreenHeight,
            DisplayDpi: sysInfo.DisplayDpi,
            RefreshHz: sysInfo.RefreshHz,
            KeyboardDevices: (int)raw.KeyboardCount,
            MouseDevices: (int)raw.MouseCount,
            HidDevices: (int)raw.HidCount,
            UnsupportedHardware:
            [
                "Camera",
                "Microphone",
                "Bluetooth",
                "GPS / location sensors",
                "Accelerometer / gyroscope",
                "NFC / USB / telephony"
            ]);

        var api = BuildApiCapabilities(det, config, queryLiveRuntime && runtime.IsRuntimeRunning());

        var envSummary = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ANDROID_RUNTIME"] = $"{runtime.RuntimeId} v{det.Version ?? "unknown"}",
            ["ANDROID_API_LEVEL"] = sysInfo.AndroidApiLevel.ToString(),
            ["ANDROID_CPU_ABILIST"] = abiList,
            ["WAR_DISPLAY_PREF"] = deviceConfig.DisplaySize ?? "auto",
            ["WAR_DENSITY_PREF"] = deviceConfig.DisplayDpi?.ToString() ?? "auto",
            ["WAR_LOCALE_PREF"] = deviceConfig.Locale ?? sysInfo.Locale,
            ["WAR_TIMEZONE_PREF"] = deviceConfig.Timezone ?? sysInfo.Timezone,
            ["WAR_GL_MODE"] = selGl,
            ["WAR_SHARED_DIR"] = string.IsNullOrWhiteSpace(config.SharedFolderPath) ? "none" : "/sdcard/Computer"
        };

        var boundary = new AclAntiCheatBoundary(
            IsVirtualized: true,
            SpoofsHardwareIdentity: false,
            ModifiesGameExecutables: false,
            InterceptsAntiCheat: false,
            InjectsCode: false,
            DisablesSecurity: false,
            Statement:
                "WAR-ACL transparently reports the actual Tinydroid Android 11 (userdebug) runtime and host hardware. " +
                "It never hides virtualization, spoofs device fingerprints, injects code, modifies APKs, or intercepts anti-cheat checks.");

        return new WarAclSnapshot(
            LayerVersion: LayerVersion,
            ArchitectureFlow: ArchitectureFlow,
            SystemInfo: sysInfo,
            ApiCapabilities: api,
            Hardware: hw,
            GraphicsPolicy: gfxPolicy,
            DeviceConfig: deviceConfig,
            RuntimeEnvironmentSummary: envSummary,
            AntiCheatBoundary: boundary);
    }

    private static AclApiCapabilities BuildApiCapabilities(RuntimeDetectionResult det, WarConfig config, bool queryLive)
    {
        var apiReport = CompatibilityEngine.InspectAndroidApi(det);
        var props = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ro.build.version.sdk"] = apiReport.RuntimeApiLevel.ToString(),
            ["ro.build.version.release"] = apiReport.AndroidRelease,
            ["ro.build.type"] = apiReport.BuildType,
            ["ro.build.tags"] = apiReport.BuildTags,
            ["ro.product.cpu.abilist"] = apiReport.CpuAbiList,
            ["ro.system.build.fingerprint"] = apiReport.BuildFingerprint
        };

        bool liveOk = false;
        if (queryLive)
        {
            // Read-only documented Android system property queries over loopback ADB.
            var (rc, output) = NativeBridge.ExecAdb(
                config.AdbPort,
                "shell:getprop ro.build.version.sdk; getprop ro.build.version.release; getprop ro.product.cpu.abilist; getprop ro.build.type",
                3000);
            if (rc == 0 && !string.IsNullOrWhiteSpace(output))
            {
                var lines = output.Split('\n', StringSplitOptions.TrimEntries);
                if (lines.Length >= 4 && !string.IsNullOrWhiteSpace(lines[0]))
                {
                    props["live.ro.build.version.sdk"] = lines[0];
                    props["live.ro.build.version.release"] = lines[1];
                    props["live.ro.product.cpu.abilist"] = lines[2];
                    props["live.ro.build.type"] = lines[3];
                    liveOk = true;
                }
            }
        }

        var dataDir = det.DataDirectoryPath;
        bool storageOk = !string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(Path.Combine(dataDir, "storage", "emulated", "0"));
        bool obbOk = !string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(Path.Combine(dataDir, "storage", "emulated", "0", "Android", "obb"));
        bool keymapOk = !string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(Path.Combine(dataDir, "data", "system", "keys"));

        return new AclApiCapabilities(
            LiveRuntimeQueried: liveOk,
            SystemProperties: props,
            StorageRootReady: storageOk,
            ObbDirectoryReady: obbOk,
            KeymapDirectoryReady: keymapOk,
            HasPackageInstallerApk: apiReport.HasPackageInstallerApk,
            SystemNativeLibraryCount: apiReport.AvailableSystemLibraries.Count,
            SupportedInterfaces:
            [
                "Android 11 (API 30) framework (Tinydroid slim image)",
                "ADB package manager install / split session / list / uninstall",
                "Activity launch via resolved launcher component",
                "Emulated storage (/sdcard, /sdcard/Android/obb, optional /sdcard/Computer)",
                "App permission inspection & runtime warnings",
                "Keymap config (/data/system/keys/<pkg>)"
            ],
            MissingOrLimitedInterfaces:
            [
                "Google Play Services / Play Store / Play Integrity (absent; not spoofed)",
                "AOSP PackageInstaller.apk UI (slim image relies on ADB pm)",
                "32-bit armeabi-v7a / x86 / x86_64 native libraries (arm64-v8a only)",
                "API level 31+ (Android 12+) requirements",
                "Unimplemented Linux syscalls inside prebuilt Tinydroid binary (e.g. #271 process_vm_writev)",
                "Multi-window per-app native display (single foreground Android window)"
            ]);
    }
}
