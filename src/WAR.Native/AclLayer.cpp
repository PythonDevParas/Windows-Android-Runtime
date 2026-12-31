#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "AclLayer.h"

#include <windows.h>

#if defined(__GNUC__) || defined(__clang__)
#  if defined(__x86_64__) || defined(__i386__)
#    include <cpuid.h>
#  endif
#elif defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
#  include <intrin.h>
#endif

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace {

typedef UINT (WINAPI *GetDpiForSystemFn)(void);

void copy_cstr(char* dst, size_t cap, const char* src) {
    if (!dst || cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t len = std::strlen(src);
    if (len >= cap) len = cap - 1;
    std::memcpy(dst, src, len);
    dst[len] = '\0';
}

void wide_to_utf8_buf(const wchar_t* src, char* dst, size_t cap) {
    if (!dst || cap == 0) return;
    dst[0] = '\0';
    if (!src || !src[0]) return;
    int n = WideCharToMultiByte(CP_UTF8, 0, src, -1, dst, static_cast<int>(cap), nullptr, nullptr);
    if (n <= 0) {
        dst[cap - 1] = '\0';
    }
}

void query_cpuid(uint32_t leaf, uint32_t subleaf, uint32_t regs[4]) {
    regs[0] = regs[1] = regs[2] = regs[3] = 0;
#if (defined(__GNUC__) || defined(__clang__)) && (defined(__x86_64__) || defined(__i386__))
    unsigned int a = 0, b = 0, c = 0, d = 0;
    if (__get_cpuid_count(leaf, subleaf, &a, &b, &c, &d)) {
        regs[0] = a; regs[1] = b; regs[2] = c; regs[3] = d;
    }
#elif defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
    int buf[4] = {0, 0, 0, 0};
    __cpuidex(buf, static_cast<int>(leaf), static_cast<int>(subleaf));
    regs[0] = static_cast<uint32_t>(buf[0]);
    regs[1] = static_cast<uint32_t>(buf[1]);
    regs[2] = static_cast<uint32_t>(buf[2]);
    regs[3] = static_cast<uint32_t>(buf[3]);
#else
    (void)leaf;
    (void)subleaf;
#endif
}

void probe_cpu(war_acl_native_info_t* info) {
    SYSTEM_INFO si{};
    GetNativeSystemInfo(&si);
    info->logical_cpus = static_cast<uint32_t>(si.dwNumberOfProcessors);
    switch (si.wProcessorArchitecture) {
        case PROCESSOR_ARCHITECTURE_AMD64: copy_cstr(info->cpu_arch, sizeof(info->cpu_arch), "x64"); break;
        case PROCESSOR_ARCHITECTURE_ARM64: copy_cstr(info->cpu_arch, sizeof(info->cpu_arch), "arm64"); break;
        case PROCESSOR_ARCHITECTURE_INTEL: copy_cstr(info->cpu_arch, sizeof(info->cpu_arch), "x86"); break;
        default: copy_cstr(info->cpu_arch, sizeof(info->cpu_arch), "unknown"); break;
    }

#if defined(__x86_64__) || defined(__i386__) || defined(_M_X64) || defined(_M_IX86)
    uint32_t l0[4] = {0};
    query_cpuid(0, 0, l0);
    uint32_t max_leaf = l0[0];
    char vendor[13];
    std::memcpy(vendor + 0, &l0[1], 4);
    std::memcpy(vendor + 4, &l0[3], 4);
    std::memcpy(vendor + 8, &l0[2], 4);
    vendor[12] = '\0';
    copy_cstr(info->cpu_vendor, sizeof(info->cpu_vendor), vendor);

    if (max_leaf >= 1) {
        uint32_t l1[4] = {0};
        query_cpuid(1, 0, l1);
        info->has_sse42 = (l1[2] & (1u << 20)) ? 1u : 0u;
        info->has_popcnt = (l1[2] & (1u << 23)) ? 1u : 0u;
        info->has_aes = (l1[2] & (1u << 25)) ? 1u : 0u;
        info->has_avx = (l1[2] & (1u << 28)) ? 1u : 0u;
        info->has_fma = (l1[2] & (1u << 12)) ? 1u : 0u;
    }
    if (max_leaf >= 7) {
        uint32_t l7[4] = {0};
        query_cpuid(7, 0, l7);
        info->has_avx2 = (l7[1] & (1u << 5)) ? 1u : 0u;
    }
#else
    copy_cstr(info->cpu_vendor, sizeof(info->cpu_vendor), info->cpu_arch);
#endif
}

void probe_display(war_acl_native_info_t* info) {
    info->screen_width = static_cast<uint32_t>(std::max(0, GetSystemMetrics(SM_CXSCREEN)));
    info->screen_height = static_cast<uint32_t>(std::max(0, GetSystemMetrics(SM_CYSCREEN)));

    UINT dpi = 96;
    if (HMODULE u32 = GetModuleHandleW(L"user32.dll")) {
        FARPROC p = GetProcAddress(u32, "GetDpiForSystem");
        if (p) {
            GetDpiForSystemFn fn = nullptr;
            std::memcpy(&fn, &p, sizeof(fn));
            UINT queried = fn();
            if (queried >= 48 && queried <= 480) dpi = queried;
        }
    }
    if (dpi == 96) {
        HDC dc = GetDC(nullptr);
        if (dc) {
            int log_y = GetDeviceCaps(dc, LOGPIXELSY);
            if (log_y >= 48 && log_y <= 480) dpi = static_cast<UINT>(log_y);
            ReleaseDC(nullptr, dc);
        }
    }
    info->display_dpi = static_cast<uint32_t>(dpi);

    DEVMODEW dm{};
    dm.dmSize = sizeof(dm);
    if (EnumDisplaySettingsW(nullptr, ENUM_CURRENT_SETTINGS, &dm) && dm.dmDisplayFrequency > 0) {
        info->refresh_hz = static_cast<uint32_t>(dm.dmDisplayFrequency);
    } else {
        info->refresh_hz = 60;
    }
}

void probe_input_devices(war_acl_native_info_t* info) {
    UINT count = 0;
    if (GetRawInputDeviceList(nullptr, &count, sizeof(RAWINPUTDEVICELIST)) != 0 || count == 0) {
        return;
    }
    if (count > 256) count = 256;
    std::vector<RAWINPUTDEVICELIST> list(count);
    UINT fetched = GetRawInputDeviceList(list.data(), &count, sizeof(RAWINPUTDEVICELIST));
    if (fetched == static_cast<UINT>(-1)) {
        return;
    }
    for (UINT i = 0; i < fetched; ++i) {
        switch (list[i].dwType) {
            case RIM_TYPEKEYBOARD: info->keyboard_count++; break;
            case RIM_TYPEMOUSE: info->mouse_count++; break;
            case RIM_TYPEHID: info->hid_count++; break;
            default: break;
        }
    }
}

void probe_locale_and_tz(war_acl_native_info_t* info) {
    wchar_t loc[LOCALE_NAME_MAX_LENGTH]{};
    if (GetUserDefaultLocaleName(loc, LOCALE_NAME_MAX_LENGTH) > 0) {
        wide_to_utf8_buf(loc, info->locale, sizeof(info->locale));
    } else {
        copy_cstr(info->locale, sizeof(info->locale), "en-US");
    }

    TIME_ZONE_INFORMATION tzi{};
    DWORD tz_state = GetTimeZoneInformation(&tzi);
    if (tz_state != TIME_ZONE_ID_INVALID) {
        const wchar_t* name = (tz_state == TIME_ZONE_ID_DAYLIGHT && tzi.DaylightName[0])
            ? tzi.DaylightName
            : tzi.StandardName;
        wide_to_utf8_buf(name, info->timezone_name, sizeof(info->timezone_name));
        LONG bias = tzi.Bias;
        if (tz_state == TIME_ZONE_ID_DAYLIGHT) bias += tzi.DaylightBias;
        else if (tz_state == TIME_ZONE_ID_STANDARD) bias += tzi.StandardBias;
        /* Win32 Bias is UTC - Local in minutes; negate to express UTC+offset minutes. */
        info->timezone_utc_offset_minutes = -static_cast<int32_t>(bias);
    }
}

std::string trim_ascii(const std::string& s) {
    size_t a = 0;
    while (a < s.size() && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    size_t b = s.size();
    while (b > a && std::isspace(static_cast<unsigned char>(s[b - 1]))) --b;
    return s.substr(a, b - a);
}

void read_build_prop(const wchar_t* path, war_acl_native_info_t* info) {
    if (!path || !path[0]) return;
    HANDLE hf = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hf == INVALID_HANDLE_VALUE) return;

    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart <= 0 || sz.QuadPart > 256 * 1024) {
        CloseHandle(hf);
        return;
    }

    std::string content(static_cast<size_t>(sz.QuadPart), '\0');
    DWORD read = 0;
    BOOL ok = ReadFile(hf, content.data(), static_cast<DWORD>(content.size()), &read, nullptr);
    CloseHandle(hf);
    if (!ok || read == 0) return;
    content.resize(read);

    info->build_prop_found = 1;
    size_t pos = 0;
    while (pos < content.size()) {
        size_t nl = content.find('\n', pos);
        std::string line = (nl == std::string::npos) ? content.substr(pos) : content.substr(pos, nl - pos);
        pos = (nl == std::string::npos) ? content.size() : nl + 1;
        line = trim_ascii(line);
        if (line.empty() || line[0] == '#') continue;
        size_t eq = line.find('=');
        if (eq == std::string::npos || eq == 0) continue;

        std::string key = trim_ascii(line.substr(0, eq));
        std::string val = trim_ascii(line.substr(eq + 1));

        if (key == "ro.build.version.sdk") {
            info->android_api_level = static_cast<uint32_t>(std::strtoul(val.c_str(), nullptr, 10));
        } else if (key == "ro.build.version.release") {
            copy_cstr(info->android_release, sizeof(info->android_release), val.c_str());
        } else if (key == "ro.product.cpu.abilist") {
            copy_cstr(info->android_abi_list, sizeof(info->android_abi_list), val.c_str());
        } else if (key == "ro.build.type") {
            copy_cstr(info->android_build_type, sizeof(info->android_build_type), val.c_str());
        } else if (key == "ro.build.tags") {
            copy_cstr(info->android_build_tags, sizeof(info->android_build_tags), val.c_str());
        } else if (key == "ro.build.id") {
            copy_cstr(info->android_build_id, sizeof(info->android_build_id), val.c_str());
        } else if (key == "ro.system.build.fingerprint") {
            copy_cstr(info->android_fingerprint, sizeof(info->android_fingerprint), val.c_str());
        }
    }
}

} // namespace

extern "C" WAR_ACL_API int32_t war_acl_probe_system(
    const wchar_t* build_prop_path,
    const wchar_t* disk_probe_path,
    war_acl_native_info_t* out_info) {
    if (!out_info) {
        return ERROR_INVALID_PARAMETER;
    }
    std::memset(out_info, 0, sizeof(*out_info));

    probe_cpu(out_info);
    probe_display(out_info);
    probe_input_devices(out_info);
    probe_locale_and_tz(out_info);

    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) {
        out_info->total_ram_bytes = static_cast<uint64_t>(ms.ullTotalPhys);
        out_info->available_ram_bytes = static_cast<uint64_t>(ms.ullAvailPhys);
    }

    if (disk_probe_path && disk_probe_path[0]) {
        ULARGE_INTEGER avail{};
        if (GetDiskFreeSpaceExW(disk_probe_path, &avail, nullptr, nullptr)) {
            out_info->free_disk_bytes = static_cast<uint64_t>(avail.QuadPart);
        }
    }

    read_build_prop(build_prop_path, out_info);
    return 0;
}

extern "C" WAR_ACL_API int32_t war_acl_resolve_graphics_policy(
    uint32_t supports_gles3_offload,
    uint32_t is_software_gl,
    uint32_t vulkan_available,
    uint64_t total_ram_bytes,
    const char* requested_mode,
    char* out_mode,
    uint32_t out_mode_cap,
    uint32_t* out_recommended_fps,
    char* out_reason,
    uint32_t out_reason_cap) {
    if (!out_mode || out_mode_cap < 8 || !out_recommended_fps || !out_reason || out_reason_cap < 16) {
        return ERROR_INVALID_PARAMETER;
    }

    std::string req = requested_mode ? requested_mode : "auto";
    std::transform(req.begin(), req.end(), req.begin(),
                   [](unsigned char c) { return static_cast<char>(std::tolower(c)); });

    bool low_ram = (total_ram_bytes > 0 && total_ram_bytes <= 2048ULL * 1024ULL * 1024ULL);

    if (req == "cpu") {
        copy_cstr(out_mode, out_mode_cap, "cpu");
        *out_recommended_fps = low_ram ? 30u : 60u;
        copy_cstr(out_reason, out_reason_cap, "CPU rendering explicitly selected by configuration.");
        return 0;
    }

    if (supports_gles3_offload && !is_software_gl) {
        copy_cstr(out_mode, out_mode_cap, req == "gpu" ? "gpu" : "auto");
        *out_recommended_fps = low_ram ? 30u : 60u;
        copy_cstr(
            out_reason,
            out_reason_cap,
            vulkan_available
                ? "Host GPU supports OpenGL 4.3+ / GLES 3 offload (Vulkan ICD also detected; Tinydroid renders via GLES)."
                : "Host GPU supports OpenGL 4.3+ / GLES 3 offload.");
        return 0;
    }

    /* Fall back honestly to CPU rendering when OpenGL 4.3 / WGL_ARB_create_context is absent. */
    copy_cstr(out_mode, out_mode_cap, "cpu");
    *out_recommended_fps = 30u;
    copy_cstr(
        out_reason,
        out_reason_cap,
        "Host OpenGL lacks GLES 3 offload requirements (OpenGL 4.3+ / WGL_ARB_create_context); using CPU software rendering fallback at 30 FPS.");
    return 0;
}
