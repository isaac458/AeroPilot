"""Minimal four-control AeroPilot shell for the Live Agent."""
import ctypes
import math
from ctypes import wintypes as w

from PySide6.QtCore import QEvent, Qt, QSize, QTimer, QElapsedTimer, QRectF, QPointF, Signal
from PySide6.QtGui import QColor, QPainter, QPen, QPolygonF
from PySide6.QtWidgets import QApplication, QFrame, QWidget, QHBoxLayout, QVBoxLayout, QLabel, QPushButton, QToolButton, QMessageBox, QScrollArea


class _CircleIconButton(QPushButton):
    """Perfectly round icon button that keeps .text() for accessibility/tests without shifting the icon."""

    def __init__(self, text, bg_color="#F4F5F7", hover_color="#FFFFFF",
                 border_hover="#8A8F9C", parent=None):
        super().__init__(text, parent)
        self._bg = QColor(bg_color)
        self._hover_bg = QColor(hover_color)
        self._border_hover = QColor(border_hover)
        self._hovered = False
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)

    def set_colors(self, bg_color, hover_color=None):
        self._bg = QColor(bg_color)
        self._hover_bg = QColor(hover_color or bg_color)
        self.update()

    def enterEvent(self, event):
        self._hovered = True
        self.update()
        super().enterEvent(event)

    def leaveEvent(self, event):
        self._hovered = False
        self.update()
        super().leaveEvent(event)

    def paintEvent(self, _event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        rect = QRectF(self.rect()).adjusted(1.0, 1.0, -1.0, -1.0)
        fill = self._hover_bg if (self._hovered and self.isEnabled()) else self._bg
        if not self.isEnabled():
            p.setOpacity(0.55)
        p.setPen(QPen(self._border_hover, 1.2) if (self._hovered and self.isEnabled()) else Qt.PenStyle.NoPen)
        p.setBrush(fill)
        p.drawEllipse(rect)
        ic = self.icon()
        if not ic.isNull():
            sz = self.iconSize()
            iw = sz.width() if sz.width() > 0 else 14
            ih = sz.height() if sz.height() > 0 else 14
            pix = ic.pixmap(iw, ih)
            x = int((self.width() - iw) / 2)
            y = int((self.height() - ih) / 2)
            p.drawPixmap(x, y, pix)
        p.end()

from agent.live_agent import LiveAgent
from app.provider_profiles import voice_settings
from audio.voice import VoiceEvents
from ui.agent_bar import ORANGE, BLUE, GREY, PointerHalo, line_icon, svg_icon, hide_from_screenshots
from ui.capture import prepare_translucent_window
from ui.design import accent
from ui.edge_glow import EdgeGlowManager
from ui.icons import brand_icon
from ui.overlay import OverlayManager
from ui.settings_dialog import SettingsDialog


PLAY = '<path d="M8 5l12 7-12 7z"/>'
STOP = '<rect x="6" y="6" width="12" height="12" rx="2"/>'


def solid_icon(shape, color):
    return svg_icon(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="{color}">{shape}</svg>', 18)


class AgentLogo(QWidget):
    """The AeroPilot arrow inside a ring whose colour shows the state."""
    COLORS = {
        "Idle": QColor("#9AA0AE"), "Stopped": QColor("#9AA0AE"),
        "Listening": QColor("#FF9B3D"), "Thinking": QColor("#4C91FF"),
        "Speaking": QColor("#FF9B3D"), "Acting": QColor("#4C91FF"),
        "Executing": QColor("#4C91FF"), "Planning": QColor("#4C91FF"),
        "Verifying": QColor("#4C91FF"), "Recovering": QColor("#F2C14E"),
        "Paused": QColor("#F2C14E"), "Waiting": QColor("#F2C14E"),
        "Waiting for approval": QColor("#F2C14E"), "Error": QColor("#F07878"),
    }

    def __init__(self, reduce_motion=False, parent=None):
        super().__init__(parent)
        self.setFixedSize(48, 48)
        self.setAccessibleName("AeroPilot status")
        self.state = "Idle"
        self.detail = ""
        self.reduce_motion = bool(reduce_motion)
        self.clock = QElapsedTimer()
        self.clock.start()
        self.timer = QTimer(self)
        self.timer.setInterval(70)
        self.timer.timeout.connect(self.update)

    def set_state(self, state, detail=""):
        state = state if state in self.COLORS else (
            "Thinking" if state in {"Observing", "Recovering"} else state)
        self.state, self.detail = state, str(detail or "")
        self.setAccessibleName(f"AeroPilot status: {state}")
        self.setToolTip((state + (" · " + self.detail if self.detail else ""))[:300])
        if self.reduce_motion or state in {"Idle", "Stopped", "Error"}:
            self.timer.stop()
        elif not self.timer.isActive():
            self.timer.start()
        self.update()

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        color = QColor(self.COLORS.get(self.state, self.COLORS["Idle"]))
        pulse = 1.0
        if self.timer.isActive():
            pulse = 0.5 + 0.5 * math.sin(self.clock.elapsed() / 1000.0 * 3.5)
        center = QPointF(self.width() / 2, self.height() / 2)
        p.setBrush(Qt.BrushStyle.NoBrush)
        for step in range(1, 4):  # soft glow around the ring
            glow = QColor(color)
            glow.setAlpha(int((48 - step * 13) * (0.45 + 0.55 * pulse)))
            p.setPen(QPen(glow, 1.6))
            p.drawEllipse(center, 19 + step * 1.3, 19 + step * 1.3)
        p.setPen(QPen(color, 1.6))
        p.drawEllipse(center, 19, 19)
        arrow = QPolygonF([center + QPointF(x, y) for x, y in ((0, -9), (7, 7), (0, 3.5), (-7, 7))])
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(QColor("#F4F5F7"))
        p.drawPolygon(arrow)
        p.end()


class ApprovalPanel(QFrame):
    """Allow or Deny, shown under the capsule. No answer within two minutes means no."""
    finished = Signal(bool)
    WIDTH, MAX_TEXT_HEIGHT = 344, 170

    def __init__(self, details, parent=None):
        super().__init__(parent)
        self.setObjectName("liveApproval")
        self.setFixedWidth(self.WIDTH)
        self._done = False
        column = QVBoxLayout(self)
        column.setContentsMargins(18, 16, 18, 16)
        column.setSpacing(12)
        body = QWidget()
        text = QVBoxLayout(body)
        text.setContentsMargins(0, 0, 0, 0)
        text.setSpacing(6)
        labels = [self._line(line, role) for line, role in self._roles(str(details))]
        for item in labels:
            text.addWidget(item)
        scroll = QScrollArea()  # a long command must stay readable in full
        scroll.setWidgetResizable(True)
        scroll.setFrameShape(QFrame.Shape.NoFrame)
        scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        scroll.setWidget(body)
        inner = self.WIDTH - 36 - 10  # margins and a possible scrollbar
        height = sum(max(item.heightForWidth(inner), item.sizeHint().height() if not item.wordWrap() else 0)
                     for item in labels) + 6 * max(0, len(labels) - 1)
        scroll.setFixedHeight(min(self.MAX_TEXT_HEIGHT, height + 4))
        column.addWidget(scroll)
        row = QHBoxLayout()
        row.setSpacing(10)
        self.deny_button = QPushButton("Deny")
        self.deny_button.setObjectName("liveDeny")
        self.allow_button = QPushButton("Allow")
        self.allow_button.setObjectName("liveAllow")
        for button, answer in ((self.deny_button, False), (self.allow_button, True)):
            button.setAutoDefault(False)
            button.setCursor(Qt.CursorShape.PointingHandCursor)
            button.setFixedHeight(36)
            button.clicked.connect(lambda _=False, a=answer: self.answer(a))
            row.addWidget(button, 1)
        column.addLayout(row)
        QTimer.singleShot(120_000, self, self.reject)

    @staticmethod
    def _roles(details):
        """(line, role) pairs: warning, title, body text and small technical details."""
        lines = [line.strip() for line in details.splitlines() if line.strip()]
        result = []
        if lines and lines[0].startswith(("Warning:", "تحذير:")):
            result.append((lines.pop(0), "Warning"))
        for index, line in enumerate(lines):
            technical = line.startswith(("Window:", "النافذة:")) or (index > 1 and " {" in line)
            result.append((line, "Title" if index == 0 else "Meta" if technical else "Text"))
        return result

    def _line(self, line, role):
        item = QLabel(line, self)
        item.setObjectName("liveApproval" + role)
        item.setTextFormat(Qt.TextFormat.PlainText)  # never render screen text as markup
        item.setWordWrap(True)
        item.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse)
        # Each line follows its own first letter, so Arabic and English do not scramble each other.
        first = next((c for c in line if c.isalpha()), "a")
        rtl = "\u0590" <= first <= "\u08ff"
        item.setLayoutDirection(Qt.LayoutDirection.RightToLeft if rtl else Qt.LayoutDirection.LeftToRight)
        item.setAlignment(Qt.AlignmentFlag.AlignAbsolute | Qt.AlignmentFlag.AlignTop
                          | (Qt.AlignmentFlag.AlignRight if rtl else Qt.AlignmentFlag.AlignLeft))
        item.ensurePolished()
        return item

    def answer(self, approved):
        if not self._done:
            self._done = True
            self.finished.emit(bool(approved))

    def reject(self):
        self.answer(False)


class LiveWindow(QWidget):
    """Logo, Start, Stop and the existing Settings dialog; no workspace/chat UI."""
    HOTKEY_ID = 0xA301

    def __init__(self, settings, credentials, app=None, parent=None):
        super().__init__(parent)
        self.settings, self.credentials, self.app = settings, credentials, app or QApplication.instance()
        self.voice_events = VoiceEvents()
        self.live = None
        self.task_facade = None
        self.state = "Idle"
        self.detail = ""
        # Keep the latest user-facing notice only in memory so a short capsule
        # message can be opened in full without writing prompt text to logs.
        self._last_notice = ""
        self._approval_box = None
        self._step = 0
        self._hotkey_registered = False
        self._closing = False
        self.overlay = OverlayManager(self.app)
        self.overlay.motion = not bool(settings.reduced_motion)
        self.setWindowTitle("AeroPilot")
        self.setWindowIcon(brand_icon())
        self.setObjectName("minimalAgent")
        self.setFocusPolicy(Qt.FocusPolicy.StrongFocus)
        self.setWindowFlags(Qt.WindowType.Window | Qt.WindowType.FramelessWindowHint |
                            Qt.WindowType.WindowStaysOnTopHint)
        prepare_translucent_window(self, exclude=False)
        self.setFixedSize(196, 88)
        self.edge_glow = EdgeGlowManager(self.app)
        self.pointer_halo = PointerHalo()
        self._build()
        self._apply_settings()
        self._set_state("Idle", "Ready")
        self._place_capsule()
        self.poll_timer = QTimer(self)
        self.poll_timer.setInterval(100)
        self.poll_timer.timeout.connect(self._poll_live)
        QTimer.singleShot(0, self._register_stop_hotkey)

    def _build(self):
        outer = QVBoxLayout(self)
        outer.setContentsMargins(0, 0, 0, 0)
        self.outer = outer
        outer.setSpacing(5)
        self.pill = QFrame(self)
        self.pill.setObjectName("livePill")
        self.pill.setFixedSize(188, 56)  # children are placed by _layout_buttons
        self.settings_button = QToolButton(self.pill)
        self.settings_button.setObjectName("liveSettings")
        self.settings_button.setText("⌄")
        self.settings_button.setIcon(line_icon("sliders", "#C9CCD4", 18))
        self.settings_button.setIconSize(QSize(18, 18))
        self.settings_button.setToolButtonStyle(Qt.ToolButtonStyle.ToolButtonIconOnly)
        self.settings_button.setAccessibleName("Open AeroPilot settings")
        self.settings_button.setToolTip("Settings")
        self.settings_button.setCursor(Qt.CursorShape.PointingHandCursor)
        self.settings_button.setFixedSize(44, 44)
        self.settings_button.clicked.connect(self.open_settings)
        self.start_button = _CircleIconButton("Start", "#F4F5F7", "#FFFFFF", "#8A8F9C", self.pill)
        self.start_button.setObjectName("liveStart")
        self.start_button.setAccessibleName("Start AeroPilot Live Agent")
        self.start_button.setIcon(solid_icon(PLAY, "#14151A"))
        self.start_button.setIconSize(QSize(18, 18))
        self.start_button.setCursor(Qt.CursorShape.PointingHandCursor)
        self.start_button.setFixedSize(44, 44)
        self.start_button.setToolTip("Start the Live Agent; microphone capture follows your saved consent")
        self.start_button.clicked.connect(self._toggle_agent)
        # A separate Stop is shown only while paused, beside Resume.
        self.stop_button = _CircleIconButton("Stop", "#B5232F", "#CE2F3C", "#8A8F9C", self.pill)
        self.stop_button.setObjectName("liveStop")
        self.stop_button.setAccessibleName("Stop Live Agent immediately")
        self.stop_button.setIcon(solid_icon(STOP, "#FFFFFF"))
        self.stop_button.setIconSize(QSize(16, 16))
        self.stop_button.setFixedSize(44, 44)
        self.stop_button.setToolTip("Stop Live, cancel desktop actions and release held input")
        self.stop_button.setEnabled(False)
        self.stop_button.hide()
        self.stop_button.clicked.connect(self.stop_agent)
        self.mark = AgentLogo(self.settings.reduced_motion, self.pill)
        self._layout_buttons("idle")
        outer.addWidget(self.pill, 0, Qt.AlignmentFlag.AlignHCenter)
        self.status_badge = QFrame(self)
        self.status_badge.setObjectName("liveStatusBadge")
        self.status_badge.setFixedHeight(22)
        status_row = QHBoxLayout(self.status_badge)
        status_row.setContentsMargins(9, 2, 9, 2)
        status_row.setSpacing(5)
        self.status_dot = QLabel(self.status_badge)
        self.status_dot.setObjectName("liveStatusDot")
        self.status_dot.setFixedSize(7, 7)
        status_row.addWidget(self.status_dot)
        self.status_label = QLabel("Off", self.status_badge)
        self.status_label.setObjectName("liveStatus")
        self.status_label.setAccessibleName("AeroPilot status message; click to view full details")
        self.status_label.setCursor(Qt.CursorShape.PointingHandCursor)
        self.status_label.installEventFilter(self)
        status_row.addWidget(self.status_label)
        outer.addWidget(self.status_badge, 0, Qt.AlignmentFlag.AlignHCenter)
        self.setStyleSheet(f"""
            QWidget#minimalAgent {{ background: transparent; border: none; }}
            QFrame#livePill {{ background: #000000; border: 1px solid #2A2A2A; border-radius: 28px; }}
            QFrame#liveStatusBadge {{ background: #000000; border: none; border-radius: 10px; }}
            QLabel#liveStatus {{ color: #F4F5F7; font-size: 12px; font-weight: 600; padding: 0; }}
            QLabel#liveStatusDot {{ background: {GREY}; border: none; border-radius: 3px; }}
            QPushButton#liveStart, QPushButton#liveStop {{
                color: transparent; background: transparent; border: none;
                padding: 0; min-width: 44px; max-width: 44px; min-height: 44px; max-height: 44px; font-size: 1px;
            }}
            QToolButton#liveSettings {{ color: transparent; background: #0D0D0D; border: 1px solid transparent;
                                        border-radius: 22px; padding: 0; }}
            QToolButton#liveSettings:hover {{ background: #1A1A1A; border-color: #8A8F9C; }}
            QToolButton#liveSettings:focus {{ border: 2px solid {accent()}; }}
            QFrame#liveApproval {{ background: #000000; border: 2px solid #FFFFFF; border-radius: 18px; }}
            QFrame#liveApproval QScrollArea, QFrame#liveApproval QScrollArea QWidget {{ background: transparent; }}
            QLabel#liveApprovalTitle {{ color: #FFFFFF; font-size: 15px; font-weight: 700; }}
            QLabel#liveApprovalText {{ color: #EDEDED; font-size: 13px; }}
            QLabel#liveApprovalMeta {{ color: #8A8A8A; font-size: 11px; }}
            QLabel#liveApprovalWarning {{ color: #E8A33D; font-size: 12px; font-weight: 700; }}
            QPushButton#liveAllow, QPushButton#liveDeny {{ border-radius: 9px; padding: 0;
                min-width: 0; min-height: 30px; font-size: 13px; font-weight: 600; }}
            QPushButton#liveAllow {{ background: #FFFFFF; color: #000000; border: 2px solid #FFFFFF; }}
            QPushButton#liveDeny {{ background: #000000; color: #FFFFFF; border: 2px solid #3A3A3A; }}
            QPushButton#liveDeny:hover {{ border-color: #FFFFFF; }}
        """)
        self._layout_buttons("idle")

    def _layout_buttons(self, mode):
        """The mark stays in the middle; Stop moves to the left while working."""
        left, middle, right = 6, 70, 138
        # The app-wide button style is applied late and would stretch these.
        for button in (self.settings_button, self.stop_button, self.start_button):
            button.ensurePolished()
            button.resize(44, 44)
        self.mark.move(middle, 4)
        self.settings_button.move(left, 6)
        self.settings_button.setVisible(mode == "idle")
        self.stop_button.move(left, 6)
        self.stop_button.setVisible(mode == "paused")
        self.start_button.move(left if mode == "running" else right, 6)
        self.start_button.setVisible(True)

    def _state_text(self, state, detail):
        if state == "Error":
            return detail or "Error"
        if state in {"Idle", "Stopped"}:
            return detail if detail == "Settings saved" else "Ready"
        if state in {"Acting", "Executing"}:
            return f"Executing · step {max(1, self._step)}"
        return {"Listening": "Listening…", "Speaking": "Speaking…", "Paused": "Paused",
                "Waiting": "Waiting…", "Waiting for approval": "Needs your approval",
                "Recovering": "Recovering…"}.get(state, "Thinking…")

    def _fit_badge(self):
        """Size the pill to its new text, so no word is cut off."""
        self.status_label.ensurePolished()
        width = self.status_label.fontMetrics().horizontalAdvance(self.status_label.text())
        self.status_badge.setFixedWidth(min(width + 38, 192))

    def _apply_settings(self):
        self.mark.reduce_motion = bool(self.settings.reduced_motion)
        # This UI is the compact always-on-top capsule; keep its placement stable.
        self.setWindowFlag(Qt.WindowType.WindowStaysOnTopHint, True)
        if self.isVisible():
            self.show()
            self._place_capsule()

    def showEvent(self, event):
        super().showEvent(event)
        self.setFocus(Qt.FocusReason.ActiveWindowFocusReason)

    def _place_capsule(self):
        screen = QApplication.primaryScreen()
        if screen is None:
            return
        area = screen.availableGeometry()
        self.move(area.center().x() - self.width() // 2, area.top() + 8)

    def _set_state(self, state, detail=""):
        working = {"Acting", "Executing"}
        if state in working and self.state not in working:
            self._step += 1
        elif state in {"Idle", "Stopped", "Listening", "Error"}:
            self._step = 0
        self.state, self.detail = state, str(detail or "")
        hook_error = getattr(getattr(self.live, "control", None), "hook_error", "")
        if isinstance(hook_error, str) and hook_error:
            # Keep the degraded-input warning visible across state changes.
            detail = f"{hook_error} · {detail}"
        self.mark.set_state(state, detail)
        status_text = (detail or state or "").strip()
        if len(status_text) > 58:
            status_text = status_text[:55] + "..."
        if hasattr(self, "status_label"):
            text = self._state_text(state, status_text)
            if len(text) > 30:
                text = text[:27] + "..."
            self.status_label.setText(text)
            self._fit_badge()
            self.status_label.setToolTip(self._last_notice or status_text)
            color = self.mark.COLORS.get(state, self.mark.COLORS["Idle"]).name()
            self.status_dot.setStyleSheet(f"background: {color}; border: none; border-radius: 3px;")
        glow_states = {"Listening", "Speaking", "Thinking", "Planning", "Acting", "Executing",
                       "Verifying", "Paused", "Waiting", "Waiting for approval", "Recovering", "Error"}
        paused = state in {"Paused", "Waiting", "Waiting for approval"}
        self.edge_glow.update(state in glow_states, paused, not bool(self.settings.reduced_motion), state)
        halo_color = (ORANGE if state in {"Listening", "Speaking"}
                      else BLUE if state in {"Thinking", "Planning", "Acting", "Executing", "Verifying"}
                      else None)
        if halo_color and not bool(self.settings.reduced_motion) and self.isVisible():
            self.pointer_halo.color = QColor(halo_color)
            self.pointer_halo.follow()
            self.pointer_halo.show()
            hide_from_screenshots(self.pointer_halo)
            self.pointer_halo.update()
            if not self.pointer_halo.timer.isActive():
                self.pointer_halo.timer.start()
            self.raise_()
        else:
            self.pointer_halo.timer.stop()
            self.pointer_halo.hide()
        self.setAccessibleName(f"AeroPilot · {state}")
        if state == "Error":
            self.start_button.setText("Retry")
            self.stop_button.setEnabled(False)
        elif state in {"Paused", "Waiting", "Waiting for approval"} and self.live and not self.live.control.running.is_set():
            self.start_button.setText("Resume")
            self.stop_button.setEnabled(True)
        elif self.live and self.live.active:
            self.start_button.setText("Resume" if not self.live.control.running.is_set() else "Start")
            self.stop_button.setEnabled(True)
        else:
            self.start_button.setText("Start")
            self.stop_button.setEnabled(False)
        active = bool(self.live and getattr(self.live, "active", False))
        control = getattr(self.live, "control", None)
        runtime_paused = bool(active and control and not control.running.is_set())
        paused = state in {"Paused", "Waiting", "Waiting for approval"} or runtime_paused
        running = active and not paused and state not in {"Idle", "Stopped", "Error"}
        if running:
            self.start_button.setIcon(solid_icon(STOP, "#FFFFFF"))
            if hasattr(self.start_button, "set_colors"):
                self.start_button.set_colors("#C4314B", "#DD3C57")
            self.start_button.setAccessibleName("Stop Live Agent immediately")
            self.start_button.setToolTip("Stop Live, cancel desktop actions and release held input")
        elif paused:
            self.start_button.setIcon(solid_icon(PLAY, "#14151A"))
            if hasattr(self.start_button, "set_colors"):
                self.start_button.set_colors("#F4F5F7", "#FFFFFF")
            self.start_button.setAccessibleName("Resume AeroPilot Live Agent")
            self.start_button.setToolTip("Resume the paused Live Agent")
        else:
            self.start_button.setIcon(solid_icon(PLAY, "#14151A"))
            if hasattr(self.start_button, "set_colors"):
                self.start_button.set_colors("#F4F5F7", "#FFFFFF")
            if state == "Error":
                self.start_button.setAccessibleName("Retry starting AeroPilot Live Agent")
                self.start_button.setToolTip("Retry the Live Agent connection")
            elif paused:
                self.start_button.setAccessibleName("Resume AeroPilot Live Agent")
                self.start_button.setToolTip("Resume the paused Live Agent")
            else:
                self.start_button.setAccessibleName("Start AeroPilot Live Agent")
                self.start_button.setToolTip("Start Live; the microphone follows your saved consent")
        waiting = state == "Waiting for approval"
        self._layout_buttons("running" if running or (waiting and active) else
                             "paused" if paused else "idle")
        if waiting and active:  # the only useful control while a question is open is Stop
            self.start_button.setIcon(solid_icon(STOP, "#FFFFFF"))
            self.start_button.set_colors("#C4314B", "#DD3C57")
            self.start_button.setAccessibleName("Stop Live Agent immediately")
            self.start_button.setToolTip("Stop Live, cancel desktop actions and release held input")

    def _toggle_agent(self):
        active = bool(self.live and getattr(self.live, "active", False))
        if active and self.state == "Waiting for approval":
            self.stop_agent()
            return
        if active and self.state not in {"Idle", "Stopped", "Error"}:
            control = getattr(self.live, "control", None)
            if control and not control.running.is_set():
                self.start_or_resume()
            else:
                self.stop_agent()
        else:
            self.start_or_resume()

    def start_or_resume(self):
        if self.live:
            if self.live.active:
                if self.live.control.cancelled.is_set():
                    self._finish_live()
                elif not self.live.control.running.is_set():
                    self.live.resume()
                return
            self._finish_live()
        routed = voice_settings(self.settings)
        if routed.provider != "Gemini" or routed.voice_engine != "Gemini Live":
            self._open_settings_page("Model")
            self._set_state("Error", "Select a Gemini Live audio provider in Settings")
            return
        if not routed.send_audio:
            self._set_state("Error", "Microphone sharing is off in Settings")
            QMessageBox.information(self, "Microphone consent",
                "Gemini Live needs microphone sharing consent. Open Settings → Voice and enable "
                "\"Allow microphone audio while the microphone is active\". "
                "AeroPilot will not enable it for you.")
            self._open_settings_page("Voice")
            return
        if not self.credentials.get(routed):
            self._set_state("Error", "No Gemini key is saved for the selected provider")
            self._open_settings_page("Model")
            return
        session_events = VoiceEvents()
        runtime = LiveAgent(routed, self.credentials, session_events, self)
        session_events.ended.connect(lambda current=runtime: self._live_ended(current))
        runtime.state_changed.connect(self._set_state)
        runtime.approval_requested.connect(self._ask_approval)
        runtime.notice.connect(self._show_notice)
        runtime.draw_requested.connect(self._draw_annotation)
        self.live = runtime
        try:
            runtime.start()
            self.stop_button.setEnabled(True)
            self.poll_timer.start()
            self._set_state("Thinking", "Connecting to Gemini Live")
        except Exception as exc:
            runtime.close()
            self.live = None
            self._set_state("Error", str(exc)[:240])

    def stop_agent(self):
        runtime = self.live
        if runtime:
            # Cancellation is issued before socket/audio cleanup.
            runtime.stop()
            self.overlay.clear()
            if self._approval_box:
                self._approval_box.reject()
            self._set_state("Stopped", "Stopped")

    def attach_task_facade(self, facade):
        """Attach the session facade that owns all delegated desktop task work."""
        self.task_facade = facade

    def _finish_live(self):
        runtime, self.live = self.live, None
        self.task_facade = None
        self.poll_timer.stop()
        self.overlay.clear()
        if runtime:
            runtime.close()
        if not self._closing and self.state != "Error":
            self._set_state("Idle", "Ready")

    def _live_ended(self, ended_runtime=None):
        # An old worker may finish after the user has already started a new
        # session. Its completion must not tear down that newer session.
        if ended_runtime is not None and ended_runtime is not self.live:
            return
        runtime_error = str(getattr(ended_runtime or self.live, "error_detail", "") or "")
        was_error = self.state == "Error" or bool(runtime_error)
        runtime, self.live = self.live, None
        self.poll_timer.stop()
        self.overlay.clear()
        if runtime:
            runtime.close()
        self.stop_button.setEnabled(False)
        if self._approval_box:
            self._approval_box.reject()
        if runtime_error:
            self._set_state("Error", runtime_error)
            if not self._closing:
                QMessageBox.warning(self, "Gemini Live did not start", runtime_error)
        elif not was_error:
            self._set_state("Idle", "Ready")

    def _poll_live(self):
        if self.live:
            self.live.poll()

    def open_settings(self):
        self._open_settings_page("Appearance")

    def _open_settings_page(self, page):
        if self.live and self.live.active:
            QMessageBox.information(self, "Settings", "Stop the Live session before changing Settings.")
            return
        routed = voice_settings(self.settings)
        target = self.live.target_hwnd if self.live else 0
        dialog = SettingsDialog(self.settings, self.credentials, self.voice_events, target, self)
        item = next((dialog.nav.item(i) for i in range(dialog.nav.count())
                     if dialog.nav.item(i).data(Qt.UserRole) == page), None)
        if item:
            dialog.nav.setCurrentItem(item)
        if dialog.exec() and dialog.result_settings:
            self.settings = dialog.result_settings
            try:
                self.settings.save()
            except (OSError, TypeError, ValueError) as exc:
                self._set_state("Error", f"Could not save Settings: {type(exc).__name__}")
                QMessageBox.warning(self, "Settings", "AeroPilot could not save these settings. Check the app-data folder permissions.")
                return
            self._apply_settings()
            self._set_state("Idle", "Settings saved")

    def _ask_approval(self, request):
        if self._closing or not (self.live or getattr(self, "ask_busy", False)):
            request.respond(False)
            return
        if self._approval_box:
            request.respond(False)
            return
        panel = ApprovalPanel(request.details, self)
        self._approval_box = panel

        def finished(approved):
            self._approval_box = None
            self.outer.removeWidget(panel)
            panel.hide()
            panel.deleteLater()
            self._resize_capsule(196, 88)
            if self.state == "Waiting for approval":
                self._set_state("Thinking", "Answer received")
            request.respond(approved)

        panel.finished.connect(finished)
        self.outer.addWidget(panel, 0, Qt.AlignmentFlag.AlignHCenter)
        panel.adjustSize()
        self._resize_capsule(360, 88 + 8 + panel.sizeHint().height())
        panel.show()
        self._set_state("Waiting for approval", "Action needs confirmation")

    def _resize_capsule(self, width, height):
        """Grow or shrink around the same centre, wherever the capsule was moved."""
        centre = self.x() + self.width() // 2
        self.setFixedSize(width, height)
        self.move(centre - width // 2, self.y())

    def _show_notice(self, message):
        text = str(message or "").strip()[:2000]
        if not text:
            return
        self._last_notice = text
        self.mark.setToolTip(text)
        self.setToolTip(text)
        self.status_badge.setToolTip(text)
        # While working, the line keeps showing the state; the message is in its tooltip.
        if hasattr(self, "status_label") and self.state in {"Idle", "Stopped", "Error", "Waiting"}:
            self.status_label.setText(text[:27] + "..." if len(text) > 30 else text)
            self._fit_badge()
            self.status_label.setToolTip(text)

    def _show_last_notice(self):
        """Open the latest full status message; its content stays out of logs."""
        if self._last_notice:
            QMessageBox.information(self, "AeroPilot message", self._last_notice)

    def eventFilter(self, watched, event):
        if (watched is getattr(self, "status_label", None)
                and event.type() == QEvent.Type.MouseButtonRelease
                and event.button() == Qt.MouseButton.LeftButton):
            self._show_last_notice()
            return True
        return super().eventFilter(watched, event)

    def _draw_annotation(self, request):
        """Run overlay painting on the GUI thread and return visibility to LiveAgent."""
        visible = False
        visible_count = 0
        try:
            self.overlay.motion = not bool(self.settings.reduced_motion)
            if request.get("clear"):
                self.overlay.clear()
                visible = True
            elif isinstance(request.get("items"), list):
                annotations = [
                    (it["x"], it["y"], it["x2"], it["y2"],
                     it.get("label", ""), it.get("style", "circle"),
                     it.get("color", "accent"), it.get("number", i + 1))
                    for i, it in enumerate(request["items"])
                ]
                visible_count = self.overlay.show_guide(
                    annotations,
                    answer_text=request.get("answer", ""),
                    keep=bool(request.get("keep", False)),
                )
                visible = visible_count > 0
            else:
                annotations = [(request["x"], request["y"], request["x2"], request["y2"],
                                request.get("label", ""), request.get("style", "box"),
                                request.get("color", "accent"), request.get("number", 1))]
                visible_count = self.overlay.show_guide(
                    annotations,
                    answer_text=request.get("answer", ""),
                    keep=bool(request.get("keep", False)),
                )
                visible = visible_count > 0
        except (KeyError, TypeError, ValueError, RuntimeError):
            visible = False
        respond = request.get("respond")
        if callable(respond):
            respond(visible_count if isinstance(request.get("items"), list) else visible)

    def _register_stop_hotkey(self):
        try:
            user = ctypes.windll.user32
            modifiers = 0x0001 | 0x0002 | 0x0004 | 0x4000
            self._hotkey_registered = bool(user.RegisterHotKey(w.HWND(int(self.winId())), self.HOTKEY_ID,
                                                               modifiers, 0x7B))
        except (AttributeError, OSError, ValueError):
            self._hotkey_registered = False

    def nativeEvent(self, event_type, message):
        try:
            msg = w.MSG.from_address(int(message))
            if msg.message == 0x0312 and int(msg.wParam) == self.HOTKEY_ID:
                self.stop_agent()
                return True, 0
        except (ValueError, TypeError, OSError):
            pass
        return super().nativeEvent(event_type, message)

    def closeEvent(self, event):
        self._closing = True
        if self._hotkey_registered:
            try:
                ctypes.windll.user32.UnregisterHotKey(w.HWND(int(self.winId())), self.HOTKEY_ID)
            except (AttributeError, OSError, ValueError):
                pass
        if self.live:
            self.live.stop()
            self.live.close()
        self.pointer_halo.timer.stop()
        self.pointer_halo.close()
        self.overlay.clear()
        self.edge_glow.clear()
        event.accept()
