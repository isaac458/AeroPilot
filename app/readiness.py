"""Local setup information for the first-run wizard."""
import ctypes
import shutil
from pathlib import Path
from audio.devices import input_devices


def available_memory():
    class MemoryStatus(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong),
                    ("total", ctypes.c_ulonglong), ("available", ctypes.c_ulonglong),
                    ("page_total", ctypes.c_ulonglong), ("page_available", ctypes.c_ulonglong),
                    ("virtual_total", ctypes.c_ulonglong), ("virtual_available", ctypes.c_ulonglong),
                    ("extended", ctypes.c_ulonglong)]
    status = MemoryStatus()
    status.length = ctypes.sizeof(status)
    try:
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            return status.available
    except (AttributeError, OSError):
        pass
    return None


def readiness_lines(settings):
    try:
        disk = f"{shutil.disk_usage(Path.home()).free / 2**30:.1f} GB free"
    except OSError:
        disk = "Unavailable"
    memory = available_memory()
    return [
        "Application UI and runtime: loaded",
        "Home drive: " + disk,
        "Available RAM: " + (f"{memory / 2**30:.1f} GB" if memory is not None else "Unavailable"),
        f"Microphone inputs: {len(input_devices())}",
        f"Current provider: {settings.provider}",
        "Current model: " + (settings.model or "Not selected"),
        "Local inference service: optional, configured through a provider profile",
    ]
