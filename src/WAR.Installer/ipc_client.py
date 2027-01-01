"""Local-only Windows Named Pipe IPC client for WAR Installer.

Uses Win32 kernel32 APIs directly via ctypes to avoid extra dependencies and
keep installer memory usage minimal.
"""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import json
import threading
import time
from typing import Callable, Optional

GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
OPEN_EXISTING = 3
ERROR_FILE_NOT_FOUND = 2
ERROR_PIPE_BUSY = 231
ERROR_BROKEN_PIPE = 109
ERROR_NO_DATA = 232
INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value
MAX_MESSAGE_BYTES = 64 * 1024

_kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
_kernel32.CreateFileW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.LPVOID,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.HANDLE,
]
_kernel32.CreateFileW.restype = wintypes.HANDLE
_kernel32.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
_kernel32.WaitNamedPipeW.restype = wintypes.BOOL
_kernel32.ReadFile.argtypes = [
    wintypes.HANDLE,
    wintypes.LPVOID,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    wintypes.LPVOID,
]
_kernel32.ReadFile.restype = wintypes.BOOL
_kernel32.WriteFile.argtypes = [
    wintypes.HANDLE,
    wintypes.LPCVOID,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    wintypes.LPVOID,
]
_kernel32.WriteFile.restype = wintypes.BOOL
_kernel32.PeekNamedPipe.argtypes = [
    wintypes.HANDLE,
    wintypes.LPVOID,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    ctypes.POINTER(wintypes.DWORD),
    ctypes.POINTER(wintypes.DWORD),
]
_kernel32.PeekNamedPipe.restype = wintypes.BOOL
_kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
_kernel32.CloseHandle.restype = wintypes.BOOL


def validate_pipe_name(pipe_name: str) -> str:
    """Ensures pipe path stays strictly local under \\\\.\\pipe\\WAR."""
    if not pipe_name:
        raise ValueError("Pipe name must not be empty.")
    if pipe_name.startswith("\\\\.\\pipe\\"):
        full = pipe_name
    elif "\\" in pipe_name or "/" in pipe_name:
        raise ValueError("Pipe name must not contain path separators.")
    else:
        full = f"\\\\.\\pipe\\{pipe_name}"

    short = full[len("\\\\.\\pipe\\") :]
    if not short.startswith("WAR.") or len(short) > 120:
        raise ValueError("Unexpected IPC pipe namespace.")
    for ch in short:
        if not (ch.isalnum() or ch in "._-"):
            raise ValueError("Pipe name contains invalid characters.")
    return full


def validate_status_message(payload: object) -> Optional[dict]:
    """Validates structured JSON status messages received from WAR Core."""
    if not isinstance(payload, dict):
        return None
    operation = payload.get("operation")
    status = payload.get("status")
    message = payload.get("message")
    if not isinstance(operation, str) or not isinstance(status, str):
        return None
    if message is not None and not isinstance(message, str):
        return None

    progress = payload.get("progress")
    if progress is not None:
        if isinstance(progress, bool) or not isinstance(progress, (int, float)):
            return None
        progress = max(0, min(100, int(round(progress))))

    can_cancel = payload.get("can_cancel")
    if can_cancel is None:
        can_cancel = status not in ("completed", "failed", "cancelled", "launching")
    elif not isinstance(can_cancel, bool):
        return None

    file_name = payload.get("file", "")
    if not isinstance(file_name, str):
        file_name = ""

    return {
        "operation": operation,
        "file": file_name,
        "status": status,
        "progress": progress,
        "message": message or "",
        "can_cancel": can_cancel,
        "error_code": payload.get("error_code") if isinstance(payload.get("error_code"), str) else None,
        "warning": payload.get("warning") if isinstance(payload.get("warning"), str) else None,
        "compat_status": payload.get("compat_status") if isinstance(payload.get("compat_status"), str) else None,
        "app_name": payload.get("app_name") if isinstance(payload.get("app_name"), str) else None,
        "icon_path": payload.get("icon_path") if isinstance(payload.get("icon_path"), str) else None,
    }


class NamedPipeClient:
    """Thread-safe local Named Pipe client using newline-delimited UTF-8 JSON."""

    def __init__(
        self,
        pipe_name: str,
        on_message: Callable[[dict], None],
        on_disconnect: Callable[[str], None],
        connect_timeout_sec: float = 10.0,
    ) -> None:
        self._pipe_path = validate_pipe_name(pipe_name)
        self._on_message = on_message
        self._on_disconnect = on_disconnect
        self._connect_timeout_sec = connect_timeout_sec
        self._handle: Optional[int] = None
        self._stop_event = threading.Event()
        self._write_lock = threading.Lock()
        self._thread: Optional[threading.Thread] = None

    def connect_and_start(self) -> None:
        deadline = time.monotonic() + self._connect_timeout_sec
        while not self._stop_event.is_set():
            handle = _kernel32.CreateFileW(
                self._pipe_path,
                GENERIC_READ | GENERIC_WRITE,
                0,
                None,
                OPEN_EXISTING,
                0,
                None,
            )
            if handle != INVALID_HANDLE_VALUE and handle is not None:
                self._handle = handle
                break

            err = ctypes.get_last_error()
            if err == ERROR_PIPE_BUSY:
                _kernel32.WaitNamedPipeW(self._pipe_path, 250)
            elif err == ERROR_FILE_NOT_FOUND and time.monotonic() < deadline:
                time.sleep(0.05)
            else:
                raise OSError(err, f"Could not connect to WAR Core IPC pipe (error {err}).")

            if time.monotonic() >= deadline:
                raise TimeoutError("Timed out waiting for WAR Core IPC pipe.")

        self._thread = threading.Thread(target=self._reader_loop, name="war-ipc-reader", daemon=True)
        self._thread.start()

    def send_cancel(self, operation: str = "install") -> bool:
        return self.send_json({"operation": operation, "action": "cancel"})

    def send_json(self, obj: dict) -> bool:
        handle = self._handle
        if not handle or self._stop_event.is_set():
            return False
        raw = (json.dumps(obj, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
        if len(raw) > MAX_MESSAGE_BYTES:
            return False
        written = wintypes.DWORD(0)
        with self._write_lock:
            ok = _kernel32.WriteFile(handle, raw, len(raw), ctypes.byref(written), None)
        return bool(ok and written.value == len(raw))

    def close(self) -> None:
        self._stop_event.set()
        handle = self._handle
        self._handle = None
        if handle:
            _kernel32.CloseHandle(handle)

    def _reader_loop(self) -> None:
        buf = bytearray()
        read_chunk = ctypes.create_string_buffer(4096)
        bytes_read = wintypes.DWORD(0)
        bytes_avail = wintypes.DWORD(0)
        disconnect_reason = "closed"

        try:
            while not self._stop_event.is_set():
                handle = self._handle
                if not handle:
                    break

                # Poll cleanly with PeekNamedPipe so Cancel/Close never hangs on ReadFile.
                ok_peek = _kernel32.PeekNamedPipe(
                    handle, None, 0, None, ctypes.byref(bytes_avail), None
                )
                if not ok_peek:
                    err = ctypes.get_last_error()
                    if err in (ERROR_BROKEN_PIPE, ERROR_NO_DATA):
                        disconnect_reason = "pipe_closed"
                    else:
                        disconnect_reason = f"pipe_error_{err}"
                    break

                if bytes_avail.value == 0:
                    time.sleep(0.03)
                    continue

                to_read = min(len(read_chunk), bytes_avail.value)
                ok_read = _kernel32.ReadFile(
                    handle, read_chunk, to_read, ctypes.byref(bytes_read), None
                )
                if not ok_read or bytes_read.value == 0:
                    disconnect_reason = "pipe_closed"
                    break

                buf.extend(read_chunk.raw[: bytes_read.value])
                if len(buf) > MAX_MESSAGE_BYTES * 2:
                    disconnect_reason = "message_too_large"
                    break

                while True:
                    nl = buf.find(b"\n")
                    if nl < 0:
                        break
                    line = bytes(buf[:nl]).strip()
                    del buf[: nl + 1]
                    if not line:
                        continue
                    try:
                        decoded = json.loads(line.decode("utf-8"))
                    except (UnicodeDecodeError, json.JSONDecodeError):
                        continue
                    validated = validate_status_message(decoded)
                    if validated is not None:
                        self._on_message(validated)
        finally:
            self._on_disconnect(disconnect_reason)
