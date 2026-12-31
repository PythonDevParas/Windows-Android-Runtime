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

    // ---- WAR.Native.dll ----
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
