#define WIN32_LEAN_AND_MEAN

#include "AdbClient.h"

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <algorithm>
#include <cstring>

namespace war::adb {

namespace {

inline SOCKET to_sock(uintptr_t s) { return static_cast<SOCKET>(s); }
inline uintptr_t from_sock(SOCKET s) { return static_cast<uintptr_t>(s); }

uint32_t read_u32_le(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

void write_u32_le(uint8_t* p, uint32_t v) {
    p[0] = static_cast<uint8_t>(v & 0xFFu);
    p[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    p[2] = static_cast<uint8_t>((v >> 16) & 0xFFu);
    p[3] = static_cast<uint8_t>((v >> 24) & 0xFFu);
}

uint32_t adb_checksum(const uint8_t* data, uint32_t len) {
    uint32_t sum = 0;
    for (uint32_t i = 0; i < len; ++i) {
        sum += data[i];
    }
    return sum;
}

std::wstring utf8_to_wide(const std::string& utf8) {
    if (utf8.empty()) return {};
    int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(needed, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), needed);
    return out;
}

} // namespace

AdbClient::AdbClient() = default;

AdbClient::~AdbClient() {
    Close();
    if (wsa_initialized_) {
        WSACleanup();
        wsa_initialized_ = false;
    }
}

bool AdbClient::EnsureWinsock() {
    if (wsa_initialized_) return true;
    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        return false;
    }
    wsa_initialized_ = true;
    return true;
}

bool AdbClient::IsConnected() const {
    return to_sock(sock_) != INVALID_SOCKET;
}

void AdbClient::Close() {
    SOCKET s = to_sock(sock_);
    if (s != INVALID_SOCKET) {
        shutdown(s, SD_BOTH);
        closesocket(s);
        sock_ = from_sock(INVALID_SOCKET);
    }
    supports_abb_exec_ = false;
    device_banner_.clear();
}

bool AdbClient::SetRecvTimeout(uint32_t timeout_ms) {
    SOCKET s = to_sock(sock_);
    if (s == INVALID_SOCKET) return false;
    DWORD tv = timeout_ms;
    return setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&tv), sizeof(tv)) == 0 &&
           setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&tv), sizeof(tv)) == 0;
}

bool AdbClient::SendAll(const uint8_t* data, size_t len) {
    SOCKET s = to_sock(sock_);
    if (s == INVALID_SOCKET) return false;
    size_t sent = 0;
    while (sent < len) {
        int chunk = static_cast<int>(std::min<size_t>(len - sent, 65536));
        int n = send(s, reinterpret_cast<const char*>(data + sent), chunk, 0);
        if (n <= 0) return false;
        sent += static_cast<size_t>(n);
    }
    return true;
}

bool AdbClient::RecvAll(
    uint8_t* data,
    size_t len,
    uint32_t timeout_ms,
    std::atomic<bool>* cancel_flag,
    bool& out_cancelled) {
    out_cancelled = false;
    SOCKET s = to_sock(sock_);
    if (s == INVALID_SOCKET) return false;

    const ULONGLONG deadline = GetTickCount64() + timeout_ms;
    size_t got = 0;
    while (got < len) {
        if (cancel_flag && cancel_flag->load()) {
            out_cancelled = true;
            return false;
        }
        ULONGLONG now = GetTickCount64();
        if (now >= deadline) return false;

        ULONGLONG rem_ms = deadline - now;
        DWORD poll_ms = static_cast<DWORD>(std::min<ULONGLONG>(rem_ms, 150));

        fd_set readfds;
        FD_ZERO(&readfds);
        FD_SET(s, &readfds);
        timeval tv{};
        tv.tv_sec = static_cast<long>(poll_ms / 1000);
        tv.tv_usec = static_cast<long>((poll_ms % 1000) * 1000);

        int sel = select(0, &readfds, nullptr, nullptr, &tv);
        if (sel < 0) return false;
        if (sel == 0) continue;

        int chunk = static_cast<int>(std::min<size_t>(len - got, 65536));
        int n = recv(s, reinterpret_cast<char*>(data + got), chunk, 0);
        if (n <= 0) return false;
        got += static_cast<size_t>(n);
    }
    return true;
}

bool AdbClient::SendPacket(uint32_t cmd, uint32_t arg0, uint32_t arg1, const uint8_t* data, uint32_t len) {
    if (len > kMaxData) return false;
    uint8_t hdr[24];
    uint32_t sum = (cmd == kCmdCnxn || peer_version_ < kAdbVersion) ? adb_checksum(data, len) : 0u;
    write_u32_le(hdr + 0, cmd);
    write_u32_le(hdr + 4, arg0);
    write_u32_le(hdr + 8, arg1);
    write_u32_le(hdr + 12, len);
    write_u32_le(hdr + 16, sum);
    write_u32_le(hdr + 20, ~cmd);
    if (!SendAll(hdr, sizeof(hdr))) return false;
    if (len > 0 && data != nullptr) {
        if (!SendAll(data, len)) return false;
    }
    return true;
}

bool AdbClient::RecvPacket(
    Packet& out_pkt,
    uint32_t timeout_ms,
    std::atomic<bool>* cancel_flag,
    bool& out_cancelled) {
    out_pkt = Packet{};
    uint8_t hdr[24]{};
    if (!RecvAll(hdr, sizeof(hdr), timeout_ms, cancel_flag, out_cancelled)) {
        return false;
    }
    uint32_t cmd = read_u32_le(hdr + 0);
    uint32_t arg0 = read_u32_le(hdr + 4);
    uint32_t arg1 = read_u32_le(hdr + 8);
    uint32_t len = read_u32_le(hdr + 12);
    uint32_t magic = read_u32_le(hdr + 20);
    if (magic != ~cmd || len > (1u << 20)) {
        return false;
    }
    out_pkt.cmd = cmd;
    out_pkt.arg0 = arg0;
    out_pkt.arg1 = arg1;
    if (len > 0) {
        out_pkt.data.resize(len);
        if (!RecvAll(out_pkt.data.data(), len, timeout_ms, cancel_flag, out_cancelled)) {
            return false;
        }
    }
    return true;
}

int32_t AdbClient::Connect(uint16_t port, uint32_t timeout_ms, std::string& out_banner, bool& out_abb_exec) {
    Close();
    out_banner.clear();
    out_abb_exec = false;

    if (port == 0) return ERROR_INVALID_PARAMETER;
    if (!EnsureWinsock()) return WSAEFAULT;

    SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (s == INVALID_SOCKET) {
        return WSAGetLastError();
    }

    u_long nonblock = 1;
    ioctlsocket(s, FIONBIO, &nonblock);

    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    /* Strictly loopback-only: never connect to external hosts. */
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);

    int rc = connect(s, reinterpret_cast<const sockaddr*>(&addr), sizeof(addr));
    if (rc == SOCKET_ERROR) {
        int err = WSAGetLastError();
        if (err != WSAEWOULDBLOCK) {
            closesocket(s);
            return err;
        }
        fd_set writefds, errfds;
        FD_ZERO(&writefds);
        FD_ZERO(&errfds);
        FD_SET(s, &writefds);
        FD_SET(s, &errfds);
        timeval tv{};
        tv.tv_sec = static_cast<long>(timeout_ms / 1000);
        tv.tv_usec = static_cast<long>((timeout_ms % 1000) * 1000);
        int sel = select(0, nullptr, &writefds, &errfds, &tv);
        if (sel <= 0 || FD_ISSET(s, &errfds)) {
            closesocket(s);
            return sel == 0 ? WAIT_TIMEOUT : WSAECONNREFUSED;
        }
        int so_err = 0;
        int so_len = sizeof(so_err);
        if (getsockopt(s, SOL_SOCKET, SO_ERROR, reinterpret_cast<char*>(&so_err), &so_len) != 0 || so_err != 0) {
            closesocket(s);
            return so_err != 0 ? so_err : WSAECONNREFUSED;
        }
    }

    nonblock = 0;
    ioctlsocket(s, FIONBIO, &nonblock);
    BOOL nodelay = TRUE;
    setsockopt(s, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&nodelay), sizeof(nodelay));

    sock_ = from_sock(s);
    SetRecvTimeout(timeout_ms);

    const std::string host_banner = "host::features=shell_v2,cmd,stat_v2,ls_v2,abb_exec";
    if (!SendPacket(
            kCmdCnxn,
            kAdbVersion,
            kMaxData,
            reinterpret_cast<const uint8_t*>(host_banner.data()),
            static_cast<uint32_t>(host_banner.size()))) {
        Close();
        return WSAECONNRESET;
    }

    Packet reply{};
    bool cancelled = false;
    if (!RecvPacket(reply, timeout_ms, nullptr, cancelled)) {
        Close();
        return WSAETIMEDOUT;
    }
    if (reply.cmd == kCmdAuth) {
        /* Tinydroid does not request AUTH on loopback. Report clearly if another daemon does. */
        Close();
        return ERROR_ACCESS_DENIED;
    }
    if (reply.cmd != kCmdCnxn) {
        Close();
        return ERROR_INVALID_DATA;
    }

    peer_version_ = std::min(reply.arg0, kAdbVersion);
    peer_max_data_ = std::clamp(reply.arg1, 4096u, kMaxData);
    device_banner_.assign(reinterpret_cast<const char*>(reply.data.data()), reply.data.size());
    supports_abb_exec_ = device_banner_.find("abb_exec") != std::string::npos;

    out_banner = device_banner_;
    out_abb_exec = supports_abb_exec_;
    return 0;
}

AdbResult AdbClient::RunCommand(
    const std::string& service_spec,
    uint32_t timeout_ms,
    std::atomic<bool>* cancel_flag) {
    return RunStream(service_spec, {}, 0, timeout_ms, cancel_flag, nullptr);
}

AdbResult AdbClient::RunStream(
    const std::string& service_spec,
    const std::string& stdin_file_path_utf8,
    uint64_t total_stdin_bytes,
    uint32_t timeout_ms,
    std::atomic<bool>* cancel_flag,
    ProgressCallback on_progress) {
    AdbResult res;
    if (!IsConnected()) {
        res.error_code = WSAENOTCONN;
        return res;
    }
    res.device_banner = device_banner_;
    res.supports_abb_exec = supports_abb_exec_;

    if (service_spec.empty() || service_spec.size() + 1 > kMaxData) {
        res.error_code = ERROR_INVALID_PARAMETER;
        return res;
    }

    HANDLE hFile = INVALID_HANDLE_VALUE;
    if (!stdin_file_path_utf8.empty()) {
        std::wstring wpath = utf8_to_wide(stdin_file_path_utf8);
        hFile = CreateFileW(
            wpath.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE) {
            res.error_code = static_cast<int32_t>(GetLastError());
            return res;
        }
    }

    const uint32_t local_id = next_local_id_++;
    if (next_local_id_ == 0) next_local_id_ = 1;

    /* ADB OPEN payload includes trailing NUL terminator. */
    std::vector<uint8_t> open_payload(service_spec.begin(), service_spec.end());
    open_payload.push_back(0);
    if (!SendPacket(kCmdOpen, local_id, 0, open_payload.data(), static_cast<uint32_t>(open_payload.size()))) {
        if (hFile != INVALID_HANDLE_VALUE) CloseHandle(hFile);
        res.error_code = WSAECONNRESET;
        return res;
    }

    const ULONGLONG deadline = GetTickCount64() + timeout_ms;
    uint32_t remote_id = 0;
    bool opened = false;
    bool send_eof = (hFile == INVALID_HANDLE_VALUE);
    bool waiting_okay = false;
    uint64_t bytes_sent = 0;

    /* Use up to the peer's advertised MAX (clamped to 64 KiB for Tinydroid)
       to reduce stop-and-wait round-trips for large game APKs and splits. */
    const uint32_t chunk_cap = std::min<uint32_t>(peer_max_data_, 65536u);
    std::vector<uint8_t> file_buf(chunk_cap);

    auto send_next_chunk = [&]() -> bool {
        if (hFile == INVALID_HANDLE_VALUE || send_eof || waiting_okay) return true;
        DWORD read = 0;
        if (!ReadFile(hFile, file_buf.data(), chunk_cap, &read, nullptr)) {
            res.error_code = static_cast<int32_t>(GetLastError());
            return false;
        }
        if (read == 0) {
            send_eof = true;
            return true;
        }
        if (!SendPacket(kCmdWrte, local_id, remote_id, file_buf.data(), read)) {
            res.error_code = WSAECONNRESET;
            return false;
        }
        waiting_okay = true;
        bytes_sent += read;
        if (on_progress) {
            on_progress(bytes_sent, total_stdin_bytes);
        }
        return true;
    };

    while (true) {
        if (cancel_flag && cancel_flag->load()) {
            res.cancelled = true;
            res.error_code = ERROR_CANCELLED;
            if (opened) {
                SendPacket(kCmdClse, local_id, remote_id, nullptr, 0);
            }
            break;
        }
        ULONGLONG now = GetTickCount64();
        if (now >= deadline) {
            res.error_code = WAIT_TIMEOUT;
            if (opened) {
                SendPacket(kCmdClse, local_id, remote_id, nullptr, 0);
            }
            break;
        }

        Packet pkt{};
        bool cancelled = false;
        uint32_t wait_ms = static_cast<uint32_t>(std::min<ULONGLONG>(deadline - now, 5000));
        if (!RecvPacket(pkt, wait_ms, cancel_flag, cancelled)) {
            if (cancelled) {
                res.cancelled = true;
                res.error_code = ERROR_CANCELLED;
                if (opened) SendPacket(kCmdClse, local_id, remote_id, nullptr, 0);
            } else {
                res.error_code = WSAECONNABORTED;
            }
            break;
        }

        if (pkt.cmd == kCmdOkay && pkt.arg1 == local_id) {
            if (!opened) {
                opened = true;
                remote_id = pkt.arg0;
                if (!send_next_chunk()) break;
            } else {
                waiting_okay = false;
                if (!send_next_chunk()) break;
            }
        } else if (pkt.cmd == kCmdWrte && pkt.arg1 == local_id) {
            if (!pkt.data.empty() && res.output.size() < (4u << 20)) {
                res.output.append(reinterpret_cast<const char*>(pkt.data.data()), pkt.data.size());
            }
            if (!SendPacket(kCmdOkay, local_id, pkt.arg0, nullptr, 0)) {
                res.error_code = WSAECONNRESET;
                break;
            }
        } else if (pkt.cmd == kCmdClse && pkt.arg1 == local_id) {
            if (!opened) {
                res.error_code = ERROR_NOT_SUPPORTED;
            } else {
                SendPacket(kCmdClse, local_id, pkt.arg0, nullptr, 0);
                res.error_code = 0;
            }
            break;
        } else if (pkt.cmd == kCmdClse && pkt.arg0 == 0 && pkt.arg1 == local_id) {
            res.error_code = ERROR_NOT_SUPPORTED;
            break;
        }
    }

    if (hFile != INVALID_HANDLE_VALUE) {
        CloseHandle(hFile);
    }
    return res;
}

} // namespace war::adb
