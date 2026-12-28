import threading
import time
import unittest
from types import SimpleNamespace

from PIL import Image

from agent.control import ActionInterrupted, Cancelled, ReplanRequested
from agent.openskydive_execution import OpenSkydiveWindowsExecutor, frame_from_desktop
from agent.openskydive_bridge import parse_command
from agent.contracts import Bounds


class _Control:
    def __init__(self):
        self.lock = threading.RLock()
        self.running = threading.Event()
        self.running.set()
        self.cancelled = threading.Event()
        self.replanning = threading.Event()
        self.in_action = True
        self.expected = []

    def checkpoint(self):
        if self.cancelled.is_set():
            raise Cancelled()
        if self.replanning.is_set():
            raise ReplanRequested()
        if self.in_action and not self.running.is_set():
            raise ActionInterrupted()

    def check_active(self):
        self.checkpoint()

    def commit_input(self, operation):
        with self.lock:
            self.check_active()
            return operation()

    def expect_move(self, point):
        self.expected.append(point)


class _Backend:
    def __init__(self, control=None, cancel_after=None):
        self.events = []
        self.control = control
        self.cancel_after = cancel_after

    def post(self, event):
        self.events.append(event)
        if self.cancel_after and len(self.events) == self.cancel_after:
            self.control.cancelled.set()


def _source_frame(left=-1920, top=0, width=1920, height=1080, shot_width=960, shot_height=540):
    return SimpleNamespace(
        image=Image.new("RGB", (shot_width, shot_height), "white"),
        bounds=Bounds(left, top, width, height),
        fingerprint=b"test-frame",
        sequence=7,
        captured_at=time.monotonic(),
        changed=True,
    )


class OpenSkydiveExecutionTests(unittest.TestCase):
    def test_frame_adapter_preserves_negative_monitor_origin_and_physical_scale(self):
        frame = frame_from_desktop(_source_frame(), SimpleNamespace(now=lambda: 1.0))
        self.assertEqual((frame.width, frame.height), (960, 540))
        self.assertEqual((frame.display.x, frame.display.y), (-1920.0, 0.0))
        self.assertEqual((frame.display.width_pt, frame.display.height_pt), (1920.0, 1080.0))
        self.assertEqual(frame.display.scale, 1.0)
        self.assertTrue(frame.jpeg.startswith(b"\xff\xd8"))

    def test_native_executor_posts_mouse_events_in_global_display_coordinates(self):
        control, backend = _Control(), _Backend()
        executor = OpenSkydiveWindowsExecutor(control, backend=backend)
        result = executor.execute(parse_command("click 50 25", 960, 540), _source_frame())
        self.assertTrue(result.injected)
        self.assertTrue(any(event.kind == "mouse_down" for event in backend.events))
        move = backend.events[0]
        self.assertEqual(move.kind, "mouse_move")
        self.assertEqual((move.x, move.y), (-1819.0, 51.0))
        self.assertEqual(control.expected, [(-1819, 51), (-1819, 51)])

    def test_native_executor_inserts_arabic_unicode_and_uses_upstream_key_mapping(self):
        control, backend = _Control(), _Backend()
        executor = OpenSkydiveWindowsExecutor(control, backend=backend)
        text = "مرحبا، AeroPilot 2026"
        typed = executor.execute(parse_command(f'type "{text}"', 960, 540), _source_frame())
        self.assertTrue(typed.injected)
        self.assertEqual("".join(event.text or "" for event in backend.events if event.kind == "unicode"), text)

        backend.events.clear()
        pressed = executor.execute(parse_command("press ctrl+a", 960, 540), _source_frame())
        self.assertTrue(pressed.injected)
        self.assertEqual([event.kind for event in backend.events],
                         ["key_down", "key_down", "key_up", "key_up"])
        self.assertEqual([event.key for event in backend.events], ["control", "a", "a", "control"])

    def test_pause_blocks_next_event_and_stop_cleanup_releases_held_keys(self):
        control, backend = _Control(), _Backend()
        executor = OpenSkydiveWindowsExecutor(control, backend=backend)
        result = executor.execute(parse_command("hold ctrl", 960, 540), _source_frame())
        self.assertTrue(result.injected)
        self.assertEqual([event.kind for event in backend.events], ["key_down"])
        executor.release_all()
        self.assertEqual([event.kind for event in backend.events], ["key_down", "key_up"])

        backend.events.clear()
        executor = OpenSkydiveWindowsExecutor(control, backend=backend)
        backend.control = control
        backend.cancel_after = 1
        with self.assertRaises(Cancelled):
            executor.execute(parse_command("press ctrl+a", 960, 540), _source_frame())
        self.assertEqual([event.kind for event in backend.events], ["key_down", "key_up"])
        self.assertEqual([event.key for event in backend.events], ["control", "control"])

    def test_executor_rejects_input_after_manual_pause(self):
        control, backend = _Control(), _Backend()
        control.running.clear()
        executor = OpenSkydiveWindowsExecutor(control, backend=backend)
        with self.assertRaises(ActionInterrupted):
            executor.execute(parse_command('type "hello"', 960, 540), _source_frame())
        self.assertEqual(backend.events, [])


if __name__ == "__main__":
    unittest.main()
