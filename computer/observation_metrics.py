"""Lightweight process and observation measurements."""
import os
import time


def working_set_bytes():
    if os.name != "nt":
        return None
    import ctypes
    from ctypes import wintypes

    class MemoryCounters(ctypes.Structure):
        _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD)] + [
            (name, ctypes.c_size_t) for name in (
                "PeakWorkingSetSize", "WorkingSetSize", "QuotaPeakPagedPoolUsage",
                "QuotaPagedPoolUsage", "QuotaPeakNonPagedPoolUsage", "QuotaNonPagedPoolUsage",
                "PagefileUsage", "PeakPagefileUsage")]

    counters = MemoryCounters()
    counters.cb = ctypes.sizeof(counters)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    kernel.GetCurrentProcess.restype = wintypes.HANDLE
    psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD]
    if psapi.GetProcessMemoryInfo(kernel.GetCurrentProcess(), ctypes.byref(counters), counters.cb):
        return counters.WorkingSetSize
    return None


class ObservationMetrics:
    def __init__(self):
        self.started = time.monotonic()
        self.cpu_started = time.process_time()
        self.captured = 0
        self.delivered = 0
        self.dropped = 0
        self.last_sequence = 0
        self.last_age = 0.0

    def capture(self):
        self.captured += 1

    def deliver(self, frame):
        if frame.sequence <= self.last_sequence:
            return
        self.dropped += max(0, frame.sequence - self.last_sequence - 1)
        self.last_sequence = frame.sequence
        self.delivered += 1
        self.last_age = max(0, time.monotonic() - frame.captured_at)

    def snapshot(self):
        elapsed = max(0.001, time.monotonic() - self.started)
        return {"captured": self.captured, "delivered": self.delivered,
                "capture_fps": self.captured / elapsed, "delivery_fps": self.delivered / elapsed,
                "dropped": self.dropped, "frame_age_ms": self.last_age * 1000,
                "process_cpu_percent": 100 * (time.process_time() - self.cpu_started) / elapsed,
                "process_working_set_bytes": working_set_bytes()}
