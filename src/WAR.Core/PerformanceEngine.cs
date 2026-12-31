using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

/// <summary>
/// Lightweight, zero-daemon Performance Engine for WAR 1.1.
/// Manages the 3 performance profiles (Ultra Lightweight, Balanced, Compatibility),
/// captures on-demand CPU/RAM/process snapshots, and performs safe temp cleanup.
/// </summary>
public static class PerformanceEngine
{
    public const string ProfileUltraLightweight = "ultra_lightweight";
    public const string ProfileBalanced = "balanced";
    public const string ProfileCompatibility = "compatibility";

    public static string NormalizeProfile(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_') switch
        {
            "ultra_lightweight" or "ultra" or "light" or "lightweight" => ProfileUltraLightweight,
            "compatibility" or "compat" => ProfileCompatibility,
            _ => ProfileBalanced
        };

    public static string DisplayName(string profile) => NormalizeProfile(profile) switch
    {
        ProfileUltraLightweight => "Ultra Lightweight",
        ProfileCompatibility => "Compatibility",
        _ => "Balanced"
    };

    public static string RecommendProfile(HostSystemInfo host)
    {
        if (host.TotalRamMb <= 2048 || host.LogicalCpuCount <= 2)
            return ProfileUltraLightweight;
        return ProfileBalanced;
    }

    public static void ApplyProfile(WarConfig config, string profile, GraphicsCapabilities? graphics = null)
    {
        var normalized = NormalizeProfile(profile);
        config.PerformanceProfile = normalized;

        switch (normalized)
        {
            case ProfileUltraLightweight:
                config.MemoryBudgetMb = 0; // auto-sized tightly inside TinydroidRuntimeAdapter
                config.DisablePack = false;
                config.GameMode = "off";
                config.TargetFps = 30;
                config.GlMode = (graphics is not null && !graphics.SupportsGles3Offload) ? "cpu" : "auto";
                config.SafeWrites = false;
                config.Rgb565 = false; // preserve 32-bit color for GLES compatibility
                config.DisplaySize = null;
                config.DisplayDpi = null;
                break;

            case ProfileCompatibility:
                config.MemoryBudgetMb = 0;
                config.DisablePack = true;
                config.GameMode = "on";
                config.TargetFps = 60;
                config.GlMode = (graphics is not null && !graphics.SupportsGles3Offload) ? "cpu" : "auto";
                config.SafeWrites = true;
                config.Rgb565 = false;
                config.DisplaySize = null;
                config.DisplayDpi = null;
                break;

            default: // Balanced
                config.MemoryBudgetMb = 0;
                config.DisablePack = false;
                config.GameMode = "auto";
                config.TargetFps = 60;
                config.GlMode = "auto";
                config.SafeWrites = false;
                config.Rgb565 = false;
                config.DisplaySize = null;
                config.DisplayDpi = null;
                break;
        }
    }

    public static PerformanceSnapshot CaptureSnapshot(RuntimeManager runtimeManager, bool sampleCpu = true)
    {
        var host = runtimeManager.QueryHostInfo();
        var status = runtimeManager.GetStatus();
        var arch = NativeBridge.GetCpuArchitecture();
        var cpuPct = sampleCpu ? NativeBridge.SampleSystemCpuPercent(150) : 0.0;

        ulong ws = 0, priv = 0;
        if (status.IsRunning && status.ProcessId.HasValue)
        {
            (ws, priv) = NativeBridge.GetProcessMemoryBytes(status.ProcessId.Value);
        }

        int? budget = runtimeManager.ActiveRuntime is TinydroidRuntimeAdapter td
            ? td.ResolveEffectiveMemoryBudgetMb(host)
            : (runtimeManager.Config.MemoryBudgetMb >= 24 ? runtimeManager.Config.MemoryBudgetMb : null);

        return new PerformanceSnapshot(
            ActiveProfile: NormalizeProfile(runtimeManager.Config.PerformanceProfile),
            RecommendedProfile: RecommendProfile(host),
            CpuArchitecture: arch,
            LogicalCpuCount: host.LogicalCpuCount,
            SystemCpuPercent: cpuPct,
            TotalRamMb: Math.Round(host.TotalRamMb, 1),
            AvailableRamMb: Math.Round(host.AvailableRamMb, 1),
            MemoryLoadPercent: host.TotalRamBytes > 0
                ? (uint)Math.Clamp(((host.TotalRamBytes - host.AvailableRamBytes) * 100.0) / host.TotalRamBytes, 0, 100)
                : 0,
            FreeDiskMb: Math.Round(host.AvailableDiskMb, 1),
            RuntimeRunning: status.IsRunning,
            RuntimePid: status.ProcessId,
            RuntimeWorkingSetMb: Math.Round(ws / (1024.0 * 1024.0), 1),
            RuntimePrivateMb: Math.Round(priv / (1024.0 * 1024.0), 1),
            EffectiveMemoryBudgetMb: budget,
            CapturedAtUtc: DateTime.UtcNow);
    }

    /// <summary>
    /// Cleans abandoned WAR temporary extraction folders older than maxAge.
    /// Never deletes active directories or user app storage.
    /// </summary>
    public static int CleanupStaleTempDirs(TimeSpan? maxAge = null, Logger? logger = null)
    {
        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromHours(1));
        var tmpRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WAR",
            "tmp");
        if (!Directory.Exists(tmpRoot)) return 0;

        int removed = 0;
        foreach (var dir in Directory.GetDirectories(tmpRoot))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
            }
            catch (Exception ex)
            {
                logger?.Warn("PerformanceEngine", $"Skipped stale temp folder '{dir}': {ex.Message}");
            }
        }
        if (removed > 0)
            logger?.Info("PerformanceEngine", $"Cleaned {removed} stale temporary folder(s).");
        return removed;
    }
}
