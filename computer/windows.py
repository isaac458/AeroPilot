"""Windows window information and lightweight input status."""
import ctypes
from ctypes import wintypes as w
from dataclasses import dataclass
import os
import time
from agent.contracts import Bounds

user = ctypes.WinDLL("user32", use_last_error=True)
user.GetForegroundWindow.restype = w.HWND
user.GetWindowRect.argtypes = [w.HWND, ctypes.POINTER(w.RECT)]
user.IsWindow.argtypes = [w.HWND]
user.IsWindowVisible.argtypes = [w.HWND]
user.IsIconic.argtypes = [w.HWND]
user.IsZoomed.argtypes = [w.HWND]
user.ShowWindow.argtypes = [w.HWND, ctypes.c_int]
user.SetForegroundWindow.argtypes = [w.HWND]
user.BringWindowToTop.argtypes = [w.HWND]
user.GetAncestor.argtypes = [w.HWND, w.UINT]
user.GetAncestor.restype = w.HWND
user.PostMessageW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM]
user.PostMessageW.restype = w.BOOL
user.GetWindowTextLengthW.argtypes = [w.HWND]
user.GetWindowTextW.argtypes = [w.HWND, w.LPWSTR, ctypes.c_int]
user.GetWindowThreadProcessId.argtypes = [w.HWND, ctypes.POINTER(w.DWORD)]
user.GetCursorPos.argtypes = [ctypes.POINTER(w.POINT)]
user.GetClientRect.argtypes = [w.HWND, ctypes.POINTER(w.RECT)]
user.ClientToScreen.argtypes = [w.HWND, ctypes.POINTER(w.POINT)]
kernel = ctypes.WinDLL("kernel32", use_last_error=True)
kernel.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
kernel.OpenProcess.restype = w.HANDLE
kernel.QueryFullProcessImageNameW.argtypes = [w.HANDLE, w.DWORD, w.LPWSTR, ctypes.POINTER(w.DWORD)]
kernel.CloseHandle.argtypes = [w.HANDLE]
kernel.GetCurrentThreadId.restype = w.DWORD
user.AttachThreadInput.argtypes = [w.DWORD, w.DWORD, w.BOOL]
user.AttachThreadInput.restype = w.BOOL


@dataclass(frozen=True)
class Window:
    hwnd: int
    title: str


class WindowUnavailable(RuntimeError):
    """The selected window can no longer be observed."""


class WindowFocusUnavailable(RuntimeError):
    """Windows declined to make the selected window active."""


def window_available(hwnd):
    return bool(hwnd and user.IsWindow(hwnd) and not user.IsIconic(hwnd))


def title_of(hwnd):
    length = user.GetWindowTextLengthW(hwnd)
    buffer = ctypes.create_unicode_buffer(length + 1)
    user.GetWindowTextW(hwnd, buffer, len(buffer))
    return buffer.value


def process_id(hwnd):
    pid = w.DWORD()
    user.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def process_name(hwnd):
    handle = kernel.OpenProcess(0x1000, False, process_id(hwnd))
    if not handle:
        return ""
    try:
        size = w.DWORD(32768)
        buffer = ctypes.create_unicode_buffer(size.value)
        if kernel.QueryFullProcessImageNameW(handle, 0, buffer, ctypes.byref(size)):
            return os.path.basename(buffer.value).lower()
        return ""
    finally:
        kernel.CloseHandle(handle)


def windows(include_minimized=False):
    result = []
    callback_type = ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)

    @callback_type
    def collect(hwnd, _):
        if user.IsWindowVisible(hwnd) and (include_minimized or not user.IsIconic(hwnd)):
            title = title_of(hwnd).strip()
            if title and process_id(hwnd) != os.getpid():
                result.append(Window(int(hwnd), title))
        return True

    user.EnumWindows(collect, 0)
    return result


def bounds_of(hwnd):
    rect = w.RECT()
    if not user.IsWindow(hwnd):
        raise WindowUnavailable("The selected window was closed.")
    if user.IsIconic(hwnd):
        raise WindowUnavailable("The selected window was minimized.")
    if not user.GetWindowRect(hwnd, ctypes.byref(rect)):
        raise RuntimeError("Cannot read window bounds.")
    width, height = rect.right - rect.left, rect.bottom - rect.top
    if width < 8 or height < 8:
        raise RuntimeError("The selected window has no visible area.")
    return Bounds(rect.left, rect.top, width, height)


def client_bounds(hwnd):
    rect, point = w.RECT(), w.POINT(0, 0)
    if not user.GetClientRect(hwnd, ctypes.byref(rect)) or not user.ClientToScreen(hwnd, ctypes.byref(point)):
        raise RuntimeError("Cannot locate the window client area.")
    return Bounds(point.x, point.y, rect.right, rect.bottom)


def _attached_focus(hwnd):
    """Try activation with temporarily joined input queues."""
    current = kernel.GetCurrentThreadId()
    foreground = int(user.GetForegroundWindow() or 0)
    threads = []
    for window in (foreground, hwnd):
        thread = user.GetWindowThreadProcessId(window, None) if window else 0
        if thread and thread != current and thread not in threads:
            threads.append(thread)
    attached = []
    try:
        for thread in threads:
            if user.AttachThreadInput(current, thread, True):
                attached.append(thread)
        if attached:
            user.BringWindowToTop(hwnd)
            user.SetForegroundWindow(hwnd)
    finally:
        for thread in reversed(attached):
            user.AttachThreadInput(current, thread, False)


def _is_effectively_foreground(hwnd):
    fg = int(user.GetForegroundWindow() or 0)
    if fg == hwnd:
        return True
    if not fg:
        return False
    try:
        return int(user.GetAncestor(fg, 3) or 0) == hwnd  # GA_ROOTOWNER
    except Exception:
        return False


def focus(hwnd):
    if not user.IsWindow(hwnd):
        raise WindowUnavailable("The selected window was closed.")
    if user.IsIconic(hwnd):
        user.ShowWindow(hwnd, 9)
    if not _is_effectively_foreground(hwnd):
        user.BringWindowToTop(hwnd)
        user.SetForegroundWindow(hwnd)
    if not _is_effectively_foreground(hwnd):
        _attached_focus(hwnd)
        for _ in range(3):
            if _is_effectively_foreground(hwnd):
                return
            time.sleep(0.04)
    if not _is_effectively_foreground(hwnd):
        if not user.IsWindow(hwnd):
            raise WindowUnavailable("The selected window was closed.")
        raise WindowFocusUnavailable("Windows could not activate the selected window. "
                                     "Activate it manually, then send the task again.")


def request_close(hwnd):
    """Ask a window to close through WM_CLOSE; application save prompts remain intact."""
    if not hwnd or not user.IsWindow(hwnd):
        raise WindowUnavailable("The selected window was already closed.")
    if not user.PostMessageW(hwnd, 0x0010, 0, 0):  # WM_CLOSE
        error = ctypes.get_last_error()
        raise RuntimeError(f"Windows could not request that window to close (error {error}).")


class LastInput(ctypes.Structure):
    _fields_ = [("cbSize", w.UINT), ("dwTime", w.DWORD)]


def last_input():
    info = LastInput()
    info.cbSize = ctypes.sizeof(info)
    if user.GetLastInputInfo(ctypes.byref(info)):
        return info.dwTime
    return 0


def cursor():
    point = w.POINT()
    user.GetCursorPos(ctypes.byref(point))
    return point.x, point.y


def key_down(code):
    return bool(user.GetAsyncKeyState(code) & 0x8000)

