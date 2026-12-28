"""Reusable workspace surfaces and real-state indicators."""
import html
import re
import unicodedata
from PySide6.QtCore import Qt, Signal, QTimer, QPointF, QRectF, QSize, QVariantAnimation, QEasingCurve
from PySide6.QtGui import QColor, QPainter, QPen, QFont, QFontMetrics
from PySide6.QtWidgets import (QWidget, QFrame, QLabel, QPushButton, QVBoxLayout, QHBoxLayout,
    QScrollArea, QPlainTextEdit, QGraphicsOpacityEffect, QToolButton, QDialog,
    QApplication, QListWidget, QListWidgetItem, QLayout, QTextBrowser, QComboBox, QSizePolicy)
from ui.design import D, accent
from ui.icons import icon, brand_icon, brand_pixmap


def label(text, name="", parent=None):
    w = QLabel(text, parent)
    if name:
        w.setObjectName(name)
    return w


def action(name, text, callback=None, style="", tip=None):
    w = AnimatedButton(text)
    w.setIcon(icon(name, "#000000" if style == "primary" else
                   D.danger if style == "danger" else D.secondary))
    w.setIconSize(QSize(D.icon, D.icon))
    if style:
        w.setObjectName(style)
    if tip:
        w.setToolTip(tip)
        w.setAccessibleName(tip)
    if callback:
        w.clicked.connect(callback)
    return w


class WheelSafeComboBox(QComboBox):
    """Keep scrolling a page from changing a closed combo-box selection."""

    def wheelEvent(self, event):
        if self.view().isVisible():
            super().wheelEvent(event)
        else:
            event.ignore()


class AnimatedButton(QPushButton):
    def __init__(self, text):
        super().__init__(text)
        self._hover = 0.0
        self._hover_anim = None

    def hover_to(self, value):
        app = QApplication.instance()
        if not self.isEnabled() or (app and app.property("reducedMotion")):
            self._hover = 0.0
            self.update()
            return
        if self._hover_anim is None:
            self._hover_anim = QVariantAnimation(self)
            self._hover_anim.setDuration(D.fast)
            self._hover_anim.setEasingCurve(QEasingCurve.Type.OutCubic)
            self._hover_anim.valueChanged.connect(self.hover_value)
        self._hover_anim.stop()
        self._hover_anim.setStartValue(self._hover)
        self._hover_anim.setEndValue(value)
        self._hover_anim.start()

    def hover_value(self, value):
        self._hover = float(value)
        self.update()

    def enterEvent(self, event):
        super().enterEvent(event)
        self.hover_to(1.0)

    def leaveEvent(self, event):
        super().leaveEvent(event)
        self.hover_to(0.0)

    def paintEvent(self, event):
        super().paintEvent(event)
        if self._hover > 0 and self.isEnabled():
            p = QPainter(self)
            p.setRenderHint(QPainter.RenderHint.Antialiasing)
            color = QColor(accent())
            color.setAlpha(round(90 * self._hover))
            p.setPen(QPen(color, 1))
            p.setBrush(Qt.BrushStyle.NoBrush)
            p.drawRoundedRect(QRectF(self.rect()).adjusted(1, 1, -1, -1), 8, 8)


def tool(name, callback, tip, style="iconButton"):
    w = action(name, "", callback, style, tip)
    w.setFixedSize(36, 36)
    return w


class TitleBar(QFrame):
    double_clicked = Signal()

    def mousePressEvent(self, event):
        if event.button() == Qt.MouseButton.LeftButton:
            handle = self.window().windowHandle()
            if handle:
                handle.startSystemMove()
        super().mousePressEvent(event)

    def mouseDoubleClickEvent(self, event):
        if event.button() == Qt.MouseButton.LeftButton:
            self.double_clicked.emit()
        super().mouseDoubleClickEvent(event)


class HeroMark(QWidget):
    """An original, lightweight illustration for the empty conversation."""
    def __init__(self):
        super().__init__()
        self.setFixedSize(112, 84)

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        for r, alpha in ((39, 22), (31, 34), (23, 45)):
            glow = QColor(accent())
            glow.setAlpha(alpha + 25)
            p.setPen(QPen(glow, 1))
            glow.setAlpha(alpha)
            p.setBrush(glow)
            p.drawEllipse(QPointF(56, 42), r + 8, r * .77)
        p.drawPixmap(34, 19, 44, 44, brand_pixmap(44))
        p.setBrush(QColor(accent()))
        p.drawEllipse(QPointF(15, 40), 2.4, 2.4)
        p.drawEllipse(QPointF(96, 48), 2, 2)


class Welcome(QWidget):
    suggested = Signal(str)

    def __init__(self, setup_needed):
        super().__init__()
        self.layout_box = QVBoxLayout(self)
        layout = self.layout_box
        layout.setContentsMargins(24, 22, 24, 22)
        layout.setSpacing(9)
        self.title = label("What should we do?", "welcomeTitle")
        self.title.setAlignment(Qt.AlignmentFlag.AlignCenter)
        layout.addWidget(self.title)
        self.desc = label("Type a task, or ask about your screen.", "welcomeBody")
        self.desc.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.desc.setWordWrap(True)
        layout.addWidget(self.desc)
        self.note = None
        if setup_needed:
            self.note = label("Choose a provider and enable observation in Settings to begin.", "welcomeNote")
            self.note.setWordWrap(True)
            self.note.setAlignment(Qt.AlignmentFlag.AlignCenter)
            layout.addWidget(self.note)
        layout.addSpacing(10)
        self.suggestions = QWidget()
        row = QHBoxLayout(self.suggestions)
        row.setContentsMargins(0, 0, 0, 0)
        row.addStretch()
        for text in ("Guide me", "Summarize window", "Open Notepad"):
            b = AnimatedButton(text)
            b.setObjectName("suggestion")
            b.clicked.connect(lambda checked=False, t=text: self.suggested.emit(t))
            row.addWidget(b)
        row.addStretch()
        layout.addWidget(self.suggestions)

    def fit_height(self, height):
        short = height < 220
        if self.note:
            self.note.setVisible(height >= 185)
        self.suggestions.setVisible(height >= 150)
        self.layout_box.setContentsMargins(12, 6, 12, 6) if short else self.layout_box.setContentsMargins(24, 22, 24, 22)
        self.layout_box.setSpacing(4 if short else 9)


def rich_text(text):
    fence = re.escape(chr(96) * 3)
    parts = re.split("(" + fence + r"[\s\S]*?" + fence + ")", text)
    out = []
    for part in parts:
        if part.startswith(chr(96) * 3) and part.endswith(chr(96) * 3):
            code = part[3:-3].lstrip("\n")
            if "\n" in code and re.fullmatch(r"[\w.+-]+", code.split("\n", 1)[0]):
                code = code.split("\n", 1)[1]
            out.append('<pre style="background-color:#0D0D0D;color:#EDEDED;">' +
                       html.escape(code) + '</pre>')
        else:
            out.append(html.escape(part).replace("\n", "<br>"))
    return "".join(out)


def text_direction(text):
    for ch in text:
        direction = unicodedata.bidirectional(ch)
        if direction in ("R", "AL"):
            return Qt.LayoutDirection.RightToLeft
        if direction == "L":
            return Qt.LayoutDirection.LeftToRight
    return Qt.LayoutDirection.LayoutDirectionAuto


class ChatView(QScrollArea):
    suggested = Signal(str)

    def __init__(self):
        super().__init__()
        self.setObjectName("chatView")
        self.setWidgetResizable(True)
        self.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.container = QWidget()
        self.container.setObjectName("chatCanvas")
        self.stack = QVBoxLayout(self.container)
        self.stack.setContentsMargins(18, 12, 18, 12)
        self.stack.setSpacing(15)
        self.stack.setSizeConstraint(QLayout.SizeConstraint.SetMinimumSize)
        self.stack.addStretch()
        self.setWidget(self.container)
        self.motion = True
        self.welcome_widget = None
        self.bubbles = []

    def clear(self):
        while self.stack.count():
            item = self.stack.takeAt(0)
            if item.widget():
                item.widget().deleteLater()
        self.stack.addStretch()
        self.welcome_widget = None
        self.bubbles.clear()

    def welcome(self, setup_needed):
        self.clear()
        self.welcome_widget = Welcome(setup_needed)
        self.welcome_widget.suggested.connect(self.suggested)
        self.welcome_widget.fit_height(self.viewport().height())
        self.stack.insertWidget(0, self.welcome_widget, 1, Qt.AlignmentFlag.AlignCenter)

    def append_message(self, who, message):
        bar = self.verticalScrollBar()
        follow_new_message = bar.value() >= bar.maximum() - 2
        if self.welcome_widget:
            self.stack.removeWidget(self.welcome_widget)
            self.welcome_widget.deleteLater()
            self.welcome_widget = None
        row = QWidget()
        line = QHBoxLayout(row)
        line.setContentsMargins(0, 0, 0, 0)
        line.setSpacing(10)
        user = who == "You"
        if user:
            line.addStretch(1)
        else:
            avatar = label("", "avatar")
            avatar.setPixmap(icon("home", accent()).pixmap(18, 18))
            avatar.setFixedSize(34, 34)
            avatar.setAlignment(Qt.AlignmentFlag.AlignCenter)
            line.addWidget(avatar, 0, Qt.AlignmentFlag.AlignTop)
        bubble = QFrame()
        bubble.setObjectName("userBubble" if user else "assistantBubble")
        bl = QVBoxLayout(bubble)
        bl.setContentsMargins(14, 10, 14, 12)
        bl.setSpacing(5)
        bl.addWidget(label(who, "messageName"))
        body = label("", "messageBody")
        body.setTextFormat(Qt.TextFormat.RichText)
        body.setText(rich_text(message))
        body.setLayoutDirection(text_direction(message))
        body.setAlignment(Qt.AlignmentFlag.AlignLeading | Qt.AlignmentFlag.AlignTop)
        body.setWordWrap(True)
        body.setTextInteractionFlags(Qt.TextInteractionFlag.TextSelectableByMouse |
                                     Qt.TextInteractionFlag.TextSelectableByKeyboard)
        bl.addWidget(body)
        bubble._message_text = message
        self.bubbles.append(bubble)
        self.fit_bubble(bubble)
        line.addWidget(bubble, 0, Qt.AlignmentFlag.AlignTop)
        if not user:
            line.addStretch(1)
        self.stack.insertWidget(max(0, self.stack.count() - 1), row)
        if self.motion:
            fade_in(bubble)
        if follow_new_message:
            QTimer.singleShot(0, self.scroll_bottom)

    def scroll_bottom(self):
        bar = self.verticalScrollBar()
        bar.setValue(bar.maximum())

    def fit_bubble(self, bubble):
        metrics = QFontMetrics(self.font())
        longest = max((metrics.horizontalAdvance(line) for line in bubble._message_text.splitlines()), default=0)
        limit = max(180, int(self.viewport().width() * .82))
        bubble.setFixedWidth(min(limit, max(150, min(560, longest + 32))))

    def resizeEvent(self, event):
        super().resizeEvent(event)
        if getattr(self, "welcome_widget", None):
            self.welcome_widget.fit_height(self.viewport().height())
        for bubble in getattr(self, "bubbles", []):
            self.fit_bubble(bubble)


def fade_in(widget):
    effect = QGraphicsOpacityEffect(widget)
    widget.setGraphicsEffect(effect)
    anim = QVariantAnimation(widget)
    anim.setDuration(D.normal)
    anim.setStartValue(0.45)
    anim.setEndValue(1.0)
    anim.setEasingCurve(QEasingCurve.Type.OutCubic)
    anim.valueChanged.connect(effect.setOpacity)
    anim.finished.connect(lambda: widget.setGraphicsEffect(None))
    widget._fade = anim
    anim.start()


class Composer(QPlainTextEdit):
    submit = Signal()

    def __init__(self):
        super().__init__()
        self.setObjectName("composerInput")
        self.setMinimumHeight(44)
        self.setMaximumHeight(160)
        self.setFixedHeight(44)
        self.setVerticalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.textChanged.connect(self.fit_text)

    def fit_text(self):
        """Grow and shrink with visible wrapped lines, scrolling after the cap."""
        lines = max(1, round(self.document().size().height()))
        height = lines * self.fontMetrics().lineSpacing() + 24
        self.setVerticalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAsNeeded if height > 160
                                        else Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.setFixedHeight(max(44, min(160, height)))

    def resizeEvent(self, event):
        super().resizeEvent(event)
        self.fit_text()

    def keyPressEvent(self, event):
        if event.key() in (Qt.Key.Key_Return, Qt.Key.Key_Enter) and not (
                event.modifiers() & Qt.KeyboardModifier.ShiftModifier):
            self.submit.emit()
        else:
            super().keyPressEvent(event)


class PreviewSurface(QLabel):
    def __init__(self):
        super().__init__("Preview is off")
        self.setObjectName("previewSurface")
        self.setMinimumHeight(115)
        self.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.frame_pix = None

    def set_frame(self, pix):
        self.frame_pix = pix
        self.update()

    def inactive(self, text="Preview is off"):
        self.frame_pix = None
        self.setText(text)
        self.update()

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        r = QRectF(self.rect()).adjusted(.5, .5, -.5, -.5)
        p.setPen(QPen(QColor(D.line), 1))
        p.setBrush(QColor("#161616"))
        p.drawRoundedRect(r, 12, 12)
        if self.frame_pix and not self.frame_pix.isNull():
            pix = self.frame_pix.scaled(self.size() - QSize(8, 8), Qt.AspectRatioMode.KeepAspectRatio,
                                         Qt.TransformationMode.SmoothTransformation)
            p.drawPixmap((self.width()-pix.width())//2, (self.height()-pix.height())//2, pix)
            return
        border = QColor(D.border)
        border.setAlpha(90)
        p.setPen(QPen(border, 1))
        for x in range(10, self.width(), 18):
            for y in range(10, self.height(), 18):
                p.drawPoint(x, y)
        if self.height() < 85:
            cy = self.height()/2
            p.setPen(QPen(QColor(D.secondary), 1.5))
            p.setBrush(QColor(D.surface3))
            p.drawRoundedRect(QRectF(14, cy-10, 27, 17), 4, 4)
            p.drawLine(QPointF(27.5, cy+7), QPointF(27.5, cy+11))
            p.drawLine(QPointF(22, cy+11), QPointF(33, cy+11))
            p.setPen(QColor(D.secondary))
            p.setFont(QFont("Segoe UI", 9))
            p.drawText(QRectF(50, 0, self.width()-55, self.height()),
                       Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignLeft, self.text())
            return
        center = self.width() / 2
        y = max(14, self.height()/2 - 28)
        p.setPen(QPen(QColor(D.secondary), 1.6))
        p.setBrush(QColor(D.surface3))
        p.drawRoundedRect(QRectF(center-19, y, 38, 25), 5, 5)
        p.drawLine(QPointF(center, y+25), QPointF(center, y+31))
        p.drawLine(QPointF(center-8, y+31), QPointF(center+8, y+31))
        p.setPen(QColor(D.secondary))
        p.setFont(QFont("Segoe UI", 9))
        p.drawText(QRectF(0, y+34, self.width(), 20), Qt.AlignmentFlag.AlignCenter, self.text())


class PreviewDialog(QDialog):
    def __init__(self, parent=None):
        super().__init__(parent)
        self.setWindowIcon(brand_icon())
        self.setWindowTitle("Desktop preview")
        self.resize(760, 460)
        layout = QVBoxLayout(self)
        header = QHBoxLayout()
        header.addWidget(label("Desktop preview", "dialogTitle"))
        header.addStretch()
        self.exit_fullscreen = QPushButton("Exit fullscreen")
        self.exit_fullscreen.setToolTip("Exit fullscreen preview (Esc)")
        self.exit_fullscreen.clicked.connect(self.showNormal)
        header.addWidget(self.exit_fullscreen)
        layout.addLayout(header)
        layout.addWidget(label("Periodic screenshots · local preview", "muted"))
        self.surface = PreviewSurface()
        layout.addWidget(self.surface, 1)

    def keyPressEvent(self, event):
        if event.key() == Qt.Key.Key_Escape and self.isFullScreen():
            self.showNormal()
            event.accept()
            return
        super().keyPressEvent(event)

    def set_frame(self, pix):
        self.surface.set_frame(pix)


class HistoryDialog(QDialog):
    def __init__(self, messages, parent=None):
        super().__init__(parent)
        self.setWindowIcon(brand_icon())
        self.setWindowTitle("Session history")
        self.resize(560, 420)
        layout = QVBoxLayout(self)
        layout.addWidget(label("Session history", "dialogTitle"))
        layout.addWidget(label("Messages from this session", "muted"))
        self.messages = QTextBrowser()
        self.messages.setOpenExternalLinks(False)
        self.set_messages(messages)
        layout.addWidget(self.messages, 1)
        close = QPushButton("Close")
        close.clicked.connect(self.close)
        layout.addWidget(close, alignment=Qt.AlignmentFlag.AlignRight)

    def set_messages(self, messages):
        self.messages.setPlainText("\n\n".join(messages) if messages else "No messages yet.")
        option = self.messages.document().defaultTextOption()
        option.setAlignment(Qt.AlignmentFlag.AlignHCenter if not messages else Qt.AlignmentFlag.AlignLeft)
        self.messages.document().setDefaultTextOption(option)


class Waveform(QWidget):
    def __init__(self):
        super().__init__()
        self.levels = [0.0] * 31
        self.active = False
        self.setMinimumSize(58, 22)
        self.setMaximumHeight(24)
        self.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Fixed)

    def set_level(self, value):
        self.active = True
        self.levels = self.levels[1:] + [min(1.0, max(0.0, value / 3500))]
        self.update()

    def reset(self):
        self.active = False
        self.levels = [0.0] * 31
        self.update()

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(QColor(D.teal if self.active else "#A0A0A0"))
        slot = self.width() / len(self.levels)
        bar_width = max(2.0, min(4.0, slot * .42))
        for i, v in enumerate(self.levels):
            h = 3 + v * (self.height() - 4)
            x = (i + .5) * slot - bar_width / 2
            p.drawRoundedRect(QRectF(x, (self.height()-h)/2, bar_width, h), 1.2, 1.2)


STATE_ICON = {"pending": "plan", "running": "play", "completed": "check",
              "failed": "alert", "cancelled": "close", "approval": "hand"}


class TimelineRow(QFrame):
    def __init__(self, title, state, stamp, detail=""):
        super().__init__()
        self.setObjectName("timelineRow")
        layout = QVBoxLayout(self)
        layout.setContentsMargins(9, 8, 9, 8)
        layout.setSpacing(5)
        line = QHBoxLayout()
        self.mark = label("", "timelineMark")
        self.mark.setFixedSize(26, 26)
        self.mark.setAlignment(Qt.AlignmentFlag.AlignCenter)
        line.addWidget(self.mark)
        self.title = label(title, "timelineTitle")
        self.title.setWordWrap(True)
        line.addWidget(self.title, 1)
        layout.addLayout(line)
        footer = QHBoxLayout()
        self.state = label("", "muted")
        self.stamp = label(stamp, "muted")
        footer.addWidget(self.state)
        footer.addStretch()
        footer.addWidget(self.stamp)
        self.more = QToolButton()
        self.more.setIcon(icon("chevron"))
        self.more.setToolTip("Show step details")
        self.more.clicked.connect(self.toggle_detail)
        footer.addWidget(self.more)
        layout.addLayout(footer)
        self.detail_label = label(detail, "muted")
        self.detail_label.setWordWrap(True)
        self.detail_label.hide()
        layout.addWidget(self.detail_label)
        self.set_state(state, title, detail)

    def set_state(self, state, title, detail=""):
        self.state_name = state
        self.title.setText(title)
        self.state.setText({"approval": "Waiting for approval"}.get(state, state.title()))
        self.mark.setPixmap(icon(STATE_ICON.get(state, "plan"),
            D.danger if state == "failed" else D.teal if state == "completed" else accent()).pixmap(16, 16))
        self.detail_label.setText(detail)
        self.more.setVisible(bool(detail))
        if not detail:
            self.detail_label.hide()

    def toggle_detail(self):
        self.detail_label.setVisible(not self.detail_label.isVisible())


class TimelineView(QScrollArea):
    def __init__(self):
        super().__init__()
        self.setObjectName("timelineView")
        self.setWidgetResizable(True)
        self.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.inner = QWidget()
        self.layout_rows = QVBoxLayout(self.inner)
        self.layout_rows.setContentsMargins(3, 3, 3, 3)
        self.layout_rows.setSpacing(6)
        self.rows = {}
        self.motion = True
        self.empty = QFrame()
        self.empty.setObjectName("timelineEmpty")
        box = QVBoxLayout(self.empty)
        box.setContentsMargins(10, 14, 10, 14)
        box.setSpacing(5)
        mark = label("")
        mark.setPixmap(icon("plan", accent()).pixmap(22, 22))
        mark.setAlignment(Qt.AlignmentFlag.AlignCenter)
        box.addWidget(mark)
        self.empty_title = label("No active task", "timelineTitle")
        self.empty_title.setAlignment(Qt.AlignmentFlag.AlignCenter)
        box.addWidget(self.empty_title)
        self.empty_detail = label("Steps will appear here when a task starts.", "muted")
        self.empty_detail.setWordWrap(True)
        self.empty_detail.setAlignment(Qt.AlignmentFlag.AlignCenter)
        box.addWidget(self.empty_detail)
        self.layout_rows.addWidget(self.empty)
        self.layout_rows.addStretch()
        self.setWidget(self.inner)

    def reset(self):
        for row in self.rows.values():
            self.layout_rows.removeWidget(row)
            row.deleteLater()
        self.rows.clear()
        self.empty.show()
        self.set_activity(False)

    def set_activity(self, active, paused=False):
        if paused and active:
            title, detail = "Task paused", "Press Resume to continue."
        elif active:
            title, detail = "Task in progress", "Steps will appear as they are available."
        else:
            title, detail = "No active task", "Steps will appear here when a task starts."
        self.empty_title.setText(title)
        self.empty_detail.setText(detail)

    def update_step(self, number, title, state, detail):
        from datetime import datetime
        self.empty.hide()
        if number in self.rows:
            self.rows[number].set_state(state, title, detail)
        else:
            row = TimelineRow(title, state, datetime.now().strftime("%H:%M"), detail)
            self.rows[number] = row
            self.layout_rows.insertWidget(self.layout_rows.count()-1, row)
            if self.motion:
                fade_in(row)
            if len(self.rows) > 80:
                key = next(iter(self.rows))
                old = self.rows.pop(key)
                self.layout_rows.removeWidget(old)
                old.deleteLater()
        QTimer.singleShot(0, lambda: self.verticalScrollBar().setValue(self.verticalScrollBar().maximum()))

    def finish(self, outcome, message):
        if outcome not in ("stopped", "error"):
            return
        state = "failed" if outcome == "error" else "cancelled"
        for row in self.rows.values():
            if row.state_name in ("pending", "running", "approval"):
                row.set_state(state, row.title.text(), message)


class PlanList(QListWidget):
    """Reveal only plan items that have actually arrived from the provider."""
    def __init__(self):
        super().__init__()
        self.motion = True
        self.plan = []
        self.pending = []
        self.reveal = QTimer(self)
        self.reveal.setInterval(55)
        self.reveal.timeout.connect(self.next_item)

    def clear(self):
        self.reveal.stop()
        self.plan = []
        self.pending = []
        super().clear()

    def set_plan(self, steps):
        steps = [str(s) for s in steps[:8]]
        if steps == self.plan:
            return
        self.clear()
        self.plan = steps
        self.pending = list(steps)
        if self.motion and self.pending:
            self.next_item()
            if self.pending:
                self.reveal.start()
        else:
            while self.pending:
                self.next_item()

    def next_item(self):
        if not self.pending:
            self.reveal.stop()
            return
        item = QListWidgetItem(icon("plan"), self.pending.pop(0))
        self.addItem(item)
        if not self.pending:
            self.reveal.stop()



class StatusPill(QFrame):
    """A quiet activity signal that animates only during real work."""
    def __init__(self):
        super().__init__()
        self.setObjectName("statusPill")
        line = QHBoxLayout(self)
        line.setContentsMargins(10, 5, 11, 5)
        line.setSpacing(6)
        self.dot = StatusDot()
        line.addWidget(self.dot)
        self.caption = label("Ready", "statusText")
        line.addWidget(self.caption)
        self.setText("Ready")

    def setText(self, text):
        self.caption.setText(text)
        self.dot.set_state(text)

    def set_motion(self, enabled):
        self.dot.motion = enabled
        self.dot.set_state(self.caption.text())


class StatusDot(QWidget):
    def __init__(self):
        super().__init__()
        self.setFixedSize(13, 13)
        self.tick = 0
        self.state = "Ready"
        self.motion = True
        self.timer = QTimer(self)
        self.timer.setInterval(60)
        self.timer.timeout.connect(self.advance)

    def set_state(self, state):
        self.state = state
        moving = state in ("Observing", "Thinking", "Planning", "Acting", "Verifying", "Working",
                           "Listening", "Connecting to transcription", "Local test", "Stop test")
        if moving and self.motion and not self.timer.isActive():
            self.timer.start()
        elif not moving or not self.motion:
            self.timer.stop()
            self.tick = 0
        self.update()

    def advance(self):
        self.tick = (self.tick + 1) % 30
        self.update()

    def paintEvent(self, event):
        import math
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        color = QColor(D.danger if self.state == "Error" else D.teal if self.state == "Ready" else accent())
        p.setPen(Qt.PenStyle.NoPen)
        if self.timer.isActive():
            radius = 4.8 + math.sin(self.tick / 30 * math.tau) * 1.3
            halo = QColor(color)
            halo.setAlpha(45)
            p.setBrush(halo)
            p.drawEllipse(QPointF(6.5, 6.5), radius, radius)
        p.setBrush(color)
        p.drawEllipse(QPointF(6.5, 6.5), 3.2, 3.2)

