"""Preferences for the desktop workspace."""
from dataclasses import replace
import os
import sys
from pathlib import Path
from urllib.parse import urlparse
from PySide6.QtCore import Qt, QTimer, QRectF, QUrl
from PySide6.QtGui import QColor, QPainter, QDesktopServices
from PySide6.QtWidgets import (QDialog, QVBoxLayout, QFormLayout, QHBoxLayout, QLineEdit, QCheckBox, QSpinBox, QPushButton, QWidget,
    QStackedWidget, QListWidget, QListWidgetItem, QMessageBox, QFrame, QScrollArea, QFileDialog,
    QSizePolicy, QLabel, QComboBox)
from audio.voice import test_microphone
from audio.devices import input_devices
from audio.local_voice import validate_model_path
from computer.capture import capture_image
from ui.widgets import TitleBar, label, tool, WheelSafeComboBox
from ui.icons import icon, brand_icon
from providers.registry import PROVIDERS
from ui.model_manager import ModelManager
from ui.provider_profiles import ProviderProfilesPage
from app import autostart
from ui.schedule_dialog import ScheduleDialog
from app.provider_profiles import SPEECH_ENGINES, voice_settings

# No model is filled in for the user: they choose one from their provider's list.
DEFAULTS = {p.name: (p.endpoint, p.default_model if p.name == "Local commands" else "")
            for p in PROVIDERS.all()}


def note(text):
    w = label(text, "muted")
    w.setWordWrap(True)
    return w


class MicMeter(QWidget):
    """A row of bars that fill with the live microphone level."""
    BARS = 28

    def __init__(self, parent=None):
        super().__init__(parent)
        self.setFixedHeight(18)
        self.setAccessibleName("Microphone level")
        self.level = 0.0

    def set_level(self, value):
        target = min(1.0, max(0.0, float(value) / 2800.0)) ** 0.6  # quiet speech stays visible
        self.level = max(target, self.level * 0.65)
        self.update()

    def reset(self):
        self.level = 0.0
        self.update()

    def paintEvent(self, _event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setPen(Qt.PenStyle.NoPen)
        slot = self.width() / self.BARS
        lit = round(self.level * self.BARS)
        for i in range(self.BARS):
            p.setBrush(QColor("#55D6A4" if i < lit else "#2C2C2C"))
            p.drawRoundedRect(QRectF(i * slot, 0, max(2.0, slot - 3), self.height()), 2, 2)
        p.end()


class SettingsDialog(QDialog):
    def __init__(self, settings, credentials, voice_events, hwnd, parent=None):
        super().__init__(parent)
        self.original = settings
        self.credentials = credentials
        self.voice_events = voice_events
        self.hwnd = hwnd
        self.result_settings = None
        self.setWindowTitle("AeroPilot settings")
        self.setWindowIcon(brand_icon())
        self.setWindowFlags(Qt.WindowType.Dialog | Qt.WindowType.FramelessWindowHint)
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
        self.setObjectName("settingsDialog")
        available = self.screen().availableGeometry()
        max_width = max(360, available.width() - 24)
        max_height = max(280, available.height() - 24)
        self.resize(min(760, max_width), min(640, max_height))
        self.setMinimumSize(min(580, max_width), min(380, max_height))
        root_layout = QVBoxLayout(self)
        root_layout.setContentsMargins(0, 0, 0, 0)
        root_layout.setSpacing(0)
        shell = QFrame()
        shell.setObjectName("settingsShell")
        root_layout.addWidget(shell)
        outer = QVBoxLayout(shell)
        outer.setContentsMargins(3, 3, 3, 3)
        outer.setSpacing(0)
        bar = TitleBar()
        bar.setObjectName("titlebar")
        row = QHBoxLayout(bar)
        row.setContentsMargins(20, 12, 14, 12)
        row.addWidget(label("Settings", "dialogTitle"))
        row.addStretch()
        row.addWidget(tool("close", self.reject, "Close settings"))
        outer.addWidget(bar)
        body = QVBoxLayout()
        body.setContentsMargins(16, 14, 16, 14)
        body.setSpacing(16)
        self.nav = QListWidget()
        self.nav.setObjectName("settingsNav")
        self.nav.setFlow(QListWidget.Flow.LeftToRight)  # tabs across the top
        self.nav.setFixedHeight(52)
        self.nav.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.pages = QStackedWidget()
        body.addWidget(self.nav)
        body.addWidget(self.pages, 1)
        outer.addLayout(body, 1)
        self.add_page("Model", "wave", self.provider_page(settings))
        self.add_page("Observation", "monitor", self.observation(settings))
        self.add_page("Voice", "mic", self.voice(settings))
        self.add_page("Controls", "cursor", self.controls(settings))
        self.model_manager = ModelManager(self)
        self.add_page("Models", "layers", self.model_manager)
        self.add_page("Performance", "wave", self.performance(settings))
        self.profiles_page = ProviderProfilesPage(settings, self.use_profile, self, credentials)
        self.add_page("Profiles", "layers", self.profiles_page)
        self.nav.currentRowChanged.connect(self.pages.setCurrentIndex)
        self.nav.setCurrentRow(0)
        self.update_transport()
        self.apply_advanced()  # again, now that the navigation exists
        footer_frame = QFrame()
        footer_frame.setObjectName("settingsFooter")
        footer = QHBoxLayout(footer_frame)
        footer.setContentsMargins(18, 12, 18, 14)
        footer.setSpacing(12)
        from ui.update_check import update_checker
        self.update_checker = update_checker()
        self.update_checker.finished.connect(self.update_finished)
        check_updates = QPushButton("Check for updates")
        check_updates.clicked.connect(self.check_updates)
        footer.addWidget(check_updates)
        self.update_status = QLabel("")
        footer.addWidget(self.update_status)
        footer.addStretch()
        cancel = QPushButton("Cancel")
        cancel.setMinimumSize(116, 40)
        cancel.clicked.connect(self.reject)
        save = QPushButton("Save settings")
        save.setObjectName("primary")
        save.setMinimumSize(156, 40)
        save.clicked.connect(self.save)
        footer.addWidget(cancel)
        footer.addWidget(save)
        outer.addWidget(footer_frame)
        voice_events.mic_test.connect(self.mic_finished)
        voice_events.level.connect(self.wave.set_level)
        if not settings.offline_mode and credentials.get(settings):
            QTimer.singleShot(0, self.model_manager.refresh_models)

    def done(self, result):
        if getattr(self, "update_checker", None):
            self.update_checker.finished.disconnect(self.update_finished)
        if getattr(self, "model_manager", None) and self.model_manager.job:
            self.model_manager.cancel()
        super().done(result)

    def check_updates(self):
        from app.version import RELEASE_REPOSITORY
        if not RELEASE_REPOSITORY:
            self.update_status.setText("Repository not configured.")
        elif self.update_checker.check(manual=True):
            self.update_status.setText("Checking…")
        else:
            self.update_status.setText("Check already running.")

    def update_finished(self, result, manual):
        if manual:
            status, release = result
            self.update_status.setText("" if status != "ok" else
                                       ("Update available." if release else "You are up to date."))

    def add_page(self, title, image, page):
        image = {"Appearance": "palette", "Model": "plug", "Models": "cube",
                 "Performance": "gauge", "Profiles": "user"}.get(title, image)
        item = QListWidgetItem(title)
        item.setData(Qt.UserRole, title)  # the shown text may be translated
        self.nav.addItem(item)
        scroll = QScrollArea()
        scroll.setWidgetResizable(True)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        scroll.setFrameShape(QFrame.Shape.NoFrame)
        page.setMinimumWidth(0)
        page.setSizePolicy(QSizePolicy.Policy.Ignored, QSizePolicy.Policy.Preferred)
        scroll.setWidget(page)
        page.setObjectName("settingsPage")
        self.pages.addWidget(scroll)

    def page(self, title, description):
        w = QWidget()
        layout = QVBoxLayout(w)
        layout.setContentsMargins(4, 4, 6, 6)
        layout.setSpacing(12)
        layout.addWidget(label(title, "heading"))
        layout.addWidget(note(description))
        return w, layout

    def appearance(self, s):
        w, layout = self.page("Appearance", "Adjust animations and visual motion.")
        self.motion = QCheckBox("Reduce motion")
        self.motion.setChecked(s.reduced_motion)
        layout.addWidget(self.motion)
        layout.addWidget(note("Disables pulsing edge glow, pointer halo, and overlay animations."))
        layout.addStretch()
        return w

    def performance(self, s):
        w, layout = self.page("Performance", "Adjust observation frequency independently of model requests.")
        form = QFormLayout()
        form.setRowWrapPolicy(QFormLayout.RowWrapPolicy.WrapLongRows)
        self.profile = WheelSafeComboBox()
        self.profile.addItems(["Low Resource", "Balanced", "High Performance", "Custom"])
        self.profile.setCurrentText(s.performance_profile)
        self.observation_interval = QSpinBox()
        self.observation_interval.setRange(125, 2000)
        self.observation_interval.setSingleStep(125)
        self.observation_interval.setSuffix(" ms")
        self.observation_interval.setValue(s.observation_interval_ms)
        form.addRow("Profile", self.profile)
        form.addRow("Observation interval", self.observation_interval)
        layout.addLayout(form)
        layout.addWidget(note("Local models may need several gigabytes of memory. CPU inference can take minutes on older hardware."))
        diagnostics = QPushButton("Open safe task diagnostics")
        diagnostics.setMinimumHeight(40)
        diagnostics.setToolTip(
            "Open task phases, provider timings, and action results. The diagnostic log excludes prompts and screenshots.")
        diagnostics.clicked.connect(self.open_task_diagnostics)
        layout.addWidget(diagnostics, alignment=Qt.AlignmentFlag.AlignLeft)
        layout.addStretch()
        self.profile.currentTextChanged.connect(self.apply_profile)
        self.observation_interval.valueChanged.connect(self.custom_profile)
        self.width.valueChanged.connect(self.custom_profile)
        self.rate.valueChanged.connect(self.custom_profile)
        return w

    @staticmethod
    def open_task_diagnostics():
        root = Path(os.environ.get("LOCALAPPDATA", Path.home())) / "AeroPilot" / "logs"
        path = root / "task-diagnostics.log"
        root.mkdir(parents=True, exist_ok=True)
        if not path.exists():
            path.write_text(
                "AeroPilot safe task diagnostics will appear here after the next task.\n",
                encoding="utf-8",
            )
        QDesktopServices.openUrl(QUrl.fromLocalFile(str(path)))

    def apply_profile(self, name):
        profiles = {"Low Resource": (800, 800, 6), "Balanced": (250, 1400, 12),
                    "High Performance": (125, 1920, 30)}
        if name not in profiles:
            return
        interval, width, rate = profiles[name]
        for widget, value in ((self.observation_interval, interval), (self.width, width), (self.rate, rate)):
            widget.blockSignals(True)
            widget.setValue(value)
            widget.blockSignals(False)

    def custom_profile(self, *_):
        self.profile.blockSignals(True)
        self.profile.setCurrentText("Custom")
        self.profile.blockSignals(False)

    def provider_page(self, s):
        w, layout = self.page("Model", "Pick a provider and a model, then enter your key.")
        form = QFormLayout()
        form.setRowWrapPolicy(QFormLayout.RowWrapPolicy.WrapLongRows)
        self.provider = WheelSafeComboBox()
        self.provider.addItems(list(DEFAULTS))
        self.provider.setCurrentText(s.provider)
        self.endpoint = QLineEdit(s.endpoint)
        self.model = QLineEdit(s.model)
        self.fallback_model = QLineEdit(s.fallback_model)
        self.fallback_model.setPlaceholderText("Optional model ID")
        self.transport = WheelSafeComboBox()
        self.transport.addItems(["Per step", "Realtime images"])
        self.transport.setCurrentText(s.vision_transport)
        self.realtime_model = QLineEdit(s.realtime_model)
        self.gemini_routing = QCheckBox("Enable Gemini model routing")
        self.gemini_routing.setChecked(s.gemini_routing)
        self.gemini_vision = QLineEdit(s.gemini_vision_model)
        self.gemini_reasoning = QLineEdit(s.gemini_reasoning_model)
        self.gemini_verify = QCheckBox("Verify completed tasks with Gemini")
        self.gemini_verify.setChecked(s.gemini_verify)
        self.gemini_verify_model = QLineEdit(s.gemini_verify_model)
        self.gemini_live = QLineEdit(s.gemini_live_model)
        self._provider_form = form
        self.key = QLineEdit()
        self.key.setEchoMode(QLineEdit.EchoMode.Password)
        self.key.setPlaceholderText("Enter API key")
        self.key_status = note("")
        form.addRow("Provider", self.provider)
        form.addRow("Endpoint", self.endpoint)
        form.addRow("Model", self.model)
        form.addRow("Fallback model", self.fallback_model)
        form.addRow("API key", self.key)
        self.choose_model = QPushButton("Choose model from list")
        self.choose_model.setMinimumHeight(38)
        self.choose_model.clicked.connect(self.show_models)
        form.addRow("", self.choose_model)
        form.addRow("Vision transport", self.transport)
        form.addRow("Realtime model", self.realtime_model)
        form.addRow(self.gemini_routing)
        form.addRow("Gemini vision model", self.gemini_vision)
        form.addRow("Gemini reasoning model", self.gemini_reasoning)
        form.addRow(self.gemini_verify)
        form.addRow("Gemini verification model", self.gemini_verify_model)
        form.addRow("Gemini Live model", self.gemini_live)
        layout.addLayout(form)
        layout.addWidget(self.key_status)
        self.openai_note = note("Realtime images sends changed snapshots during a task. It uses the official OpenAI endpoint and may incur additional charges.")
        self.gemini_note = note("Gemini routing uses the main Model field for fast actions, a vision model for visual questions, and a reasoning model for complex tasks. Verification runs on completion.")
        self.update_key_status(s)
        self.provider.currentTextChanged.connect(self.provider_changed)
        self.gemini_routing.toggled.connect(lambda _v: self.update_transport())
        self.gemini_verify.toggled.connect(lambda _v: self.update_transport())
        self.update_transport()
        layout.addWidget(self.openai_note)
        layout.addWidget(self.gemini_note)
        layout.addWidget(note("API keys are stored securely in Windows Credential Manager. Environment variables are also supported."))
        layout.addWidget(note("Retries honor Retry-After and can be stopped. If a fallback model is set, it is used when the main model is temporarily unavailable; it may be billed by your provider."))
        self.role_note = note("")
        self.advanced = QCheckBox("Show advanced options")
        layout.addWidget(self.role_note)
        layout.addWidget(self.advanced)
        self._notes = [layout.itemAt(i).widget() for i in range(layout.count())
                       if layout.itemAt(i).widget() and layout.itemAt(i).widget().text().startswith(
                           ("API keys are stored", "Retries honor"))]
        self.advanced.toggled.connect(lambda _on: self.apply_advanced())
        layout.addStretch()
        return w

    def show_models(self):
        """Open the list of models this key can use."""
        for i in range(self.nav.count()):
            if self.nav.item(i).data(Qt.UserRole) == "Models":
                self.nav.setCurrentRow(i)
        self.model_manager.refresh_models()

    def apply_advanced(self):
        """Show only provider, model and key unless the user asks for the rest."""
        form, on = self._provider_form, self.advanced.isChecked()
        provider = self.provider.currentText()
        routed = provider == "Gemini" and self.gemini_routing.isChecked()
        own_server = provider in ("Chat Completions", "Compatible")  # no default address
        rows = (self.fallback_model, self.transport, self.realtime_model, self.gemini_routing,
                self.gemini_vision, self.gemini_verify, self.gemini_verify_model, self.gemini_live)
        if not on:
            for widget in rows:
                form.setRowVisible(widget, False)
        form.setRowVisible(self.endpoint, provider != "Local commands" and (on or own_server))
        # With Gemini routing, tasks run on the reasoning model: that one is "Model".
        form.setRowVisible(self.gemini_reasoning, routed)
        form.setRowVisible(self.model, provider != "Local commands" and (on or not routed))
        form.labelForField(self.gemini_reasoning).setText("Model")
        form.labelForField(self.model).setText("Base model" if routed else "Model")
        self.openai_note.setVisible(on and provider == "OpenAI")
        self.gemini_note.setVisible(on and provider == "Gemini")
        for widget in self._notes:
            widget.setVisible(on)
        nav = getattr(self, "nav", None)
        if nav is not None:
            for i in range(nav.count()):
                if nav.item(i).data(Qt.UserRole) in ("Performance", "Profiles"):
                    nav.item(i).setHidden(not on)
        profiles = getattr(self, "profiles_page", None)
        roles = profiles.selections() if profiles else {}
        overridden = bool(roles.get("action") or roles.get("vision"))
        self.role_note.setText("A profile is assigned to the Action or Vision role, so it is used "
                               "instead of this model. Change it under Profiles." if overridden else "")
        self.role_note.setVisible(overridden)

    def observation(self, s):
        w, layout = self.page("Observation", "Choose what the assistant can see and share.")
        self.capture = QCheckBox("Allow local screen observation")
        self.share = QCheckBox("Allow images and window titles to be sent to the provider")
        for item, checked in ((self.capture, s.capture_enabled), (self.share, s.send_screen)):
            item.setChecked(checked)
            layout.addWidget(item)
        layout.addWidget(note(
            "AeroPilot works on the whole desktop. If provider sharing is on, screenshots can "
            "include every visible window."))
        test = QPushButton("Test local capture")
        test.setMinimumHeight(40)
        test.clicked.connect(self.test_capture)
        layout.addWidget(test, alignment=Qt.AlignmentFlag.AlignLeft)
        layout.addWidget(note("Screenshots are processed in memory. Provider requests may incur charges."))
        layout.addStretch()
        return w

    def voice(self, s):
        w, layout = self.page("Voice", "Set the input device and speech preferences.")
        self.audio = QCheckBox("Allow microphone audio while the microphone is active")
        self.audio.setChecked(s.send_audio)
        self.read = QCheckBox("Read replies using installed Windows voices")
        self.read.setChecked(s.read_aloud)
        layout.addWidget(self.audio)
        layout.addWidget(self.read)
        form = QFormLayout()
        form.setRowWrapPolicy(QFormLayout.RowWrapPolicy.WrapLongRows)
        self.voice_engine = WheelSafeComboBox()
        for name in SPEECH_ENGINES:
            if name != "Local Whisper" or not getattr(sys, "frozen", False):
                self.voice_engine.addItem(name)
        current = s.stt_engine or (s.voice_engine if s.voice_engine != "OpenAI" else "OpenAI")
        self.voice_engine.setCurrentText(current)
        form.addRow("Speech provider", self.voice_engine)
        self.stt_model = QLineEdit(s.stt_model)
        form.addRow("Speech model", self.stt_model)
        self.stt_endpoint = QLineEdit(s.stt_endpoint)
        self.stt_endpoint.setPlaceholderText("https://your-server/v1")
        form.addRow("Server URL", self.stt_endpoint)
        self.stt_key = QLineEdit()
        self.stt_key.setEchoMode(QLineEdit.EchoMode.Password)
        self.stt_key.setPlaceholderText("Leave blank to keep the saved key")
        form.addRow("API key", self.stt_key)
        self.whisper_path = QLineEdit(s.local_whisper_path)
        self.whisper_path.setPlaceholderText("faster-whisper model folder")
        self.whisper_browse = QPushButton("Browse")
        self.whisper_browse.setMinimumSize(104, 38)
        self.whisper_browse.clicked.connect(self.browse_whisper)
        path_row = QHBoxLayout()
        path_row.addWidget(self.whisper_path, 1)
        path_row.addWidget(self.whisper_browse)
        form.addRow("Local model", path_row)
        self.device = WheelSafeComboBox()
        self.device.addItem("Automatic", -1)
        for index, name in input_devices():
            self.device.addItem(name, index)
        self.device.setCurrentIndex(max(0, self.device.findData(s.audio_device)))
        form.addRow("Input device", self.device)
        layout.addLayout(form)
        self.voice_engine.currentTextChanged.connect(self.update_voice_engine)
        self.voice_engine.currentTextChanged.connect(lambda _: self.stt_model.clear())
        self.update_voice_engine()
        card = QFrame()
        card.setObjectName("micCard")
        card.setStyleSheet("QFrame#micCard { border: 1px solid #3A3A3A; border-radius: 10px; }")
        box = QVBoxLayout(card)
        box.setContentsMargins(14, 12, 14, 12)
        box.setSpacing(10)
        head = QHBoxLayout()
        head.addWidget(label("Microphone test", "cardTitle"), 1)
        self.mic_button = QPushButton("Test microphone")
        self.mic_button.setIcon(icon("mic", "#FFFFFF"))
        self.mic_button.setCursor(Qt.CursorShape.PointingHandCursor)
        self.mic_button.clicked.connect(self.test_mic)
        head.addWidget(self.mic_button)
        box.addLayout(head)
        self.wave = MicMeter()
        box.addWidget(self.wave)
        self.mic_status = note("Turn on microphone audio or press the button to test.")
        box.addWidget(self.mic_status)
        layout.addWidget(card)
        # clicked, not toggled: opening Settings with consent already on must not record.
        self.audio.clicked.connect(lambda checked: checked and self.test_mic())
        layout.addWidget(note("Microphone audio is sent only while the microphone is active. The local test does not upload audio. Gemini spoken replies are muted by default."))
        layout.addStretch()
        return w

    def browse_whisper(self):
        folder = QFileDialog.getExistingDirectory(self, "Choose faster-whisper model folder", self.whisper_path.text())
        if folder:
            self.whisper_path.setText(folder)

    def update_voice_engine(self):
        engine = self.voice_engine.currentText()
        local = engine == "Local Whisper"
        self.audio.setEnabled(not local)
        if local:
            self.audio.setChecked(False)
        self.stt_model.setPlaceholderText(SPEECH_ENGINES[engine][2] or "Uses the local model folder")
        self.stt_model.setEnabled(not local)
        self.stt_key.setEnabled(not local)
        self.stt_endpoint.setEnabled(engine == "Custom")
        self.whisper_path.setEnabled(local)
        self.whisper_browse.setEnabled(local)

    def controls(self, s):
        w, layout = self.page("Controls", "Set action speed and review preferences.")
        form = QFormLayout()
        form.setRowWrapPolicy(QFormLayout.RowWrapPolicy.WrapLongRows)
        self.width = QSpinBox()
        self.width.setRange(640, 2560)
        self.width.setSingleStep(160)
        self.width.setValue(s.image_width)
        self.steps = QSpinBox()
        self.steps.setRange(1, 100)
        self.steps.setValue(s.max_steps)
        self.retries = QSpinBox()
        self.retries.setRange(0, 5)
        self.retries.setValue(s.retry_limit)
        self.speed = QSpinBox()
        self.speed.setRange(1, 100)
        self.speed.setValue(s.mouse_speed)
        self.rate = QSpinBox()
        self.rate.setRange(1, 60)
        self.rate.setValue(s.requests_per_minute)
        for name, widget in (("Image width", self.width), ("Maximum steps", self.steps),
                             ("Transient recovery attempts", self.retries),
                             ("Cursor speed", self.speed), ("Requests per minute", self.rate)):
            form.addRow(name, widget)
        layout.addLayout(form)
        self.startup_updates = QCheckBox("Check for updates on startup")
        self.startup_updates.setChecked(s.check_updates_on_startup)
        layout.addWidget(self.startup_updates)
        self.language = QComboBox()
        self.language.addItem("English", "en")
        self.language.addItem("العربية", "ar")
        self.language.setCurrentIndex(max(0, self.language.findData(s.language)))
        layout.addWidget(QLabel("Language / اللغة (restart AeroPilot to apply · أعد تشغيل التطبيق)"))
        layout.addWidget(self.language)
        schedule = QPushButton("Scheduled tasks…")
        schedule.clicked.connect(lambda: ScheduleDialog(self).exec())
        layout.addWidget(schedule)
        self.autostart = QCheckBox("Start AeroPilot with Windows")
        self.autostart.setChecked(autostart.is_enabled())
        self.autostart.setEnabled(autostart.available())
        layout.addWidget(self.autostart)
        layout.addWidget(note("AeroPilot asks before running a terminal command, and before actions it "
                              "recognizes as deleting, buying, sending, subscribing or installing. It can "
                              "miss some. Other actions run without asking. Stop, Esc twice, or "
                              "Ctrl+Alt+Shift+F12 halts automation immediately."))
        layout.addStretch()
        return w

    def provider_changed(self, provider):
        endpoint, model = DEFAULTS[provider]
        self.endpoint.setText(endpoint)
        self.model.setText(model)
        self.fallback_model.clear()
        self.key.clear()
        self.share.setChecked(False)
        self.key_status.setText("Enter a key for this endpoint if required.")
        self.update_transport()

    def use_profile(self, profile):
        self.selected_profile = profile
        self.provider.setCurrentText(profile["protocol"])
        self.endpoint.setText(profile["endpoint"])
        self.model.setText(profile["model"])
        self.key.clear()
        self.share.setChecked(False)
        self.update_transport()
        self.nav.setCurrentRow(0)

    def update_transport(self):
        provider = self.provider.currentText()
        official = provider == "OpenAI"
        is_gemini = provider == "Gemini"
        local = provider == "Local commands"
        form = getattr(self, "_provider_form", None)
        self.endpoint.setEnabled(not local)
        self.key.setEnabled(not local)
        self.model.setEnabled(not local)
        self.fallback_model.setEnabled(not local)
        if form is not None:
            form.setRowVisible(self.endpoint, not local)
            form.setRowVisible(self.model, not local)
            form.setRowVisible(self.fallback_model, not local)
            form.setRowVisible(self.key, not local)
            form.setRowVisible(self.transport, official)
            form.setRowVisible(self.realtime_model, official)
            form.setRowVisible(self.gemini_routing, is_gemini)
            form.setRowVisible(self.gemini_vision, is_gemini and self.gemini_routing.isChecked())
            form.setRowVisible(self.gemini_reasoning, is_gemini and self.gemini_routing.isChecked())
            form.setRowVisible(self.gemini_verify, is_gemini)
            form.setRowVisible(self.gemini_verify_model, is_gemini and self.gemini_verify.isChecked())
            form.setRowVisible(self.gemini_live, is_gemini)
        for widget in (self.gemini_routing, self.gemini_vision, self.gemini_reasoning,
                       self.gemini_verify, self.gemini_verify_model, self.gemini_live):
            widget.setEnabled(is_gemini)
        self.transport.setEnabled(official)
        self.realtime_model.setEnabled(official)
        if hasattr(self, "openai_note"):
            self.openai_note.setVisible(official)
        if hasattr(self, "gemini_note"):
            self.gemini_note.setVisible(is_gemini)
        if not official:
            self.transport.setCurrentText("Per step")
        if hasattr(self, "advanced"):
            self.apply_advanced()
        self.update_key_status(replace(self.original, provider=provider,
                                       endpoint=self.endpoint.text().strip().rstrip("/")))

    def update_key_status(self, settings):
        has_key = bool(self.credentials.get(settings))
        self.key.setPlaceholderText("Saved securely — leave blank to keep" if has_key else "Enter API key")
        self.key_status.setText("A key is saved securely for this endpoint." if has_key
                                else "No key is saved for this endpoint.")

    def test_capture(self):
        if not self.capture.isChecked():
            QMessageBox.information(self, "Capture test", "Enable local screen observation first.")
            return
        try:
            _, image = capture_image(0, 640)
            QMessageBox.information(self, "Capture test", f"Captured {image.width} × {image.height} pixels locally.")
        except Exception as exc:
            QMessageBox.warning(self, "Capture test", str(exc))

    def test_mic(self):
        if not self.mic_button.isEnabled():
            return  # a test is already running
        self.mic_button.setEnabled(False)
        self.mic_button.setText("Recording…")
        self.mic_status.setText("Speak now. Recording locally for 4 seconds.")
        self.wave.reset()
        test_microphone(self.voice_events, self.device.currentData())

    def mic_finished(self, result):
        self.mic_status.setText(result)
        self.mic_button.setEnabled(True)
        self.mic_button.setText("Test again")
        self.wave.reset()

    def save(self):
        endpoint = self.endpoint.text().strip().rstrip("/")
        parsed = urlparse(endpoint)
        if self.fallback_model.text().strip() and self.transport.currentText() != "Per step":
            self.nav.setCurrentRow(0)
            QMessageBox.warning(self, "Settings", "Model fallback requires per-step planning.")
            return
        needed = [self.gemini_live]
        if self.gemini_routing.isChecked():
            needed += [self.gemini_vision, self.gemini_reasoning]
        if self.gemini_verify.isChecked():
            needed.append(self.gemini_verify_model)
        if self.provider.currentText() == "Gemini" and not all(f.text().strip() for f in needed):
            self.nav.setCurrentRow(0)
            QMessageBox.warning(self, "Gemini", "Enter a model ID for each Gemini role.")
            return
        if self.provider.currentText() != "Local commands" and (
                parsed.scheme not in ("http", "https") or not parsed.netloc or not self.model.text().strip()):
            self.nav.setCurrentRow(0)
            QMessageBox.warning(self, "Settings", "Enter a valid endpoint and choose a model.")
            return
        if self.share.isChecked() and not self.capture.isChecked():
            self.nav.setCurrentRow(1)
            QMessageBox.warning(self, "Settings", "Enable local observation before sharing screen images.")
            return
        if self.voice_engine.currentText() == "Local Whisper" and self.whisper_path.text().strip():
            try:
                validate_model_path(self.whisper_path.text().strip())
            except ValueError as exc:
                self.nav.setCurrentRow(2)
                QMessageBox.warning(self, "Voice settings", str(exc))
                return
        if self.transport.currentText() == "Realtime images" and (
                self.provider.currentText() != "OpenAI" or endpoint != "https://api.openai.com/v1"
                or not self.realtime_model.text().strip()):
            self.nav.setCurrentRow(0)
            QMessageBox.warning(self, "Settings", "Realtime images require the official OpenAI endpoint and a Realtime model.")
            return
        selected = getattr(self, "selected_profile", None)
        from app.provider_profiles import profile_settings
        caps = (profile_settings(self.original, selected).model_capabilities if selected and
                (selected["protocol"], selected["endpoint"], selected["model"]) ==
                (self.provider.currentText(), endpoint, self.model.text().strip()) else
                self.original.model_capabilities if
                (self.original.provider, self.original.endpoint, self.original.model) ==
                (self.provider.currentText(), endpoint, self.model.text().strip()) else {})
        result = replace(self.original, provider=self.provider.currentText(), endpoint=endpoint,
            check_updates_on_startup=self.startup_updates.isChecked(),
            language=self.language.currentData(),
            model_capabilities=caps,
            provider_profiles=self.profiles_page.profiles, role_profiles=self.profiles_page.selections(),
            fallback_model=self.fallback_model.text().strip(),
            gemini_routing=self.gemini_routing.isChecked(), gemini_vision_model=self.gemini_vision.text().strip(),
            gemini_reasoning_model=self.gemini_reasoning.text().strip(), gemini_verify=self.gemini_verify.isChecked(),
            gemini_verify_model=self.gemini_verify_model.text().strip(), gemini_live_model=self.gemini_live.text().strip(),
            model=self.model.text().strip(), capture_enabled=self.capture.isChecked(),
            observation_scope="desktop",
            target_window_title="", target_window_process="",
            vision_transport=self.transport.currentText(), realtime_model=self.realtime_model.text().strip() or "gpt-realtime-2.1",

            gemini_voice=self.original.gemini_voice,
            offline_mode=False,
            send_screen=self.share.isChecked(), preview=self.original.preview,
            send_audio=self.audio.isChecked(),
            live_speech_output=False,
            stt_engine=self.voice_engine.currentText(), stt_model=self.stt_model.text().strip(),
            stt_endpoint=self.stt_endpoint.text().strip().rstrip("/"),
            voice_engine=(self.voice_engine.currentText() if self.voice_engine.currentText()
                          in ("Gemini Live", "Local Whisper") else "OpenAI"), local_whisper_path=self.whisper_path.text().strip(),
            read_aloud=self.read.isChecked(),
            audio_device=self.device.currentData(), image_width=self.width.value(),
            performance_profile=self.profile.currentText(), observation_interval_ms=self.observation_interval.value(),
            max_steps=self.steps.value(), retry_limit=self.retries.value(),
            requests_per_minute=self.rate.value(),
            approval_mode="Autonomous", mouse_speed=self.speed.value(),
            always_on_top=self.original.always_on_top, accent="Mono",
            recover_conversation=self.original.recover_conversation,
            glass_level=self.original.glass_level, reduced_motion=self.original.reduced_motion,
            compact_on_start=self.original.compact_on_start)
        if self.key.text():
            self.credentials.set(result, self.key.text().strip())
        if self.stt_key.text().strip() and self.stt_key.isEnabled():
            self.credentials.set(voice_settings(result), self.stt_key.text().strip())
        if self.autostart.isChecked() != autostart.is_enabled():
            try:
                autostart.set_enabled(self.autostart.isChecked())
            except OSError:
                QMessageBox.warning(self, "Settings", "Windows did not allow changing the startup option.")
        self.result_settings = result
        self.accept()

