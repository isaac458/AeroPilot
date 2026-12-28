"""A single mailbox for corrections and target changes."""
from dataclasses import dataclass


@dataclass(frozen=True)
class Update:
    text: str = ""
    hwnd: int | None = None


class Steering:
    def __init__(self, control):
        self.control = control
        self.pending = []
        self.revision = 0

    def request(self, text="", hwnd=None):
        text = text.strip()
        if not text and hwnd is None:
            return False
        with self.control.lock:
            if self.control.cancelled.is_set():
                return False
            self.pending.append(Update(text, hwnd))
            self.revision += 1
            self.control.replanning.set()
            # Sending a correction explicitly authorizes replanning.
            self.control.running.set()
        return True

    def drain(self):
        with self.control.lock:
            updates, self.pending = self.pending, []
            self.control.replanning.clear()
            return updates
