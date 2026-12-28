"""Explicit one-time pairing dialog for the local Chromium extension."""

from __future__ import annotations

import secrets
import time

from PySide6.QtCore import QTimer, Qt
from PySide6.QtWidgets import QApplication, QDialog, QHBoxLayout, QLabel, QLineEdit, QPushButton, QVBoxLayout

from computer.browser_bridge import SHARED_BRIDGE
from ui.icons import brand_icon


class BrowserPairingDialog(QDialog):
    def __init__(self, parent=None, bridge=SHARED_BRIDGE):
        super().__init__(parent)
        self.bridge = bridge
        self.paired_extension_id = ""
        self._previous_extension_id = bridge.paired_extension_id
        self._accepted_pair = False
        self._generation = bridge.pairing_generation
        self._deadline = time.monotonic() + 180
        self.setWindowTitle("Pair Chrome extension")
        self.setWindowIcon(brand_icon())
        self.setMinimumWidth(480)
        layout = QVBoxLayout(self)
        layout.setSpacing(12)
        instructions = QLabel(
            "In Chrome, open AeroPilot DOM Grounding Bridge → Extension options. "
            "Enter this one-time code there. It expires in 3 minutes."
        )
        instructions.setWordWrap(True)
        layout.addWidget(instructions)
        self.code = QLineEdit(secrets.token_urlsafe(18))
        self.code.setReadOnly(True)
        self.code.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.code.setAccessibleName("One-time Chrome pairing code")
        self.code.setToolTip("One-time code; it expires after three minutes.")
        layout.addWidget(self.code)
        row = QHBoxLayout()
        self.copy_button = QPushButton("Copy code")
        self.copy_button.clicked.connect(lambda: QApplication.clipboard().setText(self.code.text()))
        self.status = QLabel("Waiting for the extension to pair…")
        self.status.setWordWrap(True)
        row.addWidget(self.copy_button)
        row.addWidget(self.status, 1)
        layout.addLayout(row)
        self.cancel_button = QPushButton("Cancel")
        self.cancel_button.clicked.connect(self.reject)
        layout.addWidget(self.cancel_button, alignment=Qt.AlignmentFlag.AlignRight)
        self._pairing_started = bridge.begin_pairing(self.code.text(), 180)
        if not self._pairing_started:
            self.status.setText("Could not start the local browser bridge. Check whether its port is in use.")
            self.copy_button.setEnabled(False)
            self.code.clear()
        self.timer = QTimer(self)
        self.timer.setInterval(250)
        self.timer.timeout.connect(self._poll_pairing)
        if self._pairing_started:
            self.timer.start()

    def _poll_pairing(self):
        if self.bridge.pairing_generation > self._generation:
            self.paired_extension_id = self.bridge.paired_extension_id
            self.status.setText("Chrome extension paired. Save Settings to keep this pairing.")
            self.timer.stop()
            QTimer.singleShot(400, self.accept)
        elif time.monotonic() >= self._deadline:
            self.status.setText("Pairing code expired. Start pairing again to get a new code.")
            self.timer.stop()
            self.copy_button.setEnabled(False)

    def accept(self):
        self._accepted_pair = True
        self.timer.stop()
        super().accept()

    def reject(self):
        self.timer.stop()
        if self._pairing_started:
            self.bridge.cancel_pairing()
        if (not self._accepted_pair and self.bridge.pairing_generation > self._generation):
            self.bridge.set_paired_extension_id(self._previous_extension_id)
        super().reject()

