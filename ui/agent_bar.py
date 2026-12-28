"""AeroPilot compact floating bar, sized from the approved design.

Preview:  python -m ui.agent_bar   (click the logo for the next state, right-click to quit)
App:      bar = AgentBar(); connect the *_clicked signals; bar.set_state(state_name)
"""
import sys

from PySide6.QtCore import QByteArray, QPoint, QRectF, Qt, QTimer, Signal
from PySide6.QtGui import QColor, QCursor, QIcon, QLinearGradient, QPainter, QPixmap, QRadialGradient
from PySide6.QtSvg import QSvgRenderer
from PySide6.QtWidgets import QApplication, QFrame, QHBoxLayout, QLabel, QPushButton, QVBoxLayout, QWidget
from ui.capture import prepare_translucent_window

ORANGE, BLUE, GREY = "#FF9F43", "#4D94FF", "#777B86"
# look: (label, accent, visible buttons)
LOOKS = {
    "listening": ("Listening…", ORANGE, {"stop", "mic"}),
    "thinking": ("Thinking…", BLUE, {"stop"}),
    "executing": ("Executing…", BLUE, {"stop"}),
    "paused": ("Paused", None, {"stop", "mic"}),
    "off": ("Off", None, {"retry", "mic"}),
    "error": ("Error", None, {"retry", "mic"}),
}
APP_STATES = {
    "idle": "off", "stopped": "off", "off": "off", "error": "error",
    "listening": "listening", "speaking": "listening",
    "thinking": "thinking", "observing": "thinking", "recovering": "thinking",
    "acting": "executing", "executing": "executing",
    "paused": "paused", "waiting": "paused", "waiting for approval": "paused", "approval": "paused",
}
ICONS = {
    "collapse": '<path d="M6 9l6 6 6-6"/>',
    "expand": '<path d="M6 15l6-6 6 6"/>',
    "sliders": '<path d="M4 8h9M18 8h2M4 16h2M11 16h9"/><circle cx="15.5" cy="8" r="2.2"/><circle cx="8.5" cy="16" r="2.2"/>',
    "stop": '<rect x="6" y="6" width="12" height="12" rx="2"/>',
    "retry": '<path d="M4 12a8 8 0 1 0 3-6.2M4 4v4h4"/>',
    "mic": '<rect x="9" y="3" width="6" height="11" rx="3"/><path d="M5 11a7 7 0 0 0 14 0M12 18v3"/>',
}
LOGO = ('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 56 56">'
        '<rect width="56" height="56" rx="16" fill="#EDEDED"/>'
        '<path d="M28 11l15 33-15-9-15 9z" fill="#14151A"/></svg>')
OVERLAY_FLAGS = (Qt.FramelessWindowHint | Qt.Tool | Qt.WindowStaysOnTopHint
                 | Qt.WindowDoesNotAcceptFocus)


def svg_icon(svg, size, opacity=1.0):
    ratio = 3
    pixmap = QPixmap(size * ratio, size * ratio)
    pixmap.fill(Qt.transparent)
    painter = QPainter(pixmap)
    painter.setOpacity(opacity)
    QSvgRenderer(QByteArray(svg.encode())).render(painter, QRectF(0, 0, size * ratio, size * ratio))
    painter.end()
    pixmap.setDevicePixelRatio(ratio)
    return QIcon(pixmap)


def line_icon(name, color, size=14):
    return svg_icon(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" '
                    f'stroke="{color}" stroke-width="2.2" stroke-linecap="round" '
                    f'stroke-linejoin="round">{ICONS[name]}</svg>', size)


def hide_from_screenshots(widget):
    from ui.capture import exclude_from_capture  # keeps the bar out of the model's frames
    exclude_from_capture(widget)


class Overlay(QWidget):
    """Click-through drawing surface for the screen glow and the pointer halo."""

    def __init__(self):
        super().__init__(None, OVERLAY_FLAGS | Qt.WindowTransparentForInput)
        self.setAttribute(Qt.WA_TransparentForMouseEvents)
        prepare_translucent_window(self)
        self.color = QColor(ORANGE)

    def tint(self, alpha):
        color = QColor(self.color)
        color.setAlpha(alpha)
        return color


class EdgeGlow(Overlay):
    DEPTH = 52

    def paintEvent(self, _event):
        painter = QPainter(self)
        w, h, d = self.width(), self.height(), self.DEPTH
        for rect, start, end in (
                (QRectF(0, 0, w, d), (0, 0), (0, d)), (QRectF(0, h - d, w, d), (0, h), (0, h - d)),
                (QRectF(0, 0, d, h), (0, 0), (d, 0)), (QRectF(w - d, 0, d, h), (w, 0), (w - d, 0))):
            gradient = QLinearGradient(*start, *end)
            gradient.setColorAt(0.0, self.tint(130))
            gradient.setColorAt(0.45, self.tint(40))
            gradient.setColorAt(1.0, self.tint(0))
            painter.fillRect(rect, gradient)


class PointerHalo(Overlay):
    SIZE = 64

    def __init__(self):
        super().__init__()
        self.resize(self.SIZE, self.SIZE)
        self.timer = QTimer(self, interval=16, timeout=self.follow)

    def follow(self):
        self.move(QCursor.pos() - QPoint(self.SIZE // 2 - 5, self.SIZE // 2 - 7))

    def paintEvent(self, _event):
        painter = QPainter(self)
        painter.setPen(Qt.NoPen)
        half = self.SIZE / 2
        gradient = QRadialGradient(half, half, half)
        gradient.setColorAt(0.0, self.tint(170))
        gradient.setColorAt(0.4, self.tint(70))
        gradient.setColorAt(1.0, self.tint(0))
        painter.setBrush(gradient)
        painter.drawEllipse(self.rect())


class AgentBar(QWidget):
    stop_clicked = Signal()
    retry_clicked = Signal()
    mic_clicked = Signal()
    logo_clicked = Signal()

    def __init__(self, hide_from_capture=True, preview=False):
        super().__init__(None, OVERLAY_FLAGS)
        self.hide_capture = hide_from_capture
        prepare_translucent_window(self, exclude=self.hide_capture)
        self.preview, self.hide_capture = preview, hide_from_capture
        self.look, self.collapsed, self.drag = "off", False, None
        self.glow, self.halo = EdgeGlow(), PointerHalo()

        self.pill = QFrame(objectName="pill")
        self.pill.setFixedHeight(46)
        self.pill.setStyleSheet("#pill{background:#17181D;border:1px solid #2C2E36;border-radius:23px}")
        row = QHBoxLayout(self.pill)
        row.setContentsMargins(8, 6, 8, 6)
        row.setSpacing(6)
        self.buttons = {}
        for name, title, size in (("collapse", "Collapse", 28), ("stop", "Stop", 28), ("logo", "AeroPilot", 34),
                                  ("retry", "Retry", 28), ("mic", "Microphone", 28)):
            button = QPushButton()
            button.setFixedSize(size, size)
            button.setAccessibleName(title)
            button.setToolTip(title)
            button.setCursor(Qt.PointingHandCursor)
            row.addWidget(button)
            self.buttons[name] = button
        self.buttons["collapse"].clicked.connect(self.toggle)
        for name, signal in (("stop", self.stop_clicked), ("retry", self.retry_clicked),
                             ("mic", self.mic_clicked), ("logo", self.logo_clicked)):
            self.buttons[name].clicked.connect(signal)

        self.label = QLabel(objectName="state")
        self.label.setStyleSheet("#state{background:rgba(23,24,29,215);color:#F4F5F7;border-radius:10px;"
                                 "padding:2px 9px;font:600 12px 'Segoe UI'}")
        column = QVBoxLayout(self)
        column.setContentsMargins(0, 0, 0, 0)
        column.setSpacing(5)
        column.addWidget(self.pill, 0, Qt.AlignHCenter)
        column.addWidget(self.label, 0, Qt.AlignHCenter)
        self.setFixedSize(196, 76)
        area = QApplication.primaryScreen().availableGeometry()
        self.move(area.center().x() - self.width() // 2, area.top() + 10)
        self.set_state("off")

    def style_button(self, name, background, color=None):
        button = self.buttons[name]
        size = button.width()
        button.setStyleSheet(f"QPushButton{{background:{background};border:1px solid transparent;"
                             f"border-radius:{size // 2}px;padding:0;min-width:0;min-height:0}}"
                             f"QPushButton:hover{{border-color:#8A8F9C}}")
        if color:
            icon = "expand" if name == "collapse" and self.collapsed else name
            button.setIcon(line_icon(icon, color))

    def set_state(self, state):
        self.look = APP_STATES.get(str(state).strip().casefold(), "thinking")
        text, accent, shown = LOOKS[self.look]
        self.label.setText(f'<span style="color:{accent or GREY}">●</span>&nbsp; {text}')
        self.style_button("collapse", "transparent", "#A3A7B3")
        running = self.look == "executing"
        self.style_button("stop", "#C4314B" if running else "#3A2127", "#FFFFFF" if running else "#FFB4BC")
        self.style_button("retry", "#F4F5F7", "#14151A")
        live = self.look == "listening"
        self.style_button("mic", ORANGE if live else "#2A2C34", "#14151A" if live else "#F4F5F7")
        logo = self.buttons["logo"]
        logo.setStyleSheet("QPushButton{background:transparent;border:none;padding:0;min-width:0;min-height:0}")
        logo.setIcon(svg_icon(LOGO, 34, 0.4 if self.look == "off" else 1.0))
        logo.setIconSize(logo.size())
        for name in ("stop", "retry", "mic"):
            # Stop stays reachable even when the bar is collapsed.
            self.buttons[name].setVisible(name in shown and (name == "stop" or not self.collapsed))
        self.pill.layout().activate()
        self.pill.setFixedWidth(self.pill.layout().sizeHint().width())
        for overlay in (self.glow, self.halo):
            if accent:
                overlay.color = QColor(accent)
                if overlay is self.glow:
                    overlay.setGeometry(QApplication.primaryScreen().geometry())
                self.reveal(overlay)
                overlay.update()
            else:
                overlay.hide()
        if accent:
            self.halo.follow()
            self.halo.timer.start()
            self.raise_()
        else:
            self.halo.timer.stop()

    def reveal(self, widget):
        widget.show()
        if self.hide_capture:
            hide_from_screenshots(widget)

    def toggle(self):
        self.collapsed = not self.collapsed
        self.set_state(self.look)

    def showEvent(self, event):
        super().showEvent(event)
        if self.hide_capture:
            hide_from_screenshots(self)

    def closeEvent(self, event):
        self.halo.timer.stop()
        self.glow.close()
        self.halo.close()
        super().closeEvent(event)

    def mousePressEvent(self, event):
        if event.button() == Qt.LeftButton:
            self.drag = event.globalPosition().toPoint() - self.pos()

    def mouseMoveEvent(self, event):
        if self.drag is not None:
            self.move(event.globalPosition().toPoint() - self.drag)

    def mouseReleaseEvent(self, _event):
        self.drag = None

    def contextMenuEvent(self, _event):
        if self.preview:
            QApplication.quit()


if __name__ == "__main__":
    app = QApplication(sys.argv)
    bar = AgentBar(hide_from_capture=False, preview=True)
    order = ["listening", "thinking", "executing", "off"]
    bar.logo_clicked.connect(lambda: bar.set_state(order[(order.index(bar.look) + 1) % 4]
                                                   if bar.look in order else "off"))
    bar.set_state("listening")
    bar.show()
    sys.exit(app.exec())
