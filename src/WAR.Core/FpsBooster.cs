using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using WAR.Core.Models;
using WAR.Runtime.Adapters;

namespace WAR.Core;

public sealed record FrameBottleneckReport(
    bool Found,
    double Fps,
    double FrameMs,
    double ArmMs,
    double OpenGlMs,
    double DrawingMs,
    double JavaMs,
    double CopyMs,
    string? RenderSize,
    string? WindowSize,
    string PrimaryBottleneck,
    IReadOnlyList<string> Suggestions);

public sealed record ProcessMemoryEntry(string Name, int Pid, double WorkingSetMb);

/// <summary>
/// Legitimate, zero-daemon FPS optimization toolkit for WAR.
/// Applies only real, measurable Windows + TinyDroid optimizations:
/// - Optimal GL mode selection (real OpenGL 4.3+ GPU vs CPU fallback)
/// - TinyDroid --game, --no-pack, --fps 60, and scaled internal resolution
/// - Optional AboveNormal/High priority for the active tinydroid.exe process
///   (never RealTime)
/// - Opt-in Windows High Performance power plan switch (prevents CPU downclocking)
/// - Real tinydroid.log frame-timing bottleneck analyzer
/// - Top RAM process snapshot & stale temp folder cleanup
///
/// Never injects into games, spoofs hardware, kills critical OS services, or
/// claims software rendering can match a hardware OpenGL 4.3+ GPU.
/// </summary>
public static class FpsBooster
{
    public const string HighPerfPowerGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    public const string BalancedPowerGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

    // Verified portrait sizes that rotate cleanly to 16:9 landscape in TinyDroid:
    //   "balanced" -> 360x640 @ 160 dpi (landscape 640x360 = -30.6% pixels vs 768x432)
    //   "ultra"    -> 288x512 @ 128 dpi (landscape 512x288 = -55.6% pixels vs 768x432)
    //   "default"  -> auto (TinyDroid default 432x768 @ 192 dpi)
    public static readonly (string Name, string? PortraitSize, int? Dpi, string Description)[] ResolutionPresets =
    [
        ("default", null, null, "Auto (default 768x432 landscape / 432x768 portrait)"),
        ("balanced", "360x640", 160, "640x360 landscape (-30.6% pixels, good readability)"),
        ("ultra", "288x512", 128, "512x288 landscape (-55.6% pixels, max speed for CPU OpenGL)")
    ];

    private static readonly Regex FrameLineRegex = new(
        @"([0-9.]+)\s+frames\s+per\s+second,\s+([0-9.]+)\s+ms\s+per\s+frame:(.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MetricArmRegex = new(@"ARM\s+([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex MetricGlRegex = new(@"OpenGL\s+([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex MetricDrawRegex = new(@"drawing\s+([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex MetricJavaRegex = new(@"Java\s+([0-9.]+)", RegexOptions.Compiled);
    private static readonly Regex ScreenWinRegex = new(@"screen\s+(\d+x\d+)\s+in\s+a\s+window\s+of\s+(\d+x\d+)", RegexOptions.Compiled);
    private static readonly Regex CopyMsRegex = new(@"copied\s+\d+x\s+in\s+([0-9.]+)\s+ms", RegexOptions.Compiled);

    public static string NormalizePriority(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_') switch
        {
            "high" => "high",
            "above" or "above_normal" or "abovenormal" or "boost" => "above_normal",
            _ => "normal"
        };

    public static string ApplyBoost(
        WarConfig config,
        AclDeviceConfig deviceConfig,
        GraphicsCapabilities graphics,
        string resolutionPreset = "balanced",
        string priority = "above_normal",
        bool enableRgb565 = false)
    {
        var normRes = (resolutionPreset ?? "balanced").Trim().ToLowerInvariant();
        var preset = ResolutionPresets.FirstOrDefault(p => p.Name == normRes);
        if (preset.Name is null) preset = ResolutionPresets[1]; // balanced

        config.GameMode = "on";
        config.DisablePack = true;
        config.TargetFps = 60;
        config.GlMode = graphics.SupportsGles3Offload && !graphics.IsSoftwareGl ? "gpu" : "cpu";
        config.SafeWrites = false;
        config.Rgb565 = enableRgb565;
        config.MemoryBudgetMb = 0; // unlimited with DisablePack = true
        config.ProcessPriority = NormalizePriority(priority);
        config.PerformanceProfile = PerformanceEngine.ProfileBalanced;

        deviceConfig.DisplaySize = preset.PortraitSize;
        deviceConfig.DisplayDpi = preset.Dpi;

        return preset.Description;
    }

    public static void RestoreDefaults(WarConfig config, AclDeviceConfig deviceConfig)
    {
        config.GameMode = "auto";
        config.DisablePack = false;
        config.TargetFps = null;
        config.GlMode = "auto";
        config.SafeWrites = false;
        config.Rgb565 = false;
        config.MemoryBudgetMb = 0;
        config.ProcessPriority = "normal";
        deviceConfig.DisplaySize = null;
        deviceConfig.DisplayDpi = null;
    }

    public static bool TryApplyPriorityToPid(uint pid, string? priorityName, out string detail)
    {
        var norm = NormalizePriority(priorityName);
        var cls = norm switch
        {
            "high" => ProcessPriorityClass.High,
            "above_normal" => ProcessPriorityClass.AboveNormal,
            _ => ProcessPriorityClass.Normal
        };

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            proc.PriorityClass = cls;
            detail = $"Set PID {pid} priority to {cls}.";
            return true;
        }
        catch (Exception ex)
        {
            detail = $"Could not change priority for PID {pid}: {ex.Message}";
            return false;
        }
    }

    public static FrameBottleneckReport AnalyzeLastFrameBottleneck(string? dataDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(dataDirectoryPath))
            return NotFound("Tinydroid storage directory was not found.");

        var logPath = Path.Combine(dataDirectoryPath, "tinydroid.log");
        if (!File.Exists(logPath))
            return NotFound("tinydroid.log not found yet. Launch a game briefly, then re-run --fps-boost --diagnose.");

        string? lastLine = null;
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long start = Math.Max(0, fs.Length - 256 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.Contains("frames per second,", StringComparison.OrdinalIgnoreCase))
                    lastLine = line;
            }
        }
        catch (Exception ex)
        {
            return NotFound($"Could not read tinydroid.log: {ex.Message}");
        }

        if (lastLine is null)
            return NotFound("No frame timing lines recorded yet in tinydroid.log.");

        var m = FrameLineRegex.Match(lastLine);
        if (!m.Success)
            return NotFound("Latest frame timing line could not be parsed.");

        double fps = ParseDouble(m.Groups[1].Value);
        double frameMs = ParseDouble(m.Groups[2].Value);
        string rest = m.Groups[3].Value;

        double armMs = ExtractDouble(MetricArmRegex, rest);
        double glMs = ExtractDouble(MetricGlRegex, rest);
        double drawMs = ExtractDouble(MetricDrawRegex, rest);
        double javaMs = ExtractDouble(MetricJavaRegex, rest);
        double copyMs = ExtractDouble(CopyMsRegex, rest);

        string? renderSize = null, windowSize = null;
        var sw = ScreenWinRegex.Match(rest);
        if (sw.Success)
        {
            renderSize = sw.Groups[1].Value;
            windowSize = sw.Groups[2].Value;
        }

        var suggestions = new List<string>();
        string primary;
        if (glMs > 0 && glMs >= armMs * 0.45 && glMs >= 15.0)
        {
            primary = $"OpenGL CPU software rendering ({glMs:0.0} ms / {frameMs:0.0} ms frame)";
            suggestions.Add("Keep the game window smaller (do not maximize) and use '--fps-boost --res ultra' (512x288) to cut pixel rasterization.");
            suggestions.Add("If your GPU lacks OpenGL 4.3 / WGL_ARB_create_context on Windows 10, hardware acceleration requires an OpenGL 4.3+ GPU or driver update.");
        }
        else if (drawMs >= 15.0 && drawMs >= glMs)
        {
            primary = $"2D frame composition/drawing ({drawMs:0.0} ms / {frameMs:0.0} ms frame)";
            suggestions.Add("Lower internal resolution via '--fps-boost --res ultra' (512x288) to cut pixel count.");
        }
        else if (armMs >= 20.0 && armMs >= glMs)
        {
            primary = $"ARM64 CPU emulation/game logic ({armMs:0.0} ms / {frameMs:0.0} ms frame)";
            suggestions.Add("Enable '--fps-boost --on --high-power' so CPU clocks stay at max frequency and TinyDroid gets AboveNormal priority.");
            suggestions.Add("Close heavy background apps to free CPU threads and RAM.");
        }
        else if (javaMs >= 25.0)
        {
            primary = $"Android Java/background threads ({javaMs:0.0} ms / {frameMs:0.0} ms frame)";
            suggestions.Add("Avoid running background downloads/stores alongside the game.");
        }
        else
        {
            primary = fps >= 28 ? "Balanced / near target frame rate" : "Mixed frame workload";
        }

        if (copyMs >= 4.0 && renderSize is not null && windowSize is not null && renderSize != windowSize)
        {
            suggestions.Add($"Window scaling copy is high ({copyMs:0.0} ms/frame: {renderSize} -> {windowSize}). Do NOT maximize the window.");
        }

        if (suggestions.Count == 0)
            suggestions.Add("No severe single bottleneck detected in the latest sample.");

        return new FrameBottleneckReport(true, fps, frameMs, armMs, glMs, drawMs, javaMs, copyMs, renderSize, windowSize, primary, suggestions);
    }

    public static IReadOnlyList<ProcessMemoryEntry> GetTopMemoryProcesses(int count = 6)
    {
        var list = new List<ProcessMemoryEntry>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                if (mb >= 20.0)
                    list.Add(new ProcessMemoryEntry(proc.ProcessName, proc.Id, Math.Round(mb, 1)));
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
        return list.OrderByDescending(p => p.WorkingSetMb).Take(Math.Max(1, count)).ToArray();
    }

    public static (bool Ok, string Message) SetWindowsPowerPlan(bool highPerformance)
    {
        var guid = highPerformance ? HighPerfPowerGuid : BalancedPowerGuid;
        var label = highPerformance ? "High Performance" : "Balanced";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                Arguments = $"/setactive {guid}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, "Could not start powercfg.exe.");
            p.WaitForExit(5000);
            if (p.ExitCode == 0)
                return (true, $"Windows power plan switched to {label} ({guid}).");
            var err = p.StandardError.ReadToEnd().Trim();
            return (false, $"powercfg exited {p.ExitCode}: {(string.IsNullOrEmpty(err) ? "High Performance scheme may not exist on this PC." : err)}");
        }
        catch (Exception ex)
        {
            return (false, $"Could not change power plan: {ex.Message}");
        }
    }

    public static string GetActivePowerPlanLine()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "powercfg.exe"),
                Arguments = "/getactivescheme",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return "unknown";
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(3000);
            return string.IsNullOrWhiteSpace(text) ? "unknown" : text;
        }
        catch
        {
            return "unknown";
        }
    }

    private static FrameBottleneckReport NotFound(string reason) =>
        new(false, 0, 0, 0, 0, 0, 0, 0, null, null, reason, []);

    private static double ExtractDouble(Regex rx, string text)
    {
        var m = rx.Match(text);
        return m.Success ? ParseDouble(m.Groups[1].Value) : 0.0;
    }

    private static double ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0.0;
}
