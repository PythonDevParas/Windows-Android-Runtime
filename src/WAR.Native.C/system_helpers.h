#ifndef WAR_SYSTEM_HELPERS_H
#define WAR_SYSTEM_HELPERS_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_HELPERS_EXPORTS
#    define WAR_C_API __declspec(dllexport)
#  else
#    define WAR_C_API __declspec(dllimport)
#  endif
#else
#  define WAR_C_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct war_system_info {
    uint64_t total_ram_bytes;
    uint64_t available_ram_bytes;
    uint64_t total_pagefile_bytes;
    uint64_t available_pagefile_bytes;
    uint32_t memory_load_percent;
    uint32_t logical_cpu_count;
    uint32_t os_major_version;
    uint32_t os_minor_version;
    uint32_t os_build_number;
    uint32_t is_64bit_os;
    uint32_t is_container;
    uint32_t is_hypervisor_present;
} war_system_info_t;

/* Populates host OS, memory, CPU, container, and hypervisor facts.
   Returns 0 on success, non-zero Win32 error code on failure. */
WAR_C_API int32_t war_c_get_system_info(war_system_info_t* out_info);

/* Queries free disk bytes available to the caller for a given UTF-16 path.
   Returns 0 on success, non-zero Win32 error code on failure. */
WAR_C_API int32_t war_c_get_disk_free_bytes(const wchar_t* path, uint64_t* out_free_bytes);

/* Returns 1 if the named Win32 mutex currently exists and can be probed,
   0 if it does not exist, or -1 on error (e.g. access denied counts as 1 via out_access_denied). */
WAR_C_API int32_t war_c_check_named_mutex(const wchar_t* mutex_name, int32_t* out_access_denied);

/* Validates and canonicalizes a file path (no null/control chars, resolves ..,
   rejects device paths unless standard DOS drive/UNC). Returns 0 on success. */
WAR_C_API int32_t war_c_validate_path(
    const wchar_t* input_path,
    wchar_t* out_canonical_path,
    uint32_t out_capacity_chars,
    int32_t require_existing_file);

/* Checks whether a UTF-16 path is a regular readable file (not a directory or reparse loop).
   Returns 1 if valid regular file, 0 otherwise. */
WAR_C_API int32_t war_c_is_regular_file(const wchar_t* path);

/* Returns 1 if running inside a Windows container (ContainerType != 0) or Wine. */
WAR_C_API int32_t war_c_is_restricted_env(wchar_t* out_reason, uint32_t out_capacity_chars);

/* Returns 1 if the CPU exposes a third-party hypervisor (checks CPUID leaf 0x1 bit 31
   and leaf 0x40000000 vendor string, ignoring bare Hyper-V root partition when identifiable). */
WAR_C_API int32_t war_c_detect_guest_vm(wchar_t* out_vendor, uint32_t out_capacity_chars);

/* Monotonic timestamp in milliseconds using GetTickCount64. */
WAR_C_API uint64_t war_c_monotonic_ms(void);

/* Creates a unique private temporary directory under %LOCALAPPDATA%\WAR\tmp
   (or %TEMP%\WAR) with a user-scoped DACL. Returns 0 on success. */
WAR_C_API int32_t war_c_create_secure_temp_dir(
    const wchar_t* prefix,
    wchar_t* out_dir_path,
    uint32_t out_capacity_chars);

/* Writes the host native CPU architecture label (e.g. "x64", "arm64", "x86").
   Returns 0 on success. */
WAR_C_API int32_t war_c_get_cpu_arch(wchar_t* out_arch, uint32_t out_capacity_chars);

/* Samples total system CPU times (100ns FILETIME units) via GetSystemTimes.
   Caller computes utilization delta across two samples without a daemon.
   Returns 0 on success, Win32 error code on failure. */
WAR_C_API int32_t war_c_sample_cpu_times(
    uint64_t* out_idle,
    uint64_t* out_kernel,
    uint64_t* out_user);

/* Reads Working Set and Private Usage (bytes) for a running process PID
   via K32GetProcessMemoryInfo. Returns 0 on success, Win32 error on failure. */
WAR_C_API int32_t war_c_get_process_memory_bytes(
    uint32_t pid,
    uint64_t* out_working_set,
    uint64_t* out_private_bytes);

#ifdef __cplusplus
}
#endif

#endif /* WAR_SYSTEM_HELPERS_H */
