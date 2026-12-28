"""The AeroPilot desktop workspace."""
import ctypes
import time
from ctypes import wintypes as w
from PySide6.QtCore import Qt, QTimer, QSize, QVariantAnimation, QEasingCurve
from PySide6.QtGui import QPixmap, QActionGroup, QIcon, QColor
from PySide6.QtWidgets import QStylePainter, QStyleOptionToolButton, QStyle
from PySide6.QtWidgets import (QApplication, QWidget, QFrame, QLabel, QPushButton, QComboBox,
    QHBoxLayout, QVBoxLayout, QListWidget, QCheckBox, QFileDialog, QMessageBox,
    QSystemTrayIcon, QMenu, QTabWidget, QToolButton, QScrollArea, QSizePolicy,
    QGridLayout)
from app.attachments import read_attachment
from app.provider_profiles import voice_settings, supports_voice_transport
from agent.orchestrator import Agent, Events
from agent.direct_commands import parse_direct_command
from audio.voice import VoiceEvents, SpeechOutput
from audio.manager import create_voice
from computer.windows import windows, client_bounds, window_available, title_of, process_name
from computer.local_test import LocalWorkflow
from ui.overlay import OverlayManager
from ui.edge_glow import EdgeGlowManager
from ui.activity_capsule import ActivityCapsule
from ui.preview import Preview, PreviewEvents
from ui.settings_dialog import SettingsDialog
from ui.glass import GlassWindow
from ui.design import D
from ui.icons import icon, brand_icon, brand_pixmap
from ui.theme import stylesheet
from ui.task_progress import TaskProgress
from ui.floating_bar import FloatingBar
from ui.widgets import (TitleBar, ChatView, Composer, PreviewSurface, PreviewDialog, HistoryDialog,
                        TimelineView, PlanList, Waveform, StatusPill, label, action, tool,
                        WheelSafeComboBox)


def logo(size=38):
    return brand_pixmap(size)


class NavButton(QToolButton):
    """Sidebar entry with left-aligned text and a native icon-only collapsed state."""

    def paintEvent(self, event):
        painter = QStylePainter(self)
        option = QStyleOptionToolButton()
        self.initStyleOption(option)
        if self.toolButtonStyle() == Qt.ToolButtonStyle.ToolButtonTextOnly:
            option.text = ""
            option.icon = QIcon()
            option.features &= ~QStyleOptionToolButton.ToolButtonFeature.HasMenu
            painter.drawComplexControl(QStyle.ComplexControl.CC_ToolButton, option)
            painter.setPen(QColor(D.ink if self.isChecked() else D.secondary))
            painter.drawText(self.rect().adjusted(14, 0, -8, 0),
                             Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignLeft, self.text())
        else:
            painter.drawComplexControl(QStyle.ComplexControl.CC_ToolButton, option)


class MainWindow(GlassWindow):
    def __init__(self, settings, credentials, app):
        super().__init__()
        self.settings, self.credentials, self.app = settings, credentials, app
        self.runner = None
        self.active = False
        self.approval_box = None
        self.attachments = []
        self.history = []
        self.voice_active = False
        self.voice_state = ""
        self.voice_failure = ""
        self.voice_session = None
        self.compact = False
        self.preview_dialog = None
        self.history_dialog = None
        self._mode_anim = None
        self._hide_after_fade = False
        self._visibility_anim = QVariantAnimation(self)
        self._visibility_anim.setDuration(D.normal)
        self._visibility_anim.setEasingCurve(QEasingCurve.Type.OutCubic)
        self._visibility_anim.valueChanged.connect(self.setWindowOpacity)
        self._visibility_anim.finished.connect(self.visibility_finished)
        self.expanded_geometry = None
        self.quitting = False
        self.hotkey_hwnd = 0
        self._taskbar_hook = None
        self._taskbar_hook_callback = None
        self._taskbar_capture = None
        self.events = Events()
        self.events.event.connect(self.log)
        self.events.approval.connect(self.confirm_action)
        self.events.highlight.connect(self.show_mark)
        self.events.guidance.connect(self.show_marks)
        self.events.frame.connect(self.voice_frame)
        self.events.finished.connect(self.finished)
        self.events.target.connect(self.target_changed)
        self.events.target_lost.connect(self.target_lost)
        self.events.draft.connect(self.show_draft)
        self.events.plan.connect(self.show_plan)
        self.events.phase.connect(self.show_phase)
        self.events.step.connect(self.show_step)
        self.voice_events = VoiceEvents()
        self.voice_events.status.connect(self.voice_status)
        self.voice_events.partial.connect(self.voice_partial)
        self.voice_events.final.connect(self.voice_final)
        self.voice_events.ended.connect(self.voice_ended)
        self.voice_events.speech_started.connect(self.voice_started_speaking)
        self.voice_events.assistant_text.connect(self.voice_assistant_text)
        self.voice_events.speech_error.connect(self.log)
        self.speech = SpeechOutput(self.voice_events)
        self.preview_events = PreviewEvents()
        self.preview_events.frame.connect(self.preview_frame)
        self.preview_events.error.connect(self.preview_error)
        self.preview = Preview(self.preview_events)
        self.overlay = OverlayManager(app)
        self.edge_glow = EdgeGlowManager(app)
        self.capsule = None
        self.activity_phase = "Observing"
        self.setWindowTitle("AeroPilot")
        self.app.setWindowIcon(brand_icon())
        self.setWindowIcon(brand_icon())
        screen = QApplication.primaryScreen().availableGeometry()
        minimum_width = min(1100, max(600, screen.width() - 20))
        minimum_height = min(700, max(420, screen.height() - 20))
        self.setMinimumSize(minimum_width, minimum_height)
        self.resize(min(max(1200, minimum_width), screen.width() - 20),
                    min(max(800, minimum_height), screen.height() - 20))
        self.build()
        self.voice_events.level.connect(self.voice_level)
        self.voice_events.mic_test.connect(self.reset_waveform)
        self.apply_settings()
        self.refresh_windows()
        self.welcome()
        self.move(screen.center() - self.rect().center())
        if self.settings.compact_on_start:
            self.toggle_compact(animate=False, persist=False)
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.poll)
        self.timer.setInterval(100)
        QTimer.singleShot(0, self.register_stop_hotkey)
        self.tray = None
        if QSystemTrayIcon.isSystemTrayAvailable():
            self.tray = QSystemTrayIcon(brand_icon(), self)
            menu = QMenu(self)
            menu.addAction("Show AeroPilot", self.show_window)
            menu.addAction("Stop task", self.stop_task)
            menu.addAction("Quit", self.quit_app)
            self.tray.setContextMenu(menu)
            self.tray.activated.connect(lambda reason: self.show_window()
                if reason == QSystemTrayIcon.ActivationReason.DoubleClick else None)
            self.tray.show()

    def build(self):
        center = QWidget()
        center.setObjectName("root")
        self.setCentralWidget(center)
        shell = QHBoxLayout(center)
        shell.setContentsMargins(0, 0, 0, 0)
        shell.setSpacing(0)
        self.nav_panel = QWidget()
        self.nav_panel.setObjectName("navigationRail")
        self.nav_panel.setFixedWidth(200)
        nav = QVBoxLayout(self.nav_panel)
        nav.setContentsMargins(12, 12, 12, 12)
        nav.setSpacing(8)
        brand_row = QHBoxLayout()
        self.emblem = QLabel()
        self.emblem.setFixedSize(28, 28)
        self.emblem.setPixmap(logo(28))
        brand_row.addWidget(self.emblem)
        self.brand_label = label("AeroPilot", "brand")
        self.brand_label.setObjectName("navBrand")
        brand_row.addWidget(self.brand_label, 1)
        nav.addLayout(brand_row)
        self.status = StatusPill()
        nav.addSpacing(14)
        self.nav_workspace = self.make_nav_button("home", "Workspace", self.show_workspace)
        self.nav_workspace.setChecked(True)
        self.nav_history = self.make_nav_button("history", "History", self.open_history)
        self.nav_tools = self.make_nav_button("tools", "Tools")
        self.nav_settings = self.make_nav_button("settings", "Settings", self.open_settings)
        self.setup_button = self.nav_settings
        for button in (self.nav_workspace, self.nav_history, self.nav_tools, self.nav_settings):
            nav.addWidget(button)
        nav.addStretch(1)
        self.compact_button = action("compact", "Compact Mode", self.toggle_compact, tip="Switch to compact mode")
        self.compact_button.setObjectName("navButton")
        nav.addWidget(self.compact_button)
        nav.addWidget(self.status)
        shell.addWidget(self.nav_panel)

        right = QWidget()
        self.right_column = QVBoxLayout(right)
        self.right_column.setContentsMargins(0, 0, 0, 0)
        self.right_column.setSpacing(0)
        shell.addWidget(right, 1)
        header = TitleBar()
        self.workspace_header = header
        header.setObjectName("titlebar")
        header.setFixedHeight(40)
        header.double_clicked.connect(self.toggle_maximize)
        row = QHBoxLayout(header)
        row.setContentsMargins(0, 0, 0, 0)
        row.setSpacing(0)
        self.collapse_button = tool("compact", self.toggle_sidebar, "Collapse sidebar", "windowButton")
        row.addWidget(self.collapse_button)
        self.view_title = label("Workspace", "cardTitle")
        row.addWidget(self.view_title)
        row.addStretch(1)
        row.addWidget(tool("minus", self.showMinimized, "Minimize", "windowButton"))
        self.max_button = tool("maximize", self.toggle_maximize, "Maximize or restore", "windowButton")
        row.addWidget(self.max_button)
        close = tool("close", self.close, "Close window", "windowButton")
        close.setObjectName("windowClose")
        row.addWidget(close)
        self.right_column.addWidget(header)

        body = QWidget()
        self.body_row = QHBoxLayout(body)
        self.body_row.setContentsMargins(12, 12, 12, 12)
        self.body_row.setSpacing(10)
        self.right_column.addWidget(body, 1)
        self.floating = FloatingBar()
        self.floating.hide()
        self.floating.submitted.connect(self.submit_floating)
        self.floating.microphone.connect(self.toggle_voice)
        self.floating.stopped.connect(self.stop_task)
        self.floating.paused.connect(
            lambda: self.resume_task() if self.runner and not self.runner.control.running.is_set()
            else self.pause_task())
        self.floating.expanded.connect(self.toggle_compact)
        self.floating.settings.connect(self.open_settings)
        self.body_row.addWidget(self.floating, 1)
        self.sidebar = QWidget()
        side = QVBoxLayout(self.sidebar)
        side.setContentsMargins(0, 0, 0, 0)
        side.setSpacing(12)

        desktop = QFrame()
        desktop.setObjectName("sideCard")
        self.desktop_layout = QVBoxLayout(desktop)
        d = self.desktop_layout
        d.setContentsMargins(13, 13, 13, 13)
        d.setSpacing(9)
        heading = QHBoxLayout()
        heading.addWidget(label("Screen", "cardTitle"))
        heading.addStretch()
        self.refresh = tool("refresh", self.refresh_windows, "Refresh windows")
        heading.addWidget(self.refresh)
        d.addLayout(heading)
        self.target_label = label("Target window", "muted")
        d.addWidget(self.target_label)
        self.target = WheelSafeComboBox()
        self.target.setSizeAdjustPolicy(QComboBox.SizeAdjustPolicy.AdjustToMinimumContentsLengthWithIcon)
        self.target.setMinimumContentsLength(12)
        self.target.setMinimumWidth(0)
        self.target.setToolTip("Choose the window to observe")
        self.target.setAccessibleName("Target window")
        self.target.currentIndexChanged.connect(self.selection_changed)
        self.target.activated.connect(self.steer_target)
        d.addWidget(self.target)
        self.preview_label = PreviewSurface()
        self.preview_container = QWidget()
        self.preview_container.setObjectName("previewContainer")
        preview_stack = QGridLayout(self.preview_container)
        preview_stack.setContentsMargins(0, 0, 0, 0)
        preview_stack.setSpacing(0)
        preview_stack.addWidget(self.preview_label, 0, 0)
        self.preview_overlay = QWidget()
        self.preview_overlay.setObjectName("previewOverlay")
        overlay_layout = QVBoxLayout(self.preview_overlay)
        overlay_layout.setContentsMargins(8, 8, 8, 10)
        overlay_layout.addStretch(1)
        self.preview_on_button = QPushButton("Turn on")
        self.preview_on_button.setObjectName("previewTurnOn")
        self.preview_on_button.setToolTip("Turn on the existing local screen preview")
        self.preview_on_button.clicked.connect(lambda: self.preview_check.setChecked(True))
        overlay_layout.addWidget(self.preview_on_button, alignment=Qt.AlignmentFlag.AlignHCenter)
        preview_stack.addWidget(self.preview_overlay, 0, 0)
        d.addWidget(self.preview_container)
        preview_row = QHBoxLayout()
        self.preview_check = QCheckBox("Show preview")
        self.preview_check.toggled.connect(self.toggle_preview)
        preview_row.addWidget(self.preview_check)
        preview_row.addStretch()
        self.preview_expand = tool("expand", self.open_preview, "Fullscreen preview")
        self.preview_expand.setEnabled(False)
        preview_row.addWidget(self.preview_expand)
        d.addLayout(preview_row)
        self.capture_status = label("Observation off", "muted")
        self.capture_status.setWordWrap(True)
        d.addWidget(self.capture_status)
        side.addWidget(desktop)

        execution = QFrame()
        execution.setObjectName("sideCard")
        execution.setMinimumHeight(165)
        self.execution_layout = QVBoxLayout(execution)
        e = self.execution_layout
        e.setContentsMargins(13, 13, 13, 13)
        e.setSpacing(8)
        heading = QHBoxLayout()
        heading.addWidget(label("Activity", "cardTitle"))
        heading.addStretch()
        e.addLayout(heading)
        self.execution_tabs = QTabWidget()
        self.timeline = TimelineView()
        self.execution_tabs.addTab(self.timeline, "Timeline")
        self.plan_list = PlanList()
        self.plan_list.setWordWrap(True)
        self.execution_tabs.addTab(self.plan_list, "Plan")
        self.activity = QListWidget()
        self.activity.setWordWrap(True)
        self.execution_tabs.addTab(self.activity, "Log")
        e.addWidget(self.execution_tabs, 1)
        side.addWidget(execution, 1)
        self.side_scroller = QScrollArea()
        self.side_scroller.setObjectName("sideScroll")
        self.side_scroller.setFrameShape(QFrame.Shape.NoFrame)
        self.side_scroller.setWidgetResizable(True)
        self.side_scroller.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.side_scroller.setFixedWidth(360)
        self.side_scroller.setWidget(self.sidebar)

        self.main = QWidget()
        self.main.setObjectName("workspacePanel")
        self.main_layout = QVBoxLayout(self.main)
        main = self.main_layout
        main.setContentsMargins(16, 15, 16, 13)
        main.setSpacing(10)
        self.conversation_head = QWidget()
        top = QHBoxLayout(self.conversation_head)
        top.setContentsMargins(0, 0, 0, 0)
        top.addStretch()
        self.history_button = self.nav_history
        self.clear_button = tool("trash", self.clear_history, "Clear chat")
        top.addWidget(self.clear_button)
        self.tools_button = self.nav_tools
        self.nav_tools.setFocusPolicy(Qt.FocusPolicy.TabFocus)
        self.tools_button.setObjectName("navButton")
        self.tools_button.setPopupMode(QToolButton.ToolButtonPopupMode.InstantPopup)
        menu = QMenu(self.tools_button)
        menu.setToolTipsVisible(True)
        self.local_button = menu.addAction(icon("monitor"), "Local workflow test", self.local_test)
        self.overlay_button = menu.addAction(icon("cursor"), "Preview guidance", self.test_overlay)
        self.control_test_button = menu.addAction(icon("stop"), "Test stop", self.test_stop)
        self.local_button.setToolTip("Run the built-in local workflow test")
        self.overlay_button.setToolTip("Show sample guidance marks on Microphone and Send")
        self.control_test_button.setToolTip("Start a harmless task to try the stop controls")
        menu.addSeparator()
        self.voice_menu = menu.addMenu(icon("mic"), "Voice controls")
        self.mic_action = self.voice_menu.addAction("Start microphone")
        self.mic_action.setCheckable(True)
        self.mic_action.triggered.connect(self.toggle_voice)
        self.voice_menu.addSeparator()
        self.voice_mode_group = QActionGroup(self)
        self.voice_mode_group.setExclusive(True)
        self.voice_mode_actions = []
        for index, mode in enumerate(("Push to talk", "Live voice", "Realtime conversation")):
            mode_action = self.voice_menu.addAction(mode)
            mode_action.setCheckable(True)
            mode_action.triggered.connect(lambda checked=False, i=index: self.set_voice_mode(i))
            self.voice_mode_group.addAction(mode_action)
            self.voice_mode_actions.append(mode_action)
        self.voice_menu.addSeparator()
        self.auto_voice_action = self.voice_menu.addAction("Auto-send")
        self.auto_voice_action.setCheckable(True)
        self.tools_button.setMenu(menu)
        self.voice_options_button = QToolButton()
        self.voice_options_button.setObjectName("voiceOptionsButton")
        self.voice_options_button.setIcon(icon("chevron-down"))
        self.voice_options_button.setIconSize(QSize(14, 14))
        self.voice_options_button.setFixedSize(24, 36)
        self.voice_options_button.setToolTip("Voice mode and Auto-send")
        self.voice_options_button.setAccessibleName("Voice mode and Auto-send")
        self.voice_options_menu = QMenu(self.voice_options_button)
        self.voice_options_menu.setToolTipsVisible(True)
        for mode_action in self.voice_mode_actions:
            self.voice_options_menu.addAction(mode_action)
        self.voice_options_menu.addSeparator()
        self.voice_options_menu.addAction(self.auto_voice_action)
        self.voice_options_button.setMenu(self.voice_options_menu)
        self.voice_options_button.setPopupMode(QToolButton.ToolButtonPopupMode.InstantPopup)
        main.addWidget(self.conversation_head)
        self.task_progress = TaskProgress()
        self.chat = ChatView()
        self.chat.motion = not self.settings.reduced_motion
        self.status.set_motion(not self.settings.reduced_motion)
        self.chat.suggested.connect(self.use_suggestion)
        main.addWidget(self.chat, 1)
        self.compact_summary = label("Ready for a task.", "muted")
        self.compact_summary.setWordWrap(True)
        self.compact_summary.hide()
        main.addWidget(self.compact_summary, 1)
        self.attach_label = label("", "muted")
        self.attach_label.setWordWrap(True)
        main.addWidget(self.attach_label)
        self.live_message = label("", "liveMessage")
        self.live_message.setWordWrap(True)
        self.live_message.setTextFormat(Qt.TextFormat.PlainText)
        self.live_message.hide()
        main.addWidget(self.live_message)
        compose = QFrame()
        compose.setObjectName("composer")
        outer = QVBoxLayout(compose)
        outer.setContentsMargins(12, 8, 10, 8)
        outer.setSpacing(4)
        box = QHBoxLayout()
        box.setSpacing(6)
        self.attach_button = tool("plus", self.attach, "Attach files")
        self.attach_button.setFixedSize(36, 36)
        box.addWidget(self.attach_button, 0, Qt.AlignmentFlag.AlignVCenter)
        self.input = Composer()
        self.input.setPlaceholderText("Describe a task or ask about your screen…")
        self.input.submit.connect(self.send)
        self.input.setMinimumWidth(0)
        self.input.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Preferred)
        self.wave = Waveform()
        self.wave.setMinimumWidth(180)
        self.wave.setMaximumWidth(360)
        self.wave.hide()
        wave_row = QHBoxLayout()
        wave_row.setContentsMargins(0, 0, 0, 0)
        wave_row.addStretch(1)
        wave_row.addWidget(self.wave, 0, Qt.AlignmentFlag.AlignCenter)
        wave_row.addStretch(1)
        outer.addWidget(self.input)
        outer.addLayout(wave_row)
        outer.addLayout(box)
        box.addStretch(1)
        self.mic_button = tool("mic", self.toggle_voice, "Turn microphone on")
        self.mic_button.setCheckable(True)
        box.addWidget(self.mic_button, 0, Qt.AlignmentFlag.AlignVCenter)
        box.addWidget(self.voice_options_button, 0, Qt.AlignmentFlag.AlignVCenter)
        self.voice_mode = WheelSafeComboBox()
        self.voice_mode.addItems(["Push to talk", "Live voice", "Realtime conversation"])
        if voice_settings(self.settings).voice_engine == "Gemini Live":
            self.voice_mode.setCurrentIndex(2)
        self.voice_mode.setParent(compose)
        self.voice_mode.hide()
        self.auto_voice = QCheckBox("Auto-send")
        self.auto_voice.setChecked(bool(getattr(self.settings, "voice_auto_send", True)))
        self.auto_voice_action.toggled.connect(self.auto_voice.setChecked)
        self.auto_voice.toggled.connect(self.set_voice_auto_send)
        self.voice_mode.setToolTip("Voice conversation mode")
        self.voice_mode.setAccessibleName("Voice conversation mode")
        self.auto_voice.setParent(compose)
        self.auto_voice.hide()
        self.send_button = action("send", "", self.send, "primary", "Send task")
        self.send_button.setAccessibleName("Send")
        self.send_button.setFixedSize(36, 36)
        box.addWidget(self.send_button, 0, Qt.AlignmentFlag.AlignVCenter)
        main.addWidget(compose)
        self.input.setFocus()
        self.control_panel = QFrame()
        self.control_panel.setObjectName("controlPanel")
        controls = QVBoxLayout(self.control_panel)
        controls.setContentsMargins(0, 0, 0, 0)
        controls.setSpacing(6)
        button_grid = QGridLayout()
        button_grid.setContentsMargins(0, 0, 0, 0)
        button_grid.setHorizontalSpacing(6)
        button_grid.setVerticalSpacing(6)
        self.pause_button = action("pause", "Pause", self.pause_task)
        self.takeover_button = action("hand", "Take over", self.take_over)
        self.resume_button = action("play", "Resume", self.resume_task)
        self.stop_button = action("stop", "Stop", self.stop_task, "danger", "Stop current task")
        for b in (self.resume_button, self.pause_button, self.takeover_button, self.stop_button):
            b.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Fixed)
            b.setMinimumWidth(0)
            b.setMinimumHeight(34)
        button_grid.addWidget(self.resume_button, 0, 0)
        button_grid.addWidget(self.pause_button, 0, 1)
        button_grid.addWidget(self.takeover_button, 1, 0)
        button_grid.addWidget(self.stop_button, 1, 1)
        button_grid.setColumnStretch(0, 1)
        button_grid.setColumnStretch(1, 1)
        self.pause_button.setToolTip("Pause automation (available while a task runs)")
        self.takeover_button.setToolTip("Pause and clear guidance so you can work manually")
        self.resume_button.setToolTip("Resume a paused task")
        controls.addLayout(button_grid)
        self.stop_hint = label("Press Esc twice to stop", "muted")
        self.stop_hint.setWordWrap(True)
        self.stop_hint.setAlignment(Qt.AlignmentFlag.AlignHCenter | Qt.AlignmentFlag.AlignVCenter)
        controls.addWidget(self.stop_hint)
        side.insertWidget(1, self.control_panel)
        side.insertWidget(2, self.task_progress)
        self.body_row.addWidget(self.main, 1)
        self.body_row.addWidget(self.side_scroller, 0)
        self.update_controls()
        if hasattr(self, "update_voice_menu"):
            self.update_voice_menu()

    def set_voice_mode(self, index):
        if 0 <= index < self.voice_mode.count() and self.voice_mode.isEnabled():
            self.voice_mode.setCurrentIndex(index)
            self.update_voice_menu()

    def set_voice_auto_send(self, enabled):
        enabled = bool(enabled)
        if getattr(self.settings, "voice_auto_send", True) == enabled:
            return
        self.settings.voice_auto_send = enabled
        try:
            self.settings.save()
        except OSError:
            self.log("Could not save voice auto-send preference.")
        self.update_voice_menu()

    def update_voice_menu(self):
        if not hasattr(self, "mic_action"):
            return
        self.mic_action.blockSignals(True)
        self.mic_action.setChecked(bool(self.voice_active))
        self.mic_action.setText("Stop microphone" if self.voice_active else "Start microphone")
        self.mic_action.setEnabled(self.mic_button.isEnabled() or self.voice_active)
        self.mic_action.blockSignals(False)
        for index, mode_action in enumerate(self.voice_mode_actions):
            mode_action.blockSignals(True)
            mode_action.setChecked(self.voice_mode.currentIndex() == index)
            mode_action.setEnabled(self.voice_mode.isEnabled() and self.voice_mode.model().item(index).isEnabled())
            mode_action.blockSignals(False)
        self.auto_voice_action.blockSignals(True)
        self.auto_voice_action.setChecked(self.auto_voice.isChecked())
        self.auto_voice_action.setEnabled(self.auto_voice.isEnabled())
        self.auto_voice_action.blockSignals(False)

    def make_nav_button(self, glyph, text, callback=None):
        button = NavButton()
        button.setObjectName("navButton")
        button.setText(text)
        button.setIcon(icon(glyph))
        button.setIconSize(QSize(18, 18))
        button.setToolButtonStyle(Qt.ToolButtonStyle.ToolButtonTextOnly)
        button.setToolTip(text)
        button.setCheckable(glyph == "home")
        button.setAutoRaise(True)
        button.setMinimumHeight(38)
        button.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Fixed)
        if callback:
            button.clicked.connect(callback)
        return button

    def show_workspace(self):
        self.view_title.setText("Workspace")
        self.nav_workspace.setChecked(True)
        if not self.compact:
            self.main.show()
            self.side_scroller.show()

    def show_tools(self):
        if getattr(self, "tools_button", None) and self.tools_button.menu():
            self.tools_button.menu().popup(self.tools_button.mapToGlobal(self.tools_button.rect().bottomLeft()))

    def toggle_sidebar(self):
        collapsed = self.nav_panel.width() > 56
        self.nav_panel.setFixedWidth(56 if collapsed else 200)
        self.brand_label.setVisible(not collapsed)
        self.status.setVisible(not collapsed)
        names = {self.nav_workspace: "Workspace", self.nav_history: "History",
                 self.nav_tools: "Tools", self.nav_settings: "Settings"}
        for button in names:
            button.setToolButtonStyle(Qt.ToolButtonStyle.ToolButtonIconOnly if collapsed
                                      else Qt.ToolButtonStyle.ToolButtonTextOnly)
            button.setText("" if collapsed else names[button])
        self.compact_button.setText("" if collapsed else "Compact Mode")
        self.collapse_button.setToolTip("Expand sidebar" if collapsed else "Collapse sidebar")

    def showEvent(self, event):
        super().showEvent(event)
        QTimer.singleShot(0, self.resize_preview)

    def welcome(self):
        self.chat.welcome(not self.settings.capture_enabled or not self.settings.send_screen)
        if self.settings.provider == "Local commands":
            self.status.setText("Ready")
        elif not self.settings.capture_enabled or not self.settings.send_screen:
            self.status.setText("Setup needed")
        else:
            self.status.setText("Ready")

    def say(self, who, message):
        self.chat.append_message(who, message)
        self.compact_summary.setText(who + " · " + message[:220])
        if who != "You" and hasattr(self, "floating"):
            self.floating.show_message(message)

    def record_history(self):
        if hasattr(self, "lifecycle"):
            self.lifecycle.record(self.history)

    def submission_error(self, message):
        """Show a rejected submission where the user can see why it stayed in the composer."""
        self.log(message)
        self.say("AeroPilot", message)

    def submit_floating(self, message):
        self.input.setPlainText(message)
        self.send()
        if not self.input.toPlainText().strip():
            self.floating.input.clear()
            self.floating.show_message("Working…" if self.active else "")

    def use_suggestion(self, suggestion):
        prompts = {
            "Guide me": "Show me where to click for the next step.",
            "Summarize window": "Summarize what is visible in the selected window.",
            "Open Notepad": "Open Notepad.",
        }
        self.input.setPlainText(prompts.get(suggestion, suggestion))
        self.input.setFocus()
        self.input.moveCursor(self.input.textCursor().MoveOperation.End)

    def show_phase(self, phase):
        if self.capsule:
            self.capsule.set_state(phase, bool(self.runner and not self.runner.control.running.is_set()))
        if self.active:
            self.activity_phase = phase
            if self.runner and not self.runner.control.running.is_set():
                return
            self.task_progress.set_phase(phase)
            self.status.setText(phase)
            self.floating.show_message(phase + "…")

    def show_step(self, number, title, state, detail):
        self.timeline.update_step(number, title, state, detail)

    def log(self, message):
        self.activity.addItem(message)
        while self.activity.count() > 150:
            self.activity.takeItem(0)
        self.activity.scrollToBottom()

    def show_draft(self, message):
        self.live_message.setText("AeroPilot · " + message[:600] if message else "")
        self.live_message.setVisible(bool(message))

    def show_plan(self, steps):
        self.plan_list.set_plan(steps)

    def apply_settings(self):
        self.unregister_stop_hotkey()
        self.app.setStyleSheet(stylesheet(self.settings))
        self.app.setProperty("reducedMotion", self.settings.reduced_motion)
        self.emblem.setPixmap(logo(28))
        self.setWindowIcon(brand_icon())
        if getattr(self, "tray", None):
            self.tray.setIcon(brand_icon())
        self.apply_glass(self.settings.glass_level)
        self.chat.motion = not self.settings.reduced_motion
        self.timeline.motion = not self.settings.reduced_motion
        self.plan_list.motion = not self.settings.reduced_motion
        self.overlay.motion = not self.settings.reduced_motion
        self.setWindowFlag(Qt.WindowType.WindowStaysOnTopHint, self.settings.always_on_top)
        QTimer.singleShot(0, self.register_stop_hotkey)
        self.preview_check.blockSignals(True)
        self.preview_check.setChecked(self.settings.preview and self.settings.capture_enabled)
        self.preview_check.blockSignals(False)
        self.preview_check.setEnabled(self.settings.capture_enabled)
        self.toggle_preview(self.preview_check.isChecked(), persist=False)
        self.refresh_voice_controls()
        self.update_observation_status()

    def refresh_voice_controls(self):
        voice = self.settings if self.settings.offline_mode else voice_settings(self.settings)
        local = voice.voice_engine == "Local Whisper"
        key_available = bool(not local and not voice.offline_mode and
                             getattr(self, "credentials", None) and self.credentials.get(voice))
        available = (bool(voice.local_whisper_path) if local else
                     key_available and voice.send_audio and supports_voice_transport(voice))
        self.voice_available = bool(available)
        if local and self.voice_mode.currentIndex() == 2:
            self.voice_mode.setCurrentIndex(1)
        self.voice_mode.model().item(2).setEnabled(not local)
        self.mic_button.setEnabled(True)
        for widget in (self.voice_mode, self.auto_voice):
            widget.setEnabled(self.voice_available)
        self.update_voice_ui()
        if hasattr(self, "update_voice_menu"):
            self.update_voice_menu()

    def update_voice_ui(self, state=None, details=""):
        """Keep microphone status consistent in the composer and compact bar."""
        if state is not None:
            self.voice_state = state
        active = bool(self.voice_active)
        color = D.teal if active else D.secondary if self.voice_available else D.muted
        if active:
            button_tip = "Turn microphone off"
            accessible = "Microphone on · " + (self.voice_state or "Connecting")
        elif self.voice_failure:
            button_tip = self.voice_failure + " · Click to retry"
            accessible = "Microphone error · Click to retry"
        elif self.voice_available:
            button_tip = "Turn microphone on"
            accessible = "Microphone off · Ready"
        else:
            button_tip = "Voice is not configured · open Voice settings"
            accessible = button_tip
        for button in (getattr(self, "mic_button", None), getattr(self.floating, "mic", None)):
            if button is None:
                continue
            button.setIcon(icon("mic", color))
            button.setChecked(active)
            button.setToolTip(button_tip)
            button.setAccessibleName(accessible)
        status = self.voice_state if active else "Voice error" if self.voice_failure else ""
        info = details or self.voice_failure or status
        self.floating.set_voice_status(status, info)
        listening = active and self.voice_state in ("Listening", "Speaking")
        self.wave.setVisible(listening)
        if not listening:
            self.wave.reset()
        if self.capsule and self.active:
            paused = bool(self.runner and not self.runner.control.running.is_set())
            self.capsule.set_state(self.voice_state if active else self.activity_phase, paused)

    def open_settings(self):
        self.open_settings_page("Appearance")

    def open_voice_settings(self):
        self.open_settings_page("Voice")

    def open_settings_page(self, page_title):
        if self.active or self.voice_active:
            if page_title == "Voice":
                self.log("Finish or stop the active task before opening Voice settings.")
            return
        self.nav_workspace.setChecked(True)
        dialog = SettingsDialog(self.settings, self.credentials, self.voice_events,
                                self.target.currentData(), self)
        page_items = dialog.nav.findItems(page_title, Qt.MatchFlag.MatchExactly)
        if page_items:
            dialog.nav.setCurrentItem(page_items[0])
        if dialog.exec() and dialog.result_settings:
            self.settings = dialog.result_settings
            if hasattr(self, "lifecycle"):
                self.lifecycle.set_recovery(self.settings.recover_conversation)
                self.record_history()
            try:
                self.settings.save()
            except OSError as exc:
                QMessageBox.warning(self, "Settings", "Could not save settings. " + str(exc))
            self.apply_settings()
            if self.compact != self.settings.compact_on_start:
                self.toggle_compact(animate=False, persist=False)
            self.show()
            self.status.setText("Ready" if self.settings.provider == "Local commands" or
                                self.settings.capture_enabled and self.settings.send_screen
                                else "Setup needed")
            self.log("Settings updated")

    def refresh_windows(self, clear_selection=False):
        old = self.target.currentData() if self.target.count() and not clear_selection else None
        saved_title = self.settings.target_window_title
        saved_process = self.settings.target_window_process.casefold()
        self.target.blockSignals(True)
        self.target.clear()
        self.target.addItem("Select a window or Desktop", None)
        self.target.model().item(0).setEnabled(False)
        self.target.addItem("Desktop · all displays", 0)
        available = windows(include_minimized=True)
        for win in available:
            self.target.addItem(win.title[:55], win.hwnd)
        index = self.target.findData(old) if old is not None else -1
        if index < 0 and not clear_selection:
            if saved_title == "__desktop__":
                index = self.target.findData(0)
            elif saved_title:
                for win in available:
                    if win.title == saved_title and (not saved_process or
                                                     process_name(win.hwnd).casefold() == saved_process):
                        index = self.target.findData(win.hwnd)
                        break
        if index < 0:
            index = 0 if clear_selection else self.target.findData(0)
            if index < 0:
                index = 0
        self.target.setCurrentIndex(max(0, index))
        self.target.blockSignals(False)
        self.selection_changed()

    def target_changed(self, hwnd):
        index = self.target.findData(hwnd)
        if index < 0:
            self.refresh_windows()
            index = self.target.findData(hwnd)
        if index >= 0:
            self.target.setCurrentIndex(index)

    def target_lost(self, hwnd):
        if self.target.currentData() != hwnd:
            return
        self.refresh_windows(clear_selection=True)
        self.log("Selected window unavailable · choose a window or Desktop")

    def selection_changed(self):
        hwnd = self.target.currentData()
        self.preview.hwnd = hwnd or 0
        self.update_preview_on_button()
        if hwnd is not None:
            if hwnd == 0:
                self.settings.target_window_title = "__desktop__"
                self.settings.target_window_process = ""
            else:
                self.settings.target_window_title = title_of(hwnd)
                self.settings.target_window_process = process_name(hwnd)
            try:
                self.settings.save()
            except OSError:
                self.log("Could not save the selected window.")
            if self.settings.preview and self.settings.capture_enabled and not self.preview_check.isChecked():
                self.preview_check.setChecked(True)
        if self.target.currentData() is None and self.preview_check.isChecked():
            self.preview_check.setChecked(False)

    def steer_target(self, index):
        if self.active and isinstance(self.runner, Agent):
            hwnd = self.target.itemData(index) or 0
            if self.runner.change_target(hwnd):
                self.cancel_pending_review()
                self.overlay.clear()
                self.log("Target changed · replanning")
                self.status.setText("Replanning")

    def cancel_pending_review(self):
        if self.approval_box:
            self.approval_box.reject()

    def toggle_preview(self, enabled, persist=True):
        if enabled and self.target.currentData() is None:
            self.preview_check.blockSignals(True)
            self.preview_check.setChecked(False)
            self.preview_check.blockSignals(False)
            self.log("Select a window or Desktop before showing a preview.")
            return
        if enabled and not self.settings.capture_enabled:
            self.preview_check.blockSignals(True)
            self.preview_check.setChecked(False)
            self.preview_check.blockSignals(False)
            self.log("Enable local observation in Setup to show a preview.")
            return
        self.settings.preview = bool(enabled)
        self.preview_expand.setEnabled(bool(enabled))
        self.update_preview_on_button()
        self.resize_preview()
        if enabled:
            self.preview_label.inactive("Sampling screenshots…")
            self.preview.start(self.target.currentData() or 0)
        else:
            self.preview.stop()
            self.preview_label.inactive()
            if self.preview_dialog:
                self.preview_dialog.close()
        if persist:
            try:
                self.settings.save()
            except OSError:
                self.log("Could not save preview preference.")
        self.update_observation_status()

    def update_preview_on_button(self):
        if not hasattr(self, "preview_on_button"):
            return
        enabled = (self.target.currentData() is not None and self.settings.capture_enabled)
        self.preview_on_button.setEnabled(enabled)
        show_overlay = not self.preview_check.isChecked()
        self.preview_overlay.setVisible(show_overlay)
        if show_overlay:
            self.preview_overlay.raise_()

    def update_observation_status(self):
        if self.active and isinstance(self.runner, Agent):
            if not self.runner.control.running.is_set():
                text = "Paused · screen sharing paused"
            elif self.settings.send_screen:
                text = ("Screen sharing · realtime images" if self.settings.vision_transport == "Realtime images"
                        else "Screen sharing · per-step images")
            else:
                text = "Local observation only"
        elif self.active and isinstance(self.runner, LocalWorkflow):
            text = "Local test · observing Notepad"
        elif self.preview_check.isChecked():
            text = "Preview · sampling screenshots"
        elif self.settings.capture_enabled:
            text = "Observation allowed · idle"
        else:
            text = "Observation off · enable in Settings"
        self.capture_status.setText(text)

    def preview_frame(self, hwnd, data):
        if not self.preview_check.isChecked() or hwnd != (self.target.currentData() or 0):
            return
        pix = QPixmap()
        if pix.loadFromData(data, "JPEG"):
            self.preview_label.set_frame(pix)
            if self.preview_dialog:
                self.preview_dialog.set_frame(pix)

    def open_preview(self):
        if not self.preview_check.isChecked():
            return
        if not self.preview_dialog:
            self.preview_dialog = PreviewDialog(self)
            self.preview_dialog.finished.connect(self.preview_closed)
            if self.preview_label.frame_pix:
                self.preview_dialog.set_frame(self.preview_label.frame_pix)
        self.preview_dialog.show()
        self.preview_dialog.raise_()
        self.preview_dialog.showFullScreen()
        self.preview_dialog.raise_()
        self.preview_dialog.activateWindow()

    def preview_closed(self):
        dialog, self.preview_dialog = self.preview_dialog, None
        if dialog:
            dialog.deleteLater()

    def preview_error(self, message):
        if self.preview_check.isChecked():
            self.preview_label.inactive("Preview unavailable")

    def attach(self):
        if len(self.attachments) >= 4:
            self.log("Up to four attachments are supported.")
            return
        paths, _ = QFileDialog.getOpenFileNames(self, "Attach files", "",
                                                "Text and images (*.txt *.md *.csv *.png *.jpg *.jpeg)")
        for path in paths[:4 - len(self.attachments)]:
            try:
                self.attachments.append(read_attachment(path))
            except (OSError, ValueError, UnicodeError) as exc:
                QMessageBox.warning(self, "Attachment", str(exc))
        self.update_attachment_label()

    def update_attachment_label(self):
        self.attach_label.setText("Attached · " + ", ".join(a.name for a in self.attachments)
                                  if self.attachments else "")

    def send(self):
        self.submit_message(self.input.toPlainText(), source="text")

    def submit_message(self, message, *, source="text"):
        """Dispatch typed or transcribed speech through the existing agent path."""
        message = message.strip()
        if not message:
            return
        from_voice = source == "voice"
        clear_input = not from_voice
        attachments = [] if from_voice else self.attachments
        if self.active:
            if isinstance(self.runner, Agent):
                self.say("You", message)
                self.history.append("User: " + message)
                self.record_history()
                if clear_input:
                    self.input.clear()
                self.runner.add_feedback(message)
                if hasattr(self.voice_session, "interrupt"):
                    self.voice_session.interrupt()
                label = "Spoken" if from_voice else "Typed"
                self.voice_context(label + " user correction: " + message)
                self.cancel_pending_review()
                self.overlay.clear()
                self.status.setText("Replanning")
                self.log("User feedback received · replanning")
                self.update_controls()
            return
        use_gemini = not self.settings.offline_mode and self.settings.provider == "Gemini" and self.settings.gemini_routing
        direct = parse_direct_command(message) if not attachments and not use_gemini and (
            not self.settings.role_profiles or self.settings.provider == "Local commands"
            or self.settings.offline_mode) else None
        if self.settings.offline_mode and not direct:
            self.submission_error("Offline mode supports local direct commands only.")
            return
        if self.settings.provider == "Local commands" and not direct:
            self.submission_error("Local commands support opening applications and typing in a new Notepad window.")
            return
        if not direct and (not self.settings.capture_enabled or not self.settings.send_screen):
            self.submission_error("Open Setup to enable screen observation and sharing.")
            self.open_settings()
            return
        if not direct and self.target.currentData() is None:
            self.submission_error("Select a target window or Desktop before starting a task.")
            return
        if not direct and self.target.currentData() and not window_available(self.target.currentData()):
            self.target_lost(self.target.currentData())
            self.submission_error("The window was closed or minimized. Select an open window or Desktop and send again.")
            return
        if not direct and not self.credentials.get(self.settings):
            self.submission_error("A provider key is required.")
            self.open_settings()
            return
        if attachments:
            box = QMessageBox(self)
            box.setWindowTitle("Send attachments")
            box.setTextFormat(Qt.TextFormat.PlainText)
            box.setText("Send these attachments to " + self.settings.endpoint + "?\n\n" +
                        "\n".join(a.name for a in attachments))
            box.setStandardButtons(QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.Cancel)
            box.setDefaultButton(QMessageBox.StandardButton.Cancel)
            if box.exec() != QMessageBox.StandardButton.Yes:
                return
        self.speech.stop()
        self.runner = Agent(self.settings, self.credentials, self.events)
        self.timeline.reset()
        self.plan_list.clear()
        self.active = True
        self.status.setText("Working")
        self.update_controls()
        prior = self.history[-12:]
        try:
            self.runner.start(message, self.target.currentData() or 0, prior, attachments)
        except Exception as exc:
            self.active = False
            self.runner = None
            self.status.setText("Error")
            self.update_controls()
            self.submission_error(f"Could not start the task ({type(exc).__name__}).")
            return
        self.say("You", message)
        self.voice_context(("Spoken" if from_voice else "Typed") + " task instruction: " + message)
        if clear_input:
            self.input.clear()
        self.history.append("User: " + message)
        self.record_history()
        if clear_input:
            self.attachments = []
            self.update_attachment_label()

    def confirm_action(self, description):
        if not self.active or not isinstance(self.runner, Agent) or self.runner.control.cancelled.is_set():
            return
        # Approval must remain reachable while AeroPilot is in its compact
        # floating mode, even when the target application is in front.
        parent = self.floating if self.compact else self
        box = QMessageBox(parent)
        task_approval = description.startswith("Approve this task?")
        box.setWindowTitle("Approve task" if task_approval else "Review proposed action")
        box.setIcon(QMessageBox.Icon.Question)
        box.setTextFormat(Qt.TextFormat.PlainText)
        box.setText(description)
        box.setStandardButtons(QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.Cancel)
        box.button(QMessageBox.StandardButton.Yes).setText("Approve task" if task_approval else "Approve action")
        box.setDefaultButton(QMessageBox.StandardButton.Cancel)
        box.setWindowModality(Qt.WindowModality.ApplicationModal)
        box.setWindowFlag(Qt.WindowType.WindowStaysOnTopHint, True)
        self.approval_box = box
        self.status.setText("Review needed")
        self.task_progress.set_phase("Review needed")
        def answer(result):
            self.approval_box = None
            if isinstance(self.runner, Agent):
                self.runner.answer_approval(result == QMessageBox.StandardButton.Yes)
            box.deleteLater()
            if self.active:
                self.status.setText("Working")
                self.task_progress.set_phase("Planning")
        box.finished.connect(answer)
        box.open()
        box.raise_()
        box.activateWindow()

    def show_mark(self, x, y, x2, y2, label, style):
        if not self.overlay.show(x, y, x2, y2, label, style):
            self.log("Annotation could not be mapped to a display.")

    def show_marks(self, marks):
        if not self.overlay.show_many(marks):
            self.log("Annotations could not be mapped to a display.")

    def test_overlay(self):
        rect = client_bounds(int(self.winId()))
        sx, sy = rect.width / self.width(), rect.height / self.height()
        marks = []
        for number, widget, name, color in ((1, self.mic_button, "Microphone", "green"),
                                             (2, self.send_button, "Send", "blue")):
            pos = widget.mapTo(self, widget.rect().topLeft())
            x, y = rect.left + round(pos.x() * sx), rect.top + round(pos.y() * sy)
            marks.append((x, y, x + round(widget.width() * sx), y + round(widget.height() * sy),
                          name, "box", color, number))
        self.show_marks(marks)
        self.log("Guidance preview requested")

    def test_stop(self):
        if self.active:
            return
        from computer.local_test import StopTest
        self.runner = StopTest(self.events)
        self.timeline.reset()
        self.plan_list.clear()
        self.active = True
        self.status.setText("Stop test")
        self.update_controls()
        self.runner.start()

    def finished(self, outcome, message):
        self.active = False
        self.timeline.finish(outcome, message)
        self.runner = None
        self.status.setText("Ready" if outcome == "complete" else
                            "Needs input" if outcome == "question" else
                            "Error" if outcome == "error" else "Stopped")
        self.log(message)
        self.say("AeroPilot", message)
        self.history.append("AeroPilot: " + message)
        self.record_history()
        if self.voice_active and hasattr(self.voice_session, "context"):
            self.voice_context("Task result: " + message, respond=True)
        elif self.settings.read_aloud:
            self.speech.speak(message)
        self.update_controls()

    def local_test(self):
        if self.active:
            return
        box = QMessageBox(self)
        box.setWindowTitle("Local workflow test")
        box.setTextFormat(Qt.TextFormat.PlainText)
        box.setText("Open and maximize a new blank Notepad window, navigate its Edit menu when available, "
                    "type a test line, and verify the result locally? The window will remain open.")
        box.setStandardButtons(QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.Cancel)
        box.setDefaultButton(QMessageBox.StandardButton.Cancel)
        if box.exec() != QMessageBox.StandardButton.Yes:
            return
        self.runner = LocalWorkflow(self.events)
        self.timeline.reset()
        self.plan_list.clear()
        self.active = True
        self.status.setText("Local test")
        self.update_controls()
        self.runner.start()

    def pause_task(self):
        if self.active and self.runner:
            self.runner.control.pause()
            self.status.setText("Paused")
            self.log("Automation paused")
            self.update_controls()

    def take_over(self):
        if self.active and self.runner:
            self.runner.control.pause()
            self.overlay.clear()
            self.speech.stop()
            if hasattr(self.voice_session, "interrupt"):
                self.voice_session.interrupt()
            self.status.setText("Manual control")
            self.log("Manual control requested · paused")
            self.update_controls()

    def resume_task(self):
        if self.active and self.runner:
            self.runner.control.resume()
            self.status.setText("Working")
            self.log("Automation resumed")
            self.update_controls()

    def stop_task(self):
        # Signal cancellation before touching audio or overlays so Stop stays
        # immediate even if a voice transport is shutting down.
        if self.active and self.runner:
            self.runner.control.stop()
            self.activity_phase = "Stopping"
            self.task_progress.set_phase("Stopping")
            self.status.setText("Stopping")
            if self.approval_box:
                self.approval_box.reject()
            self.log("Stop requested")
            self.update_controls()
        self.speech.stop()
        self.overlay.clear()
        if self.voice_session:
            self.voice_session.stop(cancel=True)

    def poll(self):
        if not self.active or not self.runner:
            return
        result = self.runner.control.poll()
        if result == "stop":
            self.stop_task()
        elif result == "takeover":
            self.status.setText("Manual control")
            self.log("Manual input detected · paused")
            self.update_controls()

    def register_stop_hotkey(self):
        self.unregister_stop_hotkey()
        hwnd = int(self.winId())
        user = ctypes.windll.user32
        user.RegisterHotKey.argtypes = [w.HWND, ctypes.c_int, w.UINT, w.UINT]
        self.hotkey_hwnd = hwnd
        self.stop_hotkey_registered = bool(user.RegisterHotKey(hwnd, 0xA301, 0x4000 | 0x0001 | 0x0002 | 0x0004, 0x7B))
        self.open_hotkey_registered = bool(user.RegisterHotKey(hwnd, 0xA302, 0x4000 | 0x0002, 0x20))
        if self.stop_hotkey_registered:
            self.stop_hint.setText("Ctrl+Alt+Shift+F12 · Esc twice to stop")
        self.register_taskbar_toggle()

    def register_taskbar_toggle(self):
        """Observe Explorer's taskbar button activation without a mouse hook."""
        if self._taskbar_hook:
            return
        try:
            user = ctypes.windll.user32
            shell = user.FindWindowW("Shell_TrayWnd", None)
            if not shell:
                return
            shell_pid = w.DWORD()
            user.GetWindowThreadProcessId(w.HWND(shell), ctypes.byref(shell_pid))
            callback_type = ctypes.WINFUNCTYPE(
                None, w.HANDLE, w.DWORD, w.HWND, w.LONG, w.LONG, w.DWORD, w.DWORD)
            self._taskbar_hook_callback = callback_type(self._taskbar_event)
            user.SetWinEventHook.argtypes = [
                w.DWORD, w.DWORD, w.HMODULE, callback_type, w.DWORD, w.DWORD, w.DWORD]
            user.SetWinEventHook.restype = w.HANDLE
            # Explorer reports mouse capture on its task list when a taskbar
            # button is clicked. Filtering to Explorer avoids observing other apps.
            self._taskbar_hook = user.SetWinEventHook(
                0x0008, 0x0009, None, self._taskbar_hook_callback,
                shell_pid.value, 0, 0x0002)
        except (AttributeError, OSError, TypeError, ValueError):
            self._taskbar_hook = None
            self._taskbar_hook_callback = None

    def _taskbar_event(self, hook, event, hwnd, object_id, child_id, thread_id, timestamp):
        """Toggle only when Explorer reports a left-click on AeroPilot's button."""
        try:
            user = ctypes.windll.user32
            class_name = ctypes.create_unicode_buffer(64)
            user.GetClassNameW(hwnd, class_name, len(class_name))
            if class_name.value != "MSTaskListWClass":
                return
            if event == 0x0008:  # EVENT_SYSTEM_CAPTURESTART
                self._taskbar_capture = (self.isActiveWindow(), self.isMinimized(), time.monotonic())
                return
            if event != 0x0009 or not self._taskbar_capture:  # EVENT_SYSTEM_CAPTUREEND
                return
            was_active, was_minimized, started = self._taskbar_capture
            self._taskbar_capture = None
            if not was_active or was_minimized or time.monotonic() - started > 3:
                return
            point = w.POINT()
            if not user.GetCursorPos(ctypes.byref(point)):
                return
            name = self._accessible_name_at(point.x, point.y)
            normalized = "".join(ch for ch in name if ch.isprintable()).casefold()
            if self.windowTitle().casefold() not in normalized:
                return
            # Let Explorer finish handling the click first. If Windows already
            # minimized us, this is a no-op; otherwise provide the expected toggle.
            QTimer.singleShot(0, self._minimize_after_taskbar_click)
        except (AttributeError, OSError, TypeError, ValueError):
            self._taskbar_capture = None

    @staticmethod
    def _accessible_name_at(x, y):
        """Return the MSAA name under a point, without importing a mouse hook."""
        class VariantUnion(ctypes.Union):
            _fields_ = [("llVal", ctypes.c_longlong), ("lVal", ctypes.c_long),
                        ("pointer", ctypes.c_void_p)]

        class Variant(ctypes.Structure):
            _anonymous_ = ("value",)
            _fields_ = [("vt", w.WORD), ("reserved1", w.WORD), ("reserved2", w.WORD),
                        ("reserved3", w.WORD), ("value", VariantUnion)]

        ole32 = ctypes.windll.ole32
        oleacc = ctypes.windll.oleacc
        oleaut = ctypes.windll.oleaut32
        initialized = ole32.CoInitialize(None) in (0, 1)
        accessible = ctypes.c_void_p()
        child = Variant()
        try:
            get_accessible = oleacc.AccessibleObjectFromPoint
            get_accessible.argtypes = [w.POINT, ctypes.POINTER(ctypes.c_void_p),
                                       ctypes.POINTER(Variant)]
            get_accessible.restype = ctypes.c_long
            if get_accessible(w.POINT(x, y), ctypes.byref(accessible),
                              ctypes.byref(child)) != 0 or not accessible.value:
                return ""
            vtable = ctypes.cast(accessible, ctypes.POINTER(
                ctypes.POINTER(ctypes.c_void_p))).contents
            get_name = ctypes.WINFUNCTYPE(
                ctypes.c_long, ctypes.c_void_p, ctypes.POINTER(Variant),
                ctypes.POINTER(ctypes.c_void_p))(vtable[10])
            bstr = ctypes.c_void_p()
            if get_name(accessible, ctypes.byref(child), ctypes.byref(bstr)) != 0 or not bstr.value:
                return ""
            try:
                oleaut.SysStringLen.argtypes = [ctypes.c_void_p]
                oleaut.SysStringLen.restype = w.UINT
                return ctypes.wstring_at(bstr, oleaut.SysStringLen(bstr))
            finally:
                oleaut.SysFreeString(bstr)
        finally:
            if accessible.value:
                vtable = ctypes.cast(accessible, ctypes.POINTER(
                    ctypes.POINTER(ctypes.c_void_p))).contents
                release = ctypes.WINFUNCTYPE(w.ULONG, ctypes.c_void_p)(vtable[2])
                release(accessible)
            if initialized:
                ole32.CoUninitialize()

    def _minimize_after_taskbar_click(self):
        if self.isVisible() and not self.isMinimized() and self.isActiveWindow():
            self.showMinimized()

    def unregister_stop_hotkey(self):
        taskbar_hook = getattr(self, "_taskbar_hook", None)
        if taskbar_hook:
            try:
                ctypes.windll.user32.UnhookWinEvent(taskbar_hook)
            except (AttributeError, OSError):
                pass
            self._taskbar_hook = None
            self._taskbar_hook_callback = None
            self._taskbar_capture = None
        hwnd = getattr(self, "hotkey_hwnd", 0)
        if hwnd:
            ctypes.windll.user32.UnregisterHotKey(w.HWND(hwnd), 0xA301)
            ctypes.windll.user32.UnregisterHotKey(w.HWND(hwnd), 0xA302)
            self.hotkey_hwnd = 0

    def nativeEvent(self, event_type, message):
        try:
            msg = w.MSG.from_address(int(message))
            if msg.message == 0x0312 and msg.wParam == 0xA301:
                self.stop_task()
                return True, 0
            if msg.message == 0x0312 and msg.wParam == 0xA302:
                self.show_window()
                if not self.compact:
                    self.toggle_compact(animate=False, persist=False)
                self.floating.input.setFocus()
                return True, 0
        except (ValueError, TypeError):
            pass
        return super().nativeEvent(event_type, message)

    def update_controls(self):
        paused = self.active and self.runner and not self.runner.control.running.is_set()
        self.edge_glow.update(self.active, bool(paused), not self.settings.reduced_motion)
        self.control_panel.setVisible(bool(self.active))
        if self.active:
            if self.capsule:
                paused = bool(self.runner and not self.runner.control.running.is_set())
                self.capsule.set_state(self.activity_phase, paused)
            if self.capsule is None:
                self.capsule = ActivityCapsule(self.app.primaryScreen(), logo())
                self.capsule.workspace_requested.connect(self.show_window)
                self.capsule.stop_requested.connect(self.stop_task)
                self.capsule.pause_requested.connect(
                    lambda: self.resume_task() if self.runner and not self.runner.control.running.is_set()
                    else self.pause_task())
            self.capsule.set_state(self.activity_phase, bool(paused))
            self.capsule.show()
        elif self.capsule:
            self.capsule.close()
            self.capsule.deleteLater()
            self.capsule = None
            self.activity_phase = "Observing"
        if self.active and self.runner:
            if not self.task_progress.active:
                provider = self.settings.provider if isinstance(self.runner, Agent) else "local test"
                self.task_progress.begin(provider)
            self.task_progress.set_paused(bool(paused))
        else:
            self.task_progress.end()
        self.timeline.set_activity(bool(self.active), bool(paused))
        self.pause_button.setEnabled(bool(self.active and not paused))
        self.takeover_button.setEnabled(bool(self.active and not paused))
        self.resume_button.setEnabled(bool(paused))
        stopping = bool(self.active and self.runner and self.runner.control.cancelled.is_set())
        self.stop_button.setEnabled(bool(self.active and not stopping))
        self.update_preview_on_button()
        self.floating.stop.setVisible(bool(self.active))
        self.floating.stop.setEnabled(not stopping)
        self.floating.pause.setVisible(bool(self.active))
        if self.capsule:
            self.capsule.stop.setEnabled(not stopping)
        self.floating.mic.setEnabled(not self.active or isinstance(self.runner, Agent))
        self.setup_button.setEnabled(not self.active)
        self.local_button.setEnabled(not self.active)
        self.control_test_button.setEnabled(not self.active)
        self.overlay_button.setEnabled(not self.active)
        self.clear_button.setEnabled(not self.active)
        self.attach_button.setEnabled(not self.active)
        self.refresh.setEnabled(not self.active or isinstance(self.runner, Agent))
        self.target.setEnabled(not self.active or isinstance(self.runner, Agent))
        self.send_button.setToolTip("Send and resume the task" if paused else "Send task")
        self.send_button.setAccessibleName("Send and resume" if paused else "Send")
        self.update_observation_status()
        if hasattr(self, "timer"):
            if self.active and not self.timer.isActive():
                self.timer.start()
            elif not self.active:
                self.timer.stop()

    def clear_history(self):
        if self.history or self.attachments:
            result = QMessageBox.question(self, "Clear conversation",
                "Clear this session's conversation, attachments, and activity?",
                QMessageBox.StandardButton.Yes | QMessageBox.StandardButton.Cancel,
                QMessageBox.StandardButton.Cancel)
            if result != QMessageBox.StandardButton.Yes:
                return
        if self.history_dialog:
            self.history_dialog.close()
        self.history.clear()
        self.record_history()
        self.attachments.clear()
        self.update_attachment_label()
        self.chat.clear()
        self.activity.clear()
        self.plan_list.clear()
        self.timeline.reset()
        self.welcome()

    def open_history(self):
        self.nav_workspace.setChecked(True)
        if not self.history_dialog:
            self.history_dialog = HistoryDialog(self.history, self)
            self.history_dialog.finished.connect(self.history_closed)
        else:
            self.history_dialog.set_messages(self.history)
        self.history_dialog.show()
        self.history_dialog.raise_()

    def history_closed(self):
        dialog, self.history_dialog = self.history_dialog, None
        if dialog:
            dialog.deleteLater()

    def toggle_voice(self):
        if self.voice_active:
            self.voice_session.stop()
            self.mic_button.setEnabled(False)
            self.update_voice_ui("Stopping")
            self.update_voice_menu()
            return
        if not getattr(self, "voice_available", False):
            self.open_voice_settings()
            return
        voice = self.settings if self.settings.offline_mode else voice_settings(self.settings)
        key = "" if self.settings.offline_mode else self.credentials.get(voice)
        if self.settings.offline_mode and voice.voice_engine != "Local Whisper":
            self.open_voice_settings()
            return
        local = voice.voice_engine == "Local Whisper"
        if not local and (not key or not voice.send_audio or not supports_voice_transport(voice)):
            self.open_voice_settings()
            return
        session = create_voice(self.voice_mode.currentText(), self.voice_events, voice)
        self.voice_failure = ""
        self.speech.stop()
        self.voice_active = True
        self.update_voice_ui("Connecting")
        self.update_voice_menu()
        self.setup_button.setEnabled(False)
        self.voice_session = session
        self.voice_mode.setEnabled(False)
        self.voice_session.start(key, self.voice_mode.currentIndex() != 0, self.settings.audio_device)
        if hasattr(self.voice_session, "publish") and isinstance(self.runner, Agent) and self.runner.latest_frame:
            self.voice_session.publish(self.runner.latest_frame)
        if hasattr(self.voice_session, "context") and self.history:
            self.voice_session.context("Conversation context:\n" + "\n".join(self.history[-12:]))
        self.voice_status("Starting local transcription" if local else "Connecting to transcription")

    def voice_context(self, message, respond=False):
        if self.voice_active and hasattr(self.voice_session, "context"):
            self.voice_session.context(message, respond)

    def voice_frame(self, frame):
        if not self.settings.offline_mode and self.voice_active and hasattr(self.voice_session, "publish"):
            self.voice_session.publish(frame)

    def voice_started_speaking(self):
        self.update_voice_ui("Listening")
        if self.capsule:
            self.capsule.set_state("Listening")
        self.speech.stop()
        if self.active and isinstance(self.runner, Agent):
            self.runner.control.pause()
            self.overlay.clear()
            self.status.setText("Listening · task paused")
            self.log("Speech detected · task paused for correction")
            self.update_controls()

    def voice_assistant_text(self, text):
        if self.voice_active and text.strip():
            self.status.setText("Speaking")
            self.update_voice_ui("Speaking")
            self.say("Voice", text)

    def voice_status(self, message):
        self.log(message)
        if self.voice_active:
            lowered = message.casefold()
            if "unavailable" in lowered or "failed" in lowered:
                self.voice_failure = message
                self.status.setText("Voice error")
                self.status.setToolTip(message)
                self.update_voice_ui("Voice error", message)
                return
            state = ("Muted" if "muted" in lowered or "microphone off" in lowered else
                     "Listening" if "microphone on" in lowered else
                     "Transcribing" if "transcrib" in lowered else
                     "Thinking" if "connecting" in lowered or "loading" in lowered else message[:32])
            self.status.setText(state)
            self.update_voice_ui(state, message)

    def voice_partial(self, text):
        self.status.setText("Transcribing · " + text[:24])
        self.update_voice_ui("Transcribing", text[:120])

    def voice_final(self, text):
        if not text.strip():
            return
        if self.active:
            from audio.commands import voice_command
            command = voice_command(text)
            if command == "stop":
                self.stop_task()
                return
            if command == "pause":
                self.pause_task()
                return
            if command == "resume" and self.auto_voice.isChecked():
                self.resume_task()
                return
        if self.auto_voice.isChecked():
            if self.active and isinstance(self.runner, Agent):
                self.say("You", text)
                self.history.append("User: " + text)
                self.record_history()
                self.runner.add_feedback(text)
                self.cancel_pending_review()
                self.overlay.clear()
                self.status.setText("Replanning")
                self.update_controls()
            else:
                self.submit_message(text, source="voice")
        else:
            self.input.insertPlainText((" " if self.input.toPlainText() else "") + text)

    def voice_ended(self):
        failure = self.voice_failure
        self.voice_active = False
        self.voice_session = None
        self.refresh_voice_controls()
        self.update_voice_menu()
        self.wave.reset()
        self.wave.hide()
        self.setup_button.setEnabled(not self.active)
        if failure:
            self.status.setText("Voice error")
            self.status.setToolTip(failure)
            self.voice_failure = failure
            self.update_voice_ui("Voice error", failure)
            self.voice_failure = ""
        else:
            self.status.setToolTip("")
            self.status.setText(("Working" if self.runner.control.running.is_set() else "Paused")
                                if self.active and self.runner else "Ready")
            self.update_voice_ui("")
        if self.capsule and self.active:
            paused = bool(self.runner and not self.runner.control.running.is_set())
            self.capsule.set_state(self.activity_phase, paused)

    def voice_level(self, value):
        if not self.voice_active:
            return
        self.wave.set_level(value)
        if self.capsule:
            self.capsule.wave.set_level(value)
        if self.voice_state in ("Listening", "Speaking"):
            self.wave.show()
            if self.floating.voice_wave.isVisible():
                self.floating.voice_wave.set_level(value)

    def reset_waveform(self, result=None):
        self.wave.reset()
        self.wave.hide()
        if hasattr(self, "floating"):
            self.floating.voice_wave.reset()
            self.floating.voice_wave.hide()

    def toggle_maximize(self):
        if self.isMaximized():
            self.showNormal()
        else:
            self.showMaximized()

    def animate_open(self):
        if self.settings.reduced_motion:
            return
        self._hide_after_fade = False
        self._visibility_anim.stop()
        self._visibility_anim.setStartValue(.78)
        self._visibility_anim.setEndValue(1.0)
        self._visibility_anim.start()

    def visibility_finished(self):
        if self._hide_after_fade:
            self.hide()
            self._hide_after_fade = False
            self.setWindowOpacity(1.0)

    def toggle_compact(self, checked=False, *, animate=True, persist=True):
        if self.isMaximized():
            self.showNormal()
        self.compact = not self.compact
        screen = self.screen().availableGeometry()
        visible = self.isVisible()
        if self.compact:
            self.expanded_geometry = self.geometry()
        self.workspace_header.setVisible(not self.compact)
        self.nav_panel.setVisible(not self.compact)
        self.side_scroller.setVisible(not self.compact)
        self.main.setVisible(not self.compact)
        self.floating.setVisible(self.compact)
        self.body_row.setContentsMargins(*( (0, 0, 0, 0) if self.compact else (16, 16, 16, 16) ))
        self.apply_glass(self.glass_level)
        self.setMinimumSize(360, 64) if self.compact else self.setMinimumSize(
            min(1100, max(600, screen.width()-20)), min(700, max(420, screen.height()-20)))
        if visible:
            self.unregister_stop_hotkey()
        self.setWindowFlag(Qt.WindowType.WindowStaysOnTopHint, self.settings.always_on_top)
        if self.compact:
            width = min(560, screen.width()-20)
            self.resize(width, 64)
            self.move(screen.center().x() - width // 2, screen.top() + 12)
        else:
            if self.expanded_geometry:
                self.setGeometry(self.expanded_geometry)
            else:
                self.resize(min(1040, screen.width()-20), min(680, screen.height()-20))
                self.move(screen.center() - self.rect().center())
        if visible:
            self.show()
            QTimer.singleShot(0, self.register_stop_hotkey)
        if self.compact:
            self.floating.input.setFocus()
        if persist:
            self.settings.compact_on_start = self.compact
            try:
                self.settings.save()
            except OSError:
                self.log("Could not save layout preference.")

    def resizeEvent(self, event):
        super().resizeEvent(event)
        if hasattr(self, "main_layout") and hasattr(self, "preview_label"):
            short = event.size().height() < 540
            self.main_layout.setContentsMargins(12, 10, 12, 10) if short else self.main_layout.setContentsMargins(16, 15, 16, 13)
            self.main_layout.setSpacing(6 if short else 10)
            self.resize_preview()
            self.target_label.setVisible(not short)
            self.desktop_layout.setContentsMargins(9, 9, 9, 9) if short else self.desktop_layout.setContentsMargins(13, 13, 13, 13)
            self.desktop_layout.setSpacing(4 if short else 9)
            self.execution_layout.setContentsMargins(9, 9, 9, 9) if short else self.execution_layout.setContentsMargins(13, 13, 13, 13)
            self.execution_layout.setSpacing(4 if short else 8)
            self.refresh.setFixedSize(30, 30) if short else self.refresh.setFixedSize(36, 36)
            self.preview_expand.setFixedSize(30, 30) if short else self.preview_expand.setFixedSize(36, 36)

    def resize_preview(self):
        short = self.height() < 540
        column_height = self.side_scroller.height() if hasattr(self, "side_scroller") else self.height()
        height = min(250, max(72, int(column_height * 0.40)))
        if short:
            height = min(height, 100 if self.preview_check.isChecked() else 60)
        self.preview_container.setFixedHeight(height)

    def show_window(self):
        hidden = not self.isVisible()
        self._hide_after_fade = False
        self._visibility_anim.stop()
        if self.isMinimized():
            state = self.windowState() & ~Qt.WindowState.WindowMinimized
            self.setWindowState(state | Qt.WindowState.WindowActive)
        else:
            self.show()
        self.raise_()
        self.activateWindow()
        if hidden:
            self.animate_open()

    def quit_app(self):
        self.quitting = True
        self.stop_task()
        if self.voice_session:
            self.voice_session.stop(cancel=True)
        self.preview.stop()
        self.overlay.clear()
        self.edge_glow.clear()
        if self.capsule:
            self.capsule.close()
        self.unregister_stop_hotkey()
        if self.tray:
            self.tray.hide()
        self.app.quit()

    def closeEvent(self, event):
        if self.tray and not self.quitting:
            event.ignore()
            if self.settings.reduced_motion:
                self.hide()
            else:
                self._hide_after_fade = True
                self._visibility_anim.stop()
                self._visibility_anim.setStartValue(float(self.windowOpacity()))
                self._visibility_anim.setEndValue(0.1)
                self._visibility_anim.start()
            return
        self.stop_task()
        if self.voice_session:
            self.voice_session.stop(cancel=True)
        self.preview.stop()
        self.overlay.clear()
        self.unregister_stop_hotkey()
        event.accept()

