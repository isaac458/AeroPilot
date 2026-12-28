"""Windows Unicode text insertion primitives used by the desktop driver."""
import ctypes
from ctypes import wintypes
import os


def text_input_events(text):
    """Yield bounded text chunks and explicit Enter events for line breaks."""
    normalized = text.replace("\r\n", "\n").replace("\r", "\n")
    chunk = []
    for character in normalized:
        if character == "\n":
            if chunk:
                yield "text", "".join(chunk)
                chunk.clear()
            yield "key", "ENTER"
        else:
            chunk.append(character)
            if len(chunk) >= 256:
                yield "text", "".join(chunk)
                chunk.clear()
    if chunk:
        yield "text", "".join(chunk)


if os.name == "nt":
    class _MouseInput(ctypes.Structure):
        _fields_ = [
            ("dx", wintypes.LONG),
            ("dy", wintypes.LONG),
            ("mouseData", wintypes.DWORD),
            ("dwFlags", wintypes.DWORD),
            ("time", wintypes.DWORD),
            ("dwExtraInfo", ctypes.c_size_t),
        ]

    class _KeybdInput(ctypes.Structure):
        _fields_ = [
            ("wVk", wintypes.WORD),
            ("wScan", wintypes.WORD),
            ("dwFlags", wintypes.DWORD),
            ("time", wintypes.DWORD),
            ("dwExtraInfo", ctypes.c_size_t),
        ]

    class _HardwareInput(ctypes.Structure):
        _fields_ = [
            ("uMsg", wintypes.DWORD),
            ("wParamL", wintypes.WORD),
            ("wParamH", wintypes.WORD),
        ]

    class _InputUnion(ctypes.Union):
        # INPUT is sized to its largest union member (MOUSEINPUT), even when
        # every event we send is keyboard input. An undersized union makes
        # SendInput reject cbSize with ERROR_INVALID_PARAMETER (87).
        _fields_ = [("mi", _MouseInput), ("ki", _KeybdInput), ("hi", _HardwareInput)]

    class _Input(ctypes.Structure):
        _fields_ = [("type", wintypes.DWORD), ("value", _InputUnion)]

    _KEYEVENTF_KEYUP = 0x0002
    _KEYEVENTF_UNICODE = 0x0004
    _INPUT_KEYBOARD = 1
    _user32 = ctypes.WinDLL("user32", use_last_error=True)
    _send_input = _user32.SendInput
    _send_input.argtypes = (wintypes.UINT, ctypes.POINTER(_Input), ctypes.c_int)
    _send_input.restype = wintypes.UINT
else:  # pragma: no cover - AeroPilot's desktop driver is Windows-only
    _Input = None
    _send_input = None


def send_unicode_text(text):
    """Insert a bounded string in one SendInput call, preserving UTF-16 scalars."""
    if not text:
        return
    if _send_input is None:
        raise RuntimeError("Unicode desktop input is only available on Windows.")
    events = []
    for character in text:
        encoded = character.encode("utf-16-le", errors="strict")
        for i in range(0, len(encoded), 2):
            unit = encoded[i] | (encoded[i + 1] << 8)
            events.append(_Input(
                _INPUT_KEYBOARD,
                _InputUnion(ki=_KeybdInput(0, unit, _KEYEVENTF_UNICODE, 0, 0)),
            ))
            events.append(_Input(
                _INPUT_KEYBOARD,
                _InputUnion(ki=_KeybdInput(0, unit, _KEYEVENTF_UNICODE | _KEYEVENTF_KEYUP, 0, 0)),
            ))
    buffer = (_Input * len(events))(*events)
    sent = _send_input(len(events), buffer, ctypes.sizeof(_Input))
    if sent != len(events):
        error = ctypes.get_last_error()
        raise OSError(error, "Windows did not accept the complete Unicode input event.")


def send_unicode(character):
    """Backwards-compatible single-scalar helper."""
    if len(character) != 1:
        raise ValueError("Unicode insertion requires exactly one character.")
    send_unicode_text(character)
