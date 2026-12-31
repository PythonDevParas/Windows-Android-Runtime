#ifndef WAR_ADB_CLIENT_H
#define WAR_ADB_CLIENT_H

#include <atomic>
#include <cstdint>
#include <functional>
#include <string>
#include <vector>

namespace war::adb {

struct AdbResult {
    int32_t error_code = 0;
    std::string output;
    std::string device_banner;
    bool supports_abb_exec = false;
    bool cancelled = false;
};

using ProgressCallback = std::function<void(uint64_t bytes_sent, uint64_t total_bytes)>;

/* Direct loopback-only ADB TCP wire protocol client compatible with Tinydroid
   (core/src/adb/mod.rs & droid.rs) and standard adbd without spawning adb.exe. */
class AdbClient {
public:
    AdbClient();
    ~AdbClient();

    AdbClient(const AdbClient&) = delete;
    AdbClient& operator=(const AdbClient&) = delete;

    /* Connects to 127.0.0.1:<port> and completes ADB CNXN handshake.
       Refuses non-loopback hosts for security. */
    int32_t Connect(uint16_t port, uint32_t timeout_ms, std::string& out_banner, bool& out_abb_exec);

    void Close();
    bool IsConnected() const;

    /* Executes a service command (e.g. "abb_exec:package\0list\0packages" or "shell:...").
       If abb_exec is used, payload must contain the exact UTF-8 service string. */
    AdbResult RunStream(
        const std::string& service_spec,
        const std::string& stdin_file_path_utf8,
        uint64_t total_stdin_bytes,
        uint32_t timeout_ms,
        std::atomic<bool>* cancel_flag,
        ProgressCallback on_progress);

    AdbResult RunCommand(
        const std::string& service_spec,
        uint32_t timeout_ms,
        std::atomic<bool>* cancel_flag = nullptr);

private:
    static constexpr uint32_t kCmdCnxn = 0x4e584e43u;
    static constexpr uint32_t kCmdOpen = 0x4e45504fu;
    static constexpr uint32_t kCmdOkay = 0x59414b4fu;
    static constexpr uint32_t kCmdWrte = 0x45545257u;
    static constexpr uint32_t kCmdClse = 0x45534c43u;
    static constexpr uint32_t kCmdAuth = 0x48545541u;
    static constexpr uint32_t kAdbVersion = 0x01000001u;
    static constexpr uint32_t kMaxData = 65536u;

    struct Packet {
        uint32_t cmd = 0;
        uint32_t arg0 = 0;
        uint32_t arg1 = 0;
        std::vector<uint8_t> data;
    };

    bool EnsureWinsock();
    bool SetRecvTimeout(uint32_t timeout_ms);
    bool SendAll(const uint8_t* data, size_t len);
    bool RecvAll(uint8_t* data, size_t len, uint32_t timeout_ms, std::atomic<bool>* cancel_flag, bool& out_cancelled);
    bool SendPacket(uint32_t cmd, uint32_t arg0, uint32_t arg1, const uint8_t* data, uint32_t len);
    bool RecvPacket(Packet& out_pkt, uint32_t timeout_ms, std::atomic<bool>* cancel_flag, bool& out_cancelled);

    uintptr_t sock_ = ~uintptr_t(0);
    bool wsa_initialized_ = false;
    uint32_t peer_version_ = kAdbVersion;
    uint32_t peer_max_data_ = 4096u;
    uint32_t next_local_id_ = 1u;
    bool supports_abb_exec_ = false;
    std::string device_banner_;
};

} // namespace war::adb

#endif /* WAR_ADB_CLIENT_H */
