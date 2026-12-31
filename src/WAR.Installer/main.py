"""WAR Installer entry point.

Launched only by WAR Core for the duration of an APK installation, then exits.
"""

from __future__ import annotations

import argparse
import os
import sys

from PySide6.QtWidgets import QApplication

from ipc_client import NamedPipeClient
from progress_window import IpcBridge, WarInstallerWindow


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="WAR Installer progress window")
    parser.add_argument("--pipe", required=True, help="Local WAR Core named pipe (WAR.*)")
    parser.add_argument("--file", default="", help="Initial APK filename to display")
    parser.add_argument(
        "--auto-close-ms",
        type=int,
        default=1200,
        help="Delay before closing automatically after successful installation",
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)

    app = QApplication(sys.argv[:1])
    app.setApplicationName("WAR Installer")
    app.setQuitOnLastWindowClosed(True)

    bridge = IpcBridge()
    client_holder: list[NamedPipeClient] = []

    def send_cancel() -> None:
        if client_holder:
            client_holder[0].send_cancel("install")

    display_name = os.path.basename(args.file) if args.file else "Android package"
    window = WarInstallerWindow(
        initial_filename=display_name,
        on_cancel=send_cancel,
        auto_close_ms=max(0, args.auto_close_ms),
    )

    bridge.message_received.connect(window.apply_status)
    bridge.disconnected.connect(window.handle_disconnect)

    client = NamedPipeClient(
        pipe_name=args.pipe,
        on_message=bridge.message_received.emit,
        on_disconnect=bridge.disconnected.emit,
    )
    client_holder.append(client)

    window.show()
    try:
        client.connect_and_start()
    except Exception as exc:  # noqa: BLE001
        window.apply_status(
            {
                "status": "failed",
                "file": display_name,
                "progress": None,
                "message": f"Unable to connect to WAR Core: {exc}",
            }
        )

    exit_code = app.exec()
    client.close()
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
