"""Compact, lightweight WAR Installer progress window using PySide6.

This window is intentionally minimal: no dashboard, no app library, no
animations, and no background residency once installation completes.
"""

from __future__ import annotations

import os
import sys

from PySide6.QtCore import Qt, QTimer, Signal, QObject
from PySide6.QtGui import QColor, QFont, QIcon, QPainter, QPixmap
from PySide6.QtWidgets import (
    QApplication,
    QHBoxLayout,
    QLabel,
    QProgressBar,
    QPushButton,
    QVBoxLayout,
    QWidget,
)

STATUS_HEADINGS = {
    "starting": "Starting WAR",
    "checking": "Checking package",
    "starting_runtime": "Starting Android runtime",
    "connecting": "Connecting to runtime",
    "installing": "Installing Android application",
    "registering": "Registering application",
    "launching": "Launching application",
    "completed": "Installation completed",
    "failed": "Installation failed",
    "cancelled": "Installation cancelled",
}


class IpcBridge(QObject):
    """Marshals IPC worker-thread callbacks safely onto the Qt GUI thread."""

    message_received = Signal(dict)
    disconnected = Signal(str)


def _find_war_icon_path() -> str | None:
    base_dirs = [os.path.dirname(os.path.abspath(__file__))]
    if getattr(sys, "frozen", False):
        base_dirs.insert(0, os.path.dirname(os.path.abspath(sys.executable)))
    candidates = []
    for d in base_dirs:
        candidates.append(os.path.join(d, "War-icon.ico"))
        candidates.append(os.path.join(d, "..", "icon", "War-icon.ico"))
        candidates.append(os.path.join(d, "..", "..", "icon", "War-icon.ico"))
    for path in candidates:
        if os.path.isfile(path):
            return path
    return None


def _create_war_icon(size: int = 32) -> QIcon:
    icon_path = _find_war_icon_path()
    if icon_path:
        loaded = QIcon(icon_path)
        if not loaded.isNull():
            return loaded

    pixmap = QPixmap(size, size)
    pixmap.fill(Qt.GlobalColor.transparent)
    painter = QPainter(pixmap)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing, False)
    painter.fillRect(2, 2, size - 4, size - 4, QColor("#1F5FA8"))
    painter.setPen(QColor("#FFFFFF"))
    font = QFont("Segoe UI", max(8, size // 3), QFont.Weight.Bold)
    painter.setFont(font)
    painter.drawText(pixmap.rect(), Qt.AlignmentFlag.AlignCenter, "W")
    painter.end()
    return QIcon(pixmap)


class WarInstallerWindow(QWidget):
    """Minimal 'WAR installer' progress dialog."""

    def __init__(
        self,
        initial_filename: str,
        on_cancel,
        auto_close_ms: int = 1200,
    ) -> None:
        super().__init__()
        self._on_cancel = on_cancel
        self._auto_close_ms = auto_close_ms
        self._finished = False
        self._cancel_requested = False

        self.setWindowTitle("WAR installer")
        self.setWindowIcon(_create_war_icon(32))
        self.setFixedWidth(400)
        self.setMinimumHeight(188)
        self.setWindowFlags(
            Qt.WindowType.Window
            | Qt.WindowType.WindowTitleHint
            | Qt.WindowType.WindowMinimizeButtonHint
            | Qt.WindowType.WindowCloseButtonHint
        )

        # Keep visual styling minimal and native-friendly for fast rendering.
        root = QVBoxLayout(self)
        root.setContentsMargins(16, 14, 16, 14)
        root.setSpacing(8)

        header_row = QHBoxLayout()
        header_row.setSpacing(10)

        icon_label = QLabel()
        icon_label.setPixmap(_create_war_icon(24).pixmap(24, 24))
        icon_label.setFixedSize(24, 24)
        header_row.addWidget(icon_label)

        self._heading_label = QLabel("Starting WAR")
        heading_font = self._heading_label.font()
        heading_font.setPointSize(10)
        heading_font.setBold(True)
        self._heading_label.setFont(heading_font)
        header_row.addWidget(self._heading_label, 1)
        root.addLayout(header_row)

        self._file_label = QLabel(initial_filename or "Android package")
        self._file_label.setTextInteractionFlags(Qt.TextInteractionFlag.NoTextInteraction)
        self._file_label.setStyleSheet("color: #333333;")
        self._file_label.setWordWrap(False)
        root.addWidget(self._file_label)

        # Progress bar starts indeterminate (never show fake percentages).
        self._progress_bar = QProgressBar()
        self._progress_bar.setRange(0, 0)
        self._progress_bar.setTextVisible(True)
        self._progress_bar.setFixedHeight(18)
        root.addWidget(self._progress_bar)

        self._status_label = QLabel("Initializing...")
        self._status_label.setWordWrap(True)
        self._status_label.setStyleSheet("color: #555555;")
        root.addWidget(self._status_label)

        self._warning_label = QLabel("")
        self._warning_label.setWordWrap(True)
        self._warning_label.setStyleSheet("color: #8A5A00;")
        self._warning_label.setVisible(False)
        root.addWidget(self._warning_label)

        button_row = QHBoxLayout()
        button_row.addStretch(1)
        self._action_button = QPushButton("Cancel")
        self._action_button.setMinimumWidth(84)
        self._action_button.clicked.connect(self._handle_action_button)
        button_row.addWidget(self._action_button)
        root.addLayout(button_row)

    def apply_status(self, msg: dict) -> None:
        status = msg.get("status", "")
        filename = msg.get("file") or msg.get("app_name")
        if filename:
            elided = self._file_label.fontMetrics().elidedText(
                filename, Qt.TextElideMode.ElideMiddle, 360
            )
            self._file_label.setText(elided)

        heading = STATUS_HEADINGS.get(status, "Installing Android application")
        self._heading_label.setText(heading)

        detail = msg.get("message") or heading
        self._status_label.setText(detail)

        warning = msg.get("warning")
        compat_status = msg.get("compat_status")
        if warning:
            prefix = f"[{compat_status}] " if compat_status else "Note: "
            self._warning_label.setStyleSheet("color: #8A5A00;")
            self._warning_label.setText(f"{prefix}{warning}")
            self._warning_label.setVisible(True)
        elif compat_status:
            self._warning_label.setText(f"Compatibility: {compat_status}")
            self._warning_label.setStyleSheet(
                "color: #146C2E;" if compat_status == "Compatible" else "color: #8A5A00;"
            )
            self._warning_label.setVisible(True)

        progress = msg.get("progress")
        if status == "completed":
            self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(100)
            self._progress_bar.setFormat("100%")
        elif status in ("failed", "cancelled"):
            # Stop the marquee animation cleanly on terminal failure/cancel states.
            self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(0)
            self._progress_bar.setFormat("")
        elif progress is None:
            # Indeterminate mode when runtime does not expose real progress.
            self._progress_bar.setRange(0, 0)
            self._progress_bar.setFormat("")
        else:
            if self._progress_bar.maximum() == 0:
                self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(int(progress))
            self._progress_bar.setFormat(f"{int(progress)}%")

        if status in ("completed", "failed", "cancelled"):
            self._finished = True
            self._action_button.setText("Close")
            self._action_button.setEnabled(True)
            if status == "failed":
                self._heading_label.setStyleSheet("color: #A40000;")
            elif status == "completed":
                self._heading_label.setStyleSheet("color: #146C2E;")
                if self._auto_close_ms > 0:
                    QTimer.singleShot(self._auto_close_ms, self.close)
        else:
            can_cancel = bool(msg.get("can_cancel", True)) and not self._cancel_requested
            self._action_button.setText("Cancel")
            self._action_button.setEnabled(can_cancel)

    def handle_disconnect(self, reason: str) -> None:
        if self._finished:
            return
        self._finished = True
        if self._cancel_requested:
            self.apply_status(
                {
                    "status": "cancelled",
                    "message": "Installation was cancelled.",
                    "progress": None,
                }
            )
            if self._auto_close_ms > 0:
                QTimer.singleShot(self._auto_close_ms, self.close)
        else:
            self.apply_status(
                {
                    "status": "failed",
                    "message": f"Lost connection to WAR Core ({reason}).",
                    "progress": None,
                }
            )

    def _handle_action_button(self) -> None:
        if self._finished:
            self.close()
            return
        if not self._cancel_requested:
            self._cancel_requested = True
            self._action_button.setEnabled(False)
            self._status_label.setText("Cancelling installation...")
            self._on_cancel()

    def closeEvent(self, event) -> None:
        if not self._finished and not self._cancel_requested:
            if self._action_button.isEnabled():
                self._cancel_requested = True
                self._on_cancel()
                event.ignore()
                return
            event.ignore()
            return
        event.accept()
        QApplication.quit()
