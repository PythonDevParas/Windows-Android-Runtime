using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WAR.Core.Models;

namespace WAR.Core;

public sealed record WnrOsCandidate(
    string Id,
    string Name,
    string Status,
    string License,
    string CpuBaseline,
    string KernelAndGpu,
    string AndroidTarget,
    bool Recommended,
    string Notes);

public sealed record WnrVolumeInfo(
    string Root,
    string Label,
    string Filesystem,
    string Kind,
    double TotalGb,
    double FreeGb);

public sealed record WnrIsoVerificationResult(
    bool Valid,
    bool IsIso9660,
    bool IsBootableElTorito,
    string? Sha256MatchStatus,
    string VolumeId,
    string Sha256Hex,
    long FileSizeBytes,
    string? ErrorMessage);

public sealed record WnrHardwareReport(
    string WarVersion,
    string RuntimeArchitecture,
    bool Experimental,
    bool BundledOsIncluded,
    bool ModifiesPartitionsAutomatically,
    bool SpoofsHardwareIdentity,
    bool HostProbeVerified,
    bool BootTestedOnPhysicalHardware,
    string CpuVendor,
    string CpuBrand,
    string CpuArchitecture,
    uint LogicalCpus,
    bool SupportsX86_64V2,
    IReadOnlyList<string> SimdFeatures,
    double TotalRamGb,
    double AvailableRamGb,
    string FirmwareMode,
    string SecureBootState,
    IReadOnlyList<string> GpuAdapters,
    string GpuDriverGuidance,
    GraphicsCapabilities HostGraphicsProbe,
    IReadOnlyList<WnrVolumeInfo> FixedVolumes,
    IReadOnlyList<WnrVolumeInfo> RemovableUsbVolumes,
    IReadOnlyList<string> NetworkAdapters,
    IReadOnlyList<string> AudioDevices,
    string RecommendedOsId,
    string RecommendedOsReason,
    string CompatibilitySummary,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> NextSteps);

public sealed record WnrDiagnosticReport(
    string JsonPath,
    string TextPath,
    WnrHardwareReport Hardware,
    WnrIsoVerificationResult? IsoCheck,
    IReadOnlyDictionary<string, string> PhysicalBootTestMatrix);

/// <summary>
/// WAR Native Runtime (WNR, v1.2.0 — Experimental).
/// Separate architecture from the existing Windows/Tinydroid runtime: evaluates
/// real PC hardware/firmware/storage/network/audio compatibility for booting a
/// genuine user-supplied Android-x86-compatible OS natively on bare metal.
/// Never bundles third-party OS ISOs, never modifies disk partitions automatically,
/// never spoofs hardware, and never bypasses anti-cheat restrictions.
/// </summary>
public static class NativeRuntimeManager
{
    public const string ArchitectureName = "WAR Native Runtime (WNR — Experimental Bare-Metal)";
    public const string ArchitectureFlow =
        "Physical PC Hardware -> UEFI/BIOS -> Android-x86 Compatible Bootloader -> Genuine Android OS Kernel -> Android Framework -> Android Applications";

    public const double RecommendedRamGb = 4.0;
    public const double MinimumUsbGb = 8.0;
    public const double MinimumDualBootFreeGb = 32.0;

    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;

    public static IReadOnlyList<WnrOsCandidate> GetOsCatalog() =>
    [
        new(
            Id: "bliss-os",
            Name: "Bliss OS (FOSS / non-GApps)",
            Status: "Active transition (mainstream public ISOs paused; SourceForge 14/15/16 are unmaintained archives)",
            License: "Dual-licensed: GNU GPL v3 (personal/open-source) or commercial license from Navotpala Tech / Bliss Co-Labs Inc. (required for commercial products or bundling proprietary GApps/Native Bridge/Widevine/fonts)",
            CpuBaseline: "x86_64-v2 mandatory on modern builds (SSE4.2 + POPCNT + CX16 + LAHF)",
            KernelAndGpu: "Linux 5.10–6.x+, Mesa Crocus (older Intel), Iris (modern Intel), radeonsi (AMD); Secure Boot must be disabled",
            AndroidTarget: "Android 11–14+ (varies by archived/dev tree)",
            Recommended: true,
            Notes: "Primary WNR experimental target for personal use on SSE4.2+ PCs with 4 GB+ RAM. User must supply/import their own ISO; WAR never bundles Bliss OS."),
        new(
            Id: "android-x86",
            Name: "Android-x86 (9.0-r2 / 8.1-r6)",
            Status: "Dormant / inactive upstream (last stable 9.0-r2 in 2020, 8.1-r6 in 2021)",
            License: "Apache-2.0 / GPL-2.0 (kernel)",
            CpuBaseline: "Legacy x86 / x86_64 (SSE4.2 not required)",
            KernelAndGpu: "Linux 4.19 LTS; good for older Intel HD GPUs, struggles on newer Ryzen APUs / modern GPUs",
            AndroidTarget: "Android 9.0 (API 28) / 8.1 (API 27)",
            Recommended: false,
            Notes: "Legacy fallback only for pre-SSE4.2 PCs where Bliss OS cannot boot. Too old for many modern APKs requiring API 29+."),
        new(
            Id: "brunch",
            Name: "Brunch Framework",
            Status: "Active open-source framework (GPL-3.0)",
            License: "Framework GPL-3.0, but depends on proprietary Google ChromeOS recovery images",
            CpuBaseline: "Modern x86_64 (Intel/AMD)",
            KernelAndGpu: "ChromeOS kernel + container (ArcVM / Android container, not pure bare-metal Android kernel)",
            AndroidTarget: "ChromeOS Android layer",
            Recommended: false,
            Notes: "Not selected as pure Android kernel OS; documented for comparison only."),
        new(
            Id: "primeos",
            Name: "PrimeOS",
            Status: "Standalone open-source PC versions discontinued (~2022); shifted proprietary for Primebook",
            License: "Proprietary / commercial",
            CpuBaseline: "x86_64",
            KernelAndGpu: "Legacy Android-x86 fork",
            AndroidTarget: "Legacy",
            Recommended: false,
            Notes: "Rejected for open-source WNR due to discontinued PC release and proprietary shift."),
        new(
            Id: "phoenix-os",
            Name: "Phoenix OS",
            Status: "Dormant / abandoned",
            License: "Partial source / closed-source userspace",
            CpuBaseline: "x86_64",
            KernelAndGpu: "Outdated Android-x86 fork",
            AndroidTarget: "Legacy",
            Recommended: false,
            Notes: "Rejected due to abandonment and closed-source desktop components."),
        new(
            Id: "fydeos",
            Name: "FydeOS",
            Status: "Active commercial product (openFyde upstream exists)",
            License: "Proprietary / commercial per-device license",
            CpuBaseline: "x86_64 / ARM",
            KernelAndGpu: "ChromiumOS fork with Android container",
            AndroidTarget: "Containerized Android",
            Recommended: false,
            Notes: "Rejected for WNR because it is proprietary and not a pure open-source Android OS.")
    ];

    public static unsafe WnrHardwareReport AssessHardware()
    {
        var (_, raw) = NativeBridge.ProbeWnrHardware();
        var gfx = NativeBridge.ProbeGraphics();

        var simd = new List<string>();
        if (raw.HasSse42 != 0) simd.Add("SSE4.2");
        if (raw.HasPopcnt != 0) simd.Add("POPCNT");
        if (raw.HasAvx != 0) simd.Add("AVX");
        if (raw.HasAvx2 != 0) simd.Add("AVX2");
        if (raw.SupportsX86_64V2 != 0) simd.Add("x86_64-v2");

        var gpus = new List<string>();
        for (int i = 0; i < (int)Math.Min(raw.GpuCount, 4u); i++)
            gpus.Add(ReadFixedString(raw.GpuNames + i * 128, 128));

        var fixedVols = new List<WnrVolumeInfo>();
        var usbVols = new List<WnrVolumeInfo>();
        int volStructSize = sizeof(NativeBridge.WarWnrVolumeRaw);
        for (int i = 0; i < (int)Math.Min(raw.VolumeCount, 16u); i++)
        {
            var v = *(NativeBridge.WarWnrVolumeRaw*)(raw.Volumes + i * volStructSize);
            var info = new WnrVolumeInfo(
                Root: ReadFixedString(v.Root, 8),
                Label: ReadFixedString(v.Label, 64),
                Filesystem: ReadFixedString(v.Filesystem, 32),
                Kind: v.DriveType == DriveRemovable ? "Removable USB" : "Fixed Disk",
                TotalGb: Math.Round(v.TotalBytes / (1024.0 * 1024.0 * 1024.0), 1),
                FreeGb: Math.Round(v.FreeBytes / (1024.0 * 1024.0 * 1024.0), 1));
            if (v.DriveType == DriveRemovable) usbVols.Add(info);
            else if (v.DriveType == DriveFixed) fixedVols.Add(info);
        }

        var nics = new List<string>();
        for (int i = 0; i < (int)Math.Min(raw.NetworkAdapterCount, 8u); i++)
            nics.Add(ReadFixedString(raw.NetworkAdapters + i * 128, 128));

        var audio = new List<string>();
        for (int i = 0; i < (int)Math.Min(raw.AudioDeviceCount, 8u); i++)
            audio.Add(ReadFixedString(raw.AudioDevices + i * 128, 128));

        var fwMode = ReadFixedString(raw.FirmwareMode, 16);
        var secureBoot = raw.SecureBootState switch
        {
            1 => "Enabled (must be disabled manually in UEFI firmware for Bliss OS / Android-x86)",
            0 => "Disabled",
            _ => fwMode == "BIOS" ? "Not applicable (Legacy BIOS)" : "Unknown"
        };

        double totalRamGb = Math.Round(raw.TotalRamBytes / (1024.0 * 1024.0 * 1024.0), 2);
        double availRamGb = Math.Round(raw.AvailableRamBytes / (1024.0 * 1024.0 * 1024.0), 2);
        bool hasV2 = raw.SupportsX86_64V2 != 0;
        var cpuArch = ReadFixedString(raw.CpuArch, 16);
        var cpuVendor = ReadFixedString(raw.CpuVendor, 32);
        var cpuBrand = ReadFixedString(raw.CpuBrand, 64);

        string recOs;
        string recReason;
        if (cpuArch != "x64")
        {
            recOs = "none";
            recReason = $"Detected host architecture '{cpuArch}' is not x86-64; Android-x86/Bliss OS x86_64 targets require an x86-64 PC.";
        }
        else if (hasV2)
        {
            recOs = "bliss-os";
            recReason = "CPU supports x86_64-v2 (SSE4.2 + POPCNT + CX16 + LAHF). Bliss OS (user-supplied FOSS/GPLv3 ISO) is the best technical candidate for personal testing (note: public mainstream ISOs are currently paused).";
        }
        else
        {
            recOs = "android-x86";
            recReason = "CPU lacks mandatory x86_64-v2 / SSE4.2 instructions required by modern Bliss OS. Legacy Android-x86 9.0-r2 is the only fallback option (upstream dormant).";
        }

        string gpuGuide = InferGpuGuidance(gpus);
        var warnings = new List<string>();
        var steps = new List<string>();

        if (totalRamGb < 2.0)
            warnings.Add($"Only {totalRamGb:0.0} GB RAM detected. 4 GB RAM is preferred for WNR; modern Android games will likely crash or fail to run on 1 GB RAM.");
        else if (totalRamGb < RecommendedRamGb)
            warnings.Add($"{totalRamGb:0.0} GB RAM detected (minimum practical target). 4 GB+ RAM is preferred for smooth native Android multitasking and games.");

        if (raw.SecureBootState == 1)
            warnings.Add("UEFI Secure Boot is currently ENABLED. Bliss OS and Android-x86 typically fail to boot until Secure Boot is disabled manually in firmware.");

        if (!fixedVols.Any(v => v.FreeGb >= MinimumDualBootFreeGb))
            warnings.Add($"No fixed volume currently shows >= {MinimumDualBootFreeGb:0} GB free for a safe separate dual-boot partition.");

        if (usbVols.Count == 0)
            warnings.Add($"No removable USB flash drive detected. Connect an {MinimumUsbGb:0} GB+ USB drive to prepare bootable live media (never overwrite Windows disks).");

        if (cpuBrand.Contains("2400", StringComparison.OrdinalIgnoreCase) || gpuGuide.Contains("Crocus", StringComparison.OrdinalIgnoreCase))
            warnings.Add("Older integrated Intel HD graphics (pre-Skylake / Sandy Bridge era) may lack Vulkan and OpenGL ES 3.1+ in native Linux/Mesa; expect reduced 3D game compatibility.");

        warnings.Add("Native Android execution does NOT guarantee Play Integrity certification or access to games with strict anti-cheat restrictions. WAR never spoofs hardware or bypasses security checks.");
        warnings.Add("WNR has NOT been cold-boot tested on physical hardware from inside Windows. Follow docs\\WNR_NATIVE_RUNTIME.md to verify on your hardware.");

        steps.Add("1. Keep WAR Windows Runtime (Tinydroid) for everyday Windows-integrated APK installs.");
        steps.Add("2. Obtain a verified open-source Android-x86-compatible ISO from its official project (e.g. Bliss OS / Android-x86). Do NOT use random third-party mirrors.");
        steps.Add("3. Verify the ISO locally: WAR.exe --wnr-verify-iso \"C:\\path\\to\\image.iso\" --sha256 <official-hash>");
        steps.Add("4. Review removable USB media with scripts\\prepare_wnr_usb.ps1 (defaults to safe -DryRun) or Rufus/Ventoy — never overwrite your Windows partition.");
        steps.Add("5. Test via live USB first (verify boot, GPU, Wi-Fi/Ethernet, audio, input) before considering a manual dual-boot partition.");

        string summary = cpuArch == "x64"
            ? $"Host ready for WNR evaluation ({recOs}); physical USB boot test still required."
            : $"Host architecture '{cpuArch}' is unsupported for x86-64 native Android OS booting.";

        return new WnrHardwareReport(
            WarVersion: DiagnosticsEngine.WarVersion,
            RuntimeArchitecture: ArchitectureName,
            Experimental: true,
            BundledOsIncluded: false,
            ModifiesPartitionsAutomatically: false,
            SpoofsHardwareIdentity: false,
            HostProbeVerified: true,
            BootTestedOnPhysicalHardware: false,
            CpuVendor: cpuVendor,
            CpuBrand: cpuBrand,
            CpuArchitecture: cpuArch,
            LogicalCpus: raw.LogicalCpus,
            SupportsX86_64V2: hasV2,
            SimdFeatures: simd,
            TotalRamGb: totalRamGb,
            AvailableRamGb: availRamGb,
            FirmwareMode: fwMode,
            SecureBootState: secureBoot,
            GpuAdapters: gpus,
            GpuDriverGuidance: gpuGuide,
            HostGraphicsProbe: gfx,
            FixedVolumes: fixedVols,
            RemovableUsbVolumes: usbVols,
            NetworkAdapters: nics,
            AudioDevices: audio,
            RecommendedOsId: recOs,
            RecommendedOsReason: recReason,
            CompatibilitySummary: summary,
            Warnings: warnings,
            NextSteps: steps);
    }

    public static unsafe WnrIsoVerificationResult VerifyIsoImage(
        string isoPath,
        string? expectedSha256Hex = null,
        Action<ulong, ulong>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(isoPath))
        {
            return new WnrIsoVerificationResult(false, false, false, null, string.Empty, string.Empty, 0, "No ISO path provided.");
        }

        var (pathRc, canonical) = NativeBridge.ValidatePath(isoPath, requireExistingFile: true);
        if (pathRc != 0 || canonical is null)
        {
            return new WnrIsoVerificationResult(false, false, false, null, string.Empty, string.Empty, 0, "ISO image file could not be found or its path is invalid.");
        }

        NativeBridge.war_wnr_reset_cancel();
        var (rc, raw) = NativeBridge.VerifyWnrIso(canonical, expectedSha256Hex, onProgress);

        var volId = ReadFixedString(raw.VolumeId, 64);
        var sha = ReadFixedString(raw.Sha256Hex, 65);
        var err = ReadFixedString(raw.ErrorMessage, 256);
        var matchStr = raw.Sha256Matched switch
        {
            1 => "MATCHED",
            0 => "MISMATCH",
            _ => "NOT_CHECKED (no expected SHA-256 provided)"
        };

        bool valid = rc == 0 && raw.IsIso9660 != 0;
        if (rc == 0 && raw.IsIso9660 == 0 && string.IsNullOrWhiteSpace(err))
            err = "File is readable but does not contain a valid ISO 9660 ('CD001') header at sector 16.";

        return new WnrIsoVerificationResult(
            Valid: valid,
            IsIso9660: raw.IsIso9660 != 0,
            IsBootableElTorito: raw.IsElToritoBootable != 0,
            Sha256MatchStatus: matchStr,
            VolumeId: volId,
            Sha256Hex: sha,
            FileSizeBytes: (long)raw.FileSizeBytes,
            ErrorMessage: string.IsNullOrWhiteSpace(err) ? null : err);
    }

    public static WnrDiagnosticReport GenerateDiagnosticReport(
        Logger logger,
        string? isoPath = null,
        string? expectedSha256 = null,
        string? outputDirectory = null)
    {
        var hw = AssessHardware();
        WnrIsoVerificationResult? iso = null;
        if (!string.IsNullOrWhiteSpace(isoPath))
            iso = VerifyIsoImage(isoPath, expectedSha256);

        var matrix = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["host_hardware_probe"] = "VERIFIED_ON_WINDOWS",
            ["iso_integrity_verifier"] = iso is null ? "NOT_RUN" : (iso.Valid ? "PASSED" : "FAILED"),
            ["cold_boot_physical_hardware"] = "NOT TESTED (requires physical USB/dual-boot)",
            ["restart_and_shutdown"] = "NOT TESTED (requires physical boot)",
            ["native_apk_install_launch"] = "NOT TESTED (requires physical boot)",
            ["native_gpu_opengl_vulkan"] = "NOT TESTED (requires physical boot)",
            ["native_audio_and_network"] = "NOT TESTED (requires physical boot)",
            ["native_memory_storage_stability"] = "NOT TESTED (requires physical boot)"
        };

        var dir = outputDirectory ?? Path.GetDirectoryName(logger.LogPath) ??
                  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WAR", "logs");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var jsonPath = Path.Combine(dir, $"wnr-diagnostics-{stamp}.json");
        var textPath = Path.Combine(dir, $"wnr-diagnostics-{stamp}.txt");

        var payload = new
        {
            generated_at_utc = DateTime.UtcNow,
            architecture_flow = ArchitectureFlow,
            developer = "Paras Tech Industries",
            hardware = hw,
            iso_check = iso,
            os_catalog = GetOsCatalog(),
            physical_boot_test_matrix = matrix
        };

        File.WriteAllText(jsonPath, DiagnosticsEngine.RedactSecrets(JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true })), new UTF8Encoding(false));
        File.WriteAllText(textPath, DiagnosticsEngine.RedactSecrets(FormatText(hw, iso, matrix)), new UTF8Encoding(false));
        logger.Info("WNR", $"Saved WNR diagnostic report: {jsonPath}");
        return new WnrDiagnosticReport(jsonPath, textPath, hw, iso, matrix);
    }

    private static string FormatText(WnrHardwareReport hw, WnrIsoVerificationResult? iso, IReadOnlyDictionary<string, string> matrix)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"WAR Native Runtime (WNR — Experimental) v{hw.WarVersion}");
        sb.AppendLine("Developer: Paras Tech Industries");
        sb.AppendLine($"Architecture: {ArchitectureFlow}");
        sb.AppendLine(new string('=', 64));
        sb.AppendLine($"CPU:            {hw.CpuBrand} ({hw.CpuVendor}, {hw.CpuArchitecture}, {hw.LogicalCpus} threads)");
        sb.AppendLine($"SIMD / v2:      {string.Join(", ", hw.SimdFeatures)} (x86_64-v2={hw.SupportsX86_64V2})");
        sb.AppendLine($"RAM:            {hw.AvailableRamGb:0.00} GB free / {hw.TotalRamGb:0.00} GB total");
        sb.AppendLine($"Firmware:       {hw.FirmwareMode} | Secure Boot: {hw.SecureBootState}");
        sb.AppendLine($"GPUs:           {(hw.GpuAdapters.Count > 0 ? string.Join("; ", hw.GpuAdapters) : "none detected")}");
        sb.AppendLine($"GPU Guidance:   {hw.GpuDriverGuidance}");
        sb.AppendLine($"Windows GL:     {hw.HostGraphicsProbe.GlVendor} | {hw.HostGraphicsProbe.GlRenderer} | {hw.HostGraphicsProbe.GlVersion}");
        sb.AppendLine($"Network:        {(hw.NetworkAdapters.Count > 0 ? string.Join("; ", hw.NetworkAdapters) : "none detected")}");
        sb.AppendLine($"Audio:          {(hw.AudioDevices.Count > 0 ? string.Join("; ", hw.AudioDevices) : "none detected")}");
        sb.AppendLine($"Recommended OS: {hw.RecommendedOsId} — {hw.RecommendedOsReason}");
        sb.AppendLine();
        sb.AppendLine("[Fixed Volumes]");
        foreach (var v in hw.FixedVolumes) sb.AppendLine($"  {v.Root} [{v.Filesystem}] {v.FreeGb:0.0} GB free / {v.TotalGb:0.0} GB ({v.Label})");
        sb.AppendLine("[Removable USB Volumes]");
        if (hw.RemovableUsbVolumes.Count == 0) sb.AppendLine("  (none connected)");
        foreach (var v in hw.RemovableUsbVolumes) sb.AppendLine($"  {v.Root} [{v.Filesystem}] {v.FreeGb:0.0} GB free / {v.TotalGb:0.0} GB ({v.Label})");
        if (iso is not null)
        {
            sb.AppendLine();
            sb.AppendLine("[ISO Verification]");
            sb.AppendLine($"  Valid ISO9660: {iso.IsIso9660} | El Torito Bootable: {iso.IsBootableElTorito}");
            sb.AppendLine($"  Volume ID:     {iso.VolumeId}");
            sb.AppendLine($"  SHA-256:       {iso.Sha256Hex} ({iso.Sha256MatchStatus})");
            if (!string.IsNullOrWhiteSpace(iso.ErrorMessage)) sb.AppendLine($"  Error:         {iso.ErrorMessage}");
        }
        sb.AppendLine();
        sb.AppendLine("[Physical Boot Verification Status]");
        foreach (var kv in matrix) sb.AppendLine($"  {kv.Key}: {kv.Value}");
        sb.AppendLine();
        sb.AppendLine("[Warnings]");
        foreach (var w in hw.Warnings) sb.AppendLine($"  - {w}");
        return sb.ToString();
    }

    private static string InferGpuGuidance(IReadOnlyList<string> gpus)
    {
        var joined = string.Join(" ", gpus).ToLowerInvariant();
        if (joined.Contains("intel"))
        {
            if (joined.Contains("uhd") || joined.Contains("iris") || joined.Contains("arc") ||
                joined.Contains("hd graphics 5") || joined.Contains("hd graphics 6"))
                return "Intel Skylake+ / UHD / Iris / Arc detected: Linux Mesa 'iris' driver recommended (strong OpenGL ES & Vulkan on modern kernels).";
            return "Older Intel HD integrated graphics detected: Linux Mesa 'crocus' driver (pre-Skylake); OpenGL ES 3.0 typical, Vulkan may be unavailable or incomplete.";
        }
        if (joined.Contains("amd") || joined.Contains("radeon"))
            return "AMD GPU/APU detected: Linux Mesa 'radeonsi' / amdgpu driver (requires Linux 5.10+ kernel for Ryzen APUs; modern Bliss OS recommended over Android-x86 4.19).";
        if (joined.Contains("nvidia"))
            return "NVIDIA GPU detected: Open-source Linux 'nouveau' driver often struggles with 3D acceleration on Android-x86 / Bliss OS; integrated GPU fallback may be required.";
        return "Unrecognized GPU adapter; test live USB boot carefully to confirm hardware acceleration vs software fallback.";
    }

    private static unsafe string ReadFixedString(byte* ptr, int maxBytes)
    {
        int len = 0;
        while (len < maxBytes && ptr[len] != 0) len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
    }
}
