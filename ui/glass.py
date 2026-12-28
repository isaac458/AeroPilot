"""Optional Windows composition and a resizable, frameless shell."""
import ctypes
from ctypes import wintypes as w
from PySide6.QtCore import Qt, QRectF
from PySide6.QtGui import QColor, QPainter, QPen, QLinearGradient
from PySide6.QtWidgets import QMainWindow
from ui.design import D


class AccentPolicy(ctypes.Structure):
    _fields_ = [("state", ctypes.c_int), ("flags", ctypes.c_int),
                ("color", ctypes.c_uint), ("animation", ctypes.c_int)]


class CompositionData(ctypes.Structure):
    _fields_ = [("attribute", ctypes.c_int), ("data", ctypes.c_void_p), ("size", ctypes.c_size_t)]


def set_blur(hwnd, enabled):
    """Use the optional Windows composition effect when available."""
    try:
        fn = ctypes.windll.user32.SetWindowCompositionAttribute
        policy = AccentPolicy(3 if enabled else 0, 2, 0, 0)
        data = CompositionData(19, ctypes.cast(ctypes.pointer(policy), ctypes.c_void_p), ctypes.sizeof(policy))
        return bool(fn(w.HWND(hwnd), ctypes.byref(data)))
    except (AttributeError, OSError, ValueError):
        return False


class GlassWindow(QMainWindow):
    def __init__(self):
        super().__init__()
        self.setWindowFlags(Qt.WindowType.Window | Qt.WindowType.FramelessWindowHint)
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground)
        self.glass_level = 70
        self.blur_available = False
        self._composition_ready = False

    def apply_glass(self, level):
        self.glass_level = max(0, min(100, level))
        if self._composition_ready:
            self.blur_available = set_blur(int(self.winId()), self.wants_blur())
        self.update()

    def wants_blur(self):
        # Compact mode draws an opaque bar and should not blur the desktop behind it.
        return self.glass_level > 0 and not getattr(self, "compact", False)

    def showEvent(self, event):
        super().showEvent(event)
        if not self._composition_ready:
            self._composition_ready = True
            self.blur_available = set_blur(int(self.winId()), self.wants_blur())
            self.update()

    def paintEvent(self, event):
        p = QPainter(self)
        p.setRenderHint(QPainter.RenderHint.Antialiasing)
        if getattr(self, "compact", False):
            return
        alpha = max(205, 252 - round(self.glass_level * .42)) if self.blur_available and self.glass_level else 255
        rect = QRectF(self.rect()).adjusted(.5, .5, -.5, -.5)
        grad = QLinearGradient(0, 0, self.width(), self.height())
        grad.setColorAt(0, QColor(0, 0, 0, alpha))
        grad.setColorAt(1, QColor(0, 0, 0, alpha))
        p.setBrush(grad)
        p.setPen(QPen(QColor(D.border), 1))
        radius = 0 if self.isMaximized() else D.radius
        p.drawRoundedRect(rect, radius, radius)

    def nativeEvent(self, event_type, message):
        try:
            msg = w.MSG.from_address(int(message))
            if msg.message == 0x0084 and not self.isMaximized():
                rect = w.RECT()
                ctypes.windll.user32.GetWindowRect(msg.hWnd, ctypes.byref(rect))
                x = ctypes.c_short(msg.lParam & 0xffff).value
                y = ctypes.c_short((msg.lParam >> 16) & 0xffff).value
                edge = max(5, round(6 * self.devicePixelRatioF()))
                left, right = x < rect.left + edge, x >= rect.right - edge
                top, bottom = y < rect.top + edge, y >= rect.bottom - edge
                hit = (13 if left and top else 14 if right and top else
                       16 if left and bottom else 17 if right and bottom else
                       10 if left else 11 if right else 12 if top else 15 if bottom else 0)
                if hit:
                    return True, hit
        except (ValueError, TypeError, OSError):
            pass
        return super().nativeEvent(event_type, message)

