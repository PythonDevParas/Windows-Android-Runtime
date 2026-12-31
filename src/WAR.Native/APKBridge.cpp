#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "APKBridge.h"

#include <windows.h>
#include <bcrypt.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

namespace {

std::atomic<bool> g_preflight_cancel{false};

constexpr uint32_t kZipEocdSig = 0x06054b50u;
constexpr uint32_t kZipCdSig   = 0x02014b50u;
constexpr uint32_t kZipLocalSig = 0x04034b50u;
constexpr uint64_t kMaxApkFileSize = 4ULL * 1024ULL * 1024ULL * 1024ULL; /* 4 GiB */
constexpr uint64_t kMaxTotalUncompressed = 16ULL * 1024ULL * 1024ULL * 1024ULL; /* 16 GiB */
constexpr uint32_t kMaxEntries = 200000u;

void set_error(war_apk_preflight_t* out, const wchar_t* msg) {
    if (!out) return;
    size_t len = wcslen(msg);
    if (len >= 255) len = 255;
    wmemcpy(out->error_message, msg, len);
    out->error_message[len] = L'\0';
}

uint16_t read_u16_le(const uint8_t* p) {
    return static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8);
}

uint32_t read_u32_le(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

bool is_unsafe_zip_entry(const std::string& name) {
    if (name.empty()) return true;
    if (name.front() == '/' || name.front() == '\\') return true;
    if (name.find('\0') != std::string::npos) return true;
    if (name.size() >= 2 && name[1] == ':') return true;

    size_t i = 0;
    while (i < name.size()) {
        size_t sep = name.find_first_of("/\\", i);
        size_t len = (sep == std::string::npos) ? (name.size() - i) : (sep - i);
        if (len == 2 && name[i] == '.' && name[i + 1] == '.') {
            return true;
        }
        if (sep == std::string::npos) break;
        i = sep + 1;
    }
    return false;
}

bool compute_sha256_file(
    HANDLE hFile,
    uint64_t total_size,
    war_preflight_progress_cb progress_cb,
    void* user_data,
    bool& out_cancelled,
    char out_hex[65]) {
    out_cancelled = false;
    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) {
        return false;
    }

    DWORD obj_len = 0, cb_data = 0;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&obj_len), sizeof(obj_len), &cb_data, 0) != 0) {
        BCryptCloseAlgorithmProvider(alg, 0);
        return false;
    }

    std::vector<uint8_t> hash_obj(obj_len);
    bool ok = false;
    if (BCryptCreateHash(alg, &hash, hash_obj.data(), obj_len, nullptr, 0, 0) == 0) {
        LARGE_INTEGER zero{};
        SetFilePointerEx(hFile, zero, nullptr, FILE_BEGIN);

        /* 1 MiB sequential read buffer keeps HDD hashing fast and responsive to cancel. */
        std::vector<uint8_t> buf(1024 * 1024);
        DWORD read = 0;
        uint64_t done = 0;
        uint64_t last_pct = 999;
        ok = true;
        while (ReadFile(hFile, buf.data(), static_cast<DWORD>(buf.size()), &read, nullptr)) {
            if (g_preflight_cancel.load()) {
                out_cancelled = true;
                ok = false;
                break;
            }
            if (read == 0) break;
            if (BCryptHashData(hash, buf.data(), read, 0) != 0) {
                ok = false;
                break;
            }
            done += read;
            if (progress_cb && total_size > 0) {
                uint64_t pct = (done * 100ULL) / total_size;
                if (pct != last_pct) {
                    last_pct = pct;
                    progress_cb(done, total_size, user_data);
                }
            }
        }
        if (ok) {
            uint8_t digest[32]{};
            if (BCryptFinishHash(hash, digest, sizeof(digest), 0) == 0) {
                static const char kHex[] = "0123456789abcdef";
                for (size_t i = 0; i < 32; ++i) {
                    out_hex[i * 2] = kHex[(digest[i] >> 4) & 0xF];
                    out_hex[i * 2 + 1] = kHex[digest[i] & 0xF];
                }
                out_hex[64] = '\0';
            } else {
                ok = false;
            }
        }
        BCryptDestroyHash(hash);
    }

    BCryptCloseAlgorithmProvider(alg, 0);
    return ok;
}

} /* namespace */

extern "C" WAR_CPP_API void war_apk_preflight_request_cancel(void) {
    g_preflight_cancel.store(true);
}

extern "C" WAR_CPP_API void war_apk_preflight_reset_cancel(void) {
    g_preflight_cancel.store(false);
}

extern "C" WAR_CPP_API int32_t war_apk_preflight_check(
    const wchar_t* apk_path,
    war_apk_preflight_t* out_result) {
    return war_apk_preflight_check_ex(apk_path, 1, nullptr, nullptr, out_result);
}

extern "C" WAR_CPP_API int32_t war_apk_preflight_check_ex(
    const wchar_t* apk_path,
    int32_t compute_hash,
    war_preflight_progress_cb progress_cb,
    void* user_data,
    war_apk_preflight_t* out_result) {
    if (!out_result) {
        return ERROR_INVALID_PARAMETER;
    }
    std::memset(out_result, 0, sizeof(*out_result));

    if (!apk_path || !apk_path[0]) {
        set_error(out_result, L"APK path is empty.");
        return ERROR_INVALID_PARAMETER;
    }

    HANDLE hFile = CreateFileW(
        apk_path,
        GENERIC_READ,
        FILE_SHARE_READ,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        set_error(out_result, L"Unable to open APK file for reading.");
        return static_cast<int32_t>(GetLastError());
    }

    LARGE_INTEGER file_size{};
    if (!GetFileSizeEx(hFile, &file_size) || file_size.QuadPart <= 0) {
        CloseHandle(hFile);
        set_error(out_result, L"APK file is empty or unreadable.");
        return ERROR_BAD_FORMAT;
    }
    uint64_t total_size = static_cast<uint64_t>(file_size.QuadPart);
    out_result->file_size_bytes = total_size;

    if (total_size < 22 || total_size > kMaxApkFileSize) {
        CloseHandle(hFile);
        set_error(out_result, L"File size is outside valid APK bounds.");
        return ERROR_BAD_FORMAT;
    }

    /* Check leading local file header magic (PK\x03\x04) or empty archive (PK\x05\x06). */
    uint8_t magic[4]{};
    DWORD read = 0;
    if (!ReadFile(hFile, magic, 4, &read, nullptr) || read != 4) {
        CloseHandle(hFile);
        set_error(out_result, L"Could not read APK header.");
        return ERROR_READ_FAULT;
    }
    uint32_t lead_sig = read_u32_le(magic);
    if (lead_sig != kZipLocalSig) {
        CloseHandle(hFile);
        set_error(out_result, L"File is not a valid APK/ZIP archive (missing PK signature).");
        return ERROR_BAD_FORMAT;
    }

    /* Search backward for End of Central Directory (max comment 65535 + 22 bytes). */
    uint64_t tail_len = std::min<uint64_t>(total_size, 65557ULL);
    LARGE_INTEGER tail_pos{};
    tail_pos.QuadPart = static_cast<LONGLONG>(total_size - tail_len);
    if (!SetFilePointerEx(hFile, tail_pos, nullptr, FILE_BEGIN)) {
        CloseHandle(hFile);
        set_error(out_result, L"Failed to seek APK archive footer.");
        return ERROR_SEEK;
    }
    std::vector<uint8_t> tail(static_cast<size_t>(tail_len));
    if (!ReadFile(hFile, tail.data(), static_cast<DWORD>(tail_len), &read, nullptr) || read != tail_len) {
        CloseHandle(hFile);
        set_error(out_result, L"Failed to read APK archive footer.");
        return ERROR_READ_FAULT;
    }

    int64_t eocd_idx = -1;
    for (int64_t i = static_cast<int64_t>(tail_len) - 22; i >= 0; --i) {
        if (read_u32_le(tail.data() + i) == kZipEocdSig) {
            uint16_t comment_len = read_u16_le(tail.data() + i + 20);
            if (static_cast<uint64_t>(i) + 22 + comment_len == tail_len) {
                eocd_idx = i;
                break;
            }
        }
    }
    if (eocd_idx < 0) {
        CloseHandle(hFile);
        set_error(out_result, L"Corrupt or truncated APK (missing ZIP central directory footer).");
        return ERROR_BAD_FORMAT;
    }

    const uint8_t* eocd = tail.data() + eocd_idx;
    uint16_t cd_entries = read_u16_le(eocd + 10);
    uint32_t cd_size = read_u32_le(eocd + 12);
    uint32_t cd_offset = read_u32_le(eocd + 16);

    if (cd_entries == 0 || cd_entries > kMaxEntries) {
        CloseHandle(hFile);
        set_error(out_result, L"APK archive has an invalid entry count.");
        return ERROR_BAD_FORMAT;
    }
    if (static_cast<uint64_t>(cd_offset) + cd_size > total_size || cd_size > 64u * 1024u * 1024u) {
        CloseHandle(hFile);
        set_error(out_result, L"APK central directory bounds are corrupted.");
        return ERROR_BAD_FORMAT;
    }

    LARGE_INTEGER cd_pos{};
    cd_pos.QuadPart = static_cast<LONGLONG>(cd_offset);
    if (!SetFilePointerEx(hFile, cd_pos, nullptr, FILE_BEGIN)) {
        CloseHandle(hFile);
        set_error(out_result, L"Failed to seek APK central directory.");
        return ERROR_SEEK;
    }
    std::vector<uint8_t> cd(cd_size);
    if (!ReadFile(hFile, cd.data(), cd_size, &read, nullptr) || read != cd_size) {
        CloseHandle(hFile);
        set_error(out_result, L"Failed to read APK central directory.");
        return ERROR_READ_FAULT;
    }

    size_t pos = 0;
    uint32_t parsed = 0;
    uint64_t total_uncomp = 0;
    while (pos + 46 <= cd.size() && parsed < cd_entries) {
        if (read_u32_le(cd.data() + pos) != kZipCdSig) {
            CloseHandle(hFile);
            set_error(out_result, L"Corrupt entry inside APK central directory.");
            return ERROR_BAD_FORMAT;
        }
        uint32_t uncomp_size = read_u32_le(cd.data() + pos + 24);
        uint16_t name_len = read_u16_le(cd.data() + pos + 28);
        uint16_t extra_len = read_u16_le(cd.data() + pos + 30);
        uint16_t comment_len = read_u16_le(cd.data() + pos + 32);

        size_t next = pos + 46 + name_len + extra_len + comment_len;
        if (next > cd.size()) {
            CloseHandle(hFile);
            set_error(out_result, L"Truncated entry metadata in APK central directory.");
            return ERROR_BAD_FORMAT;
        }

        std::string name(reinterpret_cast<const char*>(cd.data() + pos + 46), name_len);
        if (is_unsafe_zip_entry(name)) {
            out_result->has_unsafe_entry_name = 1;
        }
        if (name == "AndroidManifest.xml") {
            out_result->has_android_manifest = 1;
        } else if (name == "classes.dex" || (name.rfind("classes", 0) == 0 && name.size() > 11 && name.compare(name.size() - 4, 4, ".dex") == 0)) {
            out_result->has_classes_dex = 1;
        } else if (name == "resources.arsc") {
            out_result->has_resources_arsc = 1;
        } else if (name.rfind("lib/", 0) == 0 && name.size() > 7 && name.compare(name.size() - 3, 3, ".so") == 0) {
            out_result->has_native_libs = 1;
        }

        total_uncomp += uncomp_size;
        if (total_uncomp > kMaxTotalUncompressed) {
            out_result->has_zip_bomb_suspect = 1;
        }

        pos = next;
        ++parsed;
    }

    out_result->entry_count = parsed;
    out_result->total_uncompressed_bytes = total_uncomp;

    if (out_result->has_unsafe_entry_name) {
        CloseHandle(hFile);
        set_error(out_result, L"APK rejected: contains unsafe path-traversal entry names.");
        return ERROR_INVALID_NAME;
    }
    if (out_result->has_zip_bomb_suspect) {
        CloseHandle(hFile);
        set_error(out_result, L"APK rejected: uncompressed size exceeds safety limits.");
        return ERROR_FILE_TOO_LARGE;
    }
    if (!out_result->has_android_manifest) {
        CloseHandle(hFile);
        set_error(out_result, L"Invalid APK: AndroidManifest.xml is missing.");
        return ERROR_BAD_FORMAT;
    }

    if (compute_hash) {
        bool cancelled = false;
        if (!compute_sha256_file(hFile, total_size, progress_cb, user_data, cancelled, out_result->sha256_hex)) {
            CloseHandle(hFile);
            if (cancelled) {
                set_error(out_result, L"APK verification cancelled.");
                return ERROR_CANCELLED;
            }
            set_error(out_result, L"Failed to compute APK integrity hash.");
            return ERROR_GEN_FAILURE;
        }
    }

    CloseHandle(hFile);
    return 0;
}
