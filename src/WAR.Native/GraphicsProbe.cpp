#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "GraphicsProbe.h"

#include <windows.h>
#include <GL/gl.h>

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <string>

namespace {

typedef const char* (WINAPI *WglGetExtensionsStringARBFn)(HDC);

/* Minimal Vulkan ABI types so we probe dynamically with zero SDK link dependency. */
typedef int32_t VkResult;
typedef uint32_t VkFlags;
typedef uint32_t VkStructureType;
typedef struct VkInstance_T* VkInstance;
typedef struct VkPhysicalDevice_T* VkPhysicalDevice;

struct VkApplicationInfoMin {
    VkStructureType sType;
    const void* pNext;
    const char* pApplicationName;
    uint32_t applicationVersion;
    const char* pEngineName;
    uint32_t engineVersion;
    uint32_t apiVersion;
};

struct VkInstanceCreateInfoMin {
    VkStructureType sType;
    const void* pNext;
    VkFlags flags;
    const VkApplicationInfoMin* pApplicationInfo;
    uint32_t enabledLayerCount;
    const char* const* ppEnabledLayerNames;
    uint32_t enabledExtensionCount;
    const char* const* ppEnabledExtensionNames;
};

typedef VkResult (*VkEnumerateInstanceVersionFn)(uint32_t*);
typedef VkResult (*VkCreateInstanceFn)(const VkInstanceCreateInfoMin*, const void*, VkInstance*);
typedef void (*VkDestroyInstanceFn)(VkInstance, const void*);
typedef VkResult (*VkEnumeratePhysicalDevicesFn)(VkInstance, uint32_t*, VkPhysicalDevice*);

void copy_cstr(char* dst, size_t cap, const char* src) {
    if (!dst || cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t len = std::strlen(src);
    if (len >= cap) len = cap - 1;
    std::memcpy(dst, src, len);
    dst[len] = '\0';
}

std::string to_lower(const char* s) {
    if (!s) return {};
    std::string out(s);
    std::transform(out.begin(), out.end(), out.begin(),
                   [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return out;
}

bool contains_token(const char* haystack, const char* needle) {
    if (!haystack || !needle) return false;
    const char* p = haystack;
    const size_t nlen = std::strlen(needle);
    while ((p = std::strstr(p, needle)) != nullptr) {
        bool left_ok = (p == haystack || p[-1] == ' ');
        bool right_ok = (p[nlen] == '\0' || p[nlen] == ' ');
        if (left_ok && right_ok) return true;
        p += nlen;
    }
    return false;
}

void parse_gl_version(const char* version_str, uint32_t* out_major, uint32_t* out_minor) {
    *out_major = 0;
    *out_minor = 0;
    if (!version_str) return;
    unsigned maj = 0, min = 0;
    if (std::sscanf(version_str, "%u.%u", &maj, &min) == 2) {
        *out_major = maj;
        *out_minor = min;
    }
}

void probe_opengl(war_graphics_info_t* info) {
    static const wchar_t* kClassName = L"WAR_GL_Probe_Window";
    HINSTANCE hinst = GetModuleHandleW(nullptr);

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.style = CS_OWNDC;
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = hinst;
    wc.lpszClassName = kClassName;
    RegisterClassExW(&wc);

    HWND hwnd = CreateWindowExW(
        0, kClassName, L"", WS_POPUP,
        0, 0, 1, 1,
        nullptr, nullptr, hinst, nullptr);
    if (!hwnd) {
        UnregisterClassW(kClassName, hinst);
        return;
    }

    HDC hdc = GetDC(hwnd);
    if (!hdc) {
        DestroyWindow(hwnd);
        UnregisterClassW(kClassName, hinst);
        return;
    }

    PIXELFORMATDESCRIPTOR pfd{};
    pfd.nSize = sizeof(pfd);
    pfd.nVersion = 1;
    pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
    pfd.iPixelType = PFD_TYPE_RGBA;
    pfd.cColorBits = 32;
    pfd.cDepthBits = 24;
    pfd.iLayerType = PFD_MAIN_PLANE;

    int pf = ChoosePixelFormat(hdc, &pfd);
    if (pf != 0 && SetPixelFormat(hdc, pf, &pfd)) {
        HGLRC hglrc = wglCreateContext(hdc);
        if (hglrc) {
            HGLRC prev_rc = wglGetCurrentContext();
            HDC prev_dc = wglGetCurrentDC();
            if (wglMakeCurrent(hdc, hglrc)) {
                info->gl_available = 1;
                const char* vendor = reinterpret_cast<const char*>(glGetString(GL_VENDOR));
                const char* renderer = reinterpret_cast<const char*>(glGetString(GL_RENDERER));
                const char* version = reinterpret_cast<const char*>(glGetString(GL_VERSION));
                copy_cstr(info->gl_vendor, sizeof(info->gl_vendor), vendor);
                copy_cstr(info->gl_renderer, sizeof(info->gl_renderer), renderer);
                copy_cstr(info->gl_version, sizeof(info->gl_version), version);
                parse_gl_version(version, &info->gl_major, &info->gl_minor);

                std::string rl = to_lower(renderer);
                if (rl.find("gdi generic") != std::string::npos ||
                    rl.find("llvmpipe") != std::string::npos ||
                    rl.find("microsoft basic") != std::string::npos ||
                    rl.find("warp") != std::string::npos ||
                    rl.find("software") != std::string::npos) {
                    info->is_software_gl = 1;
                }

                FARPROC raw_ext = reinterpret_cast<FARPROC>(wglGetProcAddress("wglGetExtensionsStringARB"));
                if (raw_ext) {
                    WglGetExtensionsStringARBFn fn = nullptr;
                    std::memcpy(&fn, &raw_ext, sizeof(fn));
                    const char* exts = fn(hdc);
                    if (exts) {
                        info->has_wgl_create_context = contains_token(exts, "WGL_ARB_create_context") ? 1u : 0u;
                        info->has_wgl_create_context_profile =
                            contains_token(exts, "WGL_ARB_create_context_profile") ? 1u : 0u;
                    }
                }

                /* Tinydroid requires OpenGL 4.3+ (or GLES 3) with WGL_ARB_create_context for GPU offload. */
                bool gl_43_plus = (info->gl_major > 4) || (info->gl_major == 4 && info->gl_minor >= 3);
                info->supports_gles3_offload =
                    (!info->is_software_gl && info->has_wgl_create_context && gl_43_plus) ? 1u : 0u;

                wglMakeCurrent(prev_dc, prev_rc);
            }
            wglDeleteContext(hglrc);
        }
    }

    ReleaseDC(hwnd, hdc);
    DestroyWindow(hwnd);
    UnregisterClassW(kClassName, hinst);
}

void probe_vulkan(war_graphics_info_t* info) {
    HMODULE vk = LoadLibraryW(L"vulkan-1.dll");
    if (!vk) {
        return;
    }

    auto resolve = [&](const char* name) -> FARPROC {
        return GetProcAddress(vk, name);
    };

    VkEnumerateInstanceVersionFn enum_ver = nullptr;
    if (FARPROC p = resolve("vkEnumerateInstanceVersion")) {
        std::memcpy(&enum_ver, &p, sizeof(enum_ver));
    }

    uint32_t api_version = (1u << 22); /* Vulkan 1.0 default if enum_ver absent */
    if (enum_ver && enum_ver(&api_version) == 0) {
        info->vulkan_major = (api_version >> 22) & 0x7Fu;
        info->vulkan_minor = (api_version >> 12) & 0x3FFu;
    } else {
        info->vulkan_major = 1;
        info->vulkan_minor = 0;
    }

    VkCreateInstanceFn create_inst = nullptr;
    VkDestroyInstanceFn destroy_inst = nullptr;
    VkEnumeratePhysicalDevicesFn enum_devs = nullptr;
    if (FARPROC p = resolve("vkCreateInstance")) std::memcpy(&create_inst, &p, sizeof(create_inst));
    if (FARPROC p = resolve("vkDestroyInstance")) std::memcpy(&destroy_inst, &p, sizeof(destroy_inst));
    if (FARPROC p = resolve("vkEnumeratePhysicalDevices")) std::memcpy(&enum_devs, &p, sizeof(enum_devs));

    if (create_inst && destroy_inst && enum_devs) {
        VkApplicationInfoMin app{};
        app.sType = 0; /* VK_STRUCTURE_TYPE_APPLICATION_INFO */
        app.pApplicationName = "WAR-Probe";
        app.applicationVersion = 1;
        app.pEngineName = "WAR";
        app.engineVersion = 1;
        app.apiVersion = (1u << 22); /* Vulkan 1.0 */

        VkInstanceCreateInfoMin ci{};
        ci.sType = 1; /* VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO */
        ci.pApplicationInfo = &app;

        VkInstance inst = nullptr;
        if (create_inst(&ci, nullptr, &inst) == 0 && inst != nullptr) {
            uint32_t count = 0;
            if (enum_devs(inst, &count, nullptr) == 0) {
                info->vulkan_device_count = count;
                if (count > 0) {
                    info->vulkan_available = 1;
                }
            }
            destroy_inst(inst, nullptr);
        }
    }

    FreeLibrary(vk);
}

} // namespace

extern "C" WAR_GFX_API int32_t war_graphics_probe(war_graphics_info_t* out_info) {
    if (!out_info) {
        return ERROR_INVALID_PARAMETER;
    }
    std::memset(out_info, 0, sizeof(*out_info));

    probe_opengl(out_info);
    probe_vulkan(out_info);

    if (out_info->supports_gles3_offload) {
        copy_cstr(
            out_info->recommendation,
            sizeof(out_info->recommendation),
            "GPU OpenGL ES 3 offload available (--gl auto / --gl gpu).");
    } else if (out_info->gl_available && !out_info->has_wgl_create_context) {
        copy_cstr(
            out_info->recommendation,
            sizeof(out_info->recommendation),
            "Legacy OpenGL driver lacks WGL_ARB_create_context; Tinydroid will use CPU software rendering (--gl cpu fallback).");
    } else if (out_info->gl_available && out_info->is_software_gl) {
        copy_cstr(
            out_info->recommendation,
            sizeof(out_info->recommendation),
            "Only software OpenGL (GDI Generic/WARP) detected; use CPU rendering (--gl cpu) and expect lower 3D FPS.");
    } else if (out_info->gl_available) {
        copy_cstr(
            out_info->recommendation,
            sizeof(out_info->recommendation),
            "OpenGL version is below 4.3; GPU OpenGL ES 3 offload is unavailable so CPU rendering fallback is used.");
    } else {
        copy_cstr(
            out_info->recommendation,
            sizeof(out_info->recommendation),
            "No usable OpenGL context detected; CPU rendering fallback is required.");
    }

    return 0;
}
