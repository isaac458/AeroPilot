"""An unobtrusive desktop border showing the current task state."""
from PySide6.QtCore import Qt, QRectF, QVariantAnimation, QEasingCurve, QTimer
from ui.design import accent, D
from ui.capture import exclude_from_capture, prepare_translucent_window
from PySide6.QtGui import QColor, QPainter, QLinearGradient
from PySide6.QtWidgets import QWidget


STATE_COLORS = {
    "Listening": "#FF9B3D",
    "Speaking": "#FF9B3D",
    "Thinking": "#4C91FF",
    "Planning": "#4C91FF",
    "Acting": "#4C91FF",
    "Executing": "#4C91FF",
    "Verifying": "#4C91FF",
    "Paused": "#E8A33D",
    "Waiting": "#E8A33D",
    "Waiting for approval": "#E8A33D",
    "Recovering": "#E8A33D",
    "Error": "#F07878",
}


class EdgeGlow(QWidget):
    def __init__(self, screen):
        flags = (Qt.WindowType.Tool | Qt.WindowType.FramelessWindowHint |
                 Qt.WindowType.WindowStaysOnTopHint | Qt.WindowType.WindowTransparentForInput |
                 Qt.WindowType.WindowDoesNotAcceptFocus)
        super().__init__(None, flags)
        self.setAttribute(Qt.WidgetAttribute.WA_ShowWithoutActivating)
        self.setAttribute(Qt.WidgetAttribute.WA_TransparentForMouseEvents)
        prepare_translucent_window(self)
        self.windowHandle().setScreen(screen)
        self.setGeometry(screen.geometry())
        self.color = QColor(accent())
        self.strength = 0.0
        self.pulse_level = 1.0
        self.pulse = QVariantAnimation(self)
        self.pulse.setDuration(2400)
        self.pulse.setStartValue(1.0)
        self.pulse.setKeyValueAt(0.5, 0.55)
        self.pulse.setEndValue(1.0)
        self.pulse.setLoopCount(-1)
        self.pulse.valueChanged.connect(self.set_pulse)
        self.fade = QVariantAnimation(self)
        self.fade.setDuration(200)
        self.fade.setEasingCurve(QEasingCurve.Type.OutCubic)
        self.fade.valueChanged.connect(self.set_strength)

    def set_strength(self, value):
        self.strength = float(value)
        self.update()

    def set_pulse(self, value):
        self.pulse_level = float(value)
        self.update()

    def showEvent(self, event):
        super().showEvent(event)
        exclude_from_capture(self)

    def set_state(self, paused, motion, state=None):
        self.color = QColor(STATE_COLORS.get(state, D.status_amber if paused else accent()))
        if motion and not paused and state != "Error":
            self.pulse.start()
        else:
            self.pulse.stop()
            self.pulse_level = 1.0
        target = 0.65 if paused else 1.0
        self.fade.stop()
        if motion:
            self.fade.setStartValue(self.strength)
            self.fade.setEndValue(target)
            self.fade.start()
        else:
            self.set_strength(target)
        self.show()
        self.update()

    def dismiss(self, motion):
        self.pulse.stop()
        self.fade.stop()
        if motion:
            self.fade.setStartValue(self.strength)
            self.fade.setEndValue(0.0)
            self.fade.start()
        else:
            self.set_strength(0)

    def paintEvent(self, event):
        painter = QPainter(self)
        painter.setRenderHint(QPainter.RenderHint.Antialiasing)
        painter.setOpacity(self.strength * self.pulse_level)
        width, height = self.width(), self.height()
        depth = 60
        for start, end, area in (
            ((0, 0), (0, depth), QRectF(0, 0, width, depth)),
            ((0, height), (0, height-depth), QRectF(0, height-depth, width, depth)),
            ((0, 0), (depth, 0), QRectF(0, 0, depth, height)),
            ((width, 0), (width-depth, 0), QRectF(width-depth, 0, depth, height)),
        ):
            gradient = QLinearGradient(*start, *end)
            bright = QColor(self.color)
            bright.setAlpha(95)
            clear = QColor(self.color)
            clear.setAlpha(0)
            gradient.setColorAt(0, bright)
            middle = QColor(self.color)
            middle.setAlpha(30)
            gradient.setColorAt(0.4, middle)
            gradient.setColorAt(1, clear)
            painter.fillRect(area, gradient)


class EdgeGlowManager:
    def __init__(self, app):
        self.app = app
        self.windows = []
        self.state = None
        self._screen_refresh_pending = False
        self._watched_screens = set()
        self.cleanup = QTimer()
        self.cleanup.setSingleShot(True)
        self.cleanup.timeout.connect(self.clear)
        for signal_name in ("screenAdded", "screenRemoved"):
            signal = getattr(self.app, signal_name, None)
            if signal is not None:
                signal.connect(self._screen_topology_changed)
        self._watch_screens()

    def _watch_screens(self):
        for screen in self.app.screens():
            marker = id(screen)
            if marker in self._watched_screens:
                continue
            self._watched_screens.add(marker)
            for signal_name in ("geometryChanged", "availableGeometryChanged",
                                "logicalDotsPerInchChanged", "physicalDotsPerInchChanged"):
                signal = getattr(screen, signal_name, None)
                if signal is not None:
                    signal.connect(self._screen_topology_changed)

    def _screen_topology_changed(self, *_args):
        if self._screen_refresh_pending:
            return
        self._screen_refresh_pending = True
        QTimer.singleShot(0, self._refresh_screens)

    def _refresh_screens(self):
        self._screen_refresh_pending = False
        self._watch_screens()
        request = self.state
        if request is None or not request[0]:
            return
        self.clear()
        self.update(*request)

    def update(self, active, paused=False, motion=True, state=None):
        request = (bool(active), bool(paused), bool(motion), state)
        if request == self.state:
            return
        self.state = request
        self.cleanup.stop()
        if not active:
            if motion and self.windows:
                for window in self.windows:
                    window.dismiss(True)
                self.cleanup.start(220)
            else:
                self.clear()
            return
        if not self.windows:
            self.windows = [EdgeGlow(screen) for screen in self.app.screens()]
        elif len(self.windows) != len(self.app.screens()) or any(
                (window.geometry() != screen.geometry())
                for window, screen in zip(self.windows, self.app.screens())):
            self.clear()
            self.state = request
            self.windows = [EdgeGlow(screen) for screen in self.app.screens()]
        for window in self.windows:
            window.set_state(paused, motion, state)

    def clear(self):
        self.cleanup.stop()
        for window in self.windows:
            window.fade.stop()
            window.close()
            window.deleteLater()
        self.windows.clear()
        self.state = None
