#ifndef WAR_APK_SIGNATURE_VERIFIER_H
#define WAR_APK_SIGNATURE_VERIFIER_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_NATIVE_EXPORTS
#    define WAR_CPP_API __declspec(dllexport)
#  else
#    define WAR_CPP_API __declspec(dllimport)
#  endif
#else
#  define WAR_CPP_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/*
 * Cryptographically verifies an Android APK using APK Signature Scheme v2/v3:
 *   1. Validates APK Signing Block 42 magic and block boundaries.
 *   2. Verifies the signer's cryptographic signature over signed_data (RSA-PKCS1/PSS or ECDSA).
 *   3. Verifies the 1 MiB chunked SHA-256 content digest across ZIP sections 1, 3, and EOCD.
 *   4. Computes the signer X.509 certificate SHA-256 fingerprint and (if expected_cert_sha256_hex
 *      is non-empty) requires an exact match.
 *
 * Returns 0 on valid verified signature, non-zero otherwise (details in out_error).
 */
WAR_CPP_API int32_t war_apk_verify_v2_signature(
    const wchar_t* apk_path,
    const char* expected_cert_sha256_hex,
    char* out_cert_sha256_hex,
    uint32_t out_cert_capacity,
    wchar_t* out_error,
    uint32_t out_error_capacity);

#ifdef __cplusplus
}
#endif

#endif /* WAR_APK_SIGNATURE_VERIFIER_H */
