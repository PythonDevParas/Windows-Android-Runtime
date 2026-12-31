#ifndef WAR_GRAPHICS_PROBE_H
#define WAR_GRAPHICS_PROBE_H

#include <stdint.h>

#ifdef _WIN32
#  ifdef WAR_NATIVE_EXPORTS
#    define WAR_GFX_API __declspec(dllexport)
#  else
#    define WAR_GFX_API __declspec(dllimport)
#  endif
#else
#  define WAR_GFX_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct war_graphics_info {
    uint32_t gl_available;
    uint32_t gl_major;
    uint32_t gl_minor;
    uint32_t has_wgl_create_context;
    uint32_t has_wgl_create_context_profile;
    uint32_t supports_gles3_offload;
    uint32_t is_software_gl;
    uint32_t vulkan_available;
    uint32_t vulkan_major;
    uint32_t vulkan_minor;
    uint32_t vulkan_device_count;
    char gl_vendor[128];
    char gl_renderer[128];
    char gl_version[128];
    char recommendation[256];
} war_graphics_info_t;

/* Performs a lightweight, one-shot OpenGL + Vulkan capability probe on Windows
   using a temporary hidden window (destroyed immediately before returning).
   Returns 0 on success (fields populated even if GL/Vulkan are unavailable). */
WAR_GFX_API int32_t war_graphics_probe(war_graphics_info_t* out_info);

#ifdef __cplusplus
}
#endif

#endif /* WAR_GRAPHICS_PROBE_H */
