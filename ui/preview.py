"""Adaptive, in-memory preview sampling."""
import threading
from PySide6.QtCore import QObject, Signal
from computer.capture import capture_image, fingerprint, difference, jpeg_bytes


class PreviewEvents(QObject):
    frame = Signal(object, bytes)
    error = Signal(str)


class Preview:
    def __init__(self, events):
        self.events = events
        self.stop_event = threading.Event()
        self.hwnd = 0
        self.thread = None

    def start(self, hwnd):
        self.hwnd = hwnd
        if self.thread and self.thread.is_alive() and not self.stop_event.is_set():
            return
        self.stop_event = threading.Event()
        self.thread = threading.Thread(target=self.run, args=(self.stop_event,), daemon=True)
        self.thread.start()

    def stop(self):
        self.stop_event.set()

    def run(self, stop_event):
        previous = b""
        previous_hwnd = None
        while not stop_event.is_set():
            hwnd = self.hwnd
            try:
                _, image = capture_image(hwnd, 480)
                current = fingerprint(image)
                changed = hwnd != previous_hwnd or difference(previous, current) > 0.002
                if changed:
                    self.events.frame.emit(hwnd, jpeg_bytes(image))
                previous = current
                previous_hwnd = hwnd
                delay = 0.8 if changed else 2.5
            except Exception as exc:
                self.events.error.emit("Preview unavailable · " + str(exc)[:120])
                delay = 4
            stop_event.wait(delay)

