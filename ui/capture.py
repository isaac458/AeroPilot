"""Keep AeroPilot overlays out of screenshots where Windows supports it."""
import ctypes
import sys
from ctypes import wintypes
from PySide6.QtCore import Qt

WDA_EXCLUDEFROMCAPTURE = 0x11


def prepare_translucent_window(widget, *, exclude=True):
    """Enable per-pixel transparency before Qt creates the native HWND.

    Calling ``winId`` first can leave a Qt top-level window with an opaque
    native surface even after WA_TranslucentBackground is set.  That is
    especially visible for full-screen edge overlays, which then cover the
    desktop with black outside their painted glow.
    """
    widget.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
    widget.winId()
    return exclude_from_capture(widget) if exclude else True


def exclude_from_capture(widget):
    if sys.platform == "win32":
        try:
            user32 = ctypes.WinDLL("user32", use_last_error=True)
            hwnd_type = wintypes.HWND
            dword_type = wintypes.DWORD
            get_affinity = user32.GetWindowDisplayAffinity
            get_affinity.argtypes = (hwnd_type, ctypes.POINTER(dword_type))
            get_affinity.restype = wintypes.BOOL
            set_affinity = user32.SetWindowDisplayAffinity
            set_affinity.argtypes = (hwnd_type, dword_type)
            set_affinity.restype = wintypes.BOOL

            hwnd = hwnd_type(int(widget.winId()))
            current = dword_type(0)
            if get_affinity(hwnd, ctypes.byref(current)) and current.value == WDA_EXCLUDEFROMCAPTURE:
                return True
            return bool(set_affinity(hwnd, dword_type(WDA_EXCLUDEFROMCAPTURE)))
        except (AttributeError, OSError, ValueError):
            return False
    return False
