#ifndef WAR_PROCESS_BRIDGE_H
#define WAR_PROCESS_BRIDGE_H

#include <stdint.h>
#include <windows.h>

#include <string>
#include <vector>

namespace war::proc {

/* Quotes a single argument following Windows CommandLineToArgvW rules. */
std::wstring QuoteArg(const std::wstring& arg);

/* Builds a safe full command line from explicit executable path + argument list. */
std::wstring BuildCommandLine(const std::wstring& exe_path, const std::vector<std::wstring>& args);

/* Spawns a process safely (no cmd.exe / shell). Returns 0 on success. */
int32_t SpawnDetached(
    const std::wstring& exe_path,
    const std::vector<std::wstring>& args,
    const std::wstring& working_dir,
    uint32_t* out_pid);

/* Returns PIDs of running processes whose full image path matches exe_path (case-insensitive). */
std::vector<uint32_t> FindProcessesByPath(const std::wstring& exe_path);

/* Sends WM_CLOSE to top-level windows of pid and waits up to timeout_ms.
   If still alive and force_kill is true, terminates the process. */
int32_t StopProcessGracefully(uint32_t pid, uint32_t timeout_ms, bool force_kill);

/* Brings the primary visible top-level window of pid to the foreground. */
bool ActivateProcessWindow(uint32_t pid);

} // namespace war::proc

#endif /* WAR_PROCESS_BRIDGE_H */
