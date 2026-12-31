#ifndef WAR_APK_BRIDGE_H
#define WAR_APK_BRIDGE_H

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

typedef struct war_apk_preflight {
    uint64_t file_size_bytes;
    uint32_t entry_count;
    uint32_t has_android_manifest;
    uint32_t has_classes_dex;
    uint32_t has_resources_arsc;
    uint32_t has_native_libs;
    uint32_t has_unsafe_entry_name;
    uint32_t has_zip_bomb_suspect;
    uint64_t total_uncompressed_bytes;
    char sha256_hex[65];
    wchar_t error_message[256];
} war_apk_preflight_t;

/* Progress callback invoked while hashing large APK files during preflight. */
typedef void (*war_preflight_progress_cb)(uint64_t bytes_done, uint64_t total_bytes, void* user_data);

/* Performs fast native ZIP/APK structural verification and computes SHA-256
   without extracting or executing anything from the untrusted APK.
   Returns 0 if structurally valid ZIP/APK, non-zero otherwise (details in error_message). */
WAR_CPP_API int32_t war_apk_preflight_check(
    const wchar_t* apk_path,
    war_apk_preflight_t* out_result);

/* Extended preflight with optional SHA-256 hashing, real byte progress callback,
   and cooperative cancellation via war_apk_preflight_request_cancel(). */
WAR_CPP_API int32_t war_apk_preflight_check_ex(
    const wchar_t* apk_path,
    int32_t compute_hash,
    war_preflight_progress_cb progress_cb,
    void* user_data,
    war_apk_preflight_t* out_result);

WAR_CPP_API void war_apk_preflight_request_cancel(void);
WAR_CPP_API void war_apk_preflight_reset_cancel(void);

#ifdef __cplusplus
}
#endif

#endif /* WAR_APK_BRIDGE_H */
