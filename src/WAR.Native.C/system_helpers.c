#define WIN32_LEAN_AND_MEAN
#ifndef WAR_HELPERS_EXPORTS
#define WAR_HELPERS_EXPORTS
#endif

#include "system_helpers.h"

#include <windows.h>
#include <psapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

#if defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
#  include <intrin.h>
#elif (defined(__GNUC__) || defined(__clang__)) && (defined(__x86_64__) || defined(__i386__))
#  include <cpuid.h>
#endif

/* RtlGetVersion avoids manifest-dependent Windows version lies from GetVersionEx. */
typedef LONG (WINAPI *RtlGetVersionFn)(PRTL_OSVERSIONINFOW);

static void copy_wide_safe(wchar_t* dst, uint32_t cap, const wchar_t* src) {
    if (!dst || cap == 0) {
        return;
    }
    if (!src) {
        dst[0] = L'\0';
        return;
    }
    size_t len = wcslen(src);
    if (len >= cap) {
        len = cap - 1;
    }
    wmemcpy(dst, src, len);
    dst[len] = L'\0';
}

static int query_os_version(uint32_t* major, uint32_t* minor, uint32_t* build) {
    *major = 0;
    *minor = 0;
    *build = 0;
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    if (!ntdll) {
        return -1;
    }
    FARPROC raw_proc = GetProcAddress(ntdll, "RtlGetVersion");
    if (!raw_proc) {
        return -1;
    }
    RtlGetVersionFn rtl_get_version = NULL;
    memcpy(&rtl_get_version, &raw_proc, sizeof(rtl_get_version));
    RTL_OSVERSIONINFOW info;
    memset(&info, 0, sizeof(info));
    info.dwOSVersionInfoSize = sizeof(info);
    if (rtl_get_version(&info) != 0) {
        return -1;
    }
    *major = (uint32_t)info.dwMajorVersion;
    *minor = (uint32_t)info.dwMinorVersion;
    *build = (uint32_t)info.dwBuildNumber;
    return 0;
}

static int query_is_container(DWORD* out_type) {
    *out_type = 0;
    HKEY key = NULL;
    LONG rc = RegOpenKeyExW(
        HKEY_LOCAL_MACHINE,
        L"SYSTEM\\CurrentControlSet\\Control",
        0,
        KEY_READ,
        &key);
    if (rc != ERROR_SUCCESS) {
        return 0;
    }
    DWORD val = 0;
    DWORD size = sizeof(val);
    DWORD type = 0;
    rc = RegQueryValueExW(key, L"ContainerType", NULL, &type, (LPBYTE)&val, &size);
    RegCloseKey(key);
    if (rc == ERROR_SUCCESS && type == REG_DWORD) {
        *out_type = val;
        return val != 0 ? 1 : 0;
    }
    return 0;
}

static int is_wine_present(void) {
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    if (!ntdll) {
        return 0;
    }
    return GetProcAddress(ntdll, "wine_get_version") != NULL ? 1 : 0;
}

static void get_cpuid_regs(uint32_t leaf, uint32_t regs[4]) {
    regs[0] = regs[1] = regs[2] = regs[3] = 0;
#if defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
    int buf[4] = {0, 0, 0, 0};
    __cpuid(buf, (int)leaf);
    regs[0] = (uint32_t)buf[0];
    regs[1] = (uint32_t)buf[1];
    regs[2] = (uint32_t)buf[2];
    regs[3] = (uint32_t)buf[3];
#elif (defined(__GNUC__) || defined(__clang__)) && (defined(__x86_64__) || defined(__i386__))
    unsigned int a = 0, b = 0, c = 0, d = 0;
    if (__get_cpuid(leaf, &a, &b, &c, &d)) {
        regs[0] = a;
        regs[1] = b;
        regs[2] = c;
        regs[3] = d;
    }
#else
    (void)leaf;
#endif
}

WAR_C_API int32_t war_c_detect_guest_vm(wchar_t* out_vendor, uint32_t out_capacity_chars) {
    if (out_vendor && out_capacity_chars > 0) {
        out_vendor[0] = L'\0';
    }
    uint32_t leaf1[4] = {0};
    get_cpuid_regs(1, leaf1);
    /* ECX bit 31 indicates hypervisor presence. */
    if ((leaf1[2] & (1u << 31)) == 0) {
        return 0;
    }

    uint32_t leaf_hv[4] = {0};
    get_cpuid_regs(0x40000000u, leaf_hv);
    char vendor[13];
    memcpy(vendor + 0, &leaf_hv[1], 4);
    memcpy(vendor + 4, &leaf_hv[2], 4);
    memcpy(vendor + 8, &leaf_hv[3], 4);
    vendor[12] = '\0';

    if (out_vendor && out_capacity_chars > 0) {
        wchar_t wvendor[16];
        for (int i = 0; i < 12; ++i) {
            unsigned char ch = (unsigned char)vendor[i];
            wvendor[i] = (ch >= 32 && ch < 127) ? (wchar_t)ch : L'?';
        }
        wvendor[12] = L'\0';
        copy_wide_safe(out_vendor, out_capacity_chars, wvendor);
    }

    /* On Windows hosts with Hyper-V / VBS / WSL2 enabled, Microsoft Hv exposes
       CreatePartitions privilege (leaf 0x40000003 EBX bit 0) only in the root partition. */
    if (strcmp(vendor, "Microsoft Hv") == 0) {
        uint32_t leaf_priv[4] = {0};
        get_cpuid_regs(0x40000003u, leaf_priv);
        if ((leaf_priv[1] & 1u) != 0) {
            return 0; /* Root partition on bare metal host */
        }
    }

    return 1;
}

WAR_C_API int32_t war_c_is_restricted_env(wchar_t* out_reason, uint32_t out_capacity_chars) {
    if (out_reason && out_capacity_chars > 0) {
        out_reason[0] = L'\0';
    }
    if (is_wine_present()) {
        copy_wide_safe(out_reason, out_capacity_chars, L"Wine compatibility layer");
        return 1;
    }
    DWORD container_type = 0;
    if (query_is_container(&container_type)) {
        wchar_t buf[64];
        swprintf(buf, sizeof(buf) / sizeof(buf[0]), L"Windows container (type %lu)", (unsigned long)container_type);
        copy_wide_safe(out_reason, out_capacity_chars, buf);
        return 1;
    }
    return 0;
}

WAR_C_API int32_t war_c_get_system_info(war_system_info_t* out_info) {
    if (!out_info) {
        return ERROR_INVALID_PARAMETER;
    }
    memset(out_info, 0, sizeof(*out_info));

    MEMORYSTATUSEX ms;
    memset(&ms, 0, sizeof(ms));
    ms.dwLength = sizeof(ms);
    if (!GlobalMemoryStatusEx(&ms)) {
        return (int32_t)GetLastError();
    }
    out_info->total_ram_bytes = ms.ullTotalPhys;
    out_info->available_ram_bytes = ms.ullAvailPhys;
    out_info->total_pagefile_bytes = ms.ullTotalPageFile;
    out_info->available_pagefile_bytes = ms.ullAvailPageFile;
    out_info->memory_load_percent = (uint32_t)ms.dwMemoryLoad;

    SYSTEM_INFO si;
    GetNativeSystemInfo(&si);
    out_info->logical_cpu_count = (uint32_t)si.dwNumberOfProcessors;
    out_info->is_64bit_os = (
        si.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_AMD64 ||
        si.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_ARM64) ? 1u : 0u;

    query_os_version(
        &out_info->os_major_version,
        &out_info->os_minor_version,
        &out_info->os_build_number);

    DWORD container_type = 0;
    out_info->is_container = (uint32_t)(query_is_container(&container_type) || is_wine_present());
    out_info->is_hypervisor_present = (uint32_t)war_c_detect_guest_vm(NULL, 0);

    return 0;
}

WAR_C_API int32_t war_c_get_disk_free_bytes(const wchar_t* path, uint64_t* out_free_bytes) {
    if (!path || !path[0] || !out_free_bytes) {
        return ERROR_INVALID_PARAMETER;
    }
    *out_free_bytes = 0;
    ULARGE_INTEGER avail;
    memset(&avail, 0, sizeof(avail));
    if (!GetDiskFreeSpaceExW(path, &avail, NULL, NULL)) {
        return (int32_t)GetLastError();
    }
    *out_free_bytes = (uint64_t)avail.QuadPart;
    return 0;
}

WAR_C_API int32_t war_c_check_named_mutex(const wchar_t* mutex_name, int32_t* out_access_denied) {
    if (out_access_denied) {
        *out_access_denied = 0;
    }
    if (!mutex_name || !mutex_name[0]) {
        return -1;
    }
    HANDLE h = OpenMutexW(SYNCHRONIZE, FALSE, mutex_name);
    if (h != NULL) {
        CloseHandle(h);
        return 1;
    }
    DWORD err = GetLastError();
    if (err == ERROR_ACCESS_DENIED) {
        if (out_access_denied) {
            *out_access_denied = 1;
        }
        return 1;
    }
    if (err == ERROR_FILE_NOT_FOUND) {
        return 0;
    }
    return -1;
}

WAR_C_API int32_t war_c_is_regular_file(const wchar_t* path) {
    if (!path || !path[0]) {
        return 0;
    }
    DWORD attrs = GetFileAttributesW(path);
    if (attrs == INVALID_FILE_ATTRIBUTES) {
        return 0;
    }
    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        return 0;
    }
    if ((attrs & FILE_ATTRIBUTE_DEVICE) != 0) {
        return 0;
    }
    return 1;
}

WAR_C_API int32_t war_c_validate_path(
    const wchar_t* input_path,
    wchar_t* out_canonical_path,
    uint32_t out_capacity_chars,
    int32_t require_existing_file) {
    if (!input_path || !input_path[0] || !out_canonical_path || out_capacity_chars < 4) {
        return ERROR_INVALID_PARAMETER;
    }
    out_canonical_path[0] = L'\0';

    /* Reject ASCII control characters. */
    for (const wchar_t* p = input_path; *p != L'\0'; ++p) {
        if (*p < 0x20) {
            return ERROR_INVALID_NAME;
        }
    }

    /* Reject raw Win32 device namespace prefixes (\\.\). */
    if (wcsncmp(input_path, L"\\\\.\\", 4) == 0) {
        return ERROR_ACCESS_DENIED;
    }

    wchar_t full[32768];
    DWORD n = GetFullPathNameW(input_path, (DWORD)(sizeof(full) / sizeof(full[0])), full, NULL);
    if (n == 0 || n >= (sizeof(full) / sizeof(full[0]))) {
        return (int32_t)GetLastError();
    }

    /* Reject trailing colon alternate data streams beyond drive letter (e.g. C:\foo.apk:bar). */
    size_t start_idx = 0;
    if (n >= 2 && full[1] == L':') {
        start_idx = 2;
    }
    for (size_t i = start_idx; i < n; ++i) {
        if (full[i] == L':') {
            return ERROR_INVALID_NAME;
        }
    }

    if (n + 1 > out_capacity_chars) {
        return ERROR_INSUFFICIENT_BUFFER;
    }

    if (require_existing_file) {
        if (!war_c_is_regular_file(full)) {
            return ERROR_FILE_NOT_FOUND;
        }
    }

    copy_wide_safe(out_canonical_path, out_capacity_chars, full);
    return 0;
}

WAR_C_API uint64_t war_c_monotonic_ms(void) {
    return (uint64_t)GetTickCount64();
}

static int apply_owner_only_dacl(SECURITY_ATTRIBUTES* sa, PSECURITY_DESCRIPTOR* out_sd) {
    *out_sd = NULL;
    HANDLE token = NULL;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) {
        return 0;
    }
    DWORD size = 0;
    GetTokenInformation(token, TokenUser, NULL, 0, &size);
    if (size == 0) {
        CloseHandle(token);
        return 0;
    }
    TOKEN_USER* user = (TOKEN_USER*)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, size);
    if (!user) {
        CloseHandle(token);
        return 0;
    }
    LPWSTR sid_str = NULL;
    int ok = 0;
    if (GetTokenInformation(token, TokenUser, user, size, &size) &&
        ConvertSidToStringSidW(user->User.Sid, &sid_str)) {
        wchar_t sddl[512];
        /* Protected DACL granting full control solely to current user and SYSTEM. */
        int written = swprintf(
            sddl,
            sizeof(sddl) / sizeof(sddl[0]),
            L"D:P(A;OICI;GA;;;%ls)(A;OICI;GA;;;SY)",
            sid_str);
        if (written > 0 && written < (int)(sizeof(sddl) / sizeof(sddl[0]))) {
            if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl, SDDL_REVISION_1, out_sd, NULL)) {
                sa->nLength = sizeof(*sa);
                sa->lpSecurityDescriptor = *out_sd;
                sa->bInheritHandle = FALSE;
                ok = 1;
            }
        }
        LocalFree(sid_str);
    }
    HeapFree(GetProcessHeap(), 0, user);
    CloseHandle(token);
    return ok;
}

WAR_C_API int32_t war_c_create_secure_temp_dir(
    const wchar_t* prefix,
    wchar_t* out_dir_path,
    uint32_t out_capacity_chars) {
    if (!out_dir_path || out_capacity_chars < 32) {
        return ERROR_INVALID_PARAMETER;
    }
    out_dir_path[0] = L'\0';

    const wchar_t* safe_prefix = (prefix && prefix[0]) ? prefix : L"war";
    for (const wchar_t* p = safe_prefix; *p; ++p) {
        if (!((*p >= L'a' && *p <= L'z') || (*p >= L'A' && *p <= L'Z') ||
              (*p >= L'0' && *p <= L'9') || *p == L'_' || *p == L'-')) {
            return ERROR_INVALID_NAME;
        }
    }

    wchar_t base[MAX_PATH];
    DWORD env_len = GetEnvironmentVariableW(L"LOCALAPPDATA", base, MAX_PATH);
    wchar_t root[MAX_PATH];
    if (env_len > 0 && env_len < MAX_PATH - 32) {
        swprintf(root, MAX_PATH, L"%ls\\WAR\\tmp", base);
    } else {
        DWORD tmp_len = GetTempPathW(MAX_PATH - 16, base);
        if (tmp_len == 0) {
            return (int32_t)GetLastError();
        }
        swprintf(root, MAX_PATH, L"%lsWAR-tmp", base);
    }

    SECURITY_ATTRIBUTES sa;
    memset(&sa, 0, sizeof(sa));
    PSECURITY_DESCRIPTOR sd = NULL;
    int has_sd = apply_owner_only_dacl(&sa, &sd);
    LPSECURITY_ATTRIBUTES psa = has_sd ? &sa : NULL;

    /* Ensure parent directories exist (ignore ERROR_ALREADY_EXISTS). */
    for (wchar_t* p = root; *p; ++p) {
        if (*p == L'\\' && p > root + 2) {
            *p = L'\0';
            CreateDirectoryW(root, psa);
            *p = L'\\';
        }
    }
    if (!CreateDirectoryW(root, psa)) {
        DWORD err = GetLastError();
        if (err != ERROR_ALREADY_EXISTS) {
            if (sd) LocalFree(sd);
            return (int32_t)err;
        }
    }

    LARGE_INTEGER qpc;
    QueryPerformanceCounter(&qpc);
    wchar_t candidate[MAX_PATH];
    DWORD pid = GetCurrentProcessId();
    for (unsigned attempt = 0; attempt < 16; ++attempt) {
        swprintf(
            candidate,
            MAX_PATH,
            L"%ls\\%ls-%lu-%llx-%u",
            root,
            safe_prefix,
            (unsigned long)pid,
            (unsigned long long)qpc.QuadPart,
            attempt);
        if (CreateDirectoryW(candidate, psa)) {
            if (sd) LocalFree(sd);
            if (wcslen(candidate) + 1 > out_capacity_chars) {
                RemoveDirectoryW(candidate);
                return ERROR_INSUFFICIENT_BUFFER;
            }
            copy_wide_safe(out_dir_path, out_capacity_chars, candidate);
            return 0;
        }
        if (GetLastError() != ERROR_ALREADY_EXISTS) {
            DWORD err = GetLastError();
            if (sd) LocalFree(sd);
            return (int32_t)err;
        }
    }

    if (sd) LocalFree(sd);
    return ERROR_CANNOT_MAKE;
}

WAR_C_API int32_t war_c_get_cpu_arch(wchar_t* out_arch, uint32_t out_capacity_chars) {
    if (!out_arch || out_capacity_chars < 4) {
        return ERROR_INVALID_PARAMETER;
    }
    SYSTEM_INFO si;
    memset(&si, 0, sizeof(si));
    GetNativeSystemInfo(&si);
    switch (si.wProcessorArchitecture) {
        case PROCESSOR_ARCHITECTURE_AMD64:
            copy_wide_safe(out_arch, out_capacity_chars, L"x64");
            break;
        case PROCESSOR_ARCHITECTURE_ARM64:
            copy_wide_safe(out_arch, out_capacity_chars, L"arm64");
            break;
        case PROCESSOR_ARCHITECTURE_INTEL:
            copy_wide_safe(out_arch, out_capacity_chars, L"x86");
            break;
        case PROCESSOR_ARCHITECTURE_ARM:
            copy_wide_safe(out_arch, out_capacity_chars, L"arm");
            break;
        default:
            copy_wide_safe(out_arch, out_capacity_chars, L"unknown");
            break;
    }
    return 0;
}

static uint64_t filetime_to_u64(FILETIME ft) {
    ULARGE_INTEGER ui;
    ui.LowPart = ft.dwLowDateTime;
    ui.HighPart = ft.dwHighDateTime;
    return (uint64_t)ui.QuadPart;
}

WAR_C_API int32_t war_c_sample_cpu_times(
    uint64_t* out_idle,
    uint64_t* out_kernel,
    uint64_t* out_user) {
    if (!out_idle || !out_kernel || !out_user) {
        return ERROR_INVALID_PARAMETER;
    }
    FILETIME idle, kernel, user;
    if (!GetSystemTimes(&idle, &kernel, &user)) {
        return (int32_t)GetLastError();
    }
    *out_idle = filetime_to_u64(idle);
    *out_kernel = filetime_to_u64(kernel);
    *out_user = filetime_to_u64(user);
    return 0;
}

WAR_C_API int32_t war_c_get_process_memory_bytes(
    uint32_t pid,
    uint64_t* out_working_set,
    uint64_t* out_private_bytes) {
    if (out_working_set) *out_working_set = 0;
    if (out_private_bytes) *out_private_bytes = 0;
    if (pid == 0 || (!out_working_set && !out_private_bytes)) {
        return ERROR_INVALID_PARAMETER;
    }
    HANDLE hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, FALSE, (DWORD)pid);
    if (!hp) {
        /* Fallback without VM_READ for restricted processes. */
        hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)pid);
    }
    if (!hp) {
        return (int32_t)GetLastError();
    }
    PROCESS_MEMORY_COUNTERS_EX pmc;
    memset(&pmc, 0, sizeof(pmc));
    pmc.cb = sizeof(pmc);
    int32_t rc = 0;
    if (K32GetProcessMemoryInfo(hp, (PROCESS_MEMORY_COUNTERS*)&pmc, sizeof(pmc))) {
        if (out_working_set) *out_working_set = (uint64_t)pmc.WorkingSetSize;
        if (out_private_bytes) *out_private_bytes = (uint64_t)pmc.PrivateUsage;
    } else {
        rc = (int32_t)GetLastError();
    }
    CloseHandle(hp);
    return rc;
}
