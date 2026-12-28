"""Cooperative pause and cancellation shared by the worker and UI."""
import logging
import threading
import time
from collections import deque
from computer.windows import last_input, key_down

log = logging.getLogger(__name__)


class Cancelled(Exception):
    pass


class ActionInterrupted(Exception):
    pass


class ReplanRequested(Exception):
    pass


class Control:
    def __init__(self):
        self.lock = threading.RLock()
        self.cancelled = threading.Event()
        self.running = threading.Event()
        self.replanning = threading.Event()
        self.manual_tracking = False
        self.hook_error = ""
        self.fallback_takeover_enabled = True
        self.last_takeover_reason = ""
        self.last_interrupt_reason = ""
        self.expected_moves = deque(maxlen=24)
        self.running.set()
        self.awaiting = False
        self.in_action = False
        self.baseline = last_input()
        self.grace_until = time.monotonic() + 0.7
        self.escape_was_down = False
        self.last_escape = 0.0
        self.takeover_pending = False
        self.voice_hold = False
        self.can_takeover = None

    def check_active(self):
        if self.cancelled.is_set():
            raise Cancelled()
        if self.replanning.is_set():
            raise ReplanRequested()
        if not self.running.is_set():
            raise ActionInterrupted()

    def checkpoint(self):
        if self.cancelled.is_set():
            raise Cancelled()
        if self.replanning.is_set():
            raise ReplanRequested()
        if self.in_action and not self.running.is_set():
            raise ActionInterrupted()
        while not self.running.wait(0.05):
            if self.cancelled.is_set():
                raise Cancelled()
            if self.replanning.is_set():
                raise ReplanRequested()
        if self.cancelled.is_set():
            raise Cancelled()
        if self.replanning.is_set():
            raise ReplanRequested()

    def sleep(self, seconds):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self.checkpoint()
            time.sleep(min(0.04, max(0, end - time.monotonic())))

    def pause(self, reason=""):
        with self.lock:
            if reason:
                self.last_interrupt_reason = reason
            self.running.clear()

    def takeover(self, reason="physical_input"):
        with self.lock:
            self.last_interrupt_reason = reason
            self.running.clear()
            self.takeover_pending = True
        log.info("takeover_requested reason=%s", reason)

    def resume(self):
        with self.lock:
            self.reset_input()
            self.voice_hold = False
            self.last_interrupt_reason = ""
            self.running.set()

    def stop(self):
        with self.lock:
            self.last_interrupt_reason = "stop"
            self.cancelled.set()
            self.running.set()

    def manual_input(self, reason="physical_input"):
        paused = False
        with self.lock:
            # A user click during a speech pause is still a takeover.
            if ((self.running.is_set() or self.voice_hold) and not self.awaiting
                    and not self.cancelled.is_set()):
                self.voice_hold = False
                self.last_interrupt_reason = reason
                self.running.clear()
                self.takeover_pending = True
                paused = True
        if paused:
            log.info("manual_input_pause reason=%s", reason)

    def should_takeover_from_hook(self):
        if callable(self.can_takeover):
            try:
                return bool(self.can_takeover())
            except Exception:
                return True
        return True

    def expect_move(self, point):
        with self.lock:
            self.expected_moves.append((point, time.monotonic() + 0.12))

    def mouse_moved(self, point):
        with self.lock:
            now = time.monotonic()
            while self.expected_moves and self.expected_moves[0][1] < now:
                self.expected_moves.popleft()
            if any(abs(p[0] - point[0]) <= 1 and abs(p[1] - point[1]) <= 1
                   for p, _ in self.expected_moves):
                return
        self.manual_input()

    def commit_input(self, operation):
        """Serialize the final input event with stop and steering requests."""
        with self.lock:
            self.check_active()
            return operation()

    def reset_input(self):
        self.baseline = last_input()
        self.grace_until = time.monotonic() + 0.7

    def poll(self):
        now = time.monotonic()
        esc = key_down(0x1B)
        stopped = esc and not self.escape_was_down and now - self.last_escape < 1.0
        if esc and not self.escape_was_down:
            self.last_escape = now
        self.escape_was_down = esc
        if stopped or all(key_down(k) for k in (0x11, 0x12, 0x10, 0x7B)):
            self.stop()
            return "stop"
        if self.takeover_pending:
            self.takeover_pending = False
            self.last_takeover_reason = (self.last_interrupt_reason
                                         if self.last_interrupt_reason == "cursor_moved"
                                         else "physical_input")
            return "takeover"
        if (not self.manual_tracking and self.fallback_takeover_enabled
                and self.running.is_set() and not self.awaiting and not self.in_action
                and self.should_takeover_from_hook() and now > self.grace_until):
            tick = last_input()
            if tick != self.baseline:
                self.last_takeover_reason = "idle_fallback_pointer_or_input"
                self.pause("idle_fallback_pointer_or_input")
                log.info("takeover_requested reason=idle_fallback_pointer_or_input")
                return "takeover"
        return None

