#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "ApkSignatureVerifier.h"

#include <windows.h>
#include <bcrypt.h>
#include <wincrypt.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

#ifndef ERROR_INVALID_SIGNATURE
#  define ERROR_INVALID_SIGNATURE 0x80096010
#endif

namespace {

constexpr uint32_t kZipEocdSig = 0x06054b50u;
constexpr uint32_t kSigBlockV2 = 0x7109871au;
constexpr uint32_t kSigBlockV3 = 0xf05368c0u;
constexpr char kSigMagic[16] = {
    'A','P','K',' ','S','i','g',' ','B','l','o','c','k',' ','4','2'
};

// Android APK Signature Scheme v2/v3 algorithm IDs
constexpr uint32_t kAlgRsaPssSha256   = 0x0101u;
constexpr uint32_t kAlgRsaPkcs1Sha256 = 0x0103u;
constexpr uint32_t kAlgEcdsaSha256    = 0x0201u;
constexpr uint32_t kAlgRsaPssSha512   = 0x0102u;
constexpr uint32_t kAlgRsaPkcs1Sha512 = 0x0104u;
constexpr uint32_t kAlgEcdsaSha512    = 0x0202u;

void set_werr(wchar_t* dst, uint32_t cap, const wchar_t* msg) {
    if (!dst || cap == 0) return;
    size_t len = wcslen(msg);
    if (len >= cap) len = cap - 1;
    wmemcpy(dst, msg, len);
    dst[len] = L'\0';
}

void copy_ascii(char* dst, uint32_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    size_t n = std::min<size_t>(src.size(), cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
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

uint64_t read_u64_le(const uint8_t* p) {
    return static_cast<uint64_t>(read_u32_le(p)) |
           (static_cast<uint64_t>(read_u32_le(p + 4)) << 32);
}

void write_u32_le(uint8_t* p, uint32_t v) {
    p[0] = static_cast<uint8_t>(v & 0xFFu);
    p[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    p[2] = static_cast<uint8_t>((v >> 16) & 0xFFu);
    p[3] = static_cast<uint8_t>((v >> 24) & 0xFFu);
}

std::string to_hex_upper(const uint8_t* data, size_t len) {
    static const char kHex[] = "0123456789ABCDEF";
    std::string out(len * 2, '\0');
    for (size_t i = 0; i < len; ++i) {
        out[i * 2] = kHex[(data[i] >> 4) & 0xF];
        out[i * 2 + 1] = kHex[data[i] & 0xF];
    }
    return out;
}

std::string normalize_hex(const char* raw) {
    if (!raw) return {};
    std::string out;
    for (const char* p = raw; *p; ++p) {
        char c = *p;
        if (c == ':' || c == ' ' || c == '-' || c == '\t') continue;
        if (c >= 'a' && c <= 'f') c = static_cast<char>(c - 'a' + 'A');
        out.push_back(c);
    }
    return out;
}

bool read_len_prefixed(const uint8_t* buf, size_t buf_len, size_t& pos, const uint8_t*& out_ptr, uint32_t& out_len) {
    if (pos + 4 > buf_len) return false;
    uint32_t len = read_u32_le(buf + pos);
    pos += 4;
    if (pos + len > buf_len) return false;
    out_ptr = buf + pos;
    out_len = len;
    pos += len;
    return true;
}

bool bcrypt_hash_bytes(const wchar_t* alg_id, const uint8_t* data, size_t len, std::vector<uint8_t>& out_digest) {
    BCRYPT_ALG_HANDLE alg = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, alg_id, nullptr, 0) != 0) return false;
    DWORD obj_len = 0, hash_len = 0, cb = 0;
    bool ok = false;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&obj_len), sizeof(obj_len), &cb, 0) == 0 &&
        BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hash_len), sizeof(hash_len), &cb, 0) == 0) {
        std::vector<uint8_t> hash_obj(obj_len);
        BCRYPT_HASH_HANDLE h = nullptr;
        if (BCryptCreateHash(alg, &h, hash_obj.data(), obj_len, nullptr, 0, 0) == 0) {
            out_digest.assign(hash_len, 0);
            ok = (len == 0 || BCryptHashData(h, const_cast<PUCHAR>(data), static_cast<ULONG>(len), 0) == 0) &&
                 BCryptFinishHash(h, out_digest.data(), hash_len, 0) == 0;
            BCryptDestroyHash(h);
        }
    }
    BCryptCloseAlgorithmProvider(alg, 0);
    return ok;
}

bool is_sha512_alg(uint32_t alg_id) {
    return alg_id == kAlgRsaPssSha512 || alg_id == kAlgRsaPkcs1Sha512 || alg_id == kAlgEcdsaSha512;
}

bool is_supported_alg(uint32_t alg_id) {
    return alg_id == kAlgRsaPkcs1Sha256 || alg_id == kAlgRsaPssSha256 || alg_id == kAlgEcdsaSha256 ||
           alg_id == kAlgRsaPkcs1Sha512 || alg_id == kAlgRsaPssSha512 || alg_id == kAlgEcdsaSha512;
}

/* Computes Android APK Signature Scheme v2/v3 1 MiB chunked Merkle root digest. */
bool compute_apk_section_digest(
    HANDLE hFile,
    uint64_t sig_block_start,
    uint64_t cd_offset,
    uint64_t eocd_offset,
    uint64_t total_size,
    bool use_sha512,
    std::vector<uint8_t>& out_digest) {
    const wchar_t* alg_id = use_sha512 ? BCRYPT_SHA512_ALGORITHM : BCRYPT_SHA256_ALGORITHM;
    BCRYPT_ALG_HANDLE alg = nullptr;
    if (BCryptOpenAlgorithmProvider(&alg, alg_id, nullptr, 0) != 0) return false;

    DWORD obj_len = 0, hash_len = 0, cb = 0;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH, reinterpret_cast<PUCHAR>(&obj_len), sizeof(obj_len), &cb, 0) != 0 ||
        BCryptGetProperty(alg, BCRYPT_HASH_LENGTH, reinterpret_cast<PUCHAR>(&hash_len), sizeof(hash_len), &cb, 0) != 0) {
        BCryptCloseAlgorithmProvider(alg, 0);
        return false;
    }

    constexpr uint64_t kChunkSize = 1024ULL * 1024ULL;
    std::vector<uint8_t> hash_obj(obj_len);
    std::vector<uint8_t> chunk_digests;
    std::vector<uint8_t> io_buf(static_cast<size_t>(kChunkSize));
    uint32_t chunk_count = 0;

    auto hash_chunk = [&](const uint8_t* ptr, uint32_t len) -> bool {
        BCRYPT_HASH_HANDLE h = nullptr;
        if (BCryptCreateHash(alg, &h, hash_obj.data(), obj_len, nullptr, 0, 0) != 0) return false;
        uint8_t prefix[5];
        prefix[0] = 0xA5;
        write_u32_le(prefix + 1, len);
        bool ok = BCryptHashData(h, prefix, 5, 0) == 0 &&
                  (len == 0 || BCryptHashData(h, const_cast<PUCHAR>(ptr), len, 0) == 0);
        size_t old_sz = chunk_digests.size();
        chunk_digests.resize(old_sz + hash_len);
        if (ok) {
            ok = BCryptFinishHash(h, chunk_digests.data() + old_sz, hash_len, 0) == 0;
        }
        BCryptDestroyHash(h);
        chunk_count++;
        return ok;
    };

    auto hash_file_range = [&](uint64_t start, uint64_t length) -> bool {
        LARGE_INTEGER pos{};
        pos.QuadPart = static_cast<LONGLONG>(start);
        if (!SetFilePointerEx(hFile, pos, nullptr, FILE_BEGIN)) return false;
        uint64_t remaining = length;
        while (remaining > 0) {
            DWORD to_read = static_cast<DWORD>(std::min<uint64_t>(remaining, kChunkSize));
            DWORD got = 0;
            while (got < to_read) {
                DWORD n = 0;
                if (!ReadFile(hFile, io_buf.data() + got, to_read - got, &n, nullptr) || n == 0) {
                    return false;
                }
                got += n;
            }
            if (!hash_chunk(io_buf.data(), to_read)) return false;
            remaining -= to_read;
        }
        return true;
    };

    bool ok = true;
    // Section 1: ZIP entries before APK Signing Block
    if (ok) ok = hash_file_range(0, sig_block_start);
    // Section 3: ZIP Central Directory
    if (ok) ok = hash_file_range(cd_offset, eocd_offset - cd_offset);
    // Section 4: EOCD with cd_offset field patched to sig_block_start
    if (ok) {
        uint64_t eocd_len = total_size - eocd_offset;
        if (eocd_len < 22 || eocd_len > 65557ULL) {
            ok = false;
        } else {
            std::vector<uint8_t> eocd(static_cast<size_t>(eocd_len));
            LARGE_INTEGER pos{};
            pos.QuadPart = static_cast<LONGLONG>(eocd_offset);
            DWORD read = 0;
            if (!SetFilePointerEx(hFile, pos, nullptr, FILE_BEGIN) ||
                !ReadFile(hFile, eocd.data(), static_cast<DWORD>(eocd_len), &read, nullptr) ||
                read != eocd_len) {
                ok = false;
            } else {
                write_u32_le(eocd.data() + 16, static_cast<uint32_t>(sig_block_start));
                ok = hash_chunk(eocd.data(), static_cast<uint32_t>(eocd_len));
            }
        }
    }

    // Final top-level digest: 0x5A || LE32(chunk_count) || chunk_digests
    if (ok) {
        BCRYPT_HASH_HANDLE h = nullptr;
        if (BCryptCreateHash(alg, &h, hash_obj.data(), obj_len, nullptr, 0, 0) != 0) {
            ok = false;
        } else {
            uint8_t top[5];
            top[0] = 0x5A;
            write_u32_le(top + 1, chunk_count);
            out_digest.assign(hash_len, 0);
            ok = BCryptHashData(h, top, 5, 0) == 0 &&
                 BCryptHashData(h, chunk_digests.data(), static_cast<ULONG>(chunk_digests.size()), 0) == 0 &&
                 BCryptFinishHash(h, out_digest.data(), hash_len, 0) == 0;
            BCryptDestroyHash(h);
        }
    }

    BCryptCloseAlgorithmProvider(alg, 0);
    return ok;
}

bool verify_signature_over_signed_data(
    const uint8_t* cert_der,
    uint32_t cert_len,
    uint32_t alg_id,
    const uint8_t* signed_data,
    uint32_t signed_len,
    const uint8_t* sig_bytes,
    uint32_t sig_len) {
    PCCERT_CONTEXT cert_ctx = CertCreateCertificateContext(X509_ASN_ENCODING, cert_der, cert_len);
    if (!cert_ctx) return false;

    BCRYPT_KEY_HANDLE hKey = nullptr;
    BOOL imported = CryptImportPublicKeyInfoEx2(
        X509_ASN_ENCODING,
        &cert_ctx->pCertInfo->SubjectPublicKeyInfo,
        0,
        nullptr,
        &hKey);
    CertFreeCertificateContext(cert_ctx);
    if (!imported || !hKey) return false;

    const bool sha512 = is_sha512_alg(alg_id);
    const wchar_t* hash_alg = sha512 ? BCRYPT_SHA512_ALGORITHM : BCRYPT_SHA256_ALGORITHM;
    std::vector<uint8_t> digest;
    bool ok = false;
    if (bcrypt_hash_bytes(hash_alg, signed_data, signed_len, digest)) {
        NTSTATUS status = -1;
        if (alg_id == kAlgRsaPkcs1Sha256 || alg_id == kAlgRsaPkcs1Sha512) {
            BCRYPT_PKCS1_PADDING_INFO pad{};
            pad.pszAlgId = hash_alg;
            status = BCryptVerifySignature(
                hKey,
                &pad,
                digest.data(),
                static_cast<ULONG>(digest.size()),
                const_cast<PUCHAR>(sig_bytes),
                sig_len,
                BCRYPT_PAD_PKCS1);
        } else if (alg_id == kAlgRsaPssSha256 || alg_id == kAlgRsaPssSha512) {
            BCRYPT_PSS_PADDING_INFO pad{};
            pad.pszAlgId = hash_alg;
            pad.cbSalt = static_cast<ULONG>(digest.size());
            status = BCryptVerifySignature(
                hKey,
                &pad,
                digest.data(),
                static_cast<ULONG>(digest.size()),
                const_cast<PUCHAR>(sig_bytes),
                sig_len,
                BCRYPT_PAD_PSS);
        } else if (alg_id == kAlgEcdsaSha256 || alg_id == kAlgEcdsaSha512) {
            // Convert ASN.1 DER ECDSA signature (SEQUENCE { r, s }) to fixed raw r||s for BCrypt.
            const uint32_t coord_len = sha512 ? 66u : 32u;
            if (sig_len >= 8 && sig_bytes[0] == 0x30) {
                size_t p = 2;
                if (sig_bytes[1] & 0x80) p = 2 + (sig_bytes[1] & 0x7F);
                auto read_int = [&](std::vector<uint8_t>& out) -> bool {
                    if (p + 2 > sig_len || sig_bytes[p] != 0x02) return false;
                    size_t ilen = sig_bytes[p + 1];
                    p += 2;
                    if (p + ilen > sig_len) return false;
                    const uint8_t* src = sig_bytes + p;
                    p += ilen;
                    while (ilen > 0 && *src == 0) { src++; ilen--; }
                    if (ilen > coord_len) return false;
                    out.assign(coord_len, 0);
                    std::memcpy(out.data() + (coord_len - ilen), src, ilen);
                    return true;
                };
                std::vector<uint8_t> r, s;
                if (read_int(r) && read_int(s)) {
                    std::vector<uint8_t> raw;
                    raw.reserve(coord_len * 2);
                    raw.insert(raw.end(), r.begin(), r.end());
                    raw.insert(raw.end(), s.begin(), s.end());
                    status = BCryptVerifySignature(
                        hKey,
                        nullptr,
                        digest.data(),
                        static_cast<ULONG>(digest.size()),
                        raw.data(),
                        static_cast<ULONG>(raw.size()),
                        0);
                }
            }
        }
        ok = (status == 0);
    }

    BCryptDestroyKey(hKey);
    return ok;
}

} // namespace

extern "C" WAR_CPP_API int32_t war_apk_verify_v2_signature(
    const wchar_t* apk_path,
    const char* expected_cert_sha256_hex,
    char* out_cert_sha256_hex,
    uint32_t out_cert_capacity,
    wchar_t* out_error,
    uint32_t out_error_capacity) {
    if (out_cert_sha256_hex && out_cert_capacity > 0) out_cert_sha256_hex[0] = '\0';
    if (out_error && out_error_capacity > 0) out_error[0] = L'\0';

    if (!apk_path || !apk_path[0]) {
        set_werr(out_error, out_error_capacity, L"APK path is empty.");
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
        set_werr(out_error, out_error_capacity, L"Could not open APK for signature verification.");
        return static_cast<int32_t>(GetLastError());
    }

    LARGE_INTEGER fsz{};
    if (!GetFileSizeEx(hFile, &fsz) || fsz.QuadPart < 48) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK is too small to contain a valid signature block.");
        return ERROR_BAD_FORMAT;
    }
    const uint64_t total_size = static_cast<uint64_t>(fsz.QuadPart);

    // Find EOCD
    uint64_t tail_len = std::min<uint64_t>(total_size, 65557ULL);
    LARGE_INTEGER tail_pos{};
    tail_pos.QuadPart = static_cast<LONGLONG>(total_size - tail_len);
    std::vector<uint8_t> tail(static_cast<size_t>(tail_len));
    DWORD read = 0;
    if (!SetFilePointerEx(hFile, tail_pos, nullptr, FILE_BEGIN) ||
        !ReadFile(hFile, tail.data(), static_cast<DWORD>(tail_len), &read, nullptr) ||
        read != tail_len) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Failed to read APK EOCD footer.");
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
        set_werr(out_error, out_error_capacity, L"Missing ZIP EOCD footer.");
        return ERROR_BAD_FORMAT;
    }

    const uint64_t eocd_offset = (total_size - tail_len) + static_cast<uint64_t>(eocd_idx);
    const uint64_t cd_offset = read_u32_le(tail.data() + eocd_idx + 16);
    if (cd_offset < 32 || cd_offset > eocd_offset) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK central directory offset is invalid.");
        return ERROR_BAD_FORMAT;
    }

    // Read APK Signing Block footer (24 bytes immediately before CD)
    uint8_t sig_footer[24]{};
    LARGE_INTEGER foot_pos{};
    foot_pos.QuadPart = static_cast<LONGLONG>(cd_offset - 24);
    if (!SetFilePointerEx(hFile, foot_pos, nullptr, FILE_BEGIN) ||
        !ReadFile(hFile, sig_footer, 24, &read, nullptr) || read != 24 ||
        std::memcmp(sig_footer + 8, kSigMagic, 16) != 0) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK does not contain an APK Signature Scheme v2/v3 block.");
        return ERROR_INVALID_DATA;
    }

    uint64_t block_size = read_u64_le(sig_footer);
    if (block_size < 24 || block_size + 8 > cd_offset || block_size > (64ULL << 20)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK Signing Block size is invalid.");
        return ERROR_INVALID_DATA;
    }

    const uint64_t sig_block_start = cd_offset - block_size - 8;
    std::vector<uint8_t> block(static_cast<size_t>(block_size + 8));
    LARGE_INTEGER blk_pos{};
    blk_pos.QuadPart = static_cast<LONGLONG>(sig_block_start);
    if (!SetFilePointerEx(hFile, blk_pos, nullptr, FILE_BEGIN) ||
        !ReadFile(hFile, block.data(), static_cast<DWORD>(block.size()), &read, nullptr) ||
        read != block.size() ||
        read_u64_le(block.data()) != block_size) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK Signing Block header mismatch.");
        return ERROR_INVALID_DATA;
    }

    // Locate v3 (preferred) or v2 signer block
    const uint8_t* chosen_val = nullptr;
    uint32_t chosen_len = 0;
    uint32_t chosen_scheme = 0;
    size_t pos = 8;
    const size_t pairs_end = block.size() - 24;
    while (pos + 12 <= pairs_end) {
        uint64_t pair_len = read_u64_le(block.data() + pos);
        pos += 8;
        if (pair_len < 4 || pos + pair_len > pairs_end) break;
        uint32_t pair_id = read_u32_le(block.data() + pos);
        const uint8_t* val = block.data() + pos + 4;
        uint32_t vlen = static_cast<uint32_t>(pair_len - 4);
        if (pair_id == kSigBlockV3 || (pair_id == kSigBlockV2 && chosen_scheme != kSigBlockV3)) {
            chosen_val = val;
            chosen_len = vlen;
            chosen_scheme = pair_id;
        }
        pos += static_cast<size_t>(pair_len);
    }

    if (!chosen_val || chosen_len < 16) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK Signing Block contains no v2 or v3 signature entry.");
        return ERROR_INVALID_DATA;
    }

    // Parse first signer: signers_seq -> signer -> { signed_data, [minSdk,maxSdk for v3], signatures_seq, public_key }
    size_t sp = 0;
    const uint8_t* signers_seq = nullptr; uint32_t signers_len = 0;
    const uint8_t* signer = nullptr; uint32_t signer_len = 0;
    if (!read_len_prefixed(chosen_val, chosen_len, sp, signers_seq, signers_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Malformed signers sequence in APK signature.");
        return ERROR_INVALID_DATA;
    }
    size_t s0 = 0;
    if (!read_len_prefixed(signers_seq, signers_len, s0, signer, signer_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"No signer record present in APK signature.");
        return ERROR_INVALID_DATA;
    }

    size_t si = 0;
    const uint8_t* signed_data = nullptr; uint32_t signed_len = 0;
    if (!read_len_prefixed(signer, signer_len, si, signed_data, signed_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Malformed signed_data in APK signature.");
        return ERROR_INVALID_DATA;
    }
    if (chosen_scheme == kSigBlockV3) {
        if (si + 8 > signer_len) {
            CloseHandle(hFile);
            set_werr(out_error, out_error_capacity, L"Malformed v3 SDK range in APK signature.");
            return ERROR_INVALID_DATA;
        }
        si += 8; // skip minSdk, maxSdk
    }
    const uint8_t* sigs_seq = nullptr; uint32_t sigs_len = 0;
    if (!read_len_prefixed(signer, signer_len, si, sigs_seq, sigs_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Malformed signatures sequence in APK signature.");
        return ERROR_INVALID_DATA;
    }

    // Parse signed_data: digests_seq, certificates_seq
    size_t sd_pos = 0;
    const uint8_t* digests_seq = nullptr; uint32_t digests_len = 0;
    const uint8_t* certs_seq = nullptr; uint32_t certs_len = 0;
    if (!read_len_prefixed(signed_data, signed_len, sd_pos, digests_seq, digests_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Malformed digests sequence in APK signature.");
        return ERROR_INVALID_DATA;
    }
    if (chosen_scheme == kSigBlockV3) {
        // v3 has cert list directly after digests (no change), followed by minSdk/maxSdk/attrs
    }
    if (!read_len_prefixed(signed_data, signed_len, sd_pos, certs_seq, certs_len)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Malformed certificates sequence in APK signature.");
        return ERROR_INVALID_DATA;
    }
    size_t c0 = 0;
    const uint8_t* cert_der = nullptr; uint32_t cert_len = 0;
    if (!read_len_prefixed(certs_seq, certs_len, c0, cert_der, cert_len) || cert_len == 0) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Missing X.509 certificate in APK signature.");
        return ERROR_INVALID_DATA;
    }

    // Compute X.509 certificate SHA-256 fingerprint
    std::vector<uint8_t> cert_hash;
    if (!bcrypt_hash_bytes(BCRYPT_SHA256_ALGORITHM, cert_der, cert_len, cert_hash)) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"Failed to compute certificate fingerprint.");
        return ERROR_GEN_FAILURE;
    }
    const std::string cert_hex = to_hex_upper(cert_hash.data(), cert_hash.size());
    copy_ascii(out_cert_sha256_hex, out_cert_capacity, cert_hex);

    const std::string expected_hex = normalize_hex(expected_cert_sha256_hex);
    if (!expected_hex.empty() && cert_hex != expected_hex) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK signer certificate does NOT match the pinned official fingerprint.");
        return ERROR_INVALID_SIGNATURE;
    }

    // Find a supported signature entry and verify it over signed_data
    bool sig_verified = false;
    uint32_t verified_alg = 0;
    size_t qp = 0;
    while (qp < sigs_len) {
        const uint8_t* item = nullptr; uint32_t item_len = 0;
        if (!read_len_prefixed(sigs_seq, sigs_len, qp, item, item_len)) break;
        if (item_len < 8) continue;
        uint32_t alg_id = read_u32_le(item);
        size_t ip = 4;
        const uint8_t* sig_bytes = nullptr; uint32_t sig_len = 0;
        if (!read_len_prefixed(item, item_len, ip, sig_bytes, sig_len)) continue;
        if (!is_supported_alg(alg_id)) continue;
        if (verify_signature_over_signed_data(cert_der, cert_len, alg_id, signed_data, signed_len, sig_bytes, sig_len)) {
            sig_verified = true;
            verified_alg = alg_id;
            break;
        }
    }
    if (!sig_verified) {
        CloseHandle(hFile);
        set_werr(out_error, out_error_capacity, L"APK cryptographic signature verification failed.");
        return ERROR_INVALID_SIGNATURE;
    }

    // Find matching content digest entry and verify 1 MiB chunked APK digest
    bool digest_verified = false;
    size_t dp = 0;
    while (dp < digests_len) {
        const uint8_t* item = nullptr; uint32_t item_len = 0;
        if (!read_len_prefixed(digests_seq, digests_len, dp, item, item_len)) break;
        if (item_len < 8) continue;
        uint32_t alg_id = read_u32_le(item);
        if (alg_id != verified_alg) continue;
        size_t ip = 4;
        const uint8_t* expected_digest = nullptr; uint32_t expected_len = 0;
        if (!read_len_prefixed(item, item_len, ip, expected_digest, expected_len)) continue;

        std::vector<uint8_t> actual_digest;
        if (compute_apk_section_digest(hFile, sig_block_start, cd_offset, eocd_offset, total_size, is_sha512_alg(alg_id), actual_digest)) {
            if (actual_digest.size() == expected_len &&
                std::memcmp(actual_digest.data(), expected_digest, expected_len) == 0) {
                digest_verified = true;
                break;
            }
        }
    }

    CloseHandle(hFile);
    if (!digest_verified) {
        set_werr(out_error, out_error_capacity, L"APK content digest does not match signed digest (file may be tampered or corrupted).");
        return ERROR_INVALID_SIGNATURE;
    }

    return 0;
}
