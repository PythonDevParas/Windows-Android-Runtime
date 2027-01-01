/*
 * war-window.exe - Ultra-lightweight Win32 window title & icon brander for WAR.
 *
 * Applies the real Android app name and extracted .ico icon to the live
 * Tinydroid window (window class "Tinydroid"), keeps the title updated when
 * Tinydroid refreshes its RAM counter, tracks window handoff across app-switch
 * restarts, and exits immediately once the window closes or another app launches.
 *
 * Memory footprint: ~1 MB RSS, 0% CPU while sleeping on kernel event.
 */

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <wchar.h>
#include <string.h>
#include <stdlib.h>

#define STOP_EVENT_NAME L"Local\\WAR.WindowKeeper.Stop"
#define TINYDROID_CLASS L"Tinydroid"

typedef UINT (WINAPI *GetDpiForWindowFn)(HWND);

static UINT get_window_dpi(HWND hwnd) {
    static GetDpiForWindowFn fn = NULL;
    static int resolved = 0;
    if (!resolved) {
        resolved = 1;
        HMODULE u32 = GetModuleHandleW(L"user32.dll");
        if (u32) {
            FARPROC p = GetProcAddress(u32, "GetDpiForWindow");
            if (p) {
                memcpy(&fn, &p, sizeof(fn));
            }
        }
    }
    if (fn && hwnd) {
        UINT dpi = fn(hwnd);
        if (dpi >= 48 && dpi <= 480) return dpi;
    }
    HDC dc = GetDC(hwnd);
    UINT dpi = dc ? (UINT)GetDeviceCaps(dc, LOGPIXELSY) : 96;
    if (dc) ReleaseDC(hwnd, dc);
    return dpi >= 48 ? dpi : 96;
}

typedef struct rgn_state {
    HWND hwnd;
    int win_w;
    int win_h;
    int rgn_bottom;
    int fullscreen;
} rgn_state_t;

/* Clips away Tinydroid's bottom control bar (exact height: 44 * dpi / 96,
   verified from zhinea/tinydroid host/src/win/window.rs) while preserving the
   entire Android display area and restoring full region in F11 fullscreen. */
static void update_bottom_bar_clip(HWND hwnd, rgn_state_t* st) {
    if (!hwnd || !IsWindow(hwnd) || IsIconic(hwnd)) return;

    /* Avoid re-clipping while the user is dragging or resizing the window. */
    if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0) return;

    LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    int is_fullscreen = ((style & WS_CAPTION) == 0);

    if (is_fullscreen) {
        if (st->hwnd != hwnd || !st->fullscreen) {
            SetWindowRgn(hwnd, NULL, TRUE);
            st->hwnd = hwnd;
            st->fullscreen = 1;
            st->win_w = 0;
            st->win_h = 0;
            st->rgn_bottom = 0;
        }
        return;
    }

    RECT wr, cr;
    if (!GetWindowRect(hwnd, &wr) || !GetClientRect(hwnd, &cr)) return;
    int win_w = wr.right - wr.left;
    int win_h = wr.bottom - wr.top;
    if (win_w <= 0 || win_h <= 0 || cr.bottom <= 0) return;

    UINT dpi = get_window_dpi(hwnd);
    int bar_h = 44 * (int)dpi / 96;
    if (cr.bottom <= bar_h + 32) return;

    POINT br = { cr.right, cr.bottom - bar_h };
    ClientToScreen(hwnd, &br);
    int rgn_bottom = br.y - wr.top;
    if (rgn_bottom <= 40 || rgn_bottom >= win_h) return;

    if (st->hwnd == hwnd && !st->fullscreen &&
        st->win_w == win_w && st->win_h == win_h &&
        st->rgn_bottom == rgn_bottom) {
        return;
    }

    /* SetWindowRgn takes ownership of the HRGN on success. */
    HRGN rgn = CreateRectRgn(0, 0, win_w, rgn_bottom);
    if (rgn) {
        if (SetWindowRgn(hwnd, rgn, TRUE) != 0) {
            st->hwnd = hwnd;
            st->fullscreen = 0;
            st->win_w = win_w;
            st->win_h = win_h;
            st->rgn_bottom = rgn_bottom;
        } else {
            DeleteObject(rgn);
        }
    }
}

static void signal_previous_keeper(HANDLE stop_event) {
    if (stop_event) {
        SetEvent(stop_event);
        Sleep(260);
        ResetEvent(stop_event);
    }
}

static void stop_active_keeper_only(void) {
    HANDLE stop_event = OpenEventW(EVENT_MODIFY_STATE, FALSE, STOP_EVENT_NAME);
    if (stop_event) {
        SetEvent(stop_event);
        CloseHandle(stop_event);
    }
}

static int is_pid_alive(DWORD pid) {
    if (pid == 0) return 0;
    HANDLE hp = OpenProcess(SYNCHRONIZE, FALSE, pid);
    if (!hp) return 0;
    DWORD w = WaitForSingleObject(hp, 0);
    CloseHandle(hp);
    return w == WAIT_TIMEOUT ? 1 : 0;
}

static void send_icon_safe(HWND hwnd, WPARAM slot, HICON icon) {
    if (!hwnd || !icon || !IsWindow(hwnd)) return;
    DWORD_PTR ignored = 0;
    SendMessageTimeoutW(hwnd, WM_SETICON, slot, (LPARAM)icon, SMTO_ABORTIFHUNG | SMTO_NORMAL, 250, &ignored);
}

static int window_has_icon(HWND hwnd, WPARAM slot) {
    if (!hwnd || !IsWindow(hwnd)) return 0;
    DWORD_PTR res = 0;
    if (!SendMessageTimeoutW(hwnd, WM_GETICON, slot, 0, SMTO_ABORTIFHUNG | SMTO_NORMAL, 200, &res)) {
        return 1; /* Window busy/hung: avoid spamming WM_SETICON. */
    }
    return res != 0;
}

static void load_fallback_war_icons(HICON* out_big, HICON* out_small) {
    wchar_t self_path[MAX_PATH];
    if (GetModuleFileNameW(NULL, self_path, MAX_PATH) == 0) return;
    wchar_t* slash = wcsrchr(self_path, L'\\');
    if (!slash) return;
    *slash = L'\0';
    wchar_t war_exe[MAX_PATH];
    if (swprintf_s(war_exe, MAX_PATH, L"%ls\\WAR.exe", self_path) < 0) return;
    HICON big = NULL;
    HICON sm = NULL;
    if (ExtractIconExW(war_exe, 0, &big, &sm, 1) > 0) {
        if (out_big && !*out_big) *out_big = big;
        else if (big) DestroyIcon(big);
        if (out_small && !*out_small) *out_small = sm;
        else if (sm) DestroyIcon(sm);
    }
}

static HWND find_tinydroid_window(void) {
    HWND hwnd = NULL;
    HWND fallback = NULL;
    while ((hwnd = FindWindowExW(NULL, hwnd, TINYDROID_CLASS, NULL)) != NULL) {
        if (IsWindowVisible(hwnd)) {
            return hwnd;
        }
        fallback = hwnd;
    }
    return fallback;
}

static void apply_branding(HWND hwnd, const wchar_t* title, HICON icon_big, HICON icon_small) {
    if (!hwnd || !IsWindow(hwnd)) return;

    if (title && title[0]) {
        wchar_t current[256];
        current[0] = L'\0';
        DWORD_PTR len_out = 0;
        if (SendMessageTimeoutW(hwnd, WM_GETTEXT, 256, (LPARAM)current,
                                SMTO_ABORTIFHUNG | SMTO_NORMAL, 200, &len_out)) {
            if (wcscmp(current, title) != 0) {
                DWORD_PTR ignored = 0;
                SendMessageTimeoutW(hwnd, WM_SETTEXT, 0, (LPARAM)title,
                                    SMTO_ABORTIFHUNG | SMTO_NORMAL, 250, &ignored);
            }
        }
    }

    if (icon_big) {
        send_icon_safe(hwnd, ICON_BIG, icon_big);
    }
    if (icon_small) {
        send_icon_safe(hwnd, ICON_SMALL, icon_small);
    }
}

static void trigger_ai_keymap(const wchar_t* package_name) {
    wchar_t self_path[MAX_PATH];
    if (GetModuleFileNameW(NULL, self_path, MAX_PATH) == 0) return;
    wchar_t* slash = wcsrchr(self_path, L'\\');
    if (!slash) return;
    *slash = L'\0';

    wchar_t war_exe[MAX_PATH];
    if (swprintf_s(war_exe, MAX_PATH, L"%ls\\WAR.exe", self_path) < 0) return;
    DWORD attrs = GetFileAttributesW(war_exe);
    if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) return;

    wchar_t cmd[1024];
    if (package_name && package_name[0] != L'\0') {
        swprintf_s(cmd, 1024, L"\"%ls\" --ai-keymap \"%ls\" --from-hotkey", war_exe, package_name);
    } else {
        swprintf_s(cmd, 1024, L"\"%ls\" --ai-keymap --from-hotkey", war_exe);
    }

    STARTUPINFOW si;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi;
    ZeroMemory(&pi, sizeof(pi));

    if (CreateProcessW(war_exe, cmd, NULL, NULL, FALSE, CREATE_UNICODE_ENVIRONMENT, NULL, self_path, &si, &pi)) {
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShowCmd) {
    (void)hInst;
    (void)hPrev;
    (void)lpCmdLine;
    (void)nShowCmd;

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv || argc < 2) {
        if (argv) LocalFree(argv);
        return 1;
    }

    /* Optional one-shot mode: war-window.exe --hide */
    if (wcscmp(argv[1], L"--hide") == 0) {
        HWND hwnd = NULL;
        while ((hwnd = FindWindowExW(NULL, hwnd, TINYDROID_CLASS, NULL)) != NULL) {
            ShowWindow(hwnd, SW_MINIMIZE);
        }
        LocalFree(argv);
        return 0;
    }

    /* Optional one-shot mode: war-window.exe --stop (cleanly stop background brander) */
    if (wcscmp(argv[1], L"--stop") == 0) {
        stop_active_keeper_only();
        LocalFree(argv);
        return 0;
    }

    /* Optional one-shot mode: war-window.exe --close (close runtime window + stop brander) */
    if (wcscmp(argv[1], L"--close") == 0) {
        stop_active_keeper_only();
        HWND hwnd = NULL;
        while ((hwnd = FindWindowExW(NULL, hwnd, TINYDROID_CLASS, NULL)) != NULL) {
            PostMessageW(hwnd, WM_CLOSE, 0, 0);
        }
        LocalFree(argv);
        return 0;
    }

    int hotkey_only = (wcscmp(argv[1], L"--hotkey-only") == 0);
    const wchar_t* app_title = hotkey_only ? NULL : argv[1];
    const wchar_t* icon_path = (!hotkey_only && argc >= 3 && argv[2][0] != L'\0') ? argv[2] : NULL;
    DWORD initial_wait_ms = hotkey_only
        ? ((argc >= 3) ? (DWORD)(_wtoi(argv[2]) * 1000) : 25000)
        : ((argc >= 4) ? (DWORD)(_wtoi(argv[3]) * 1000) : 25000);
    const wchar_t* package_name = (!hotkey_only && argc >= 5 && argv[4][0] != L'\0') ? argv[4] : NULL;
    if (initial_wait_ms < 3000) initial_wait_ms = 25000;

    /* Never steal CPU from the game or Windows DWM. */
    SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);

    HANDLE stop_event = CreateEventW(NULL, TRUE, FALSE, STOP_EVENT_NAME);
    if (stop_event && GetLastError() == ERROR_ALREADY_EXISTS) {
        signal_previous_keeper(stop_event);
    }

    HICON icon_big = NULL;
    HICON icon_small = NULL;
    if (!hotkey_only) {
        if (icon_path) {
            int cx_big = GetSystemMetrics(SM_CXICON);
            int cy_big = GetSystemMetrics(SM_CYICON);
            int cx_sm = GetSystemMetrics(SM_CXSMICON);
            int cy_sm = GetSystemMetrics(SM_CYSMICON);
            icon_big = (HICON)LoadImageW(NULL, icon_path, IMAGE_ICON, cx_big, cy_big, LR_LOADFROMFILE);
            icon_small = (HICON)LoadImageW(NULL, icon_path, IMAGE_ICON, cx_sm, cy_sm, LR_LOADFROMFILE);
        }
        if (!icon_big || !icon_small) {
            load_fallback_war_icons(&icon_big, &icon_small);
        }
    }

    ULONGLONG start_tick = GetTickCount64();
    ULONGLONG last_seen_tick = 0;
    ULONGLONG last_f1_trigger_tick = 0;
    int f1_was_down = 0;
    HWND last_hwnd = NULL;
    DWORD owner_pid = 0;
    int seen_once = 0;
    int brought_to_front = 0;
    rgn_state_t rgn_state;
    memset(&rgn_state, 0, sizeof(rgn_state));

    while (1) {
        if (stop_event && WaitForSingleObject(stop_event, 0) == WAIT_OBJECT_0) {
            break;
        }

        HWND hwnd = find_tinydroid_window();
        ULONGLONG now = GetTickCount64();

        if (hwnd != NULL) {
            int is_new_window = (hwnd != last_hwnd);
            last_hwnd = hwnd;
            last_seen_tick = now;
            seen_once = 1;
            GetWindowThreadProcessId(hwnd, &owner_pid);

            if (!hotkey_only) {
                if (!brought_to_front || is_new_window) {
                    /* Only restore/focus on initial launch so user can minimize freely afterward. */
                    if (!brought_to_front) {
                        ShowWindow(hwnd, SW_RESTORE);
                        BringWindowToTop(hwnd);
                        SetForegroundWindow(hwnd);
                        brought_to_front = 1;
                    }
                    send_icon_safe(hwnd, ICON_BIG, icon_big);
                    send_icon_safe(hwnd, ICON_SMALL, icon_small);
                }

                HICON reapply_big = (!is_new_window && !window_has_icon(hwnd, ICON_BIG)) ? icon_big : NULL;
                HICON reapply_sm = (!is_new_window && !window_has_icon(hwnd, ICON_SMALL)) ? icon_small : NULL;
                apply_branding(hwnd, app_title, reapply_big, reapply_sm);
                update_bottom_bar_clip(hwnd, &rgn_state);
            }

            /* F1 AI keymap shortcut: active ONLY when the Tinydroid game window is focused. */
            if (GetForegroundWindow() == hwnd) {
                int f1_down = (GetAsyncKeyState(VK_F1) & 0x8000) != 0;
                if (f1_down && !f1_was_down && (now - last_f1_trigger_tick) > 4000) {
                    last_f1_trigger_tick = now;
                    trigger_ai_keymap(package_name);
                }
                f1_was_down = f1_down;
            } else {
                f1_was_down = 0;
            }
        } else {
            if (!seen_once && (now - start_tick) > initial_wait_ms) {
                break;
            }
            /* Allow up to 6s gap for Tinydroid's app-switch process handoff. */
            if (seen_once && (now - last_seen_tick) > 6000 && !is_pid_alive(owner_pid)) {
                break;
            }
            /* Even if the owning process is hung without a window, exit after 15s grace. */
            if (seen_once && (now - last_seen_tick) > 15000) {
                break;
            }
        }

        DWORD wait_ms = (hwnd != NULL && GetForegroundWindow() == hwnd) ? 60 : 200;
        if (stop_event) {
            if (WaitForSingleObject(stop_event, wait_ms) == WAIT_OBJECT_0) {
                break;
            }
        } else {
            Sleep(wait_ms);
        }
    }

    if (icon_big) DestroyIcon(icon_big);
    if (icon_small) DestroyIcon(icon_small);
    if (stop_event) CloseHandle(stop_event);
    LocalFree(argv);
    return 0;
}
