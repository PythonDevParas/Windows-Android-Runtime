#define WIN32_LEAN_AND_MEAN
#ifndef WAR_NATIVE_EXPORTS
#define WAR_NATIVE_EXPORTS
#endif

#include "AuroraBackend.h"

#include <windows.h>
#include <winhttp.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <string>
#include <vector>

namespace {

// Official AuroraOSS release certificate SHA-256 fingerprint (from https://auroraoss.com/)
constexpr char kPinnedAuroraCertSha256[] =
    "4C626157AD02BDA3401A7263555F68A79663FC3E13A4D4369A12570941AA280F";

constexpr uint64_t kMaxAuroraApkBytes = 64ULL * 1024ULL * 1024ULL; // 64 MiB safety cap

std::atomic<bool> g_aurora_cancel{false};

void set_werr(wchar_t* dst, uint32_t cap, const wchar_t* msg) {
    if (!dst || cap == 0) return;
    size_t len = wcslen(msg);
    if (len >= cap) len = cap - 1;
    wmemcpy(dst, msg, len);
    dst[len] = L'\0';
}

void copy_ascii(char* dst, uint32_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    size_t n = std::min<size_t>(src.size(), cap - 1);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

std::wstring utf8_to_wide(const std::string& s) {
    if (s.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), needed);
    return out;
}

bool is_allowed_official_host(const std::wstring& host) {
    std::wstring low = host;
    for (auto& ch : low) {
        if (ch >= L'A' && ch <= L'Z') ch = static_cast<wchar_t>(ch - L'A' + L'a');
    }
    return low == L"auroraoss.com" ||
           low == L"www.auroraoss.com" ||
           low == L"gitlab.com";
}

bool crack_official_https_url(const std::wstring& url, std::wstring& out_host, std::wstring& out_path, INTERNET_PORT& out_port) {
    URL_COMPONENTS uc{};
    uc.dwStructSize = sizeof(uc);
    wchar_t host_buf[256]{};
    wchar_t path_buf[2048]{};
    wchar_t extra_buf[1024]{};
    uc.lpszHostName = host_buf;
    uc.dwHostNameLength = 256;
    uc.lpszUrlPath = path_buf;
    uc.dwUrlPathLength = 2048;
    uc.lpszExtraInfo = extra_buf;
    uc.dwExtraInfoLength = 1024;
    if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc)) return false;
    if (uc.nScheme != INTERNET_SCHEME_HTTPS) return false;
    out_host.assign(host_buf);
    if (!is_allowed_official_host(out_host)) return false;
    out_path.assign(path_buf);
    out_path.append(extra_buf);
    out_port = uc.nPort;
    return true;
}

bool is_valid_version_tag(const std::string& tag) {
    if (tag.empty() || tag.size() > 32) return false;
    bool has_digit = false;
    for (char c : tag) {
        if (c >= '0' && c <= '9') { has_digit = true; continue; }
        if (c == '.') continue;
        return false;
    }
    return has_digit;
}

/* Extracts first "tag_name":"..." value from GitLab releases JSON cleanly. */
std::string extract_json_string_field(const std::string& json, const std::string& key) {
    std::string needle = "\"" + key + "\"";
    auto kpos = json.find(needle);
    if (kpos == std::string::npos) return {};
    auto colon = json.find(':', kpos + needle.size());
    if (colon == std::string::npos) return {};
    auto q1 = json.find('"', colon + 1);
    if (q1 == std::string::npos) return {};
    auto q2 = json.find('"', q1 + 1);
    if (q2 == std::string::npos) return {};
    return json.substr(q1 + 1, q2 - q1 - 1);
}

bool http_get_to_string(const std::wstring& url, std::string& out_body, wchar_t* out_error, uint32_t err_cap) {
    std::wstring host, path;
    INTERNET_PORT port = INTERNET_DEFAULT_HTTPS_PORT;
    if (!crack_official_https_url(url, host, path, port)) {
        set_werr(out_error, err_cap, L"Refused non-official or non-HTTPS Aurora URL.");
        return false;
    }

    HINTERNET ses = WinHttpOpen(L"WAR-AuroraClient/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!ses) {
        set_werr(out_error, err_cap, L"Failed to initialize WinHTTP session.");
        return false;
    }
    WinHttpSetTimeouts(ses, 10000, 10000, 15000, 15000);

    HINTERNET conn = WinHttpConnect(ses, host.c_str(), port, 0);
    if (!conn) {
        WinHttpCloseHandle(ses);
        set_werr(out_error, err_cap, L"Could not connect to official Aurora Store server.");
        return false;
    }

    HINTERNET req = WinHttpOpenRequest(conn, L"GET", path.c_str(), nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    bool ok = false;
    if (req) {
        if (WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
            WinHttpReceiveResponse(req, nullptr)) {
            DWORD status = 0, sz = sizeof(status);
            WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &status, &sz, WINHTTP_NO_HEADER_INDEX);
            if (status >= 200 && status < 300) {
                out_body.clear();
                std::vector<char> buf(16384);
                DWORD avail = 0;
                ok = true;
                while (WinHttpQueryDataAvailable(req, &avail) && avail > 0) {
                    if (g_aurora_cancel.load()) { ok = false; break; }
                    DWORD to_read = std::min<DWORD>(avail, static_cast<DWORD>(buf.size()));
                    DWORD got = 0;
                    if (!WinHttpReadData(req, buf.data(), to_read, &got) || got == 0) break;
                    if (out_body.size() + got > 2 * 1024 * 1024) { ok = false; break; }
                    out_body.append(buf.data(), got);
                }
            } else {
                set_werr(out_error, err_cap, L"Official Aurora Store server returned an unexpected HTTP status.");
            }
        } else {
            set_werr(out_error, err_cap, L"Network request to official Aurora Store server failed.");
        }
        WinHttpCloseHandle(req);
    }
    WinHttpCloseHandle(conn);
    WinHttpCloseHandle(ses);
    return ok;
}

} // namespace

extern "C" WAR_CPP_API void war_aurora_get_pinned_cert_sha256(char* out_hex, uint32_t out_capacity) {
    copy_ascii(out_hex, out_capacity, kPinnedAuroraCertSha256);
}

extern "C" WAR_CPP_API void war_aurora_request_cancel(void) {
    g_aurora_cancel.store(true);
}

extern "C" WAR_CPP_API void war_aurora_reset_cancel(void) {
    g_aurora_cancel.store(false);
}

extern "C" WAR_CPP_API int32_t war_aurora_fetch_latest_release(
    char* out_version,
    uint32_t version_capacity,
    char* out_download_url,
    uint32_t url_capacity,
    wchar_t* out_error,
    uint32_t error_capacity) {
    if (out_version && version_capacity > 0) out_version[0] = '\0';
    if (out_download_url && url_capacity > 0) out_download_url[0] = '\0';
    if (out_error && error_capacity > 0) out_error[0] = L'\0';

    std::string body;
    if (!http_get_to_string(
            L"https://gitlab.com/api/v4/projects/AuroraOSS%2FAuroraStore/releases?per_page=1",
            body, out_error, error_capacity)) {
        return ERROR_WINHTTP_CANNOT_CONNECT;
    }

    std::string tag = extract_json_string_field(body, "tag_name");
    if (!is_valid_version_tag(tag)) {
        set_werr(out_error, error_capacity, L"Could not parse a valid release version from AuroraOSS GitLab API.");
        return ERROR_INVALID_DATA;
    }

    std::string url = "https://auroraoss.com/downloads/AuroraStore/Release/AuroraStore-" + tag + ".apk";
    copy_ascii(out_version, version_capacity, tag);
    copy_ascii(out_download_url, url_capacity, url);
    return 0;
}

extern "C" WAR_CPP_API int32_t war_aurora_download_apk(
    const char* https_url_utf8,
    const wchar_t* dest_path,
    war_download_progress_cb progress_cb,
    void* user_data,
    wchar_t* out_error,
    uint32_t error_capacity) {
    if (out_error && error_capacity > 0) out_error[0] = L'\0';
    if (!https_url_utf8 || !https_url_utf8[0] || !dest_path || !dest_path[0]) {
        set_werr(out_error, error_capacity, L"Invalid download URL or destination path.");
        return ERROR_INVALID_PARAMETER;
    }

    std::wstring host, path;
    INTERNET_PORT port = INTERNET_DEFAULT_HTTPS_PORT;
    if (!crack_official_https_url(utf8_to_wide(https_url_utf8), host, path, port)) {
        set_werr(out_error, error_capacity, L"Download blocked: URL is not an official HTTPS AuroraOSS host.");
        return ERROR_ACCESS_DENIED;
    }

    HINTERNET ses = WinHttpOpen(L"WAR-AuroraClient/1.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (!ses) {
        set_werr(out_error, error_capacity, L"Failed to initialize WinHTTP session.");
        return ERROR_GEN_FAILURE;
    }
    WinHttpSetTimeouts(ses, 10000, 10000, 30000, 30000);

    HINTERNET conn = WinHttpConnect(ses, host.c_str(), port, 0);
    if (!conn) {
        WinHttpCloseHandle(ses);
        set_werr(out_error, error_capacity, L"Could not connect to official Aurora Store server.");
        return ERROR_WINHTTP_CANNOT_CONNECT;
    }

    HINTERNET req = WinHttpOpenRequest(conn, L"GET", path.c_str(), nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    if (!req) {
        WinHttpCloseHandle(conn);
        WinHttpCloseHandle(ses);
        set_werr(out_error, error_capacity, L"Could not create HTTPS download request.");
        return ERROR_GEN_FAILURE;
    }

    // Restrict redirects strictly to HTTPS on official hosts only.
    DWORD redir_policy = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
    WinHttpSetOption(req, WINHTTP_OPTION_REDIRECT_POLICY, &redir_policy, sizeof(redir_policy));

    int32_t result = ERROR_GEN_FAILURE;
    if (!WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
        !WinHttpReceiveResponse(req, nullptr)) {
        set_werr(out_error, error_capacity, L"Network error while downloading Aurora Store.");
        result = ERROR_WINHTTP_CANNOT_CONNECT;
    } else {
        DWORD status = 0, sz = sizeof(status);
        WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &status, &sz, WINHTTP_NO_HEADER_INDEX);

        // Verify final redirected URL stays on official AuroraOSS/GitLab HTTPS hosts.
        wchar_t final_url[2048]{};
        DWORD final_len = sizeof(final_url);
        if (WinHttpQueryOption(req, WINHTTP_OPTION_URL, final_url, &final_len)) {
            std::wstring fhost, fpath;
            INTERNET_PORT fport = 0;
            if (!crack_official_https_url(final_url, fhost, fpath, fport)) {
                set_werr(out_error, error_capacity, L"Download blocked: redirect left official AuroraOSS HTTPS hosts.");
                WinHttpCloseHandle(req);
                WinHttpCloseHandle(conn);
                WinHttpCloseHandle(ses);
                return ERROR_ACCESS_DENIED;
            }
        }

        if (status != 200) {
            set_werr(out_error, error_capacity, L"Official Aurora Store download returned HTTP error status.");
            result = ERROR_FILE_NOT_FOUND;
        } else {
            uint64_t total_bytes = 0;
            wchar_t cl_buf[64]{};
            DWORD cl_sz = sizeof(cl_buf);
            if (WinHttpQueryHeaders(req, WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_HEADER_NAME_BY_INDEX, cl_buf, &cl_sz, WINHTTP_NO_HEADER_INDEX)) {
                total_bytes = _wcstoui64(cl_buf, nullptr, 10);
            }
            if (total_bytes > kMaxAuroraApkBytes) {
                set_werr(out_error, error_capacity, L"Download aborted: Aurora Store APK exceeds safety size limit.");
                result = ERROR_FILE_TOO_LARGE;
            } else {
                HANDLE hFile = CreateFileW(dest_path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
                if (hFile == INVALID_HANDLE_VALUE) {
                    result = static_cast<int32_t>(GetLastError());
                    set_werr(out_error, error_capacity, L"Could not create temporary file for Aurora Store download (check disk space/permissions).");
                } else {
                    std::vector<uint8_t> buf(64 * 1024);
                    uint64_t received = 0;
                    DWORD avail = 0;
                    result = 0;
                    while (true) {
                        if (g_aurora_cancel.load()) {
                            result = ERROR_CANCELLED;
                            set_werr(out_error, error_capacity, L"Aurora Store download cancelled.");
                            break;
                        }
                        if (!WinHttpQueryDataAvailable(req, &avail)) {
                            result = ERROR_READ_FAULT;
                            set_werr(out_error, error_capacity, L"Download interrupted.");
                            break;
                        }
                        if (avail == 0) break;
                        DWORD to_read = std::min<DWORD>(avail, static_cast<DWORD>(buf.size()));
                        DWORD got = 0;
                        if (!WinHttpReadData(req, buf.data(), to_read, &got)) {
                            result = ERROR_READ_FAULT;
                            set_werr(out_error, error_capacity, L"Download interrupted.");
                            break;
                        }
                        if (got == 0) break;
                        received += got;
                        if (received > kMaxAuroraApkBytes) {
                            result = ERROR_FILE_TOO_LARGE;
                            set_werr(out_error, error_capacity, L"Download aborted: file exceeded safety size limit.");
                            break;
                        }
                        DWORD written = 0;
                        if (!WriteFile(hFile, buf.data(), got, &written, nullptr) || written != got) {
                            result = static_cast<int32_t>(GetLastError());
                            set_werr(out_error, error_capacity, L"Failed to write downloaded Aurora Store APK (insufficient storage?).");
                            break;
                        }
                        if (progress_cb) {
                            progress_cb(received, total_bytes, user_data);
                        }
                    }
                    CloseHandle(hFile);
                    if (result != 0) {
                        DeleteFileW(dest_path);
                    }
                }
            }
        }
    }

    WinHttpCloseHandle(req);
    WinHttpCloseHandle(conn);
    WinHttpCloseHandle(ses);
    return result;
}
