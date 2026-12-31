/*
 * store.exe - Tiny standalone native Win32 launcher for WAR's Aurora Store integration.
 *
 * Launches "<same folder>\WAR.exe" --aurora (forwarding any extra CLI arguments)
 * via CreateProcessW without a shell or console window, then exits immediately.
 * Memory footprint when idle: 0 MB (does not remain running).
 */

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>

static void show_error(const wchar_t* msg) {
    MessageBoxW(NULL, msg, L"WAR Store Launcher", MB_ICONERROR | MB_OK);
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

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShowCmd) {
    (void)hInst;
    (void)hPrev;
    (void)lpCmdLine;
    (void)nShowCmd;

    wchar_t self_path[MAX_PATH];
    DWORD self_len = GetModuleFileNameW(NULL, self_path, MAX_PATH);
    if (self_len == 0 || self_len >= MAX_PATH) {
        show_error(L"Could not determine store.exe path.");
        return 1;
    }

    wchar_t dir_path[MAX_PATH];
    wcscpy_s(dir_path, MAX_PATH, self_path);
    wchar_t* last_slash = wcsrchr(dir_path, L'\\');
    if (!last_slash) {
        show_error(L"Invalid store.exe directory.");
        return 1;
    }
    *last_slash = L'\0';

    wchar_t war_exe[MAX_PATH];
    if (swprintf_s(war_exe, MAX_PATH, L"%ls\\WAR.exe", dir_path) < 0) {
        show_error(L"Path to WAR.exe is too long.");
        return 1;
    }

    DWORD attrs = GetFileAttributesW(war_exe);
    if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        wchar_t err[MAX_PATH + 128];
        swprintf_s(
            err,
            MAX_PATH + 128,
            L"WAR.exe was not found next to store.exe.\n\nExpected:\n%ls",
            war_exe);
        show_error(err);
        return 1;
    }

    wchar_t cmd_line[4096];
    cmd_line[0] = L'\0';
    append_quoted_arg(cmd_line, 4096, war_exe);
    wcsncat(cmd_line, L" --aurora", 4096 - wcslen(cmd_line) - 1);

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (argv) {
        for (int i = 1; i < argc; ++i) {
            size_t cur = wcslen(cmd_line);
            if (cur + 2 >= 4096) break;
            cmd_line[cur++] = L' ';
            cmd_line[cur] = L'\0';
            append_quoted_arg(cmd_line, 4096, argv[i]);
        }
        LocalFree(argv);
    }

    STARTUPINFOW si;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi;
    ZeroMemory(&pi, sizeof(pi));

    if (!CreateProcessW(
            war_exe,
            cmd_line,
            NULL,
            NULL,
            FALSE,
            CREATE_UNICODE_ENVIRONMENT,
            NULL,
            dir_path,
            &si,
            &pi)) {
        DWORD err_code = GetLastError();
        wchar_t err[256];
        swprintf_s(err, 256, L"Failed to launch WAR.exe --aurora (Win32 error %lu).", (unsigned long)err_code);
        show_error(err);
        return 1;
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 0;
}
