/*
 * WAR-FPS-Booster.exe - Lightweight standalone native Win32 launcher for WAR FPS optimization.
 *
 * Runs "WAR.exe --fps-boost --diagnose" to show real tinydroid.log frame bottlenecks and
 * free RAM / power plan status, then lets the user enable WAR's legitimate FPS optimizations
 * (game mode, --no-pack, 60 FPS cap, scaled internal resolution, AboveNormal priority,
 * optional High Performance power plan, and stale temp cleanup) with one click.
 *
 * Zero background residency and zero extra runtime dependencies.
 */

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>
#include <stdlib.h>
#include <string.h>

#define MAX_OUTPUT_BYTES 65536
#define MAX_CMD_CHARS 4096

static void show_info(const wchar_t* msg) {
    MessageBoxW(NULL, msg, L"WAR FPS Booster", MB_ICONINFORMATION | MB_OK);
}

static void show_error(const wchar_t* msg) {
    MessageBoxW(NULL, msg, L"WAR FPS Booster", MB_ICONERROR | MB_OK);
}

static void append_quoted_arg(wchar_t* dst, size_t cap, const wchar_t* arg) {
    size_t len = wcslen(dst);
    if (len + 4 >= cap) return;
    int needs_quote = (arg[0] == L'\0' || wcschr(arg, L' ') != NULL ||
                       wcschr(arg, L'\t') != NULL || wcschr(arg, L'"') != NULL);
    if (!needs_quote) {
        wcsncat(dst, arg, cap - len - 1);
        return;
    }
    dst[len++] = L'"';
    for (size_t i = 0; arg[i] != L'\0' && len + 2 < cap; ++i) {
        if (arg[i] == L'"') dst[len++] = L'\\';
        dst[len++] = arg[i];
    }
    if (len + 1 < cap) dst[len++] = L'"';
    dst[len] = L'\0';
}

static void append_raw(wchar_t* dst, size_t cap, const wchar_t* text) {
    size_t len = wcslen(dst);
    if (len + 1 >= cap) return;
    wcsncat(dst, text, cap - len - 1);
}

static int file_exists(const wchar_t* path) {
    DWORD attrs = GetFileAttributesW(path);
    return (attrs != INVALID_FILE_ATTRIBUTES) && ((attrs & FILE_ATTRIBUTE_DIRECTORY) == 0);
}

static int locate_war_exe(wchar_t* out_exe, size_t out_exe_cap, wchar_t* out_dir, size_t out_dir_cap) {
    wchar_t self_path[MAX_PATH];
    DWORD self_len = GetModuleFileNameW(NULL, self_path, MAX_PATH);
    if (self_len > 0 && self_len < MAX_PATH) {
        wchar_t* slash = wcsrchr(self_path, L'\\');
        if (slash) {
            *slash = L'\0';
            if (swprintf_s(out_exe, out_exe_cap, L"%ls\\WAR.exe", self_path) >= 0 && file_exists(out_exe)) {
                wcscpy_s(out_dir, out_dir_cap, self_path);
                return 1;
            }
        }
    }
    wchar_t local_app[MAX_PATH];
    DWORD env_len = GetEnvironmentVariableW(L"LOCALAPPDATA", local_app, MAX_PATH);
    if (env_len > 0 && env_len < MAX_PATH) {
        if (swprintf_s(out_dir, out_dir_cap, L"%ls\\Programs\\WAR", local_app) >= 0 &&
            swprintf_s(out_exe, out_exe_cap, L"%ls\\WAR.exe", out_dir) >= 0 &&
            file_exists(out_exe)) {
            return 1;
        }
    }
    return 0;
}

static int run_war_capture(
    const wchar_t* war_exe,
    const wchar_t* work_dir,
    wchar_t* cmd_line,
    DWORD* out_exit_code,
    wchar_t* out_text,
    size_t out_text_cap) {
    out_text[0] = L'\0';
    *out_exit_code = 1;

    SECURITY_ATTRIBUTES sa;
    ZeroMemory(&sa, sizeof(sa));
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = TRUE;

    HANDLE read_pipe = NULL, write_pipe = NULL;
    if (!CreatePipe(&read_pipe, &write_pipe, &sa, 0)) return 0;
    SetHandleInformation(read_pipe, HANDLE_FLAG_INHERIT, 0);

    STARTUPINFOW si;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = write_pipe;
    si.hStdError = write_pipe;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);

    PROCESS_INFORMATION pi;
    ZeroMemory(&pi, sizeof(pi));
    BOOL ok = CreateProcessW(war_exe, cmd_line, NULL, NULL, TRUE,
                             CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                             NULL, work_dir, &si, &pi);
    CloseHandle(write_pipe);
    if (!ok) {
        CloseHandle(read_pipe);
        return 0;
    }

    char* raw = (char*)calloc(MAX_OUTPUT_BYTES + 1, 1);
    size_t total = 0;
    if (raw) {
        char buf[4096];
        DWORD got = 0;
        while (ReadFile(read_pipe, buf, sizeof(buf), &got, NULL) && got > 0) {
            if (total < MAX_OUTPUT_BYTES) {
                size_t to_copy = (total + got > MAX_OUTPUT_BYTES) ? (MAX_OUTPUT_BYTES - total) : got;
                memcpy(raw + total, buf, to_copy);
                total += to_copy;
            }
        }
        raw[total] = '\0';
        int written = MultiByteToWideChar(CP_UTF8, 0, raw, (int)total, out_text, (int)(out_text_cap - 1));
        if (written > 0) out_text[written] = L'\0';
        free(raw);
    }

    CloseHandle(read_pipe);
    WaitForSingleObject(pi.hProcess, 30000);
    GetExitCodeProcess(pi.hProcess, out_exit_code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 1;
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShowCmd) {
    (void)hInst; (void)hPrev; (void)lpCmdLine; (void)nShowCmd;

    wchar_t war_exe[MAX_PATH], work_dir[MAX_PATH];
    if (!locate_war_exe(war_exe, MAX_PATH, work_dir, MAX_PATH)) {
        show_error(L"WAR.exe was not found next to WAR-FPS-Booster.exe or under %LOCALAPPDATA%\\Programs\\WAR.");
        return 1;
    }

    wchar_t* output = (wchar_t*)calloc(MAX_OUTPUT_BYTES + 1, sizeof(wchar_t));
    if (!output) return 1;

    wchar_t diag_cmd[MAX_CMD_CHARS];
    diag_cmd[0] = L'\0';
    append_quoted_arg(diag_cmd, MAX_CMD_CHARS, war_exe);
    append_raw(diag_cmd, MAX_CMD_CHARS, L" --fps-boost --diagnose");

    DWORD rc = 1;
    if (!run_war_capture(war_exe, work_dir, diag_cmd, &rc, output, MAX_OUTPUT_BYTES)) {
        free(output);
        show_error(L"Failed to run WAR.exe --fps-boost --diagnose.");
        return 1;
    }

    wchar_t* prompt = (wchar_t*)calloc(MAX_OUTPUT_BYTES + 512, sizeof(wchar_t));
    if (!prompt) { free(output); return 1; }
    swprintf_s(prompt, MAX_OUTPUT_BYTES + 512,
        L"%ls\n\nApply WAR FPS Boost now?\n"
        L"- Game mode ON, --no-pack ON, 60 FPS cap\n"
        L"- Resolution: 360x640 (640x360 landscape, -31%% pixels)\n"
        L"- Process priority: AboveNormal\n"
        L"- Clean stale WAR temp files\n"
        L"- Switch Windows to High Performance power plan\n\n"
        L"(Click No to leave settings unchanged.)",
        output);

    int choice = MessageBoxW(NULL, prompt, L"WAR FPS Booster", MB_ICONINFORMATION | MB_YESNO | MB_DEFBUTTON1);
    free(prompt);
    if (choice != IDYES) {
        free(output);
        return 0;
    }

    wchar_t apply_cmd[MAX_CMD_CHARS];
    apply_cmd[0] = L'\0';
    append_quoted_arg(apply_cmd, MAX_CMD_CHARS, war_exe);
    append_raw(apply_cmd, MAX_CMD_CHARS, L" --fps-boost --on --res balanced --priority above_normal --high-power --clean-temp --apply-live");

    if (!run_war_capture(war_exe, work_dir, apply_cmd, &rc, output, MAX_OUTPUT_BYTES) || rc != 0) {
        show_error(output[0] ? output : L"Failed to apply FPS Boost settings.");
        free(output);
        return 1;
    }

    show_info(output);
    free(output);
    return 0;
}
