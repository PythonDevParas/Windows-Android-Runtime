#ifndef WAR_ACL_LAYER_H
#define WAR_ACL_LAYER_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_NATIVE_EXPORTS
#    define WAR_ACL_API __declspec(dllexport)
#  else
#    define WAR_ACL_API __declspec(dllimport)
#  endif
#else
#  define WAR_ACL_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct war_acl_native_info {
    /* Host display & DPI */
    uint32_t screen_width;
    uint32_t screen_height;
    uint32_t display_dpi;
    uint32_t refresh_hz;

    /* Host CPU capabilities (real CPUID bits; never fabricated) */
    uint32_t logical_cpus;
    uint32_t has_sse42;
    uint32_t has_avx;
    uint32_t has_avx2;
    uint32_t has_aes;
    uint32_t has_fma;
    uint32_t has_popcnt;
    char cpu_arch[16];
    char cpu_vendor[32];

    /* Host memory & storage (bytes) */
    uint64_t total_ram_bytes;
    uint64_t available_ram_bytes;
    uint64_t free_disk_bytes;

    /* Real host input devices (GetRawInputDeviceList) */
    uint32_t keyboard_count;
    uint32_t mouse_count;
    uint32_t hid_count;

    /* Host locale & timezone */
    char locale[64];
    char timezone_name[128];
    int32_t timezone_utc_offset_minutes;

    /* Actual Android build.prop metadata (read-only; never spoofed) */
    uint32_t build_prop_found;
    uint32_t android_api_level;
    char android_release[32];
    char android_abi_list[64];
    char android_build_type[32];
    char android_build_tags[32];
    char android_build_id[64];
    char android_fingerprint[192];
} war_acl_native_info_t;

/* Lazy, one-shot native probe for the WAR Android OS Compatibility Layer (WAR-ACL).
   Reads actual Windows hardware/display/input/locale/timezone facts and optional
   read-only Android system/build.prop metadata. Retains zero background state.
   Returns 0 on success, Win32 error code on invalid argument. */
WAR_ACL_API int32_t war_acl_probe_system(
    const wchar_t* build_prop_path,
    const wchar_t* disk_probe_path,
    war_acl_native_info_t* out_info);

/* Computes recommended runtime graphics mode ("auto" | "gpu" | "cpu") and safe
   target FPS from real OpenGL/Vulkan facts and host RAM. Never invents capabilities.
   Returns 0 on success. */
WAR_ACL_API int32_t war_acl_resolve_graphics_policy(
    uint32_t supports_gles3_offload,
    uint32_t is_software_gl,
    uint32_t vulkan_available,
    uint64_t total_ram_bytes,
    const char* requested_mode,
    char* out_mode,
    uint32_t out_mode_cap,
    uint32_t* out_recommended_fps,
    char* out_reason,
    uint32_t out_reason_cap);

#ifdef __cplusplus
}
#endif

#endif /* WAR_ACL_LAYER_H */
