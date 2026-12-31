#ifndef WAR_RUNTIME_BRIDGE_H
#define WAR_RUNTIME_BRIDGE_H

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

/* Progress callback invoked on actual bytes streamed over ADB TCP. */
typedef void (*war_progress_cb)(uint64_t bytes_sent, uint64_t total_bytes, void* user_data);

/* Launches a runtime executable safely (no shell). Returns 0 on success. */
WAR_CPP_API int32_t war_runtime_spawn(
    const wchar_t* exe_path,
    const wchar_t* const* args,
    uint32_t arg_count,
    const wchar_t* working_dir,
    uint32_t* out_pid);

/* Returns count of running processes matching exe_path; writes first PID if non-null. */
WAR_CPP_API uint32_t war_runtime_find_running(
    const wchar_t* exe_path,
    uint32_t* out_first_pid);

/* Requests graceful shutdown via WM_CLOSE, falling back to TerminateProcess if force_kill != 0. */
WAR_CPP_API int32_t war_runtime_stop(
    uint32_t pid,
    uint32_t timeout_ms,
    int32_t force_kill);

/* Activates/restores the primary visible window for the given PID. Returns 1 if activated. */
WAR_CPP_API int32_t war_runtime_activate_window(uint32_t pid);

/* Tests whether a loopback ADB endpoint responds to the ADB CNXN handshake.
   Returns 0 on success and populates banner + abb_exec capability. */
WAR_CPP_API int32_t war_adb_probe(
    uint16_t port,
    uint32_t timeout_ms,
    char* out_banner,
    uint32_t banner_capacity,
    int32_t* out_supports_abb_exec);

/* Runs an ADB service command (e.g. "abb_exec:package\0list\0packages\0-f" or "shell:...").
   Returns 0 on transport success (inspect output text for Android exit status). */
WAR_CPP_API int32_t war_adb_exec(
    uint16_t port,
    const uint8_t* service_utf8,
    uint32_t service_len,
    uint32_t timeout_ms,
    char* out_text,
    uint32_t out_capacity);

/* Streams an APK over ADB to Tinydroid/adbd package manager using abb_exec (preferred)
   or shell fallback. Emits truthful byte progress via callback. */
WAR_CPP_API int32_t war_adb_install_apk(
    uint16_t port,
    const wchar_t* apk_path,
    int32_t replace_existing,
    uint32_t timeout_ms,
    war_progress_cb progress_cb,
    void* user_data,
    char* out_text,
    uint32_t out_capacity);

/* Installs split APKs atomically using cmd package install-create / install-write /
   install-commit (or install-abandon on failure/cancellation). */
WAR_CPP_API int32_t war_adb_install_split_apks(
    uint16_t port,
    const wchar_t* const* apk_paths,
    uint32_t apk_count,
    int32_t replace_existing,
    uint32_t timeout_ms,
    war_progress_cb progress_cb,
    void* user_data,
    char* out_text,
    uint32_t out_capacity);

/* Signals cancellation for the currently running ADB operation. */
WAR_CPP_API void war_adb_request_cancel(void);

/* Clears the cancellation flag before starting a new operation. */
WAR_CPP_API void war_adb_reset_cancel(void);

#ifdef __cplusplus
}
#endif

#endif /* WAR_RUNTIME_BRIDGE_H */
