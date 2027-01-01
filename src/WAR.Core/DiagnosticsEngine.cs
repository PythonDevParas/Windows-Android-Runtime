using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WAR.Core.Models;

namespace WAR.Core;

public sealed record DiagnosticReportResult(
    string JsonPath,
    string TextPath,
    DiagnosticReportPayload Payload);

public sealed record DiagnosticReportPayload(
    string WarVersion,
    string ReleaseTitle,
    DateTime GeneratedAtUtc,
    string WindowsVersion,
    string CpuArchitecture,
    RuntimeStatusSnapshot RuntimeStatus,
    PerformanceSnapshot Performance,
    CompatibilityReport Compatibility,
    WarAclSnapshot Acl,
    IReadOnlyList<AppRegistryEntry> RegisteredApps,
    IReadOnlyList<string> RecentWarLogIssues);

/// <summary>
/// Generates structured JSON + human-readable TXT diagnostic reports in WAR's logs
/// directory. Strictly redacts secrets (passwords, tokens, API keys, cookies) so
/// reports are safe to share for troubleshooting.
/// </summary>
public static class DiagnosticsEngine
{
    public const string WarVersion = "1.0.3";
    public const string ReleaseTitle = "WAR 1.0.3 — Split Bundles & Store/microG Clarity";

    private static readonly Regex[] SecretPatterns =
    [
        new(@"(?i)(password|passwd|pwd|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|token|cookie|authorization)\s*([=:])\s*[^\s,;""']+", RegexOptions.Compiled),
        new(@"(?i)Bearer\s+[A-Za-z0-9\-_\.=]+", RegexOptions.Compiled),
        new(@"\b(gho|ghp|ghu|ghs|ghr)_[A-Za-z0-9_]{10,}\b", RegexOptions.Compiled),
    ];

    public static string RedactSecrets(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var text = input;
        text = SecretPatterns[0].Replace(text, "$1$2[REDACTED]");
        text = SecretPatterns[1].Replace(text, "Bearer [REDACTED]");
        text = SecretPatterns[2].Replace(text, "[REDACTED_TOKEN]");
        return text;
    }

    public static DiagnosticReportResult GenerateReport(
        RuntimeManager runtimeManager,
        Logger logger,
        ApkMetadata? targetApk = null,
        string? outputDirectory = null)
    {
        var perf = PerformanceEngine.CaptureSnapshot(runtimeManager, sampleCpu: true);
        var host = runtimeManager.QueryHostInfo();
        var graphics = NativeBridge.ProbeGraphics();
        var compat = targetApk is not null
            ? CompatibilityEngine.EvaluatePackage(runtimeManager.ActiveRuntime, host, targetApk, graphics, inspectElfDependencies: true, includeLogAudit: true)
            : CompatibilityEngine.EvaluateEnvironment(runtimeManager.ActiveRuntime, host, graphics, includeLogAudit: true);
        var acl = AndroidCompatLayer.CaptureSnapshot(
            runtimeManager.ActiveRuntime, runtimeManager.Config, logger, queryLiveRuntime: true, packageName: targetApk?.PackageName);

        var recentIssues = ReadRecentWarLogIssues(logger.LogPath, maxCount: 20);
        AppRegistry.EnsureInitialized();
        var apps = AppRegistry.ListAll();

        var winVer = $"{host.OsMajorVersion}.{host.OsMinorVersion}.{host.OsBuildNumber} ({(host.Is64BitOs ? "64-bit" : "32-bit")})";
        var payload = new DiagnosticReportPayload(
            WarVersion: WarVersion,
            ReleaseTitle: ReleaseTitle,
            GeneratedAtUtc: DateTime.UtcNow,
            WindowsVersion: winVer,
            CpuArchitecture: perf.CpuArchitecture,
            RuntimeStatus: runtimeManager.GetStatus(),
            Performance: perf,
            Compatibility: compat,
            Acl: acl,
            RegisteredApps: apps,
            RecentWarLogIssues: recentIssues);

        var dir = outputDirectory ?? Path.GetDirectoryName(logger.LogPath) ??
                  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR", "logs");
        Directory.CreateDirectory(dir);

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var jsonPath = Path.Combine(dir, $"diagnostics-{stamp}.json");
        var textPath = Path.Combine(dir, $"diagnostics-{stamp}.txt");

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(jsonPath, RedactSecrets(json), new UTF8Encoding(false));
        File.WriteAllText(textPath, RedactSecrets(FormatTextReport(payload)), new UTF8Encoding(false));

        logger.Info("Diagnostics", $"Saved diagnostic report: {jsonPath}");
        return new DiagnosticReportResult(jsonPath, textPath, payload);
    }

    private static string FormatTextReport(DiagnosticReportPayload p)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{p.ReleaseTitle} (v{p.WarVersion})");
        sb.AppendLine($"Generated (UTC): {p.GeneratedAtUtc:O}");
        sb.AppendLine(new string('=', 60));
        sb.AppendLine($"Windows:         {p.WindowsVersion}");
        sb.AppendLine($"CPU:             {p.CpuArchitecture}, {p.Performance.LogicalCpuCount} logical core(s), {p.Performance.SystemCpuPercent:0.0}% busy");
        sb.AppendLine($"RAM:             {p.Performance.AvailableRamMb:0.0} MB free / {p.Performance.TotalRamMb:0.0} MB total ({p.Performance.MemoryLoadPercent}% load)");
        sb.AppendLine($"Disk Free:       {p.Performance.FreeDiskMb:0.0} MB");
        sb.AppendLine($"Perf Profile:    {PerformanceEngine.DisplayName(p.Performance.ActiveProfile)} (recommended: {PerformanceEngine.DisplayName(p.Performance.RecommendedProfile)})");
        sb.AppendLine($"Budget:          {(p.Performance.EffectiveMemoryBudgetMb?.ToString() ?? "unlimited (no-pack)")} MB");
        sb.AppendLine();
        sb.AppendLine("[Graphics]");
        sb.AppendLine($"  OpenGL:        {(p.Graphics_GlSummary())}");
        sb.AppendLine($"  WGL_ARB:       create_context={p.Compatibility.Graphics.HasWglCreateContext}, profile={p.Compatibility.Graphics.HasWglCreateContextProfile}");
        sb.AppendLine($"  GLES3 Offload: {p.Compatibility.Graphics.SupportsGles3Offload}");
        sb.AppendLine($"  Vulkan:        available={p.Compatibility.Graphics.VulkanAvailable}, v{p.Compatibility.Graphics.VulkanMajor}.{p.Compatibility.Graphics.VulkanMinor}, devices={p.Compatibility.Graphics.VulkanDeviceCount}");
        sb.AppendLine($"  Note:          {p.Compatibility.Graphics.Recommendation}");
        sb.AppendLine();
        sb.AppendLine("[Runtime]");
        sb.AppendLine($"  Adapter:       {p.RuntimeStatus.RuntimeId} v{p.RuntimeStatus.Version ?? "unknown"} (detected={p.RuntimeStatus.Detected}, running={p.RuntimeStatus.IsRunning})");
        sb.AppendLine($"  Android API:   API {p.Compatibility.AndroidApi.RuntimeApiLevel} (Android {p.Compatibility.AndroidApi.AndroidRelease}, {p.Compatibility.AndroidApi.BuildType}/{p.Compatibility.AndroidApi.BuildTags})");
        sb.AppendLine($"  ABIs:          {p.Compatibility.AndroidApi.CpuAbiList}");
        sb.AppendLine($"  Google Svcs:   GMS={p.Compatibility.GoogleServices.RuntimeHasPlayServices}, PlayStore={p.Compatibility.GoogleServices.RuntimeHasPlayStore}");
        if (!string.IsNullOrWhiteSpace(p.Compatibility.GoogleServices.MicrogSupportNote))
            sb.AppendLine($"  microG:        {p.Compatibility.GoogleServices.MicrogSupportNote}");
        sb.AppendLine($"  PackageInst:   {p.Compatibility.AndroidApi.HasPackageInstallerApk}");
        sb.AppendLine();
        sb.AppendLine("[WAR-ACL (Android OS Compatibility Layer)]");
        sb.AppendLine($"  Layer Version: {p.Acl.LayerVersion}");
        sb.AppendLine($"  Display:       {p.Acl.SystemInfo.ScreenWidth}x{p.Acl.SystemInfo.ScreenHeight} @ {p.Acl.SystemInfo.DisplayDpi} DPI ({p.Acl.SystemInfo.RefreshHz} Hz)");
        sb.AppendLine($"  CPU SIMD:      {string.Join(", ", p.Acl.Hardware.CpuSimdFeatures)}");
        sb.AppendLine($"  Inputs:        keyboards={p.Acl.Hardware.KeyboardDevices}, mice={p.Acl.Hardware.MouseDevices}, hid={p.Acl.Hardware.HidDevices}");
        sb.AppendLine($"  Locale / TZ:   {p.Acl.SystemInfo.Locale} / {p.Acl.SystemInfo.Timezone}");
        sb.AppendLine($"  GL Policy:     {p.Acl.GraphicsPolicy.SelectedGlMode} (recommended {p.Acl.GraphicsPolicy.RecommendedFps} FPS) - {p.Acl.GraphicsPolicy.Reason}");
        sb.AppendLine($"  Live ADB:      queried={p.Acl.ApiCapabilities.LiveRuntimeQueried}");
        sb.AppendLine($"  Boundary:      virtualized={p.Acl.AntiCheatBoundary.IsVirtualized}, spoof={p.Acl.AntiCheatBoundary.SpoofsHardwareIdentity}, inject={p.Acl.AntiCheatBoundary.InjectsCode}");
        sb.AppendLine();
        sb.AppendLine("[Compatibility]");
        sb.AppendLine($"  Status:        {p.Compatibility.Status}");
        sb.AppendLine($"  Summary:       {p.Compatibility.Summary}");
        if (!string.IsNullOrWhiteSpace(p.Compatibility.PackageName))
            sb.AppendLine($"  Package:       {p.Compatibility.ApplicationName} ({p.Compatibility.PackageName})");
        foreach (var b in p.Compatibility.Blockers) sb.AppendLine($"  BLOCKER:       {b}");
        foreach (var w in p.Compatibility.Warnings) sb.AppendLine($"  WARNING:       {w}");
        foreach (var r in p.Compatibility.Recommendations) sb.AppendLine($"  TIP:           {r}");

        if (p.Compatibility.RuntimeLogs is { LogFound: true } logs)
        {
            sb.AppendLine();
            sb.AppendLine("[Tinydroid Log Audit]");
            sb.AppendLine($"  Syscalls:      {logs.UnimplementedSyscalls.Count} distinct unimplemented");
            foreach (var sc in logs.UnimplementedSyscalls.Take(15))
                sb.AppendLine($"    - {sc.Name} (#{sc.Number}): {sc.Count}x");
            sb.AppendLine($"  ARM Signals:   {logs.Arm64SignalEvents}");
            sb.AppendLine($"  Native Errors: {logs.NativeLinkErrors}");
            sb.AppendLine($"  Soft GL:       {logs.SoftwareGlEvents}");
            sb.AppendLine($"  Crashes:       {logs.CrashEvents}");
        }

        if (p.RecentWarLogIssues.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[Recent WAR Warnings/Errors]");
            foreach (var line in p.RecentWarLogIssues)
                sb.AppendLine($"  {line}");
        }
        return sb.ToString();
    }

    private static string Graphics_GlSummary(this DiagnosticReportPayload p)
    {
        var g = p.Compatibility.Graphics;
        if (!g.GlAvailable) return "unavailable";
        return $"{g.GlVendor} | {g.GlRenderer} | {g.GlVersion} (software={g.IsSoftwareGl})";
    }

    private static List<string> ReadRecentWarLogIssues(string logPath, int maxCount)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            return results;
        try
        {
            var matches = new Queue<string>(maxCount);
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (line.Contains("[ERROR]", StringComparison.Ordinal) ||
                    line.Contains("[WARN]", StringComparison.Ordinal))
                {
                    if (matches.Count >= maxCount) matches.Dequeue();
                    matches.Enqueue(RedactSecrets(line));
                }
            }
            results.AddRange(matches);
        }
        catch
        {
        }
        return results;
    }
}
