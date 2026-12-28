"""OpenSkydive's native Windows input executor under AeroPilot's safety gate.

This is a narrow host adapter: OpenSkydive plans and emits OS input events;
AeroPilot still owns consent, approvals, pause/takeover, cancellation and the
fresh observation supplied to each command.
"""

from __future__ import annotations

import asyncio
import threading
import time
from dataclasses import replace

from vendor.openskydive.openskydive.act.executor import Executor
from vendor.openskydive.openskydive.clock import SessionClock
from vendor.openskydive.openskydive.safety.killswitch import KillSwitch
from vendor.openskydive.openskydive.types import DisplayGeometry, Frame as SkydiveFrame

from computer.capture import jpeg_bytes


class GuardedWindowsBackend:
    """Protect each upstream SendInput event with AeroPilot's Control lock."""

    _RELEASE_EVENTS = {"key_up", "mouse_up"}

    def __init__(self, backend, control):
        self.backend = backend
        self.control = control

    def post(self, event):
        # Release events are cleanup. They must still pass after Stop/pause so
        # a partially completed chord or drag never leaves an input held down.
        if event.kind in self._RELEASE_EVENTS:
            with self.control.lock:
                # A cleanup mouse-up must release at the cursor's current
                # location; replaying its old target could steal the pointer
                # back after the user has taken over.
                safe_release = replace(event, x=None, y=None) if event.kind == "mouse_up" else event
                self.backend.post(safe_release)
            return

        self.control.checkpoint()

        def dispatch():
            self.control.check_active()
            if event.kind in {"mouse_move", "mouse_drag", "mouse_down", "mouse_up", "scroll"}:
                if event.x is not None and event.y is not None:
                    self.control.expect_move((round(event.x), round(event.y)))
            self.backend.post(event)

        self.control.commit_input(dispatch)


def frame_from_desktop(source, clock: SessionClock) -> SkydiveFrame:
    """Adapt one current AeroPilot capture without changing its coordinates."""
    image = getattr(source, "image", None)
    bounds = getattr(source, "bounds", None)
    if image is None or bounds is None or image.width <= 0 or image.height <= 0:
        raise ValueError("The current desktop observation is not usable for execution.")
    display = DisplayGeometry(
        display_id=0,
        x=float(bounds.left),
        y=float(bounds.top),
        width_pt=float(bounds.width),
        height_pt=float(bounds.height),
        scale=1.0,
        is_main=True,
    )
    captured_at = float(getattr(source, "captured_at", 0.0) or 0.0)
    age = max(0.0, time.monotonic() - captured_at) if captured_at else 0.0
    return SkydiveFrame(
        jpeg=jpeg_bytes(image),
        width=int(image.width),
        height=int(image.height),
        t=max(0.0, clock.now() - age),
        seq=int(getattr(source, "sequence", 0)),
        display=display,
        changed=bool(getattr(source, "changed", True)),
    )


class OpenSkydiveWindowsExecutor:
    """Synchronous Windows port for OpenSkydive's asynchronous Executor."""

    def __init__(self, control, backend=None, clock=None):
        if backend is None:
            from vendor.openskydive.openskydive.act.windows import WindowsBackend

            backend = WindowsBackend()
        self.control = control
        self.clock = clock or SessionClock()
        self.backend = GuardedWindowsBackend(backend, control)
        self.killswitch = KillSwitch()
        self.executor = Executor(self.backend, self.clock, self.killswitch, live=True)
        self._lock = threading.RLock()

    def execute(self, command, source_frame):
        """Run one upstream command; caller owns preflight and post-checks."""
        with self._lock:
            self.control.checkpoint()
            if self.control.cancelled.is_set() or self.control.replanning.is_set():
                self.killswitch.trigger("AeroPilot control requested cancellation")
            upstream_frame = frame_from_desktop(source_frame, self.clock)
            return asyncio.run(self.executor.execute(command, upstream_frame, wait_for_app=False))

    def release_all(self):
        with self._lock:
            return self.executor.release_all()

