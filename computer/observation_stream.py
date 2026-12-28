"""Bounded, adaptive local desktop observation. Frames stay in memory."""
from dataclasses import dataclass
import threading
import time
import mss
from computer.capture import grab_image, fingerprint, scene_changed, observe_image
from computer.windows import WindowUnavailable
from computer.observation_metrics import ObservationMetrics


@dataclass(frozen=True)
class Frame:
    hwnd: int
    bounds: object
    image: object
    fingerprint: bytes
    captured_at: float
    sequence: int
    generation: int
    changed: bool

    def observation(self, with_elements=True):
        result = observe_image(self.hwnd, self.bounds, self.image, with_elements)
        result.captured_at = self.captured_at
        result.snapshot_id = self.sequence
        return result


class DesktopStream:
    """Keep only the latest frame. The callback must never block the capture thread."""
    def __init__(self, width, on_change=None, grabber_factory=mss.mss, interval_ms=250):
        self.width = width
        self.interval = max(0.125, min(2.0, interval_ms / 1000))
        self.on_change = on_change
        self.grabber_factory = grabber_factory
        self.condition = threading.Condition()
        self.stopped = threading.Event()
        self.hwnd = 0
        self.generation = 0
        self.sequence = 0
        self.latest = None
        self.error = None
        self.busy = False
        self.thread = None
        self.capture_seconds = 0.0
        self.metrics = ObservationMetrics()
        self.capture_requested = False
        self.active = lambda: True

    def start(self, hwnd):
        with self.condition:
            if self.thread and self.thread.is_alive():
                raise RuntimeError("Observation is already running.")
            self.hwnd = hwnd
            self.stopped.clear()
            self.thread = threading.Thread(target=self._run, daemon=True)
            self.thread.start()

    def set_target(self, hwnd):
        with self.condition:
            if self.hwnd != hwnd:
                self.hwnd = hwnd
                self.generation += 1
                self.latest = None
                self.error = None
                self.condition.notify_all()

    def set_busy(self, busy):
        with self.condition:
            self.busy = busy
            self.condition.notify_all()

    def stop(self):
        self.stopped.set()
        with self.condition:
            self.condition.notify_all()
        if self.thread and self.thread is not threading.current_thread():
            self.thread.join(timeout=1)

    def delivered(self, frame):
        with self.condition:
            self.metrics.deliver(frame)

    def measurements(self):
        with self.condition:
            return self.metrics.snapshot()

    def _run(self):
        previous = None
        quiet = 0
        try:
            with self.grabber_factory() as grabber:
                while not self.stopped.is_set():
                    with self.condition:
                        if not self.active():
                            self.latest = None
                            self.condition.wait(0.05)
                            continue
                        self.capture_requested = False
                        hwnd, generation, busy = self.hwnd, self.generation, self.busy
                    try:
                        started = time.perf_counter()
                        bounds, image = grab_image(grabber, hwnd, self.width, fast=True)
                        digest = fingerprint(image)
                        changed = (previous is None or previous.generation != generation or
                                   previous.bounds != bounds or
                                   scene_changed(previous.fingerprint, digest))
                        quiet = 0 if changed else quiet + 1
                        with self.condition:
                            if generation != self.generation:
                                continue
                            self.sequence += 1
                            self.metrics.capture()
                            self.capture_seconds += time.perf_counter() - started
                            frame = Frame(hwnd, bounds, image, digest, time.monotonic(),
                                          self.sequence, generation, changed)
                            self.latest, self.error = frame, None
                            self.condition.notify_all()
                        if changed:
                            previous = frame
                            if self.on_change:
                                self.on_change(frame)
                        interval = (max(0.125, self.interval / 2) if busy else
                                    self.interval if quiet < 8 else min(3.0, self.interval * 3.2))
                        delay = max(0.025, interval - (time.perf_counter() - started))
                    except Exception as exc:
                        with self.condition:
                            if generation == self.generation:
                                self.error = exc
                                self.condition.notify_all()
                        delay = 0.5
                    with self.condition:
                        if not self.stopped.is_set() and not self.capture_requested:
                            self.condition.wait(delay)
        except Exception as exc:
            with self.condition:
                self.error = exc
                self.condition.notify_all()

    def snapshot(self, *, after=0.0, control=None, timeout=3.0):
        deadline = time.monotonic() + timeout
        while True:
            if control:
                control.checkpoint()
            with self.condition:
                if self.stopped.is_set():
                    raise RuntimeError("Desktop observation stopped.")
                if self.error:
                    if isinstance(self.error, WindowUnavailable):
                        raise self.error
                    raise RuntimeError("Desktop observation failed: " + str(self.error))
                if self.latest and self.latest.captured_at >= after:
                    return self.latest
                if not self.capture_requested:
                    self.capture_requested = True
                    self.condition.notify_all()
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError("No recent desktop frame is available.")
                self.condition.wait(min(0.05, remaining))
