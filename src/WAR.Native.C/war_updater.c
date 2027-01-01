/*
 * WAR updater.exe - Lightweight standalone native Win32 updater launcher for WAR.
 *
 * Checks "<same folder>\WAR.exe" --update --check (fallback: %LOCALAPPDATA%\Programs\WAR\WAR.exe)
 * via a redirected pipe, shows a native Windows dialog with available updates, and on confirmation
 * invokes "WAR.exe --update --apply" to generate and launch %USERPROFILE%\.war.update\update.bat
 * (which preserves installed Android apps and user data), then exits immediately so no files are
 * locked while updating.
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
    MessageBoxW(NULL, msg, L"WAR Updater", MB_ICONINFORMATION | MB_OK);
}

static void show_error(const wchar_t* msg) {
    MessageBoxW(NULL, msg, L"WAR Updater", MB_ICONERROR | MB_OK);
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
    for (size_t i = 0; ; ++i) {
        size_t backslashes = 0;
        while (arg[i] == L'\\') {
            ++i;
            ++backslashes;
        }
        if (arg[i] == L'\0') {
            for (size_t b = 0; b < backslashes * 2 && len + 2 < cap; ++b) dst[len++] = L'\\';
            break;
        } else if (arg[i] == L'"') {
            for (size_t b = 0; b < backslashes * 2 + 1 && len + 2 < cap; ++b) dst[len++] = L'\\';
            if (len + 2 < cap) dst[len++] = L'"';
        } else {
            for (size_t b = 0; b < backslashes && len + 2 < cap; ++b) dst[len++] = L'\\';
            if (len + 2 < cap) dst[len++] = arg[i];
        }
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

    HANDLE read_pipe = NULL;
    HANDLE write_pipe = NULL;
    if (!CreatePipe(&read_pipe, &write_pipe, &sa, 0)) {
        return 0;
    }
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

    BOOL ok = CreateProcessW(
        war_exe,
        cmd_line,
        NULL,
        NULL,
        TRUE,
        CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
        NULL,
        work_dir,
        &si,
        &pi);

    CloseHandle(write_pipe);
    if (!ok) {
        DWORD err = GetLastError();
        CloseHandle(read_pipe);
        swprintf_s(out_text, out_text_cap, L"Failed to start WAR.exe (Win32 error %lu).", (unsigned long)err);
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
        if (written > 0) {
            out_text[written] = L'\0';
        } else if (total > 0) {
            MultiByteToWideChar(CP_ACP, 0, raw, (int)total, out_text, (int)(out_text_cap - 1));
            out_text[out_text_cap - 1] = L'\0';
        }
        free(raw);
    }

    CloseHandle(read_pipe);
    WaitForSingleObject(pi.hProcess, 60000);
    GetExitCodeProcess(pi.hProcess, out_exit_code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 1;
}

static int contains_ci(const wchar_t* haystack, const wchar_t* needle) {
    if (!haystack || !needle || !*needle) return 0;
    size_t nlen = wcslen(needle);
    for (const wchar_t* p = haystack; *p; ++p) {
        if (_wcsnicmp(p, needle, nlen) == 0) return 1;
    }
    return 0;
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShowCmd) {
    (void)hInst;
    (void)hPrev;
    (void)lpCmdLine;
    (void)nShowCmd;

    wchar_t war_exe[MAX_PATH];
    wchar_t work_dir[MAX_PATH];
    if (!locate_war_exe(war_exe, MAX_PATH, work_dir, MAX_PATH)) {
        show_error(
            L"WAR.exe was not found next to WAR updater.exe or under %LOCALAPPDATA%\\Programs\\WAR.\n\n"
            L"Place WAR updater.exe inside your WAR folder and try again.");
        return 1;
    }

    int check_only = 0;
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    wchar_t extra_args[1024];
    extra_args[0] = L'\0';
    if (argv) {
        for (int i = 1; i < argc; ++i) {
            if (_wcsicmp(argv[i], L"--check") == 0) {
                check_only = 1;
                continue;
            }
            if (_wcsicmp(argv[i], L"--apply") == 0 ||
                _wcsicmp(argv[i], L"--yes") == 0 ||
                _wcsicmp(argv[i], L"-y") == 0) {
                continue;
            }
            append_raw(extra_args, 1024, L" ");
            append_quoted_arg(extra_args, 1024, argv[i]);
        }
        LocalFree(argv);
    }

    wchar_t* output = (wchar_t*)calloc(MAX_OUTPUT_BYTES + 1, sizeof(wchar_t));
    if (!output) {
        show_error(L"Out of memory while checking for updates.");
        return 1;
    }

    wchar_t check_cmd[MAX_CMD_CHARS];
    check_cmd[0] = L'\0';
    append_quoted_arg(check_cmd, MAX_CMD_CHARS, war_exe);
    append_raw(check_cmd, MAX_CMD_CHARS, L" --update --check");
    append_raw(check_cmd, MAX_CMD_CHARS, extra_args);

    DWORD exit_code = 1;
    int started = run_war_capture(war_exe, work_dir, check_cmd, &exit_code, output, MAX_OUTPUT_BYTES);
    if (!started || exit_code != 0) {
        if (output[0] == L'\0') {
            show_error(L"Failed to check for WAR updates. Check your internet connection and try again.");
        } else {
            show_error(output);
        }
        free(output);
        return 1;
    }

    if (contains_ci(output, L"already up to date") || !contains_ci(output, L"Newer update(s) available")) {
        show_info(output[0] ? output : L"You are already up to date.");
        free(output);
        return 0;
    }

    if (check_only) {
        show_info(output);
        free(output);
        return 0;
    }

    wchar_t* prompt = (wchar_t*)calloc(MAX_OUTPUT_BYTES + 512, sizeof(wchar_t));
    if (!prompt) {
        free(output);
        show_error(L"Out of memory.");
        return 1;
    }
    swprintf_s(
        prompt,
        MAX_OUTPUT_BYTES + 512,
        L"%ls\nDownload and install the update now?\n\n"
        L"Your installed Android apps and user data will NOT be removed.",
        output);

    int choice = MessageBoxW(NULL, prompt, L"WAR Updater", MB_ICONINFORMATION | MB_YESNO | MB_DEFBUTTON1);
    free(prompt);
    if (choice != IDYES) {
        free(output);
        return 0;
    }

    wchar_t apply_cmd[MAX_CMD_CHARS];
    apply_cmd[0] = L'\0';
    append_quoted_arg(apply_cmd, MAX_CMD_CHARS, war_exe);
    append_raw(apply_cmd, MAX_CMD_CHARS, L" --update --apply");
    append_raw(apply_cmd, MAX_CMD_CHARS, extra_args);

    DWORD apply_code = 1;
    int apply_started = run_war_capture(war_exe, work_dir, apply_cmd, &apply_code, output, MAX_OUTPUT_BYTES);
    if (!apply_started || apply_code != 0) {
        show_error(output[0] ? output : L"Failed to launch WAR update script.");
        free(output);
        return 1;
    }

    free(output);
    return 0;
}
