"""Click-through annotations mapped from physical desktop coordinates."""
import ctypes
import math
from ctypes import wintypes as w
from PySide6.QtCore import Qt, QTimer, QRect, QRectF, QPointF, QVariantAnimation, QEasingCurve, Signal
from PySide6.QtGui import QPainter, QPainterPath, QPen, QColor, QFont, QFontMetrics, QGuiApplication
from PySide6.QtWidgets import QWidget, QToolButton
from ui.capture import exclude_from_capture, prepare_translucent_window

# Guides sit on top of any app, light or dark: a saturated ink inside a white
# casing stays visible on both. The workspace's mono accent does not.
INK = "#F0436B"
PANEL = "#17181C"
COLORS = {"accent": INK, "blue": "#2F7BF6", "green": "#12A876", "amber": "#D98207",
          "violet": "#8B5CF6", "red": "#E5484D"}


class MonitorInfo(ctypes.Structure):
    _fields_ = [("cbSize", w.DWORD), ("rcMonitor", w.RECT), ("rcWork", w.RECT),
                ("dwFlags", w.DWORD), ("szDevice", w.WCHAR * 32)]


def monitor_rects():
    user = ctypes.windll.user32
    found = {}
    callback_type = ctypes.WINFUNCTYPE(w.BOOL, w.HANDLE, w.HDC, ctypes.POINTER(w.RECT), w.LPARAM)

    @callback_type
    def visit(monitor, dc, rect, data):
        info = MonitorInfo()
        info.cbSize = ctypes.sizeof(info)
        if user.GetMonitorInfoW(w.HANDLE(monitor), ctypes.byref(info)):
            r = info.rcMonitor
            found[info.szDevice.lower()] = (r.left, r.top, r.right, r.bottom)
        return True

    user.EnumDisplayMonitors(None, None, visit, 0)
    return found


def match_screens(screens, native):
    """Match Qt screens to Windows monitors even when Qt reports a display alias."""
    remaining = dict(native)
    pairs = []
    for screen in screens:
        name = screen.name().lower()
        if name in remaining:
            pairs.append((screen, remaining.pop(name)))
            continue
        g, scale = screen.geometry(), screen.devicePixelRatio()
        size = (round(g.width() * scale), round(g.height() * scale))
        candidates = [(key, r) for key, r in remaining.items()
                      if abs((r[2] - r[0]) - size[0]) <= 3 and abs((r[3] - r[1]) - size[1]) <= 3]
        if not candidates:
            continue
        key, rect = min(candidates, key=lambda item: abs(item[1][0] - g.x()) + abs(item[1][1] - g.y()))
        pairs.append((screen, rect))
        remaining.pop(key)
    return pairs


def map_physical_points(rect, physical, screen_geometry):
    """Map physical desktop coordinates into a screen's logical local coordinates."""
    left, top, right, bottom = physical
    scale_x = screen_geometry.width() / max(1, right - left)
    scale_y = screen_geometry.height() / max(1, bottom - top)
    x1, y1, x2, y2 = rect
    return (QPointF((x1 - left) * scale_x, (y1 - top) * scale_y),
            QPointF((x2 - left) * scale_x, (y2 - top) * scale_y))


class ScreenMark(QWidget):
    def __init__(self, screen, physical, rect, label, style, motion=True, color="accent", number=1):
        flags = (Qt.WindowType.Tool | Qt.WindowType.FramelessWindowHint |
                 Qt.WindowType.WindowStaysOnTopHint | Qt.WindowType.WindowTransparentForInput |
                 Qt.WindowType.WindowDoesNotAcceptFocus)
        super().__init__(None, flags)
        self.setAttribute(Qt.WidgetAttribute.WA_ShowWithoutActivating)
        # Configure alpha before Qt creates the native surface. The capture
        # exclusion helper then applies affinity to the resulting top-level HWND.
        prepare_translucent_window(self)
        self.windowHandle().setScreen(screen)
        self.screen_geometry = screen.geometry()
        self.offset = self.screen_geometry.topLeft() - self.screen_geometry.topLeft()
        self.screen_key = screen.name()
        self.physical = physical
        self.motion = motion
        self.label, self.style = str(label or "")[:260], style
        self.color, self.number = color, number
        self.show_number = False
        self.start, self.end = self.map_points(rect)
        self.avoid_rects = []
        self.fit(self.area())
        self.anim = QVariantAnimation(self)
        self.anim.setDuration(230)
        self.anim.setEasingCurve(QEasingCurve.Type.OutCubic)
        self.anim.valueChanged.connect(self.advance)
        self.anim.finished.connect(lambda: self.fit(self.area()))
        self.appear = 1.0
        self.intro = QVariantAnimation(self)
        self.intro.setDuration(180)
        self.intro.setEasingCurve(QEasingCurve.Type.OutCubic)
        self.intro.valueChanged.connect(self.fade_mark)
        self.progress = 1.0
        self.draw_anim = QVariantAnimation(self)
        self.draw_anim.setDuration(360)
        self.draw_anim.setEasingCurve(QEasingCurve.Type.OutCubic)
        self.draw_anim.valueChanged.connect(self.advance_draw)
        self.from_points = (self.start, self.end)
        self.to_points = self.from_points

    def introduce(self):
        if self.motion:
            self.intro.setStartValue(.45)
            self.intro.setEndValue(1.0)
            self.intro.start()
            if self.style == "arrow":
                self.progress = 0.0
                self.draw_anim.setStartValue(0.0)
                self.draw_anim.setEndValue(1.0)
                self.draw_anim.start()

    def advance_draw(self, value):
        self.progress = float(value)
        self.update_area(self.area())

    def fade_mark(self, value):
        self.appear = float(value)
        self.update_area(self.area())

    def map_points(self, rect):
        return map_physical_points(rect, self.physical, self.screen_geometry)

    def showEvent(self, event):
        super().showEvent(event)
        # Keep agent guidance out of the screenshots sent to the model.
        exclude_from_capture(self)

    def _shape_rect(self, points=None):
        """Return the true geometric bounding box of the mark.

        For ``circle``, use OpenSkydive's circumscribing circle formula
        ``r = hypot(w, h) / 2 + 6`` so rectangles/buttons get a true crisp
        circle rather than a squashed oval.
        """
        start, end = points or (self.start, self.end)
        raw = QRectF(start, end).normalized()
        if self.style == "circle":
            cx, cy = raw.center().x(), raw.center().y()
            r = max(22.0, math.hypot(raw.width(), raw.height()) / 2.0 + 6.0)
            return QRectF(cx - r, cy - r, 2.0 * r, 2.0 * r)
        return raw

    def _badge_rect(self, points=None):
        """Place a callout beside its mark, avoiding targets and earlier labels."""
        shape = self._shape_rect(points)
        target = (QRectF(self.start.x() - 7, self.start.y() - 7, 14, 14)
                  if self.style == "arrow" else shape)
        font = QFont("Segoe UI", 9, QFont.Weight.DemiBold)
        fm = QFontMetrics(font)
        max_text_w = 240
        text_rect = fm.boundingRect(QRect(0, 0, max_text_w, 400),
                                    int(Qt.TextFlag.TextWordWrap), self.label or "")
        width = min(296, max(124, text_rect.width() + 44))
        height = max(34, min(148, text_rect.height() + 18))
        sw, sh = self.screen_geometry.width(), self.screen_geometry.height()
        gap = 12.0
        anchor = QRectF(self.start, self.start) if self.style == "arrow" else shape
        candidates = [
            QRectF(anchor.right() + gap, anchor.center().y() - height / 2.0, width, height),
            QRectF(anchor.left() - gap - width, anchor.center().y() - height / 2.0, width, height),
            QRectF(anchor.center().x() - width / 2.0, anchor.bottom() + gap, width, height),
            QRectF(anchor.center().x() - width / 2.0, anchor.top() - gap - height, width, height),
        ]
        bounds = QRectF(8, 8, max(1, sw - 16), max(1, sh - 16))
        ranked = []
        for idx, candidate in enumerate(candidates):
            candidate.moveLeft(max(bounds.left(), min(bounds.right() - width, candidate.left())))
            candidate.moveTop(max(bounds.top(), min(bounds.bottom() - height, candidate.top())))
            overlap = sum(candidate.intersected(QRectF(r)).width() * candidate.intersected(QRectF(r)).height()
                          for r in [target, *self.avoid_rects])
            # Any overlap with the named control is much worse than moving farther away.
            distance = math.hypot(candidate.center().x() - anchor.center().x(),
                                  candidate.center().y() - anchor.center().y())
            ranked.append((overlap * 10000 + idx * 100 + distance, candidate))
        return min(ranked, key=lambda pair: pair[0])[1]

    @staticmethod
    def _connector_points(target, badge):
        """Compute clean edge-to-edge leader line points between shape and callout."""
        tc = target.center()
        bc = badge.center()
        if badge.left() >= target.right():
            return QPointF(target.right(), tc.y()), QPointF(badge.left(), bc.y())
        if badge.right() <= target.left():
            return QPointF(target.left(), tc.y()), QPointF(badge.right(), bc.y())
        if badge.top() >= target.bottom():
            return QPointF(tc.x(), target.bottom()), QPointF(bc.x(), badge.top())
        return QPointF(tc.x(), target.top()), QPointF(bc.x(), badge.bottom())

    def area(self, points=None):
        shape_box = self._shape_rect(points).adjusted(-14, -14, 14, 14)
        badge_box = self._badge_rect(points).adjusted(-8, -8, 8, 8)
        return shape_box.united(badge_box).toAlignedRect()

    def fit(self, area):
        local = area.intersected(QRect(0, 0, self.screen_geometry.width(), self.screen_geometry.height()))
        if local.isEmpty():
            return
        self.offset = local.topLeft()
        self.setGeometry(local.translated(self.screen_geometry.topLeft()))
        self.update()

    def update_area(self, area):
        self.update(area.translated(-self.offset.x(), -self.offset.y()))

    def retarget(self, rect, label, style, motion, color="accent", number=1, physical=None):
        self.intro.stop()
        self.draw_anim.stop()
        self.appear = 1.0
        self.anim.stop()
        old = self.area()
        self.label, self.style, self.motion = str(label or "")[:260], style, motion
        self.color, self.number = color, number
        self.from_points = (self.start, self.end)
        if physical:
            self.physical = physical
        screen = self.windowHandle().screen()
        if screen is not None:
            self.screen_geometry = screen.geometry()
        self.to_points = self.map_points(rect)
        self.progress = 1.0
        if motion:
            self.fit(old.united(self.area(self.to_points)))
            self.anim.setStartValue(0.0)
            self.anim.setEndValue(1.0)
            self.anim.start()
        else:
            self.start, self.end = self.to_points
            self.fit(self.area())

    def advance(self, value):
        old = self.area()
        t = float(value)
        a, b = self.from_points
        c, d = self.to_points
        self.start = a + (c-a)*t
        self.end = b + (d-b)*t
        self.update_area(old.united(self.area()))

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        p.translate(-self.offset.x(), -self.offset.y())
        p.setOpacity(self.appear)
        ink = QColor(COLORS.get(self.color, INK))
        box = self._shape_rect()

        def stroke(color, width):
            p.setPen(QPen(color, width, Qt.PenStyle.SolidLine, Qt.PenCapStyle.RoundCap,
                          Qt.PenJoinStyle.RoundJoin))
            p.setBrush(Qt.BrushStyle.NoBrush)
            if self.style == "circle":
                p.drawEllipse(box)
            elif self.style == "arrow":
                self._draw_arrow(p)
            elif self.style == "pointer":
                p.drawEllipse(self.end, 12, 12)
                p.drawEllipse(self.end, 2, 2)
            elif self.style in ("line", "underline"):
                p.drawLine(self.start, self.end)
            else:
                extra = 3 + (1 - self.appear) * 6
                p.drawRoundedRect(box.adjusted(-extra, -extra, extra, extra), 10, 10)

        stroke(QColor(0, 0, 0, 45), 8.5)
        stroke(QColor("#FFFFFF"), 6.5)
        stroke(ink, 3.2)

        if not self.label:
            return
        badge = self._badge_rect()
        radius = min(badge.height() / 2.0, 11.0)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(QColor(0, 0, 0, 50))
        p.drawRoundedRect(badge.translated(0, 3), radius, radius)
        p.setPen(QPen(QColor(255, 255, 255, 56), 1.0))
        p.setBrush(QColor(PANEL))
        p.drawRoundedRect(badge, radius, radius)
        inset = 12
        if self.show_number:
            centre = QPointF(badge.left() + 17.0, badge.center().y())
            p.setPen(Qt.PenStyle.NoPen)
            p.setBrush(ink)
            p.drawEllipse(centre, 9, 9)
            p.setPen(QColor("#FFFFFF"))
            p.setFont(QFont("Segoe UI", 8, QFont.Weight.Bold))
            p.drawText(QRectF(centre.x() - 9, centre.y() - 9, 18, 18),
                       Qt.AlignmentFlag.AlignCenter, str(self.number))
            inset = 32
        p.setPen(QColor("#FFFFFF"))
        p.setFont(QFont("Segoe UI", 9, QFont.Weight.DemiBold))
        p.drawText(badge.adjusted(inset, 5, -12, -5),
                   int(Qt.AlignmentFlag.AlignCenter | Qt.TextFlag.TextWordWrap), self.label)

    def _draw_arrow(self, p):
        """A gently bowed stroke with an open head, drawn progressively."""
        dx, dy = self.end.x() - self.start.x(), self.end.y() - self.start.y()
        dist = math.hypot(dx, dy)
        ctrl = (self.start + self.end) / 2.0
        if dist >= 18.0:
            bow = min(48.0, max(12.0, dist * 0.2))
            ctrl += QPointF(-dy / dist * bow, dx / dist * bow)
        path = QPainterPath(self.start)
        path.quadTo(ctrl, self.end)
        shown = max(0.04, min(1.0, self.progress))
        partial = QPainterPath(self.start)
        for i in range(1, 29):
            partial.lineTo(path.pointAtPercent(shown * i / 28))
        p.drawPath(partial)
        if shown < 0.8:
            return
        angle = math.atan2(self.end.y() - ctrl.y(), self.end.x() - ctrl.x())
        head = QPainterPath()
        wings = [QPointF(self.end.x() - 13 * math.cos(angle + side), self.end.y() - 13 * math.sin(angle + side))
                 for side in (-0.65, 0.65)]
        head.moveTo(wings[0])
        head.lineTo(self.end)
        head.lineTo(wings[1])
        p.drawPath(head)


def _parse_answer_blocks(text):
    """Parse OpenSkydive-style markdown blocks for the floating AnswerCard."""
    import re as _re
    blocks = []
    for raw in str(text or "").replace("\\n", "\n").splitlines():
        line = raw.strip()
        if not line:
            continue
        if line.startswith("## "):
            blocks.append(("h2", line[3:].strip()))
        elif line.startswith("# "):
            blocks.append(("h1", line[2:].strip()))
        elif line.startswith(("- ", "* ", "• ")):
            blocks.append(("bullet", line[2:].strip()))
        else:
            m = _re.match(r"^(\d+)[.)]\s+(.*)$", line)
            if m:
                blocks.append(("numbered", (m.group(1), m.group(2).strip())))
            else:
                blocks.append(("p", line))
    return blocks or [("p", str(text or "").strip())]


class AnswerCard(QWidget):
    """Scrollable, non-activating answer card with the guide's own controls."""
    dismissed = Signal()
    HEADER_H = 48
    FOOTER_H = 28

    def __init__(self, screen, text, color="accent", near_rect=None, avoid_rects=()):
        flags = (Qt.WindowType.Tool | Qt.WindowType.FramelessWindowHint |
                 Qt.WindowType.WindowStaysOnTopHint | Qt.WindowType.WindowDoesNotAcceptFocus)
        super().__init__(None, flags)
        self.setAttribute(Qt.WidgetAttribute.WA_ShowWithoutActivating)
        prepare_translucent_window(self)
        self.windowHandle().setScreen(screen)
        self.screen_geometry = screen.geometry()
        self.text = str(text or "").strip()[:8000]
        self.color = color
        self.near_rect = QRectF(near_rect) if near_rect is not None else None
        self.avoid_rects = [QRectF(r) for r in avoid_rects if r is not None]
        self._blocks = _parse_answer_blocks(self.text)
        self.scroll_offset = 0
        self.content_height = 0
        self.copy_button = QToolButton(self)
        self.copy_button.setText("Copy")
        self.copy_button.setToolTip("Copy this explanation")
        self.copy_button.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.copy_button.clicked.connect(self._copy_answer)
        self.close_button = QToolButton(self)
        self.close_button.setText("×")
        self.close_button.setToolTip("Close explanation")
        self.close_button.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.close_button.clicked.connect(self.dismissed.emit)
        self.setStyleSheet("""
            QToolButton { color:#E9EDF5; background:rgba(255,255,255,0.08); border:1px solid rgba(255,255,255,0.10); border-radius:8px; padding:2px 7px; font:9pt 'Segoe UI'; }
            QToolButton:hover { background:rgba(255,255,255,0.16); }
            QToolButton:pressed { background:rgba(255,255,255,0.22); }
        """)
        self._layout_card()
        self._position_header_buttons()

    @staticmethod
    def _is_rtl(text):
        return any("\u0590" <= ch <= "\u08ff" for ch in str(text or ""))

    def _block_layout(self, card_w):
        body_w = max(100, card_w - 48)
        y = float(self.HEADER_H + 8)
        result = []
        for kind, payload in self._blocks:
            if kind in ("h1", "h2"):
                size = 12 if kind == "h1" else 10
                font = QFont("Segoe UI", size, QFont.Weight.Bold if kind == "h1" else QFont.Weight.DemiBold)
                text = payload
                x, width = 16.0, body_w
                gap = 9 if kind == "h1" else 7
            elif kind == "numbered":
                font = QFont("Segoe UI", 9)
                text = payload[1]
                x, width, gap = 40.0, max(64.0, body_w - 26), 7
            elif kind == "bullet":
                font = QFont("Segoe UI", 9)
                text = payload
                x, width, gap = 30.0, max(64.0, body_w - 14), 6
            else:
                font = QFont("Segoe UI", 9)
                text = payload
                x, width, gap = 16.0, body_w, 7
            flags = int(Qt.TextFlag.TextWordWrap | Qt.TextFlag.TextExpandTabs)
            bounds = QFontMetrics(font).boundingRect(QRect(0, 0, int(width), 5000), flags, text)
            h = max(20, bounds.height() + 3)
            result.append((kind, payload, font, QRectF(x, y, width, h), h))
            y += h + gap
        self.content_height = max(0.0, y - (self.HEADER_H + 8))
        return result

    def _layout_card(self):
        g = QRectF(self.screen_geometry)
        card_w = max(160, min(380, int(g.width()) - 32))
        safe = g.adjusted(8, 8, -8, -8)
        margin, gap = 16.0, 14.0
        if self.near_rect is not None:
            t = self.near_rect
            side_space = max(safe.right() - (t.right() + gap), t.left() - gap - safe.left())
            if side_space >= 180:
                card_w = min(card_w, int(side_space))
        layout = self._block_layout(card_w)
        available_h = max(96, int(g.height()) - 24)
        max_h = max(96, min(available_h, int(g.height() * 0.72)))
        card_h = min(max_h, max(132, int(self.content_height + self.HEADER_H + self.FOOTER_H + 10)))
        candidates = []
        if self.near_rect is not None:
            t = self.near_rect
            candidates.extend((
                QRectF(t.right() + gap, t.top(), card_w, card_h),
                QRectF(t.left() - gap - card_w, t.top(), card_w, card_h),
                QRectF(t.left(), t.bottom() + gap, card_w, card_h),
                QRectF(t.left(), t.top() - gap - card_h, card_w, card_h),
            ))
        else:
            x = g.left() + margin if self._is_rtl(self.text) else g.right() - card_w - margin
            candidates.append(QRectF(x, g.top() + margin + 24, card_w, card_h))
        ranked = []
        avoid = ([self.near_rect] if self.near_rect is not None else []) + self.avoid_rects
        for idx, candidate in enumerate(candidates):
            candidate.moveLeft(max(safe.left(), min(safe.right() - card_w, candidate.left())))
            candidate.moveTop(max(safe.top(), min(safe.bottom() - card_h, candidate.top())))
            overlap = 0.0
            for obstacle in avoid:
                inter = candidate.intersected(QRectF(obstacle))
                overlap += max(0.0, inter.width()) * max(0.0, inter.height())
            distance = 0.0
            if self.near_rect is not None:
                distance = math.hypot(candidate.center().x() - self.near_rect.center().x(),
                                      candidate.center().y() - self.near_rect.center().y())
            ranked.append((overlap * 10000.0 + idx * 100.0 + distance, candidate))
        chosen = min(ranked, key=lambda item: item[0])[1]
        self.setGeometry(round(chosen.x()), round(chosen.y()), round(chosen.width()), round(chosen.height()))
        viewport_h = max(0, self.height() - self.HEADER_H - self.FOOTER_H)
        self.max_scroll = max(0, int(math.ceil(self.content_height - viewport_h)))
        self.scroll_offset = min(self.scroll_offset, self.max_scroll)

    def _position_header_buttons(self):
        if not hasattr(self, "copy_button"):
            return
        self.copy_button.setGeometry(max(8, self.width() - 94), 10, 54, 26)
        self.close_button.setGeometry(max(8, self.width() - 34), 10, 26, 26)

    def resizeEvent(self, event):
        super().resizeEvent(event)
        self._position_header_buttons()

    def _copy_answer(self):
        clipboard = QGuiApplication.clipboard()
        if clipboard is not None:
            clipboard.setText(self.text)
        self.copy_button.setText("Copied")
        QTimer.singleShot(1100, lambda: self.copy_button.setText("Copy") if not self.isHidden() else None)

    def wheelEvent(self, event):
        delta = event.angleDelta().y()
        if delta:
            self.scroll_offset = max(0, min(self.max_scroll, self.scroll_offset - int(delta / 120) * 54))
            self.update()
            event.accept()
            return
        super().wheelEvent(event)

    def showEvent(self, event):
        super().showEvent(event)
        exclude_from_capture(self)

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        accent = QColor(COLORS.get(self.color, INK))
        rect = QRectF(self.rect()).adjusted(2, 2, -2, -2)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(QColor(0, 0, 0, 60))
        p.drawRoundedRect(rect.translated(0, 3), 16, 16)
        p.setPen(QPen(QColor(255, 255, 255, 36), 1.0))
        p.setBrush(QColor(PANEL))
        p.drawRoundedRect(rect, 16, 16)
        p.setPen(Qt.PenStyle.NoPen)
        p.setBrush(accent)
        p.drawEllipse(QPointF(20, 23), 5, 5)
        p.setPen(QColor("#E8ECF4"))
        p.setFont(QFont("Segoe UI", 9, QFont.Weight.DemiBold))
        p.drawText(QRectF(34, 10, max(60, self.width() - 136), 26),
                   Qt.AlignmentFlag.AlignVCenter | Qt.AlignmentFlag.AlignLeft,
                   "الإرشادات" if self._is_rtl(self.text) else "Guide")

        body = QRectF(12, self.HEADER_H + 2, self.width() - 24,
                     max(0, self.height() - self.HEADER_H - self.FOOTER_H - 2))
        p.save()
        p.setClipRect(body)
        p.translate(0, -self.scroll_offset)
        for kind, payload, font, text_rect, height in self._block_layout(self.width()):
            is_rtl = self._is_rtl(payload[1] if kind == "numbered" else payload)
            align = Qt.AlignmentFlag.AlignRight if is_rtl else Qt.AlignmentFlag.AlignLeft
            if kind in ("h1", "h2"):
                p.setPen(QColor("#FFFFFF"))
                p.setFont(font)
                p.drawText(text_rect, int(align | Qt.AlignmentFlag.AlignTop | Qt.TextFlag.TextWordWrap), payload)
            elif kind == "numbered":
                number, body_text = payload
                bx = self.width() - 29 if is_rtl else 16
                p.setPen(Qt.PenStyle.NoPen)
                p.setBrush(accent)
                p.drawEllipse(QPointF(bx + 9, text_rect.top() + 10), 9, 9)
                p.setPen(QColor("#FFFFFF"))
                p.setFont(QFont("Segoe UI", 8, QFont.Weight.Bold))
                p.drawText(QRectF(bx, text_rect.top() + 1, 18, 18), Qt.AlignmentFlag.AlignCenter, number)
                p.setPen(QColor("#F3F5FA"))
                p.setFont(font)
                p.drawText(text_rect, int(align | Qt.AlignmentFlag.AlignTop | Qt.TextFlag.TextWordWrap), body_text)
            elif kind == "bullet":
                bx = self.width() - 19 if is_rtl else 19
                p.setPen(Qt.PenStyle.NoPen)
                p.setBrush(accent)
                p.drawEllipse(QPointF(bx, text_rect.top() + 9), 3, 3)
                p.setPen(QColor("#F3F5FA"))
                p.setFont(font)
                p.drawText(text_rect, int(align | Qt.AlignmentFlag.AlignTop | Qt.TextFlag.TextWordWrap), payload)
            else:
                p.setPen(QColor("#F3F5FA"))
                p.setFont(font)
                p.drawText(text_rect, int(align | Qt.AlignmentFlag.AlignTop | Qt.TextFlag.TextWordWrap), payload)
        p.restore()

        if self.max_scroll:
            p.setPen(QColor("#9AA4B4"))
            p.setFont(QFont("Segoe UI", 8))
            p.drawText(QRectF(14, self.height() - self.FOOTER_H + 2, self.width() - 28, self.FOOTER_H - 4),
                       Qt.AlignmentFlag.AlignCenter,
                       "مرّر لقراءة الباقي" if self._is_rtl(self.text) else "Scroll to read the rest")
        if self.max_scroll:
            track = QRectF(self.width() - 8, self.HEADER_H + 8, 3,
                           max(20, self.height() - self.HEADER_H - self.FOOTER_H - 16))
            thumb_h = max(20, track.height() * track.height() / max(track.height(), self.content_height))
            thumb_y = track.top() + (track.height() - thumb_h) * (self.scroll_offset / self.max_scroll)
            p.setPen(Qt.PenStyle.NoPen)
            p.setBrush(QColor(255, 255, 255, 62))
            p.drawRoundedRect(QRectF(track.left(), thumb_y, track.width(), thumb_h), 2, 2)


class OverlayManager:
    def __init__(self, app):
        self.app = app
        self.marks = {}
        self.answer_card = None
        self.motion = True
        self._annotations = ()
        self._answer_text = ""
        self._keep = False
        self._screen_refresh_pending = False
        self._watched_screens = set()
        self.timer = QTimer()
        self.timer.setSingleShot(True)
        self.timer.timeout.connect(self.clear)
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
        QTimer.singleShot(0, self._refresh_for_screen_change)

    def _refresh_for_screen_change(self):
        self._screen_refresh_pending = False
        self._watch_screens()
        if self._annotations or self._answer_text:
            self.show_guide(self._annotations, self._answer_text, keep=self._keep)

    def clear(self):
        self.timer.stop()
        for mark in self.marks.values():
            mark.anim.stop()
            mark.intro.stop()
            mark.close()
            mark.deleteLater()
        self.marks.clear()
        self._annotations = ()
        self._answer_text = ""
        self._keep = False
        if self.answer_card is not None:
            self.answer_card.close()
            self.answer_card.deleteLater()
            self.answer_card = None

    def show(self, x, y, x2, y2, label, style="box"):
        return self.show_many([(x, y, x2, y2, label, style, "accent", 1)])

    def show_guide(self, annotations, answer_text="", keep=False):
        """Show OpenSkydive-style numbered marks together with an optional AnswerCard."""
        self._annotations = tuple(tuple(item) for item in annotations)
        self._answer_text = str(answer_text or "").strip()
        self._keep = bool(keep)
        count = self.show_many(self._annotations, keep=keep)
        if self.answer_card is not None:
            self.answer_card.close()
            self.answer_card.deleteLater()
            self.answer_card = None
        # If marks were requested but no display accepted any of them, don't
        # show an orphaned explanation card that looks like a successful guide.
        if self._answer_text and (not self._annotations or count > 0):
            screen, near, avoid = self._answer_screen_and_rect(self._annotations)
            if screen is not None:
                self.answer_card = AnswerCard(screen, self._answer_text, near_rect=near, avoid_rects=avoid)
                self.answer_card.dismissed.connect(self.clear)
                self.answer_card.show()
                if not self._annotations:
                    count = max(count, 1)
        if count:
            if keep:
                self.timer.stop()
            else:
                self.timer.start(10000)
        return count

    def _answer_screen_and_rect(self, annotations):
        screen = self.app.primaryScreen()
        if not annotations:
            return screen, None, []
        x1, y1, x2, y2 = annotations[0][:4]
        cx, cy = (x1 + x2) / 2.0, (y1 + y2) / 2.0
        for candidate, physical in match_screens(self.app.screens(), monitor_rects()):
            left, top, right, bottom = physical
            if left <= cx < right and top <= cy < bottom:
                geometry = candidate.geometry()
                a, b = map_physical_points((x1, y1, x2, y2), physical, geometry)
                near = QRectF(a, b).normalized().translated(geometry.topLeft())
                if len(annotations[0]) > 5 and annotations[0][5] == "arrow":
                    tip = b + geometry.topLeft()
                    near = QRectF(tip.x() - 20, tip.y() - 20, 40, 40)
                avoid = []
                for item in annotations:
                    ax1, ay1, ax2, ay2, _label, style, *_rest = item
                    if max(ax1, ax2) < left or min(ax1, ax2) >= right or max(ay1, ay2) < top or min(ay1, ay2) >= bottom:
                        continue
                    p1, p2 = map_physical_points((ax1, ay1, ax2, ay2), physical, geometry)
                    rect = QRectF(p1, p2).normalized().translated(geometry.topLeft())
                    if style == "arrow":
                        # The arrow tail can be far away; avoid the actual tip/control instead.
                        tip = p2 + geometry.topLeft()
                        rect = QRectF(tip.x() - 20, tip.y() - 20, 40, 40)
                    avoid.append(rect)
                return candidate, near, avoid
        return screen, None, []

    def show_many(self, annotations, keep=False):
        self._annotations = tuple(tuple(item) for item in annotations)
        self._keep = bool(keep)
        pairs = match_screens(self.app.screens(), monitor_rects())
        target_rects = {}
        for screen, physical in pairs:
            targets = []
            l, t, r, b = physical
            geometry = screen.geometry()
            for index, item in enumerate(annotations):
                x, y, x2, y2, _label, style, *_rest = item
                if max(x, x2) < l or min(x, x2) > r or max(y, y2) < t or min(y, y2) > b:
                    continue
                p1, p2 = map_physical_points((x, y, x2, y2), physical, geometry)
                rect = QRectF(p1, p2).normalized()
                if style == "arrow":
                    rect = QRectF(p2.x() - 20, p2.y() - 20, 40, 40)
                targets.append((index, rect))
            target_rects[screen.name()] = targets
        placed_badges = {screen.name(): [] for screen, _physical in pairs}
        visible = set()
        for index, (x, y, x2, y2, label, style, color, number) in enumerate(annotations):
            for screen, physical in pairs:
                l, t, r, b = physical
                if max(x, x2) < l or min(x, x2) > r or max(y, y2) < t or min(y, y2) > b:
                    continue
                key = (screen.name(), index)
                visible.add(key)
                obstacles = [rect for other, rect in target_rects.get(screen.name(), ()) if other != index]
                obstacles.extend(placed_badges.get(screen.name(), ()))
                if key in self.marks:
                    self.marks[key].retarget((x, y, x2, y2), label, style, self.motion, color, number, physical)
                    self.marks[key].avoid_rects = obstacles
                    self.marks[key].show_number = len(annotations) > 1
                    self.marks[key].fit(self.marks[key].area())
                else:
                    mark = ScreenMark(screen, physical, (x, y, x2, y2), label, style,
                                      self.motion, color, number)
                    mark.avoid_rects = obstacles
                    mark.show_number = len(annotations) > 1
                    self.marks[key] = mark
                    mark.show()
                    mark.introduce()
                placed_badges.setdefault(screen.name(), []).append(self.marks[key]._badge_rect())
        for key in list(self.marks):
            if key not in visible:
                mark = self.marks.pop(key)
                mark.close()
                mark.deleteLater()
        if visible:
            if keep:
                self.timer.stop()
            else:
                self.timer.start(8000)
        return len(visible)

