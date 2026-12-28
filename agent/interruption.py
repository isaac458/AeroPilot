"""Detect physical input without recording keys or suppressing input."""
import logging
import threading
from pynput import keyboard, mouse

log = logging.getLogger(__name__)


class InputMonitor:
    def __init__(self, control, on_error=None):
        self.control = control
        self.on_error = on_error
        self.listeners = []
        self.stopped = threading.Event()
        self.hook_error = ""

    def _report_failure(self, message):
        self.hook_error = message
        self.control.manual_tracking = False
        self.control.hook_error = message
        log.warning("input_hooks_unavailable: %s", message)
        if callable(self.on_error):
            try:
                self.on_error(message)
            except Exception:
                pass

    def start(self):
        self.hook_error = ""
        self.control.hook_error = ""

        def keyboard_filter(message, data):
            if (message in (0x0100, 0x0104) and not (data.flags & 0x10)
                    and self.control.should_takeover_from_hook()):
                self.control.manual_input()
            return False

        def mouse_filter(message, data):
            # Moving the pointer alone is not a takeover. Pause when the user
            # actually presses a mouse button or uses the wheel.
            if (not (data.flags & 0x01) and message in (
                    0x0201, 0x0204, 0x0207, 0x020A, 0x020B, 0x020E)
                    and self.control.should_takeover_from_hook()):
                self.control.manual_input()
            return False

        try:
            self.listeners = [
                keyboard.Listener(win32_event_filter=keyboard_filter),
                mouse.Listener(win32_event_filter=mouse_filter),
            ]
            for listener in self.listeners:
                listener.start()
            self.control.manual_tracking = True

            def watch():
                while not self.stopped.wait(0.5):
                    if any(not listener.is_alive() for listener in self.listeners):
                        self._report_failure(
                            "Input hooks stopped unexpectedly; falling back to coarse idle detection "
                            "(pointer movement may pause the agent)."
                        )
                        return

            threading.Thread(target=watch, daemon=True).start()
        except Exception as exc:
            self.stop()
            detail = f"{type(exc).__name__}: {exc}".strip()[:160]
            self._report_failure(
                f"Input hooks unavailable ({detail}); falling back to coarse idle detection "
                "(pointer movement may pause the agent)."
            )

    def stop(self):
        self.stopped.set()
        for listener in self.listeners:
            try:
                listener.stop()
            except Exception:
                pass
        self.listeners = []
        self.control.manual_tracking = False
