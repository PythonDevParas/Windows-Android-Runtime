using System.Runtime.InteropServices;
using System.Text;
using WAR.Core.Models;

namespace WAR.Core;

/// <summary>
/// Managed P/Invoke wrappers over WAR.Native.C.dll (C11 Win32 helpers) and
/// WAR.Native.dll (C++20 runtime bridge and loopback ADB wire client).
/// </summary>
public static class NativeBridge
{
    private const string HelpersDll = "WAR.Native.C.dll";
    private const string NativeDll = "WAR.Native.dll";

    [StructLayout(LayoutKind.Sequential)]
    public struct WarSystemInfoRaw
    {
        public ulong TotalRamBytes;
        public ulong AvailableRamBytes;
        public ulong TotalPagefileBytes;
        public ulong AvailablePagefileBytes;
        public uint MemoryLoadPercent;
        public uint LogicalCpuCount;
        public uint OsMajorVersion;
        public uint OsMinorVersion;
        public uint OsBuildNumber;
        public uint Is64BitOs;
        public uint IsContainer;
        public uint IsHypervisorPresent;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarApkPreflightExact
    {
        public ulong FileSizeBytes;
        public uint EntryCount;
        public uint HasAndroidManifest;
        public uint HasClassesDex;
        public uint HasResourcesArsc;
        public uint HasNativeLibs;
        public uint HasUnsafeEntryName;
        public uint HasZipBombSuspect;
        public ulong TotalUncompressedBytes;
        public fixed byte Sha256Hex[65];
        public fixed ushort ErrorMessage[256];
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void ProgressCallback(ulong bytesSent, ulong totalBytes, IntPtr userData);

    // ---- WAR.Native.C.dll ----
    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_c_get_system_info(out WarSystemInfoRaw outInfo);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_get_disk_free_bytes(string path, out ulong outFreeBytes);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_check_named_mutex(string mutexName, out int outAccessDenied);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_validate_path(
        string inputPath,
        [Out] StringBuilder outCanonicalPath,
        uint outCapacityChars,
        int requireExistingFile);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_is_restricted_env(
        [Out] StringBuilder outReason,
        uint outCapacityChars);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_detect_guest_vm(
        [Out] StringBuilder outVendor,
        uint outCapacityChars);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_create_secure_temp_dir(
        string prefix,
        [Out] StringBuilder outDirPath,
        uint outCapacityChars);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_c_get_cpu_arch(
        [Out] StringBuilder outArch,
        uint outCapacityChars);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_c_sample_cpu_times(
        out ulong outIdle,
        out ulong outKernel,
        out ulong outUser);

    [DllImport(HelpersDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_c_get_process_memory_bytes(
        uint pid,
        out ulong outWorkingSet,
        out ulong outPrivateBytes);

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarGraphicsInfoRaw
    {
        public uint GlAvailable;
        public uint GlMajor;
        public uint GlMinor;
        public uint HasWglCreateContext;
        public uint HasWglCreateContextProfile;
        public uint SupportsGles3Offload;
        public uint IsSoftwareGl;
        public uint VulkanAvailable;
        public uint VulkanMajor;
        public uint VulkanMinor;
        public uint VulkanDeviceCount;
        public fixed byte GlVendor[128];
        public fixed byte GlRenderer[128];
        public fixed byte GlVersion[128];
        public fixed byte Recommendation[256];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarAclNativeInfoRaw
    {
        public uint ScreenWidth;
        public uint ScreenHeight;
        public uint DisplayDpi;
        public uint RefreshHz;
        public uint LogicalCpus;
        public uint HasSse42;
        public uint HasAvx;
        public uint HasAvx2;
        public uint HasAes;
        public uint HasFma;
        public uint HasPopcnt;
        public fixed byte CpuArch[16];
        public fixed byte CpuVendor[32];
        public ulong TotalRamBytes;
        public ulong AvailableRamBytes;
        public ulong FreeDiskBytes;
        public uint KeyboardCount;
        public uint MouseCount;
        public uint HidCount;
        public fixed byte Locale[64];
        public fixed byte TimezoneName[128];
        public int TimezoneUtcOffsetMinutes;
        public uint BuildPropFound;
        public uint AndroidApiLevel;
        public fixed byte AndroidRelease[32];
        public fixed byte AndroidAbiList[64];
        public fixed byte AndroidBuildType[32];
        public fixed byte AndroidBuildTags[32];
        public fixed byte AndroidBuildId[64];
        public fixed byte AndroidFingerprint[192];
    }

    // ---- WAR.Native.dll ----
    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_graphics_probe(out WarGraphicsInfoRaw outInfo);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_acl_probe_system(
        string? buildPropPath,
        string? diskProbePath,
        out WarAclNativeInfoRaw outInfo);

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarWnrVolumeRaw
    {
        public fixed byte Root[8];
        public fixed byte Label[64];
        public fixed byte Filesystem[32];
        public uint DriveType;
        public uint ReservedPad;
        public ulong TotalBytes;
        public ulong FreeBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarWnrHardwareInfoRaw
    {
        public fixed byte CpuVendor[32];
        public fixed byte CpuBrand[64];
        public fixed byte CpuArch[16];
        public uint LogicalCpus;
        public uint HasSse42;
        public uint HasPopcnt;
        public uint HasAvx;
        public uint HasAvx2;
        public uint SupportsX86_64V2;
        public ulong TotalRamBytes;
        public ulong AvailableRamBytes;
        public fixed byte FirmwareMode[16];
        public int SecureBootState;
        public uint GpuCount;
        public fixed byte GpuNames[4 * 128];
        public uint VolumeCount;
        public uint VolumePad;
        public fixed byte Volumes[16 * 128];
        public uint NetworkAdapterCount;
        public fixed byte NetworkAdapters[8 * 128];
        public uint AudioDeviceCount;
        public fixed byte AudioDevices[8 * 128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WarWnrIsoInfoRaw
    {
        public ulong FileSizeBytes;
        public uint IsIso9660;
        public uint IsElToritoBootable;
        public uint Sha256Matched;
        public fixed byte VolumeId[64];
        public fixed byte Sha256Hex[65];
        public fixed byte ErrorMessage[256];
    }

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_wnr_probe_hardware(out WarWnrHardwareInfoRaw outInfo);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_wnr_verify_iso(
        string isoPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? expectedSha256Hex,
        ProgressCallback? progressCb,
        IntPtr userData,
        out WarWnrIsoInfoRaw outInfo);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_wnr_request_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_wnr_reset_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_acl_resolve_graphics_policy(
        uint supportsGles3Offload,
        uint isSoftwareGl,
        uint vulkanAvailable,
        ulong totalRamBytes,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string requestedMode,
        [Out] byte[] outMode,
        uint outModeCap,
        out uint outRecommendedFps,
        [Out] byte[] outReason,
        uint outReasonCap);
    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_apk_preflight_check(
        string apkPath,
        out WarApkPreflightExact outResult);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_apk_preflight_check_ex(
        string apkPath,
        int computeHash,
        ProgressCallback? progressCb,
        IntPtr userData,
        out WarApkPreflightExact outResult);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_apk_preflight_request_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_apk_preflight_reset_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_apk_verify_v2_signature(
        string apkPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? expectedCertSha256Hex,
        [Out] byte[] outCertSha256Hex,
        uint outCertCapacity,
        [Out] StringBuilder outError,
        uint outErrorCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_registry_init(string dbPath);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_registry_upsert(
        string dbPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string packageId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string appName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string version,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string iconPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDate,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string lastUpdated,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string launchActivity,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installSource);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_registry_remove(
        string dbPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string packageId);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_registry_list_json(
        string dbPath,
        [Out] byte[] outJsonUtf8,
        uint outCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void war_aurora_get_pinned_cert_sha256([Out] byte[] outHex, uint outCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_aurora_fetch_latest_release(
        [Out] byte[] outVersion,
        uint versionCapacity,
        [Out] byte[] outDownloadUrl,
        uint urlCapacity,
        [Out] StringBuilder outError,
        uint errorCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_aurora_download_apk(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string httpsUrl,
        string destPath,
        ProgressCallback? progressCb,
        IntPtr userData,
        [Out] StringBuilder outError,
        uint errorCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_aurora_request_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_aurora_reset_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_runtime_spawn(
        string exePath,
        [In] string[]? args,
        uint argCount,
        string? workingDir,
        out uint outPid);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern uint war_runtime_find_running(string exePath, out uint outFirstPid);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_runtime_stop(uint pid, uint timeoutMs, int forceKill);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_runtime_activate_window(uint pid);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_adb_probe(
        ushort port,
        uint timeoutMs,
        [Out] byte[] outBanner,
        uint bannerCapacity,
        out int outSupportsAbbExec);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int war_adb_exec(
        ushort port,
        byte[] serviceUtf8,
        uint serviceLen,
        uint timeoutMs,
        [Out] byte[] outText,
        uint outCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_adb_install_apk(
        ushort port,
        string apkPath,
        int replaceExisting,
        uint timeoutMs,
        ProgressCallback? progressCb,
        IntPtr userData,
        [Out] byte[] outText,
        uint outCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int war_adb_install_split_apks(
        ushort port,
        [In] string[] apkPaths,
        uint apkCount,
        int replaceExisting,
        uint timeoutMs,
        ProgressCallback? progressCb,
        IntPtr userData,
        [Out] byte[] outText,
        uint outCapacity);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_adb_request_cancel();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void war_adb_reset_cancel();

    public static HostSystemInfo GetHostSystemInfo(string diskProbePath)
    {
        var rc = war_c_get_system_info(out var raw);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Failed to query host system info (Win32 error {rc}).");
        }

        ulong freeDisk = 0;
        if (!string.IsNullOrWhiteSpace(diskProbePath))
        {
            _ = war_c_get_disk_free_bytes(diskProbePath, out freeDisk);
        }

        var reasonSb = new StringBuilder(128);
        var restricted = war_c_is_restricted_env(reasonSb, (uint)reasonSb.Capacity) == 1;
        var vendorSb = new StringBuilder(64);
        var guestVm = war_c_detect_guest_vm(vendorSb, (uint)vendorSb.Capacity) == 1;

        string? detail = null;
        if (restricted && reasonSb.Length > 0) detail = reasonSb.ToString();
        else if (guestVm && vendorSb.Length > 0) detail = $"Virtual machine ({vendorSb})";
        else if (guestVm) detail = "Virtual machine";

        return new HostSystemInfo(
            raw.TotalRamBytes,
            raw.AvailableRamBytes,
            freeDisk,
            raw.LogicalCpuCount,
            raw.OsMajorVersion,
            raw.OsMinorVersion,
            raw.OsBuildNumber,
            raw.Is64BitOs != 0,
            restricted || raw.IsContainer != 0,
            guestVm || raw.IsHypervisorPresent != 0,
            detail);
    }

    public static (bool Exists, bool AccessDenied) CheckNamedMutex(string mutexName)
    {
        var rc = war_c_check_named_mutex(mutexName, out var denied);
        return (rc == 1, denied != 0);
    }

    public static (int ErrorCode, string? CanonicalPath) ValidatePath(string inputPath, bool requireExistingFile)
    {
        var sb = new StringBuilder(4096);
        var rc = war_c_validate_path(inputPath, sb, (uint)sb.Capacity, requireExistingFile ? 1 : 0);
        return rc == 0 ? (0, sb.ToString()) : (rc, null);
    }

    public static string? CreateSecureTempDir(string prefix = "war")
    {
        var sb = new StringBuilder(1024);
        return war_c_create_secure_temp_dir(prefix, sb, (uint)sb.Capacity) == 0 ? sb.ToString() : null;
    }

    public static string GetCpuArchitecture()
    {
        try
        {
            var sb = new StringBuilder(32);
            return war_c_get_cpu_arch(sb, (uint)sb.Capacity) == 0 ? sb.ToString() : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    public static double SampleSystemCpuPercent(int sampleWindowMs = 150)
    {
        try
        {
            if (war_c_sample_cpu_times(out var idle1, out var kern1, out var user1) != 0)
                return 0.0;
            Thread.Sleep(Math.Clamp(sampleWindowMs, 50, 500));
            if (war_c_sample_cpu_times(out var idle2, out var kern2, out var user2) != 0)
                return 0.0;
            ulong dIdle = idle2 >= idle1 ? idle2 - idle1 : 0;
            ulong dKern = kern2 >= kern1 ? kern2 - kern1 : 0;
            ulong dUser = user2 >= user1 ? user2 - user1 : 0;
            ulong total = dKern + dUser;
            if (total == 0) return 0.0;
            double busy = total >= dIdle ? (total - dIdle) : 0.0;
            return Math.Round(Math.Clamp(busy * 100.0 / total, 0.0, 100.0), 1);
        }
        catch
        {
            return 0.0;
        }
    }

    public static (ulong WorkingSetBytes, ulong PrivateBytes) GetProcessMemoryBytes(uint pid)
    {
        try
        {
            if (pid == 0) return (0, 0);
            if (war_c_get_process_memory_bytes(pid, out var ws, out var priv) == 0)
                return (ws, priv);
        }
        catch
        {
        }
        return (0, 0);
    }

    public static unsafe GraphicsCapabilities ProbeGraphics()
    {
        try
        {
            var rc = war_graphics_probe(out var raw);
            if (rc == 0)
            {
                return new GraphicsCapabilities(
                    GlAvailable: raw.GlAvailable != 0,
                    GlMajor: (int)raw.GlMajor,
                    GlMinor: (int)raw.GlMinor,
                    HasWglCreateContext: raw.HasWglCreateContext != 0,
                    HasWglCreateContextProfile: raw.HasWglCreateContextProfile != 0,
                    SupportsGles3Offload: raw.SupportsGles3Offload != 0,
                    IsSoftwareGl: raw.IsSoftwareGl != 0,
                    VulkanAvailable: raw.VulkanAvailable != 0,
                    VulkanMajor: (int)raw.VulkanMajor,
                    VulkanMinor: (int)raw.VulkanMinor,
                    VulkanDeviceCount: (int)raw.VulkanDeviceCount,
                    GlVendor: Marshal.PtrToStringUTF8((IntPtr)raw.GlVendor) ?? string.Empty,
                    GlRenderer: Marshal.PtrToStringUTF8((IntPtr)raw.GlRenderer) ?? string.Empty,
                    GlVersion: Marshal.PtrToStringUTF8((IntPtr)raw.GlVersion) ?? string.Empty,
                    Recommendation: Marshal.PtrToStringUTF8((IntPtr)raw.Recommendation) ?? string.Empty);
            }
        }
        catch
        {
        }
        return new GraphicsCapabilities(
            false, 0, 0, false, false, false, true, false, 0, 0, 0,
            string.Empty, string.Empty, string.Empty,
            "Graphics probe could not execute; defaulting to safe CPU rendering fallback.");
    }

    public static unsafe (int ErrorCode, WarAclNativeInfoRaw Raw) ProbeAclSystem(string? buildPropPath, string? diskProbePath)
    {
        try
        {
            var rc = war_acl_probe_system(buildPropPath, diskProbePath, out var raw);
            return (rc, raw);
        }
        catch
        {
            return (-1, default);
        }
    }

    public static (string Mode, int RecommendedFps, string Reason) ResolveAclGraphicsPolicy(
        GraphicsCapabilities gfx,
        ulong totalRamBytes,
        string requestedMode)
    {
        try
        {
            var modeBuf = new byte[16];
            var reasonBuf = new byte[256];
            var rc = war_acl_resolve_graphics_policy(
                gfx.SupportsGles3Offload ? 1u : 0u,
                gfx.IsSoftwareGl ? 1u : 0u,
                gfx.VulkanAvailable ? 1u : 0u,
                totalRamBytes,
                requestedMode ?? "auto",
                modeBuf,
                (uint)modeBuf.Length,
                out var fps,
                reasonBuf,
                (uint)reasonBuf.Length);
            if (rc == 0)
            {
                return (ReadNullTerminatedUtf8(modeBuf), (int)fps, ReadNullTerminatedUtf8(reasonBuf));
            }
        }
        catch
        {
        }
        return ("cpu", 30, "Graphics policy probe unavailable; using safe CPU rendering fallback at 30 FPS.");
    }

    public static unsafe (int ErrorCode, WarWnrHardwareInfoRaw Raw) ProbeWnrHardware()
    {
        try
        {
            var rc = war_wnr_probe_hardware(out var raw);
            return (rc, raw);
        }
        catch
        {
            return (-1, default);
        }
    }

    public static unsafe (int ErrorCode, WarWnrIsoInfoRaw Raw) VerifyWnrIso(
        string isoPath,
        string? expectedSha256Hex = null,
        Action<ulong, ulong>? onProgress = null)
    {
        try
        {
            ProgressCallback? cb = null;
            if (onProgress is not null)
                cb = (done, total, _) => onProgress(done, total);
            var rc = war_wnr_verify_iso(isoPath, expectedSha256Hex, cb, IntPtr.Zero, out var raw);
            GC.KeepAlive(cb);
            return (rc, raw);
        }
        catch
        {
            return (-1, default);
        }
    }

    public static unsafe (int ErrorCode, ulong FileSize, bool HasManifest, bool HasDex, bool HasArsc, bool HasNativeLibs, string Sha256, string ErrorMessage)
        RunApkPreflight(string apkPath, bool computeHash = true, Action<ulong, ulong>? onProgress = null)
    {
        ProgressCallback? cb = null;
        if (onProgress is not null)
        {
            cb = (done, total, _) => onProgress(done, total);
        }
        var rc = war_apk_preflight_check_ex(apkPath, computeHash ? 1 : 0, cb, IntPtr.Zero, out var raw);
        GC.KeepAlive(cb);
        var sha = Marshal.PtrToStringUTF8((IntPtr)raw.Sha256Hex) ?? string.Empty;
        var err = Marshal.PtrToStringUni((IntPtr)raw.ErrorMessage) ?? string.Empty;
        return (
            rc,
            raw.FileSizeBytes,
            raw.HasAndroidManifest != 0,
            raw.HasClassesDex != 0,
            raw.HasResourcesArsc != 0,
            raw.HasNativeLibs != 0,
            sha,
            err);
    }

    public static (int ErrorCode, string CertSha256Hex, string ErrorMessage) VerifyApkV2Signature(
        string apkPath,
        string? expectedCertSha256Hex)
    {
        var certBuf = new byte[128];
        var errSb = new StringBuilder(512);
        var rc = war_apk_verify_v2_signature(apkPath, expectedCertSha256Hex, certBuf, (uint)certBuf.Length, errSb, (uint)errSb.Capacity);
        return (rc, ReadNullTerminatedUtf8(certBuf), errSb.ToString());
    }

    public static int RegistryInit(string dbPath) => war_registry_init(dbPath);

    public static int RegistryUpsert(
        string dbPath,
        string packageId,
        string appName,
        string? version,
        string? iconPath,
        string installDate,
        string lastUpdated,
        string? launchActivity,
        string installSource) =>
        war_registry_upsert(
            dbPath,
            packageId,
            appName,
            version ?? string.Empty,
            iconPath ?? string.Empty,
            installDate,
            lastUpdated,
            launchActivity ?? string.Empty,
            installSource);

    public static int RegistryRemove(string dbPath, string packageId) =>
        war_registry_remove(dbPath, packageId);

    public static (int ErrorCode, string Json) RegistryListJson(string dbPath)
    {
        var buf = new byte[1024 * 1024];
        var rc = war_registry_list_json(dbPath, buf, (uint)buf.Length);
        return (rc, rc == 0 ? ReadNullTerminatedUtf8(buf) : "[]");
    }

    public static string GetPinnedAuroraCertSha256()
    {
        var buf = new byte[128];
        war_aurora_get_pinned_cert_sha256(buf, (uint)buf.Length);
        return ReadNullTerminatedUtf8(buf);
    }

    public static (int ErrorCode, string Version, string DownloadUrl, string ErrorMessage) FetchLatestAuroraRelease()
    {
        var verBuf = new byte[64];
        var urlBuf = new byte[1024];
        var errSb = new StringBuilder(512);
        var rc = war_aurora_fetch_latest_release(verBuf, (uint)verBuf.Length, urlBuf, (uint)urlBuf.Length, errSb, (uint)errSb.Capacity);
        return (rc, ReadNullTerminatedUtf8(verBuf), ReadNullTerminatedUtf8(urlBuf), errSb.ToString());
    }

    public static (int ErrorCode, string ErrorMessage) DownloadAuroraApk(
        string httpsUrl,
        string destPath,
        Action<ulong, ulong>? onProgress)
    {
        var errSb = new StringBuilder(512);
        ProgressCallback? cb = null;
        if (onProgress is not null)
        {
            cb = (got, total, _) => onProgress(got, total);
        }
        var rc = war_aurora_download_apk(httpsUrl, destPath, cb, IntPtr.Zero, errSb, (uint)errSb.Capacity);
        GC.KeepAlive(cb);
        return (rc, errSb.ToString());
    }

    public static (int ErrorCode, uint Pid) SpawnProcess(string exePath, IReadOnlyList<string> args, string? workingDir)
    {
        var arr = args.Count > 0 ? args.ToArray() : null;
        var rc = war_runtime_spawn(exePath, arr, (uint)args.Count, workingDir, out var pid);
        return (rc, pid);
    }

    public static (uint Count, uint FirstPid) FindRunningProcesses(string exePath)
    {
        var count = war_runtime_find_running(exePath, out var pid);
        return (count, pid);
    }

    public static int StopProcess(uint pid, uint timeoutMs, bool forceKill) =>
        war_runtime_stop(pid, timeoutMs, forceKill ? 1 : 0);

    public static bool ActivateWindow(uint pid) =>
        war_runtime_activate_window(pid) == 1;

    public static (int ErrorCode, string Banner, bool SupportsAbbExec) ProbeAdb(int port, int timeoutMs = 1500)
    {
        var buf = new byte[4096];
        var rc = war_adb_probe((ushort)port, (uint)Math.Max(200, timeoutMs), buf, (uint)buf.Length, out var abb);
        return (rc, ReadNullTerminatedUtf8(buf), abb != 0);
    }

    public static (int ErrorCode, string Output) ExecAdb(int port, string serviceSpec, int timeoutMs = 15000)
    {
        var specBytes = Encoding.UTF8.GetBytes(serviceSpec);
        var buf = new byte[256 * 1024];
        var rc = war_adb_exec((ushort)port, specBytes, (uint)specBytes.Length, (uint)timeoutMs, buf, (uint)buf.Length);
        return (rc, ReadNullTerminatedUtf8(buf));
    }

    public static (int ErrorCode, string Output) InstallApkOverAdb(
        int port,
        string apkPath,
        bool replaceExisting,
        int timeoutMs,
        Action<ulong, ulong>? onProgress)
    {
        var buf = new byte[64 * 1024];
        ProgressCallback? cb = null;
        if (onProgress is not null)
        {
            cb = (sent, total, _) => onProgress(sent, total);
        }
        var rc = war_adb_install_apk(
            (ushort)port,
            apkPath,
            replaceExisting ? 1 : 0,
            (uint)timeoutMs,
            cb,
            IntPtr.Zero,
            buf,
            (uint)buf.Length);
        GC.KeepAlive(cb);
        return (rc, ReadNullTerminatedUtf8(buf));
    }

    public static (int ErrorCode, string Output) InstallSplitApksOverAdb(
        int port,
        IReadOnlyList<string> apkPaths,
        bool replaceExisting,
        int timeoutMs,
        Action<ulong, ulong>? onProgress)
    {
        var arr = apkPaths.ToArray();
        var buf = new byte[64 * 1024];
        ProgressCallback? cb = null;
        if (onProgress is not null)
        {
            cb = (sent, total, _) => onProgress(sent, total);
        }
        var rc = war_adb_install_split_apks(
            (ushort)port,
            arr,
            (uint)arr.Length,
            replaceExisting ? 1 : 0,
            (uint)timeoutMs,
            cb,
            IntPtr.Zero,
            buf,
            (uint)buf.Length);
        GC.KeepAlive(cb);
        return (rc, ReadNullTerminatedUtf8(buf));
    }

    private static string ReadNullTerminatedUtf8(byte[] buf)
    {
        var end = Array.IndexOf<byte>(buf, 0);
        var len = end >= 0 ? end : buf.Length;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(buf, 0, len);
    }
}
