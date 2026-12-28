"""Type or record a request. Used when voice is not Gemini Live, so any provider works."""
import threading

from PySide6.QtCore import Qt, Signal
from PySide6.QtWidgets import QHBoxLayout, QLabel, QLineEdit, QPushButton, QVBoxLayout, QWidget

from audio.stt import Recorder, transcribe


class AskBar(QWidget):
    submitted = Signal(str)
    stopped = Signal()
    heard = Signal(str, str)  # text, error
    approval = Signal(str)

    def __init__(self, parent=None):
        super().__init__(parent, Qt.WindowType.Tool | Qt.WindowType.WindowStaysOnTopHint)
        self.setWindowTitle("Ask AeroPilot")
        self.setFixedWidth(420)
        self.setStyleSheet("QWidget { background: #000000; color: #EDEDED; }"
                           "QLineEdit { border: 1px solid #3A3A3A; border-radius: 8px; padding: 8px; }"
                           "QPushButton { min-width: 56px; padding: 6px 10px; }")
        self.recorder = None
        self.context = None  # (settings, key) for transcription
        column = QVBoxLayout(self)
        self.text = QLineEdit()
        self.text.setPlaceholderText("Type a task, or record it")
        column.addWidget(self.text)
        row = QHBoxLayout()
        self.mic = QPushButton("Record")
        send = QPushButton("Send")
        stop = QPushButton("Stop")
        for button in (self.mic, stop, send):
            button.setAutoDefault(False)
            row.addWidget(button)
        column.addLayout(row)
        self.status = QLabel("")
        self.status.setWordWrap(True)
        self.status.setTextFormat(Qt.TextFormat.PlainText)
        column.addWidget(self.status)
        self.mic.clicked.connect(self.toggle_record)
        send.clicked.connect(self.send)
        self.text.returnPressed.connect(self.send)
        stop.clicked.connect(self.stopped.emit)
        self.heard.connect(self._heard)

    def send(self):
        if self.text.text().strip():
            self.submitted.emit(self.text.text().strip())

    def toggle_record(self):
        settings, key = self.context
        if self.recorder is None:
            if not settings.send_audio:
                self.status.setText("Turn on microphone audio in Settings → Voice first.")
                return
            try:
                self.recorder = Recorder(settings.audio_device)
            except Exception as exc:
                self.status.setText(f"Microphone error: {str(exc)[:150]}")
                return
            self.mic.setText("Finish")
            self.status.setText("Recording… press Finish when done.")
            return
        audio, self.recorder = self.recorder.stop(), None
        self.mic.setText("Record")
        self.mic.setEnabled(False)
        self.status.setText("Transcribing…")

        def run():
            try:
                self.heard.emit(transcribe(settings, key, audio), "")
            except Exception as exc:
                self.heard.emit("", type(exc).__name__)

        threading.Thread(target=run, daemon=True).start()

    def _heard(self, text, error):
        self.mic.setEnabled(True)
        if text:
            self.text.setText(text)
            self.status.setText("Check the text, then press Send.")
        else:
            self.status.setText(f"Could not transcribe ({error or 'no speech'}). This provider may not "
                                "support audio; you can type instead.")

    def closeEvent(self, event):
        if self.recorder:
            self.recorder.stop()
            self.recorder = None
            self.mic.setText("Record")
        super().closeEvent(event)
