"""Modern, lightweight WAR Installer progress window using PySide6.

Preserves WAR's minimal philosophy: no dashboard, no app library, and no
background residency once installation finishes. Once the APK is loaded, the
window displays the APK's real app name and real icon instead of WAR's icon.
"""

from __future__ import annotations

import os
import sys

from PySide6.QtCore import Qt, QTimer, Signal, QObject
from PySide6.QtGui import QColor, QFont, QIcon, QPainter, QPainterPath, QPixmap
from PySide6.QtWidgets import (
    QApplication,
    QFrame,
    QHBoxLayout,
    QLabel,
    QProgressBar,
    QPushButton,
    QVBoxLayout,
    QWidget,
)

ICON_TILE_SIZE = 56
ICON_RADIUS = 12
ALLOWED_ICON_EXTS = {".png", ".jpg", ".jpeg", ".webp", ".ico"}

STATUS_HEADINGS = {
    "starting": "Starting WAR",
    "checking": "Checking package",
    "starting_runtime": "Starting Android runtime",
    "connecting": "Connecting to runtime",
    "installing": "Installing application",
    "registering": "Registering application",
    "launching": "Launching application",
    "completed": "Installed successfully",
    "failed": "Installation failed",
    "cancelled": "Installation cancelled",
}

WINDOW_QSS = """
QWidget#warRoot {
    background-color: #F3F5F9;
    font-family: "Segoe UI", system-ui, sans-serif;
}
QFrame#warCard {
    background-color: #FFFFFF;
    border: 1px solid #E2E6EE;
    border-radius: 12px;
}
QLabel#iconTile {
    background-color: #F8FAFC;
    border: 1px solid #E5E7EB;
    border-radius: 12px;
}
QLabel#appTitle {
    color: #111827;
    font-size: 13pt;
    font-weight: 600;
}
QLabel#stageLabel {
    color: #4B5563;
    font-size: 9pt;
    font-weight: 500;
}
QLabel#fileCaption {
    color: #6B7280;
    font-size: 8pt;
}
QLabel#statusDetail {
    color: #374151;
    font-size: 8.5pt;
}
QLabel#percentLabel {
    color: #1F2937;
    font-size: 8.5pt;
    font-weight: 600;
}
QLabel#brandFooter {
    color: #9CA3AF;
    font-size: 8pt;
}
QProgressBar#modernBar {
    background-color: #E5E7EB;
    border: none;
    border-radius: 4px;
    max-height: 8px;
    min-height: 8px;
}
QProgressBar#modernBar::chunk {
    background-color: #2563EB;
    border-radius: 4px;
}
QProgressBar#modernBar[state="completed"]::chunk {
    background-color: #16A34A;
}
QProgressBar#modernBar[state="failed"]::chunk {
    background-color: #DC2626;
}
QProgressBar#modernBar[state="cancelled"]::chunk {
    background-color: #9CA3AF;
}
QPushButton#actionBtn {
    background-color: #FFFFFF;
    color: #1F2937;
    border: 1px solid #D1D5DB;
    border-radius: 6px;
    padding: 6px 18px;
    font-size: 9pt;
    font-weight: 500;
    min-width: 88px;
}
QPushButton#actionBtn:hover:!disabled {
    background-color: #F3F4F6;
    border-color: #9CA3AF;
}
QPushButton#actionBtn:pressed:!disabled {
    background-color: #E5E7EB;
}
QPushButton#actionBtn:disabled {
    color: #9CA3AF;
    background-color: #F9FAFB;
    border-color: #E5E7EB;
}
QPushButton#actionBtn[state="completed"] {
    background-color: #2563EB;
    color: #FFFFFF;
    border: 1px solid #2563EB;
}
QPushButton#actionBtn[state="completed"]:hover {
    background-color: #1D4ED8;
    border-color: #1D4ED8;
}
QPushButton#actionBtn[state="failed"] {
    border-color: #FCA5A5;
    color: #B91C1C;
}
QPushButton#actionBtn[state="failed"]:hover {
    background-color: #FEF2F2;
}
"""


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
        for name in ("WAR.ico", "War-icon.ico"):
            candidates.append(os.path.join(d, name))
            candidates.append(os.path.join(d, "..", "icon", name))
            candidates.append(os.path.join(d, "..", "..", "icon", name))
    for path in candidates:
        if os.path.isfile(path):
            return path
    return None


def _round_pixmap(source: QPixmap, size: int = ICON_TILE_SIZE, radius: int = ICON_RADIUS) -> QPixmap:
    """Scales and clips any QPixmap cleanly into a rounded square."""
    canvas = QPixmap(size, size)
    canvas.fill(Qt.GlobalColor.transparent)
    painter = QPainter(canvas)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing, True)
    painter.setRenderHint(QPainter.RenderHint.SmoothPixmapTransform, True)

    clip = QPainterPath()
    clip.addRoundedRect(0, 0, size, size, radius, radius)
    painter.setClipPath(clip)

    scaled = source.scaled(
        size,
        size,
        Qt.AspectRatioMode.KeepAspectRatioByExpanding,
        Qt.TransformationMode.SmoothTransformation,
    )
    dx = (size - scaled.width()) // 2
    dy = (size - scaled.height()) // 2
    painter.drawPixmap(dx, dy, scaled)
    painter.end()
    return canvas


def _create_monogram_pixmap(letter: str, size: int = ICON_TILE_SIZE, color_hex: str = "#2563EB") -> QPixmap:
    canvas = QPixmap(size, size)
    canvas.fill(Qt.GlobalColor.transparent)
    painter = QPainter(canvas)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing, True)
    clip = QPainterPath()
    clip.addRoundedRect(0, 0, size, size, ICON_RADIUS, ICON_RADIUS)
    painter.fillPath(clip, QColor(color_hex))
    painter.setPen(QColor("#FFFFFF"))
    font = QFont("Segoe UI", max(14, int(size * 0.4)), QFont.Weight.DemiBold)
    painter.setFont(font)
    painter.drawText(canvas.rect(), Qt.AlignmentFlag.AlignCenter, (letter or "A")[:1].upper())
    painter.end()
    return canvas


def _create_war_pixmap(size: int = ICON_TILE_SIZE) -> QPixmap:
    icon_path = _find_war_icon_path()
    if icon_path:
        loaded = QIcon(icon_path)
        if not loaded.isNull():
            # Request a large frame first so multi-size .ico files downscale crisply.
            pm = loaded.pixmap(max(size, 256), max(size, 256))
            if pm.isNull():
                pm = loaded.pixmap(size, size)
            if not pm.isNull():
                return _round_pixmap(pm, size, ICON_RADIUS)
    return _create_monogram_pixmap("W", size, "#1F5FA8")


def _load_apk_icon_pixmap(icon_path: str | None, size: int = ICON_TILE_SIZE) -> QPixmap | None:
    if not icon_path:
        return None
    ext = os.path.splitext(icon_path)[1].lower()
    if ext not in ALLOWED_ICON_EXTS or not os.path.isfile(icon_path):
        return None
    try:
        if os.path.getsize(icon_path) <= 0 or os.path.getsize(icon_path) > 4 * 1024 * 1024:
            return None
    except OSError:
        return None

    pm = QPixmap()
    if ext == ".ico":
        ico = QIcon(icon_path)
        if not ico.isNull():
            pm = ico.pixmap(max(size, 256), max(size, 256))
            if pm.isNull():
                pm = ico.pixmap(size, size)
    if pm.isNull():
        pm = QPixmap(icon_path)
    if pm.isNull():
        return None
    return _round_pixmap(pm, size, ICON_RADIUS)


class WarInstallerWindow(QWidget):
    """Modern compact 'WAR installer' progress dialog."""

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
        self._loaded_icon_path: str | None = None
        self._has_real_apk_icon = False
        self._initial_filename = initial_filename or "Android package"
        self._current_app_name: str | None = None

        self.setObjectName("warRoot")
        self.setWindowTitle("WAR installer")
        war_pm = _create_war_pixmap(ICON_TILE_SIZE)
        self.setWindowIcon(QIcon(war_pm))
        self.setFixedWidth(444)
        self.setWindowFlags(
            Qt.WindowType.Window
            | Qt.WindowType.WindowTitleHint
            | Qt.WindowType.WindowMinimizeButtonHint
            | Qt.WindowType.WindowCloseButtonHint
        )
        self.setStyleSheet(WINDOW_QSS)

        outer = QVBoxLayout(self)
        outer.setContentsMargins(14, 14, 14, 12)
        outer.setSpacing(10)

        # Elevated white header + progress card (modern Windows 11 aesthetic).
        card = QFrame()
        card.setObjectName("warCard")
        card_layout = QVBoxLayout(card)
        card_layout.setContentsMargins(16, 16, 16, 16)
        card_layout.setSpacing(12)

        header_row = QHBoxLayout()
        header_row.setSpacing(14)

        self._icon_label = QLabel()
        self._icon_label.setObjectName("iconTile")
        self._icon_label.setFixedSize(ICON_TILE_SIZE, ICON_TILE_SIZE)
        self._icon_label.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self._icon_label.setPixmap(war_pm)
        header_row.addWidget(self._icon_label, 0, Qt.AlignmentFlag.AlignTop)

        title_col = QVBoxLayout()
        title_col.setSpacing(2)
        title_col.setContentsMargins(0, 1, 0, 0)

        self._title_label = QLabel(self._elide(self._initial_filename, 330))
        self._title_label.setObjectName("appTitle")
        self._title_label.setTextInteractionFlags(Qt.TextInteractionFlag.NoTextInteraction)
        title_col.addWidget(self._title_label)

        self._stage_label = QLabel("Starting WAR")
        self._stage_label.setObjectName("stageLabel")
        title_col.addWidget(self._stage_label)

        self._file_caption = QLabel("")
        self._file_caption.setObjectName("fileCaption")
        self._file_caption.setVisible(False)
        title_col.addWidget(self._file_caption)
        title_col.addStretch(1)

        header_row.addLayout(title_col, 1)
        card_layout.addLayout(header_row)

        # Modern slim progress bar + right-aligned percentage.
        bar_row = QHBoxLayout()
        bar_row.setSpacing(10)

        self._progress_bar = QProgressBar()
        self._progress_bar.setObjectName("modernBar")
        self._progress_bar.setRange(0, 0)
        self._progress_bar.setTextVisible(False)
        self._progress_bar.setFixedHeight(8)
        self._progress_bar.setProperty("state", "active")
        bar_row.addWidget(self._progress_bar, 1)

        self._percent_label = QLabel("")
        self._percent_label.setObjectName("percentLabel")
        self._percent_label.setMinimumWidth(36)
        self._percent_label.setAlignment(Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter)
        bar_row.addWidget(self._percent_label)

        card_layout.addLayout(bar_row)

        self._status_label = QLabel("Preparing package...")
        self._status_label.setObjectName("statusDetail")
        self._status_label.setWordWrap(True)
        card_layout.addWidget(self._status_label)

        self._warning_label = QLabel("")
        self._warning_label.setWordWrap(True)
        self._warning_label.setVisible(False)
        card_layout.addWidget(self._warning_label)

        outer.addWidget(card)

        footer_row = QHBoxLayout()
        footer_row.setContentsMargins(4, 0, 2, 0)
        brand = QLabel("Win-Android Runtime")
        brand.setObjectName("brandFooter")
        footer_row.addWidget(brand)
        footer_row.addStretch(1)

        self._action_button = QPushButton("Cancel")
        self._action_button.setObjectName("actionBtn")
        self._action_button.setCursor(Qt.CursorShape.PointingHandCursor)
        self._action_button.clicked.connect(self._handle_action_button)
        footer_row.addWidget(self._action_button)

        outer.addLayout(footer_row)

    def _elide(self, text: str, width_px: int) -> str:
        return self._title_label.fontMetrics().elidedText(
            text, Qt.TextElideMode.ElideMiddle, width_px
        ) if hasattr(self, "_title_label") else text

    def _set_bar_state(self, state: str) -> None:
        self._progress_bar.setProperty("state", state)
        self._progress_bar.style().unpolish(self._progress_bar)
        self._progress_bar.style().polish(self._progress_bar)

    def _set_button_state(self, state: str) -> None:
        self._action_button.setProperty("state", state)
        self._action_button.style().unpolish(self._action_button)
        self._action_button.style().polish(self._action_button)

    def _update_app_icon(self, icon_path: str | None, app_name: str | None) -> None:
        if icon_path and icon_path != self._loaded_icon_path:
            real_pm = _load_apk_icon_pixmap(icon_path, ICON_TILE_SIZE)
            if real_pm is not None:
                self._loaded_icon_path = icon_path
                self._has_real_apk_icon = True
                self._icon_label.setPixmap(real_pm)
                self.setWindowIcon(QIcon(real_pm))
                return

        if not self._has_real_apk_icon and app_name:
            # Show a clean monogram of the real app name instead of WAR's own icon
            # when an APK uses an XML-only adaptive icon without a raster fallback.
            monogram = _create_monogram_pixmap(app_name, ICON_TILE_SIZE, "#0F766E")
            self._icon_label.setPixmap(monogram)
            self.setWindowIcon(QIcon(monogram))

    def apply_status(self, msg: dict) -> None:
        status = msg.get("status", "")
        raw_file = msg.get("file") or ""
        app_name = (msg.get("app_name") or "").strip() or None
        icon_path = msg.get("icon_path") or None

        if app_name:
            self._current_app_name = app_name
            self._title_label.setText(self._elide(app_name, 330))
            if raw_file and raw_file.lower() != app_name.lower():
                elided_file = self._file_caption.fontMetrics().elidedText(
                    raw_file, Qt.TextElideMode.ElideMiddle, 330
                )
                self._file_caption.setText(elided_file)
                self._file_caption.setVisible(True)
            else:
                self._file_caption.setVisible(False)
        elif raw_file and not self._current_app_name:
            self._title_label.setText(self._elide(raw_file, 330))

        self._update_app_icon(icon_path, self._current_app_name)

        stage_text = STATUS_HEADINGS.get(status, "Installing application")
        self._stage_label.setText(stage_text)

        detail = msg.get("message") or stage_text
        self._status_label.setText(detail)

        warning = msg.get("warning")
        compat_status = msg.get("compat_status")
        if warning:
            prefix = f"[{compat_status}] " if compat_status else ""
            self._warning_label.setStyleSheet(
                "background-color: #FEF3C7; color: #92400E; border: 1px solid #FDE68A; "
                "border-radius: 7px; padding: 6px 9px; font-size: 8pt;"
            )
            self._warning_label.setText(f"{prefix}{warning}")
            self._warning_label.setVisible(True)
        elif compat_status:
            ok = compat_status == "Compatible"
            self._warning_label.setStyleSheet(
                ("background-color: #DCFCE7; color: #166534; border: 1px solid #BBF7D0; "
                 if ok else
                 "background-color: #FEF3C7; color: #92400E; border: 1px solid #FDE68A; ")
                + "border-radius: 7px; padding: 5px 9px; font-size: 8pt;"
            )
            self._warning_label.setText(f"Compatibility: {compat_status}")
            self._warning_label.setVisible(True)

        progress = msg.get("progress")
        if status == "completed":
            self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(100)
            self._percent_label.setText("100%")
            self._set_bar_state("completed")
        elif status == "failed":
            self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(100)
            self._percent_label.setText("")
            self._set_bar_state("failed")
        elif status == "cancelled":
            self._progress_bar.setRange(0, 100)
            self._progress_bar.setValue(0)
            self._percent_label.setText("")
            self._set_bar_state("cancelled")
        elif progress is None:
            self._progress_bar.setRange(0, 0)
            self._percent_label.setText("")
            self._set_bar_state("active")
        else:
            if self._progress_bar.maximum() == 0:
                self._progress_bar.setRange(0, 100)
            pct = int(progress)
            self._progress_bar.setValue(pct)
            self._percent_label.setText(f"{pct}%")
            self._set_bar_state("active")

        if status in ("completed", "failed", "cancelled"):
            self._finished = True
            self._action_button.setText("Close")
            self._action_button.setEnabled(True)
            if status == "failed":
                self._stage_label.setStyleSheet("color: #B91C1C; font-size: 9pt; font-weight: 600;")
                self._set_button_state("failed")
            elif status == "completed":
                self._stage_label.setStyleSheet("color: #15803D; font-size: 9pt; font-weight: 600;")
                self._set_button_state("completed")
                if self._auto_close_ms > 0:
                    QTimer.singleShot(self._auto_close_ms, self.close)
            else:
                self._stage_label.setStyleSheet("color: #4B5563; font-size: 9pt; font-weight: 500;")
                self._set_button_state("default")
        else:
            can_cancel = bool(msg.get("can_cancel", True)) and not self._cancel_requested
            self._stage_label.setStyleSheet("color: #4B5563; font-size: 9pt; font-weight: 500;")
            self._action_button.setText("Cancel")
            self._action_button.setEnabled(can_cancel)
            self._set_button_state("default")

        self.adjustSize()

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
