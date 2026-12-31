#define WIN32_LEAN_AND_MEAN

#include "ProcessBridge.h"

#include <tlhelp32.h>

#include <algorithm>
#include <cwctype>

namespace war::proc {

namespace {

bool equals_ignore_case(const std::wstring& a, const std::wstring& b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        if (std::towlower(a[i]) != std::towlower(b[i])) return false;
    }
    return true;
}

struct EnumCloseCtx {
    DWORD pid;
    bool sent_close;
    HWND first_visible;
};

BOOL CALLBACK enum_close_proc(HWND hwnd, LPARAM lparam) {
    auto* ctx = reinterpret_cast<EnumCloseCtx*>(lparam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid == ctx->pid) {
        PostMessageW(hwnd, WM_CLOSE, 0, 0);
        ctx->sent_close = true;
    }
    return TRUE;
}

BOOL CALLBACK enum_find_visible_proc(HWND hwnd, LPARAM lparam) {
    auto* ctx = reinterpret_cast<EnumCloseCtx*>(lparam);
    DWORD wpid = 0;
    GetWindowThreadProcessId(hwnd, &wpid);
    if (wpid == ctx->pid && IsWindowVisible(hwnd)) {
        ctx->first_visible = hwnd;
        return FALSE;
    }
    return TRUE;
}

} // namespace

std::wstring QuoteArg(const std::wstring& arg) {
    if (!arg.empty() && arg.find_first_of(L" \t\n\v\"") == std::wstring::npos) {
        return arg;
    }
    std::wstring out;
    out.push_back(L'"');
    for (size_t i = 0;; ++i) {
        size_t backslashes = 0;
        while (i < arg.size() && arg[i] == L'\\') {
            ++i;
            ++backslashes;
        }
        if (i == arg.size()) {
            out.append(backslashes * 2, L'\\');
            break;
        } else if (arg[i] == L'"') {
            out.append(backslashes * 2 + 1, L'\\');
            out.push_back(L'"');
        } else {
            out.append(backslashes, L'\\');
            out.push_back(arg[i]);
        }
    }
    out.push_back(L'"');
    return out;
}

std::wstring BuildCommandLine(const std::wstring& exe_path, const std::vector<std::wstring>& args) {
    std::wstring cmd = QuoteArg(exe_path);
    for (const auto& a : args) {
        cmd.push_back(L' ');
        cmd.append(QuoteArg(a));
    }
    return cmd;
}

int32_t SpawnDetached(
    const std::wstring& exe_path,
    const std::vector<std::wstring>& args,
    const std::wstring& working_dir,
    uint32_t* out_pid) {
    if (out_pid) *out_pid = 0;
    if (exe_path.empty()) return ERROR_INVALID_PARAMETER;

    std::wstring cmd = BuildCommandLine(exe_path, args);
    std::vector<wchar_t> cmd_buf(cmd.begin(), cmd.end());
    cmd_buf.push_back(L'\0');

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    /* Start minimized/inactive so raw runtime UI stays out of the way during installation. */
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_SHOWMINNOACTIVE;
    PROCESS_INFORMATION pi{};

    LPCWSTR wd = working_dir.empty() ? nullptr : working_dir.c_str();
    /* CREATE_UNICODE_ENVIRONMENT ensures clean UTF-16 env propagation;
       explicit lpApplicationName prevents path ambiguity/hijacking. */
    BOOL ok = CreateProcessW(
        exe_path.c_str(),
        cmd_buf.data(),
        nullptr,
        nullptr,
        FALSE,
        CREATE_UNICODE_ENVIRONMENT,
        nullptr,
        wd,
        &si,
        &pi);
    if (!ok) {
        return static_cast<int32_t>(GetLastError());
    }

    if (out_pid) {
        *out_pid = static_cast<uint32_t>(pi.dwProcessId);
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 0;
}

std::vector<uint32_t> FindProcessesByPath(const std::wstring& exe_path) {
    std::vector<uint32_t> pids;
    if (exe_path.empty()) return pids;

    wchar_t norm_buf[32768];
    DWORD n = GetFullPathNameW(exe_path.c_str(), 32768, norm_buf, nullptr);
    std::wstring target = (n > 0 && n < 32768) ? std::wstring(norm_buf, n) : exe_path;

    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return pids;

    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    if (Process32FirstW(snap, &entry)) {
        do {
            HANDLE hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, entry.th32ProcessID);
            if (!hp) continue;
            wchar_t path_buf[32768];
            DWORD cap = 32768;
            if (QueryFullProcessImageNameW(hp, 0, path_buf, &cap)) {
                std::wstring actual(path_buf, cap);
                if (equals_ignore_case(actual, target)) {
                    pids.push_back(static_cast<uint32_t>(entry.th32ProcessID));
                }
            }
            CloseHandle(hp);
        } while (Process32NextW(snap, &entry));
    }
    CloseHandle(snap);
    return pids;
}

int32_t StopProcessGracefully(uint32_t pid, uint32_t timeout_ms, bool force_kill) {
    if (pid == 0) return ERROR_INVALID_PARAMETER;

    HANDLE hp = OpenProcess(SYNCHRONIZE | (force_kill ? PROCESS_TERMINATE : 0), FALSE, pid);
    if (!hp) {
        DWORD err = GetLastError();
        return (err == ERROR_INVALID_PARAMETER) ? 0 : static_cast<int32_t>(err);
    }

    EnumCloseCtx ctx{static_cast<DWORD>(pid), false, nullptr};
    EnumWindows(enum_close_proc, reinterpret_cast<LPARAM>(&ctx));

    DWORD wait = WaitForSingleObject(hp, timeout_ms);
    int32_t rc = 0;
    if (wait == WAIT_OBJECT_0) {
        rc = 0;
    } else if (wait == WAIT_TIMEOUT && force_kill) {
        if (!TerminateProcess(hp, 1)) {
            rc = static_cast<int32_t>(GetLastError());
        } else {
            WaitForSingleObject(hp, 3000);
            rc = 0;
        }
    } else {
        rc = ERROR_TIMEOUT;
    }

    CloseHandle(hp);
    return rc;
}

bool ActivateProcessWindow(uint32_t pid) {
    if (pid == 0) return false;
    EnumCloseCtx ctx{static_cast<DWORD>(pid), false, nullptr};
    EnumWindows(enum_find_visible_proc, reinterpret_cast<LPARAM>(&ctx));
    if (!ctx.first_visible) return false;
    if (IsIconic(ctx.first_visible)) {
        ShowWindow(ctx.first_visible, SW_RESTORE);
    }
    SetForegroundWindow(ctx.first_visible);
    return true;
}

} // namespace war::proc
