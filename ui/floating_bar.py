"""Compact desktop control for the workspace."""
import unicodedata
from PySide6.QtCore import Qt, Signal, QSize
from PySide6.QtWidgets import QWidget, QVBoxLayout, QHBoxLayout, QLineEdit, QLabel, QToolButton, QMenu
from ui.icons import icon, brand_menu_icon
from ui.widgets import Waveform


class FloatingBar(QWidget):
    submitted = Signal(str)
    microphone = Signal()
    stopped = Signal()
    paused = Signal()
    expanded = Signal()
    settings = Signal()

    def __init__(self):
        super().__init__()
        self.setObjectName("floatingBar")
        self.setAttribute(Qt.WidgetAttribute.WA_StyledBackground)
        layout = QVBoxLayout(self)
        layout.setContentsMargins(12, 9, 12, 9)
        layout.setSpacing(4)
        row = QHBoxLayout()
        row.setSpacing(6)
        self.menu_button = self.button("compact", "Workspace and settings menu")
        self.menu_button.setIcon(brand_menu_icon())
        self.menu_button.setIconSize(QSize(44, 34))
        self.menu_button.setFixedSize(44, 34)
        self.menu_button.setStyleSheet("QToolButton::menu-indicator { image: none; width: 0px; }")
        menu = QMenu(self.menu_button)
        menu.addAction(icon("expand"), "Expand workspace", self.expanded.emit)
        menu.addAction(icon("settings"), "Settings", self.settings.emit)
        self.menu_button.setMenu(menu)
        self.menu_button.setPopupMode(QToolButton.ToolButtonPopupMode.InstantPopup)
        row.addWidget(self.menu_button)
        self.input = QLineEdit()
        self.input.setObjectName("floatingInput")
        self.input.setPlaceholderText("Ask or tell AeroPilot…")
        self.input.setAlignment(Qt.AlignmentFlag.AlignLeft | Qt.AlignmentFlag.AlignVCenter)
        self.input.textChanged.connect(self.align_input)
        self.input.returnPressed.connect(self.submit)
        row.addWidget(self.input, 1)
        self.voice_wave = Waveform()
        self.voice_wave.setMinimumWidth(66)
        self.voice_wave.setMaximumWidth(115)
        self.voice_wave.hide()
        row.addWidget(self.voice_wave)
        self.mic = self.button("mic", "Toggle microphone")
        self.mic.setCheckable(True)
        self.mic.clicked.connect(self.microphone.emit)
        row.addWidget(self.mic)
        self.send_button = self.button("send", "Send task")
        self.send_button.setObjectName("floatingSend")
        self.send_button.setIcon(icon("send", "#000000"))
        self.send_button.clicked.connect(self.submit)
        row.addWidget(self.send_button)
        self.pause = self.button("pause", "Pause or resume task")
        self.pause.clicked.connect(self.paused.emit)
        self.pause.hide()
        row.addWidget(self.pause)
        self.stop = self.button("stop", "Stop task")
        self.stop.clicked.connect(self.stopped.emit)
        self.stop.hide()
        row.addWidget(self.stop)
        layout.addLayout(row)
        self.message = QLabel()
        self.message.setWordWrap(True)
        self.message.setTextFormat(Qt.TextFormat.PlainText)
        self.message.setObjectName("floatingMessage")
        self.message.setMaximumHeight(42)
        self.message.hide()
        layout.addWidget(self.message)

    @staticmethod
    def button(name, tip):
        button = QToolButton()
        button.setIcon(icon(name))
        button.setToolTip(tip)
        button.setAccessibleName(tip)
        button.setFixedSize(34, 34)
        return button

    def submit(self):
        value = self.input.text().strip()
        if value:
            self.submitted.emit(value)

    def align_input(self, text):
        """Keep the insertion edge inside the input for Arabic and mixed text."""
        direction = "left"
        for character in text:
            bidi = unicodedata.bidirectional(character)
            if bidi == "L":
                direction = "left"
                break
            if bidi in ("R", "AL"):
                direction = "right"
                break
        alignment = Qt.AlignmentFlag.AlignRight if direction == "right" else Qt.AlignmentFlag.AlignLeft
        self.input.setAlignment(alignment | Qt.AlignmentFlag.AlignVCenter)

    def show_message(self, text):
        self.message.setText(text[:240])
        self.message.setToolTip(text)
        self.message.setVisible(bool(text))
        window = self.window()
        if window is not self and self.isVisible():
            window.resize(window.width(), 112 if text else 64)

    def set_voice_status(self, state="", details=""):
        self.voice_state = state
        listening = state in ("Listening", "Speaking")
        self.voice_wave.setVisible(listening)
        self.voice_wave.setToolTip(details or state)
        if not listening:
            self.voice_wave.reset()

    def mousePressEvent(self, event):
        if event.button() == Qt.MouseButton.LeftButton and self.window().windowHandle():
            self.window().windowHandle().startSystemMove()
        super().mousePressEvent(event)
