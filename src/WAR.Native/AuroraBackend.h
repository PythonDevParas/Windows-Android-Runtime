#ifndef WAR_AURORA_BACKEND_H
#define WAR_AURORA_BACKEND_H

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

typedef void (*war_download_progress_cb)(uint64_t bytes_received, uint64_t total_bytes, void* user_data);

/*
 * Returns the pinned official AuroraOSS release signing certificate SHA-256
 * fingerprint (Rahul Patel / https://auroraoss.com/).
 */
WAR_CPP_API void war_aurora_get_pinned_cert_sha256(char* out_hex, uint32_t out_capacity);

/*
 * Queries the official AuroraOSS GitLab API for the latest stable Aurora Store
 * release tag and constructs its official HTTPS download URL (auroraoss.com).
 * Never uses third-party mirrors.
 */
WAR_CPP_API int32_t war_aurora_fetch_latest_release(
    char* out_version,
    uint32_t version_capacity,
    char* out_download_url,
    uint32_t url_capacity,
    wchar_t* out_error,
    uint32_t error_capacity);

/*
 * Downloads an APK strictly over HTTPS from official AuroraOSS hosts
 * (auroraoss.com or gitlab.com) with TLS validation, real byte progress,
 * and cooperative cancellation via war_aurora_request_cancel().
 */
WAR_CPP_API int32_t war_aurora_download_apk(
    const char* https_url_utf8,
    const wchar_t* dest_path,
    war_download_progress_cb progress_cb,
    void* user_data,
    wchar_t* out_error,
    uint32_t error_capacity);

WAR_CPP_API void war_aurora_request_cancel(void);
WAR_CPP_API void war_aurora_reset_cancel(void);

#ifdef __cplusplus
}
#endif

#endif /* WAR_AURORA_BACKEND_H */
