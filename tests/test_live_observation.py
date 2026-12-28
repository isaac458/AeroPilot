import threading
import time
import unittest
from contextlib import nullcontext
from concurrent.futures import Future
from types import SimpleNamespace
from unittest.mock import Mock, patch

from PIL import Image
from agent.orchestrator import Agent
from computer.capture import fingerprint, scene_changed
from computer.observation_metrics import ObservationMetrics
from computer.observation_stream import DesktopStream


class LiveObservationTests(unittest.TestCase):
    def test_latest_frame_and_measurements(self):
        images = [Image.new("RGB", (80, 60), color) for color in ("white", "black")]
        count = 0
        def grab(*args, **kwargs):
            nonlocal count
            count += 1
            return (0, 0, 80, 60), images[min(count - 1, 1)]
        with patch("computer.observation_stream.grab_image", side_effect=grab):
            stream = DesktopStream(80, grabber_factory=lambda: nullcontext(object()), interval_ms=125)
            stream.start(0)
            try:
                first = stream.snapshot()
                latest = stream.snapshot(after=first.captured_at + 0.01)
                self.assertGreater(latest.sequence, first.sequence)
                stream.delivered(latest)
                metrics = stream.measurements()
                self.assertGreaterEqual(metrics["dropped"], 1)
                self.assertGreater(metrics["capture_fps"], 0)
                self.assertTrue(scene_changed(first.fingerprint, latest.fingerprint))
            finally:
                stream.stop()
            self.assertFalse(stream.thread.is_alive())

    def test_pause_and_resume_capture(self):
        active = threading.Event()
        active.set()
        image = Image.new("RGB", (80, 60), "white")
        with patch("computer.observation_stream.grab_image", return_value=((0, 0, 80, 60), image)):
            stream = DesktopStream(80, grabber_factory=lambda: nullcontext(object()), interval_ms=125)
            stream.active = active.is_set
            stream.start(0)
            try:
                stream.snapshot()
                active.clear()
                time.sleep(0.3)
                sequence = stream.sequence
                time.sleep(0.2)
                self.assertEqual(stream.sequence, sequence)
                active.set()
                self.assertGreater(stream.snapshot(after=time.monotonic()).sequence, sequence)
            finally:
                stream.stop()

    def test_no_publish_without_consent_or_while_paused(self):
        agent = Agent.__new__(Agent)
        agent.settings = SimpleNamespace(capture_enabled=True, send_screen=False)
        agent.control = SimpleNamespace(running=threading.Event(), cancelled=threading.Event())
        agent.control.running.set()
        agent.last_frame_notice = time.monotonic()
        provider = Mock()
        agent.observed_frame(provider, object())
        provider.publish.assert_not_called()
        agent.settings.send_screen = True
        agent.control.running.clear()
        agent.observed_frame(provider, object())
        provider.publish.assert_not_called()
        agent.control.running.set()
        agent.observed_frame(provider, object())
        provider.publish.assert_called_once()

    def test_unchanged_image(self):
        value = fingerprint(Image.new("RGB", (80, 60), "white"))
        self.assertFalse(scene_changed(value, value))

    def test_duplicate_delivery_does_not_inflate_metrics(self):
        metrics = ObservationMetrics()
        metrics.capture()
        metrics.capture()
        frame = SimpleNamespace(sequence=4, captured_at=time.monotonic())
        metrics.deliver(frame)
        metrics.deliver(frame)
        self.assertEqual(metrics.delivered, 1)
        self.assertEqual(metrics.dropped, 3)
        snapshot = metrics.snapshot()
        self.assertEqual(snapshot["captured"], 2)
        self.assertEqual(snapshot["delivered"], 1)

    def test_realtime_reconnects_once(self):
        from providers.realtime_vision import RealtimeVisionProvider
        from agent.contracts import Bounds, Observation
        from computer.local_test import decision
        first = Mock()
        first.closed.is_set.return_value = False
        failed = Future()
        failed.set_exception(ConnectionError("disconnected"))
        first.submit.return_value = failed
        second = Mock()
        second.closed.is_set.return_value = False
        succeeded = Future()
        succeeded.set_result(decision("answer", message="Ready"))
        second.submit.return_value = succeeded
        observation = Observation(0, "Desktop", Bounds(0, 0, 80, 60), b"image", b"", [])
        with patch("providers.realtime_vision.VisionSession", side_effect=[first, second]):
            provider = RealtimeVisionProvider(SimpleNamespace(realtime_model="test"), "test")
            result = provider.decide("Hello", observation, [])
        self.assertEqual(result.message, "Ready")
        first.close.assert_called_once()

    def test_failed_capture_can_recover(self):
        image = Image.new("RGB", (80, 60), "white")
        with patch("computer.observation_stream.grab_image",
                   side_effect=[RuntimeError("temporary"), ((0, 0, 80, 60), image)]):
            stream = DesktopStream(80, grabber_factory=lambda: nullcontext(object()))
            stream.start(0)
            try:
                deadline = time.monotonic() + 3
                while stream.sequence == 0 and time.monotonic() < deadline:
                    time.sleep(0.05)
                self.assertGreater(stream.sequence, 0)
                self.assertIsNone(stream.error)
            finally:
                stream.stop()
