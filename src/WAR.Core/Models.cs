using System.Text.Json.Serialization;

namespace WAR.Core.Models;

public sealed record HostSystemInfo(
    ulong TotalRamBytes,
    ulong AvailableRamBytes,
    ulong AvailableDiskBytes,
    uint LogicalCpuCount,
    uint OsMajorVersion,
    uint OsMinorVersion,
    uint OsBuildNumber,
    bool Is64BitOs,
    bool IsContainerOrWine,
    bool IsGuestVm,
    string? EnvironmentDetail)
{
    public double TotalRamMb => TotalRamBytes / (1024.0 * 1024.0);
    public double AvailableRamMb => AvailableRamBytes / (1024.0 * 1024.0);
    public double AvailableDiskMb => AvailableDiskBytes / (1024.0 * 1024.0);
}

public sealed record ApkMetadata(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    string Sha256Hex,
    string PackageName,
    string ApplicationName,
    string VersionName,
    long VersionCode,
    int? MinSdkVersion,
    int? TargetSdkVersion,
    string? LaunchActivity,
    string? IconEntryPath,
    IReadOnlyList<string> SupportedAbis,
    IReadOnlyList<string> RequestedPermissions,
    bool IsDebuggable,
    bool HasClassesDex,
    bool HasNativeLibs,
    bool IsValid,
    string? ValidationError,
    bool IsSplitRequired = false,
    string? SplitName = null,
    string? RequiredSplitTypes = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? NativeLibrariesByAbi = null,
    int? RequiredGlEsVersion = null,
    IReadOnlyList<string>? RequiredFeatures = null,
    IReadOnlyList<string>? UsesLibraries = null,
    IReadOnlyList<string>? MetaDataKeys = null)
{
    public IReadOnlyList<string> GetRequiredSplitCategories()
    {
        if (string.IsNullOrWhiteSpace(RequiredSplitTypes)) return [];
        var categories = new List<string>();
        foreach (var raw in RequiredSplitTypes.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = raw;
            var sep = token.LastIndexOf("__", StringComparison.Ordinal);
            if (sep >= 0 && sep + 2 < token.Length)
                token = token[(sep + 2)..];
            token = token.Trim().ToLowerInvariant();
            if (token.Length > 0 && !categories.Contains(token, StringComparer.Ordinal))
                categories.Add(token);
        }
        return categories;
    }

    public bool RequiresAbiSplit =>
        GetRequiredSplitCategories().Any(c => c is "abi" || c.Contains("abi", StringComparison.Ordinal));

    public bool RequiresDensitySplit =>
        GetRequiredSplitCategories().Any(c => c is "density" || c.Contains("density", StringComparison.Ordinal));

    public bool RequiresLanguageSplit =>
        GetRequiredSplitCategories().Any(c => c is "language" or "lang" or "locale");

    public bool IsSplitPart => !string.IsNullOrWhiteSpace(SplitName);

    public bool IsSplitBase =>
        !IsSplitPart && (IsSplitRequired || !string.IsNullOrWhiteSpace(RequiredSplitTypes));

    public bool IsStandaloneApk => !IsSplitPart && !IsSplitBase;

    public string? FormatGlEsVersion()
    {
        if (!RequiredGlEsVersion.HasValue || RequiredGlEsVersion.Value <= 0) return null;
        int major = (RequiredGlEsVersion.Value >> 16) & 0xFFFF;
        int minor = RequiredGlEsVersion.Value & 0xFFFF;
        return $"{major}.{minor}";
    }
}

public sealed record GraphicsCapabilities(
    bool GlAvailable,
    int GlMajor,
    int GlMinor,
    bool HasWglCreateContext,
    bool HasWglCreateContextProfile,
    bool SupportsGles3Offload,
    bool IsSoftwareGl,
    bool VulkanAvailable,
    int VulkanMajor,
    int VulkanMinor,
    int VulkanDeviceCount,
    string GlVendor,
    string GlRenderer,
    string GlVersion,
    string Recommendation);

public sealed record PerformanceSnapshot(
    string ActiveProfile,
    string RecommendedProfile,
    string CpuArchitecture,
    uint LogicalCpuCount,
    double SystemCpuPercent,
    double TotalRamMb,
    double AvailableRamMb,
    uint MemoryLoadPercent,
    double FreeDiskMb,
    bool RuntimeRunning,
    uint? RuntimePid,
    double RuntimeWorkingSetMb,
    double RuntimePrivateMb,
    int? EffectiveMemoryBudgetMb,
    DateTime CapturedAtUtc);

public static class ApkCompatibilityStatus
{
    public const string Compatible = "Compatible";
    public const string PartiallyCompatible = "Partially compatible";
    public const string Unsupported = "Unsupported";
    public const string Unknown = "Compatibility unknown";
}

public sealed record RuntimeDetectionResult(
    bool Found,
    string? ExecutablePath,
    string? SystemImagePath,
    string? DataDirectoryPath,
    string? Version,
    string? ErrorMessage);

public sealed record CompatibilityResult(
    bool IsCompatible,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

public sealed record InstalledAppInfo(
    string PackageName,
    string? ApkPath,
    string? LaunchActivity,
    string? VersionName = null,
    long? VersionCode = null);

public sealed record RuntimeStatusSnapshot(
    string RuntimeId,
    string DisplayName,
    bool Detected,
    bool IsRunning,
    bool AdbConnected,
    uint? ProcessId,
    int AdbPort,
    string? Version,
    string? ExecutablePath,
    string? DataDirectoryPath,
    bool SupportsSplitApk,
    bool SupportsPerAppWindows,
    string? DisplayNote);

public sealed record OperationResult(
    bool Success,
    string? ErrorCode = null,
    string? UserMessage = null,
    string? DiagnosticDetail = null,
    bool IsUnsupported = false,
    bool IsCancelled = false)
{
    public static OperationResult Ok(string? message = null, string? detail = null) =>
        new(true, null, message, detail);

    public static OperationResult Fail(string errorCode, string userMessage, string? detail = null) =>
        new(false, errorCode, userMessage, detail);

    public static OperationResult Unsupported(string userMessage, string? detail = null) =>
        new(false, "UNSUPPORTED_OPERATION", userMessage, detail, IsUnsupported: true);

    public static OperationResult Cancelled(string? message = null) =>
        new(false, "CANCELLED", message ?? "Installation was cancelled.", IsCancelled: true);
}

public sealed record OperationResult<T>(
    bool Success,
    T? Value,
    string? ErrorCode = null,
    string? UserMessage = null,
    string? DiagnosticDetail = null,
    bool IsUnsupported = false)
{
    public static OperationResult<T> Ok(T value, string? detail = null) =>
        new(true, value, null, null, detail);

    public static OperationResult<T> Fail(string errorCode, string userMessage, string? detail = null) =>
        new(false, default, errorCode, userMessage, detail);

    public static OperationResult<T> Unsupported(string userMessage) =>
        new(false, default, "UNSUPPORTED_OPERATION", userMessage, IsUnsupported: true);
}

public sealed class IpcStatusMessage
{
    [JsonPropertyName("operation")]
    public string Operation { get; set; } = "install";

    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = "starting";

    [JsonPropertyName("progress")]
    public int? Progress { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("can_cancel")]
    public bool CanCancel { get; set; } = true;

    [JsonPropertyName("error_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; set; }

    [JsonPropertyName("warning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; set; }

    [JsonPropertyName("compat_status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompatStatus { get; set; }

    [JsonPropertyName("app_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppName { get; set; }

    [JsonPropertyName("icon_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IconPath { get; set; }
}

public sealed class IpcClientCommand
{
    [JsonPropertyName("operation")]
    public string? Operation { get; set; }

    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("apk_path")]
    public string? ApkPath { get; set; }
}

public sealed class WarConfig
{
    public string RuntimeId { get; set; } = "tinydroid";
    public string? TinydroidPath { get; set; }
    public string? TinydroidDataPath { get; set; }
    public int AdbPort { get; set; } = 5555;
    /// <summary>
    /// Tinydroid cold-page memory budget in MB. 0 = auto (sized from host RAM;
    /// disabled when DisablePack is true). Explicit values >= 24 override auto-sizing.
    /// </summary>
    public int MemoryBudgetMb { get; set; } = 0;
    public string GlMode { get; set; } = "auto";        // auto | gpu | cpu
    public string GameMode { get; set; } = "auto";      // auto | on | off
    public string? SharedFolderPath { get; set; }       // mounted as /sdcard/Computer
    public string? DisplaySize { get; set; }            // e.g. "1280x720" (null = auto)
    public int? DisplayDpi { get; set; }                // null = auto
    public int? TargetFps { get; set; }                 // e.g. 60, 120 (null = runtime default)
    public bool DisablePack { get; set; } = false;      // --no-pack
    public bool Rgb565 { get; set; } = false;           // --565 (16-bit color, faster CPU render)
    public bool SafeWrites { get; set; } = false;       // --safe-writes
    public bool DisableTelemetry { get; set; } = true;
    public bool EnableNetwork { get; set; } = true;
    public bool AutoLaunchAfterInstall { get; set; } = true;
    public bool InstallTimeoutCheckEnabled { get; set; } = true;
    public int InstallTimeoutSeconds { get; set; } = 180;
    public int RuntimeStartTimeoutSeconds { get; set; } = 45;
    /// <summary>
    /// Performance Engine profile: ultra_lightweight | balanced | compatibility.
    /// </summary>
    public string PerformanceProfile { get; set; } = "balanced";
    /// <summary>
    /// Host process priority for tinydroid.exe: normal | above_normal | high.
    /// </summary>
    public string ProcessPriority { get; set; } = "normal";
}
