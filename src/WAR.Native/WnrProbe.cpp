#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "WnrProbe.h"

#include <winsock2.h>
#include <windows.h>
#include <iphlpapi.h>
#include <mmsystem.h>
#include <bcrypt.h>

#if defined(__GNUC__) || defined(__clang__)
#  if defined(__x86_64__) || defined(__i386__)
#    include <cpuid.h>
#  endif
#elif defined(_MSC_VER) && (defined(_M_X64) || defined(_M_IX86))
#  include <intrin.h>
#endif

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace {

std::atomic<bool> g_wnr_cancel{false};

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

void wide_to_utf8(const wchar_t* src, char* dst, size_t cap) {
    if (!dst || cap == 0) return;
    dst[0] = '\0';
    if (!src || !src[0]) return;
    int n = WideCharToMultiByte(CP_UTF8, 0, src, -1, dst, static_cast<int>(cap), nullptr, nullptr);
    if (n <= 0) dst[cap - 1] = '\0';
}

std::string trim_copy(const char* s, size_t len) {
    size_t a = 0;
    while (a < len && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    size_t b = len;
    while (b > a && (std::isspace(static_cast<unsigned char>(s[b - 1])) || s[b - 1] == '\0')) --b;
    return std::string(s + a, b - a);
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

void probe_cpu_full(war_wnr_hardware_info_t* info) {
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
    uint32_t max_basic = l0[0];
    char vendor[13];
    std::memcpy(vendor + 0, &l0[1], 4);
    std::memcpy(vendor + 4, &l0[3], 4);
    std::memcpy(vendor + 8, &l0[2], 4);
    vendor[12] = '\0';
    copy_cstr(info->cpu_vendor, sizeof(info->cpu_vendor), vendor);

    bool has_cx16 = false;
    bool has_lahf = false;
    if (max_basic >= 1) {
        uint32_t l1[4] = {0};
        query_cpuid(1, 0, l1);
        has_cx16 = (l1[2] & (1u << 13)) != 0;
        info->has_sse42 = (l1[2] & (1u << 20)) ? 1u : 0u;
        info->has_popcnt = (l1[2] & (1u << 23)) ? 1u : 0u;
        info->has_avx = (l1[2] & (1u << 28)) ? 1u : 0u;
    }
    if (max_basic >= 7) {
        uint32_t l7[4] = {0};
        query_cpuid(7, 0, l7);
        info->has_avx2 = (l7[1] & (1u << 5)) ? 1u : 0u;
    }

    uint32_t ext0[4] = {0};
    query_cpuid(0x80000000u, 0, ext0);
    uint32_t max_ext = ext0[0];
    if (max_ext >= 0x80000001u) {
        uint32_t e1[4] = {0};
        query_cpuid(0x80000001u, 0, e1);
        has_lahf = (e1[2] & 1u) != 0;
    }
    if (max_ext >= 0x80000004u) {
        char brand[49]{};
        uint32_t b[4]{};
        query_cpuid(0x80000002u, 0, b);
        std::memcpy(brand + 0, b, 16);
        query_cpuid(0x80000003u, 0, b);
        std::memcpy(brand + 16, b, 16);
        query_cpuid(0x80000004u, 0, b);
        std::memcpy(brand + 32, b, 16);
        std::string trimmed = trim_copy(brand, 48);
        copy_cstr(info->cpu_brand, sizeof(info->cpu_brand), trimmed.c_str());
    }
    info->supports_x86_64_v2 = (info->has_sse42 && info->has_popcnt && has_cx16 && has_lahf) ? 1u : 0u;
#else
    copy_cstr(info->cpu_vendor, sizeof(info->cpu_vendor), info->cpu_arch);
    copy_cstr(info->cpu_brand, sizeof(info->cpu_brand), info->cpu_arch);
#endif
}

/* Windows FIRMWARE_TYPE ABI values: 0=Unknown, 1=BIOS, 2=UEFI */
typedef BOOL (WINAPI *GetFirmwareTypeFn)(int*);

void probe_firmware(war_wnr_hardware_info_t* info) {
    info->secure_boot_state = -1;
    int ft = 0;
    BOOL got_fw = FALSE;
    if (HMODULE k32 = GetModuleHandleW(L"kernel32.dll")) {
        if (FARPROC p = GetProcAddress(k32, "GetFirmwareType")) {
            GetFirmwareTypeFn fn = nullptr;
            std::memcpy(&fn, &p, sizeof(fn));
            got_fw = fn(&ft);
        }
    }
    if (got_fw) {
        switch (ft) {
            case 2: copy_cstr(info->firmware_mode, sizeof(info->firmware_mode), "UEFI"); break;
            case 1: copy_cstr(info->firmware_mode, sizeof(info->firmware_mode), "BIOS"); break;
            default: copy_cstr(info->firmware_mode, sizeof(info->firmware_mode), "Unknown"); break;
        }
    } else {
        copy_cstr(info->firmware_mode, sizeof(info->firmware_mode), "Unknown");
    }

    if (ft == 2) {
        HKEY key = nullptr;
        if (RegOpenKeyExW(
                HKEY_LOCAL_MACHINE,
                L"SYSTEM\\CurrentControlSet\\Control\\SecureBoot\\State",
                0,
                KEY_READ,
                &key) == ERROR_SUCCESS) {
            DWORD val = 0;
            DWORD sz = sizeof(val);
            DWORD type = 0;
            if (RegQueryValueExW(key, L"UEFISecureBootEnabled", nullptr, &type, reinterpret_cast<LPBYTE>(&val), &sz) == ERROR_SUCCESS &&
                type == REG_DWORD) {
                info->secure_boot_state = (val != 0) ? 1 : 0;
            }
            RegCloseKey(key);
        }
    }
}

void probe_gpus(war_wnr_hardware_info_t* info) {
    DISPLAY_DEVICEW dd{};
    dd.cb = sizeof(dd);
    for (DWORD i = 0; EnumDisplayDevicesW(nullptr, i, &dd, 0) && info->gpu_count < 4; ++i) {
        if (dd.DeviceString[0] == L'\0') continue;
        char utf8[128]{};
        wide_to_utf8(dd.DeviceString, utf8, sizeof(utf8));
        bool dup = false;
        for (uint32_t j = 0; j < info->gpu_count; ++j) {
            if (std::strcmp(info->gpu_names[j], utf8) == 0) {
                dup = true;
                break;
            }
        }
        if (!dup) {
            copy_cstr(info->gpu_names[info->gpu_count], sizeof(info->gpu_names[0]), utf8);
            info->gpu_count++;
        }
    }
}

void probe_volumes(war_wnr_hardware_info_t* info) {
    wchar_t drives[512]{};
    DWORD n = GetLogicalDriveStringsW(511, drives);
    if (n == 0 || n >= 511) return;

    for (const wchar_t* p = drives; *p && info->volume_count < 16; p += std::wcslen(p) + 1) {
        UINT dtype = GetDriveTypeW(p);
        if (dtype != DRIVE_FIXED && dtype != DRIVE_REMOVABLE) continue;

        war_wnr_volume_t& v = info->volumes[info->volume_count];
        wide_to_utf8(p, v.root, sizeof(v.root));
        v.drive_type = static_cast<uint32_t>(dtype);

        ULARGE_INTEGER avail{}, total{};
        if (GetDiskFreeSpaceExW(p, &avail, &total, nullptr)) {
            v.total_bytes = static_cast<uint64_t>(total.QuadPart);
            v.free_bytes = static_cast<uint64_t>(avail.QuadPart);
        }

        wchar_t label[64]{};
        wchar_t fs[32]{};
        if (GetVolumeInformationW(p, label, 64, nullptr, nullptr, nullptr, fs, 32)) {
            wide_to_utf8(label, v.label, sizeof(v.label));
            wide_to_utf8(fs, v.filesystem, sizeof(v.filesystem));
        }

        info->volume_count++;
    }
}

void probe_network(war_wnr_hardware_info_t* info) {
    ULONG buf_len = 16384;
    std::vector<uint8_t> buf(buf_len);
    ULONG rc = GetAdaptersAddresses(
        AF_UNSPEC,
        GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER,
        nullptr,
        reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data()),
        &buf_len);
    if (rc == ERROR_BUFFER_OVERFLOW) {
        buf.resize(buf_len);
        rc = GetAdaptersAddresses(
            AF_UNSPEC,
            GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER,
            nullptr,
            reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data()),
            &buf_len);
    }
    if (rc != NO_ERROR) return;

    for (auto* a = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data());
         a != nullptr && info->network_adapter_count < 8;
         a = a->Next) {
        if (a->IfType == IF_TYPE_SOFTWARE_LOOPBACK) continue;
        const char* kind = (a->IfType == IF_TYPE_IEEE80211) ? "Wi-Fi" :
                           (a->IfType == IF_TYPE_ETHERNET_CSMACD) ? "Ethernet" : "Other";
        const char* state = (a->OperStatus == IfOperStatusUp) ? "up" : "down";
        char desc[96]{};
        wide_to_utf8(a->Description, desc, sizeof(desc));
        char line[128]{};
        std::snprintf(line, sizeof(line), "%s (%s, %s)", desc, kind, state);
        copy_cstr(info->network_adapters[info->network_adapter_count], sizeof(info->network_adapters[0]), line);
        info->network_adapter_count++;
    }
}

void probe_audio(war_wnr_hardware_info_t* info) {
    UINT devs = waveOutGetNumDevs();
    for (UINT i = 0; i < devs && info->audio_device_count < 8; ++i) {
        WAVEOUTCAPSW caps{};
        if (waveOutGetDevCapsW(i, &caps, sizeof(caps)) == MMSYSERR_NOERROR) {
            wide_to_utf8(caps.szPname, info->audio_devices[info->audio_device_count], sizeof(info->audio_devices[0]));
            info->audio_device_count++;
        }
    }
}

bool equals_hex_ci(const char* a, const char* b) {
    if (!a || !b) return false;
    while (*a && *b) {
        if (std::tolower(static_cast<unsigned char>(*a)) != std::tolower(static_cast<unsigned char>(*b)))
            return false;
        ++a;
        ++b;
    }
    return *a == '\0' && *b == '\0';
}

} // namespace

extern "C" WAR_WNR_API void war_wnr_request_cancel(void) {
    g_wnr_cancel.store(true);
}

extern "C" WAR_WNR_API void war_wnr_reset_cancel(void) {
    g_wnr_cancel.store(false);
}

extern "C" WAR_WNR_API int32_t war_wnr_probe_hardware(war_wnr_hardware_info_t* out_info) {
    if (!out_info) return ERROR_INVALID_PARAMETER;
    std::memset(out_info, 0, sizeof(*out_info));

    probe_cpu_full(out_info);
    probe_firmware(out_info);
    probe_gpus(out_info);
    probe_volumes(out_info);
    probe_network(out_info);
    probe_audio(out_info);

    MEMORYSTATUSEX ms{};
    ms.dwLength = sizeof(ms);
    if (GlobalMemoryStatusEx(&ms)) {
        out_info->total_ram_bytes = static_cast<uint64_t>(ms.ullTotalPhys);
        out_info->available_ram_bytes = static_cast<uint64_t>(ms.ullAvailPhys);
    }

    return 0;
}

extern "C" WAR_WNR_API int32_t war_wnr_verify_iso(
    const wchar_t* iso_path,
    const char* expected_sha256_hex,
    war_wnr_progress_cb progress_cb,
    void* user_data,
    war_wnr_iso_info_t* out_info) {
    if (!out_info) return ERROR_INVALID_PARAMETER;
    std::memset(out_info, 0, sizeof(*out_info));
    out_info->sha256_matched = 2; /* no expected hash supplied */

    if (!iso_path || !iso_path[0]) {
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "No ISO image path provided.");
        return ERROR_INVALID_PARAMETER;
    }

    HANDLE hf = CreateFileW(
        iso_path,
        GENERIC_READ,
        FILE_SHARE_READ,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
        nullptr);
    if (hf == INVALID_HANDLE_VALUE) {
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "ISO image file could not be opened.");
        return static_cast<int32_t>(GetLastError());
    }

    LARGE_INTEGER sz{};
    if (!GetFileSizeEx(hf, &sz) || sz.QuadPart <= 0) {
        CloseHandle(hf);
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "ISO image is empty or unreadable.");
        return ERROR_INVALID_DATA;
    }
    out_info->file_size_bytes = static_cast<uint64_t>(sz.QuadPart);

    /* Check ISO 9660 Primary Volume Descriptor at sector 16 (offset 0x8000) */
    if (out_info->file_size_bytes >= 0x8800u) {
        LARGE_INTEGER off{};
        off.QuadPart = 0x8000;
        if (SetFilePointerEx(hf, off, nullptr, FILE_BEGIN)) {
            uint8_t sector[2048]{};
            DWORD got = 0;
            if (ReadFile(hf, sector, sizeof(sector), &got, nullptr) && got == sizeof(sector)) {
                if (sector[0] == 0x01 && std::memcmp(sector + 1, "CD001", 5) == 0) {
                    out_info->is_iso9660 = 1;
                    std::string vol = trim_copy(reinterpret_cast<const char*>(sector + 40), 32);
                    copy_cstr(out_info->volume_id, sizeof(out_info->volume_id), vol.c_str());
                }
            }
        }
    }

    /* Check El Torito Boot Record Volume Descriptor at sector 17 (offset 0x8800) */
    if (out_info->file_size_bytes >= 0x9000u) {
        LARGE_INTEGER off{};
        off.QuadPart = 0x8800;
        if (SetFilePointerEx(hf, off, nullptr, FILE_BEGIN)) {
            uint8_t sector[2048]{};
            DWORD got = 0;
            if (ReadFile(hf, sector, sizeof(sector), &got, nullptr) && got == sizeof(sector)) {
                if (sector[0] == 0x00 &&
                    std::memcmp(sector + 1, "CD001", 5) == 0 &&
                    std::memcmp(sector + 7, "EL TORITO SPECIFICATION", 23) == 0) {
                    out_info->is_el_torito_bootable = 1;
                }
            }
        }
    }

    /* Stream SHA-256 via Windows BCrypt (1 MiB buffer, cancellable). */
    LARGE_INTEGER zero{};
    SetFilePointerEx(hf, zero, nullptr, FILE_BEGIN);

    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) {
        CloseHandle(hf);
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "Failed to initialize SHA-256 provider.");
        return ERROR_GEN_FAILURE;
    }

    DWORD obj_len = 0, cb_data = 0;
    BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&obj_len), sizeof(obj_len), &cb_data, 0);
    std::vector<uint8_t> hash_obj(obj_len);
    if (BCryptCreateHash(alg, &hash, hash_obj.data(), obj_len, nullptr, 0, 0) != 0) {
        BCryptCloseAlgorithmProvider(alg, 0);
        CloseHandle(hf);
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "Failed to create SHA-256 hash handle.");
        return ERROR_GEN_FAILURE;
    }

    std::vector<uint8_t> buf(1024 * 1024);
    uint64_t total_read = 0;
    DWORD read = 0;
    bool cancelled = false;
    while (ReadFile(hf, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr) && read > 0) {
        if (g_wnr_cancel.load()) {
            cancelled = true;
            break;
        }
        BCryptHashData(hash, buf.data(), read, 0);
        total_read += read;
        if (progress_cb) {
            progress_cb(total_read, out_info->file_size_bytes, user_data);
        }
    }

    CloseHandle(hf);

    if (cancelled) {
        BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(alg, 0);
        copy_cstr(out_info->error_message, sizeof(out_info->error_message), "ISO verification cancelled.");
        return ERROR_CANCELLED;
    }

    uint8_t digest[32]{};
    BCryptFinishHash(hash, digest, sizeof(digest), 0);
    BCryptDestroyHash(hash);
    BCryptCloseAlgorithmProvider(alg, 0);

    static const char* kHex = "0123456789abcdef";
    for (int i = 0; i < 32; ++i) {
        out_info->sha256_hex[i * 2] = kHex[(digest[i] >> 4) & 0xF];
        out_info->sha256_hex[i * 2 + 1] = kHex[digest[i] & 0xF];
    }
    out_info->sha256_hex[64] = '\0';

    if (expected_sha256_hex && expected_sha256_hex[0]) {
        if (equals_hex_ci(out_info->sha256_hex, expected_sha256_hex)) {
            out_info->sha256_matched = 1;
        } else {
            out_info->sha256_matched = 0;
            copy_cstr(out_info->error_message, sizeof(out_info->error_message), "SHA-256 checksum mismatch!");
            return ERROR_CRC;
        }
    }

    return 0;
}
