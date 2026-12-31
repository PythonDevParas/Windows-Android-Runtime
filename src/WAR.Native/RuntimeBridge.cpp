#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "RuntimeBridge.h"
#include "AdbClient.h"
#include "ProcessBridge.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace {

std::atomic<bool> g_adb_cancel{false};

void copy_utf8_safe(char* dst, uint32_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    size_t n = std::min<size_t>(src.size(), cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

std::string wide_to_utf8(const wchar_t* src) {
    if (!src || !src[0]) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, src, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, src, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

bool get_file_size(const wchar_t* path, uint64_t& out_size) {
    out_size = 0;
    WIN32_FILE_ATTRIBUTE_DATA fad{};
    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &fad)) {
        return false;
    }
    if ((fad.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        return false;
    }
    out_size = (static_cast<uint64_t>(fad.nFileSizeHigh) << 32) | fad.nFileSizeLow;
    return out_size > 0;
}

std::string extract_session_id(const std::string& output) {
    /* Tinydroid & AOSP format: "Success: created install session [12345]" */
    auto lb = output.find('[');
    auto rb = output.find(']', lb == std::string::npos ? 0 : lb);
    if (lb == std::string::npos || rb == std::string::npos || rb <= lb + 1) {
        return {};
    }
    std::string id = output.substr(lb + 1, rb - lb - 1);
    for (char c : id) {
        if (c < '0' || c > '9') return {};
    }
    return id;
}

} // namespace

extern "C" WAR_CPP_API int32_t war_runtime_spawn(
    const wchar_t* exe_path,
    const wchar_t* const* args,
    uint32_t arg_count,
    const wchar_t* working_dir,
    uint32_t* out_pid) {
    if (!exe_path || !exe_path[0]) return ERROR_INVALID_PARAMETER;
    std::vector<std::wstring> vec;
    vec.reserve(arg_count);
    for (uint32_t i = 0; i < arg_count; ++i) {
        if (args && args[i]) {
            vec.emplace_back(args[i]);
        }
    }
    std::wstring wd = (working_dir && working_dir[0]) ? std::wstring(working_dir) : std::wstring{};
    return war::proc::SpawnDetached(exe_path, vec, wd, out_pid);
}

extern "C" WAR_CPP_API uint32_t war_runtime_find_running(
    const wchar_t* exe_path,
    uint32_t* out_first_pid) {
    if (out_first_pid) *out_first_pid = 0;
    if (!exe_path || !exe_path[0]) return 0;
    auto pids = war::proc::FindProcessesByPath(exe_path);
    if (!pids.empty() && out_first_pid) {
        *out_first_pid = pids.front();
    }
    return static_cast<uint32_t>(pids.size());
}

extern "C" WAR_CPP_API int32_t war_runtime_stop(
    uint32_t pid,
    uint32_t timeout_ms,
    int32_t force_kill) {
    return war::proc::StopProcessGracefully(pid, timeout_ms, force_kill != 0);
}

extern "C" WAR_CPP_API int32_t war_runtime_activate_window(uint32_t pid) {
    return war::proc::ActivateProcessWindow(pid) ? 1 : 0;
}

extern "C" WAR_CPP_API void war_adb_request_cancel(void) {
    g_adb_cancel.store(true);
}

extern "C" WAR_CPP_API void war_adb_reset_cancel(void) {
    g_adb_cancel.store(false);
}

extern "C" WAR_CPP_API int32_t war_adb_probe(
    uint16_t port,
    uint32_t timeout_ms,
    char* out_banner,
    uint32_t banner_capacity,
    int32_t* out_supports_abb_exec) {
    war::adb::AdbClient client;
    std::string banner;
    bool abb = false;
    int32_t rc = client.Connect(port, timeout_ms, banner, abb);
    if (rc == 0) {
        copy_utf8_safe(out_banner, banner_capacity, banner);
        if (out_supports_abb_exec) *out_supports_abb_exec = abb ? 1 : 0;
    }
    return rc;
}

extern "C" WAR_CPP_API int32_t war_adb_exec(
    uint16_t port,
    const uint8_t* service_utf8,
    uint32_t service_len,
    uint32_t timeout_ms,
    char* out_text,
    uint32_t out_capacity) {
    if (!service_utf8 || service_len == 0) return ERROR_INVALID_PARAMETER;
    war::adb::AdbClient client;
    std::string banner;
    bool abb = false;
    int32_t rc = client.Connect(port, std::min<uint32_t>(timeout_ms, 5000u), banner, abb);
    if (rc != 0) return rc;

    std::string spec(reinterpret_cast<const char*>(service_utf8), service_len);
    auto res = client.RunCommand(spec, timeout_ms, &g_adb_cancel);
    copy_utf8_safe(out_text, out_capacity, res.output);
    return res.error_code;
}

extern "C" WAR_CPP_API int32_t war_adb_install_apk(
    uint16_t port,
    const wchar_t* apk_path,
    int32_t replace_existing,
    uint32_t timeout_ms,
    war_progress_cb progress_cb,
    void* user_data,
    char* out_text,
    uint32_t out_capacity) {
    if (!apk_path || !apk_path[0]) return ERROR_INVALID_PARAMETER;
    uint64_t file_size = 0;
    if (!get_file_size(apk_path, file_size)) return ERROR_FILE_NOT_FOUND;

    war::adb::AdbClient client;
    std::string banner;
    bool abb = false;
    int32_t rc = client.Connect(port, 5000u, banner, abb);
    if (rc != 0) return rc;

    std::string size_str = std::to_string(file_size);
    std::string service;
    if (abb) {
        /* Exact format parsed by Tinydroid core/src/adb/mod.rs:403 + droid.rs:107-110 */
        service.assign("abb_exec:package");
        service.push_back('\0');
        service.append("install");
        if (replace_existing) {
            service.push_back('\0');
            service.append("-r");
        }
        service.push_back('\0');
        service.append("-S");
        service.push_back('\0');
        service.append(size_str);
    } else {
        service = std::string("exec:cmd package install") +
                  (replace_existing ? " -r" : "") +
                  " -S " + size_str;
    }

    std::string utf8_path = wide_to_utf8(apk_path);
    auto res = client.RunStream(
        service,
        utf8_path,
        file_size,
        timeout_ms,
        &g_adb_cancel,
        [progress_cb, user_data](uint64_t sent, uint64_t total) {
            if (progress_cb) progress_cb(sent, total, user_data);
        });
    copy_utf8_safe(out_text, out_capacity, res.output);
    return res.error_code;
}

extern "C" WAR_CPP_API int32_t war_adb_install_split_apks(
    uint16_t port,
    const wchar_t* const* apk_paths,
    uint32_t apk_count,
    int32_t replace_existing,
    uint32_t timeout_ms,
    war_progress_cb progress_cb,
    void* user_data,
    char* out_text,
    uint32_t out_capacity) {
    if (!apk_paths || apk_count == 0) return ERROR_INVALID_PARAMETER;

    std::vector<uint64_t> sizes(apk_count, 0);
    uint64_t total_all = 0;
    for (uint32_t i = 0; i < apk_count; ++i) {
        if (!apk_paths[i] || !get_file_size(apk_paths[i], sizes[i])) {
            return ERROR_FILE_NOT_FOUND;
        }
        total_all += sizes[i];
    }

    war::adb::AdbClient client;
    std::string banner;
    bool abb = false;
    int32_t rc = client.Connect(port, 5000u, banner, abb);
    if (rc != 0) return rc;

    std::string create_spec;
    if (abb) {
        create_spec.assign("abb_exec:package");
        create_spec.push_back('\0');
        create_spec.append("install-create");
        if (replace_existing) {
            create_spec.push_back('\0');
            create_spec.append("-r");
        }
        create_spec.push_back('\0');
        create_spec.append("-S");
        create_spec.push_back('\0');
        create_spec.append(std::to_string(total_all));
    } else {
        create_spec = std::string("exec:cmd package install-create") +
                      (replace_existing ? " -r" : "") +
                      " -S " + std::to_string(total_all);
    }

    auto create_res = client.RunCommand(create_spec, 15000u, &g_adb_cancel);
    if (create_res.error_code != 0) {
        copy_utf8_safe(out_text, out_capacity, create_res.output);
        return create_res.error_code;
    }

    std::string session_id = extract_session_id(create_res.output);
    if (session_id.empty()) {
        copy_utf8_safe(out_text, out_capacity, create_res.output);
        return ERROR_INVALID_DATA;
    }

    auto abandon = [&]() {
        std::string spec;
        if (abb) {
            spec.assign("abb_exec:package");
            spec.push_back('\0');
            spec.append("install-abandon");
            spec.push_back('\0');
            spec.append(session_id);
        } else {
            spec = "exec:cmd package install-abandon " + session_id;
        }
        (void)client.RunCommand(spec, 5000u, nullptr);
    };

    uint64_t sent_before = 0;
    for (uint32_t i = 0; i < apk_count; ++i) {
        std::string part_name = "split_" + std::to_string(i) + ".apk";
        std::string write_spec;
        if (abb) {
            write_spec.assign("abb_exec:package");
            write_spec.push_back('\0');
            write_spec.append("install-write");
            write_spec.push_back('\0');
            write_spec.append("-S");
            write_spec.push_back('\0');
            write_spec.append(std::to_string(sizes[i]));
            write_spec.push_back('\0');
            write_spec.append(session_id);
            write_spec.push_back('\0');
            write_spec.append(part_name);
        } else {
            write_spec = "exec:cmd package install-write -S " + std::to_string(sizes[i]) +
                         " " + session_id + " " + part_name;
        }

        std::string utf8_path = wide_to_utf8(apk_paths[i]);
        auto w_res = client.RunStream(
            write_spec,
            utf8_path,
            sizes[i],
            timeout_ms,
            &g_adb_cancel,
            [progress_cb, user_data, sent_before, total_all](uint64_t sent_part, uint64_t) {
                if (progress_cb) progress_cb(sent_before + sent_part, total_all, user_data);
            });
        if (w_res.error_code != 0 || w_res.output.find("Success") == std::string::npos) {
            abandon();
            copy_utf8_safe(out_text, out_capacity, w_res.output);
            return w_res.error_code != 0 ? w_res.error_code : ERROR_GEN_FAILURE;
        }
        sent_before += sizes[i];
    }

    std::string commit_spec;
    if (abb) {
        commit_spec.assign("abb_exec:package");
        commit_spec.push_back('\0');
        commit_spec.append("install-commit");
        commit_spec.push_back('\0');
        commit_spec.append(session_id);
    } else {
        commit_spec = "exec:cmd package install-commit " + session_id;
    }
    auto c_res = client.RunCommand(commit_spec, timeout_ms, &g_adb_cancel);
    copy_utf8_safe(out_text, out_capacity, c_res.output);
    return c_res.error_code;
}
