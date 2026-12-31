#ifndef WAR_WNR_PROBE_H
#define WAR_WNR_PROBE_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_NATIVE_EXPORTS
#    define WAR_WNR_API __declspec(dllexport)
#  else
#    define WAR_WNR_API __declspec(dllimport)
#  endif
#else
#  define WAR_WNR_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef void (*war_wnr_progress_cb)(uint64_t bytes_done, uint64_t total_bytes, void* user_data);

typedef struct war_wnr_volume {
    char root[8];
    char label[64];
    char filesystem[32];
    uint32_t drive_type;      /* Win32 DRIVE_FIXED (3), DRIVE_REMOVABLE (2), etc. */
    uint32_t _pad;            /* Explicit 8-byte alignment for total_bytes */
    uint64_t total_bytes;
    uint64_t free_bytes;
} war_wnr_volume_t;

typedef struct war_wnr_hardware_info {
    /* CPU */
    char cpu_vendor[32];
    char cpu_brand[64];
    char cpu_arch[16];
    uint32_t logical_cpus;
    uint32_t has_sse42;
    uint32_t has_popcnt;
    uint32_t has_avx;
    uint32_t has_avx2;
    uint32_t supports_x86_64_v2; /* SSE4.2 + POPCNT + CX16 + LAHF/SAHF */

    /* Memory */
    uint64_t total_ram_bytes;
    uint64_t available_ram_bytes;

    /* Firmware & Secure Boot (strictly read-only) */
    char firmware_mode[16];      /* "UEFI" | "BIOS" | "Unknown" */
    int32_t secure_boot_state;   /* 1=enabled, 0=disabled, -1=unknown/unsupported */

    /* GPUs (EnumDisplayDevicesW) */
    uint32_t gpu_count;
    char gpu_names[4][128];

    /* Storage volumes (fixed + removable USB) */
    uint32_t volume_count;
    uint32_t _vol_pad;        /* Explicit 8-byte alignment for volumes[] */
    war_wnr_volume_t volumes[16];

    /* Network adapters (no MAC/SSID/credentials) */
    uint32_t network_adapter_count;
    char network_adapters[8][128];

    /* Audio playback devices */
    uint32_t audio_device_count;
    char audio_devices[8][128];
} war_wnr_hardware_info_t;

typedef struct war_wnr_iso_info {
    uint64_t file_size_bytes;
    uint32_t is_iso9660;
    uint32_t is_el_torito_bootable;
    uint32_t sha256_matched;     /* 1=matched expected, 0=mismatch, 2=no expected provided */
    char volume_id[64];
    char sha256_hex[65];
    char error_message[256];
} war_wnr_iso_info_t;

/* Read-only hardware, firmware, Secure Boot, storage, network, and audio probe
   for WAR Native Runtime (WNR). Never modifies disks or firmware settings. */
WAR_WNR_API int32_t war_wnr_probe_hardware(war_wnr_hardware_info_t* out_info);

/* Verifies a user-supplied ISO/image file: checks ISO 9660 PVD magic ("CD001"
   at 0x8001), Volume Identifier, El Torito boot record, and streaming BCrypt
   SHA-256 (optional expected hex comparison). */
WAR_WNR_API int32_t war_wnr_verify_iso(
    const wchar_t* iso_path,
    const char* expected_sha256_hex,
    war_wnr_progress_cb progress_cb,
    void* user_data,
    war_wnr_iso_info_t* out_info);

WAR_WNR_API void war_wnr_request_cancel(void);
WAR_WNR_API void war_wnr_reset_cancel(void);

#ifdef __cplusplus
}
#endif

#endif /* WAR_WNR_PROBE_H */
