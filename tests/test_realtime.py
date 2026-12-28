"""Local protocol and concurrency tests. No network or audio hardware required."""
import base64
import json
import queue
import threading
import time
import unittest
from types import SimpleNamespace
from unittest.mock import MagicMock, patch
import websocket
from agent.control import ActionInterrupted, Control, ReplanRequested
from agent.request import ProviderRequest
from agent.steering import Steering
from agent.contracts import Bounds, Observation
from computer.local_test import decision
from audio.realtime import AudioPlayback, RealtimeVoice
from providers.realtime_vision import VisionSession


class Signal:
    def __init__(self):
        self.values = []

    def emit(self, *args):
        self.values.append(args)


class Events:
    def __init__(self):
        for name in ("status", "level", "speech_started", "assistant_text", "final", "partial", "ended"):
            setattr(self, name, Signal())


def wait_for(predicate, timeout=3):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return True
        time.sleep(0.01)
    return False


class Socket:
    def __init__(self, voice=False):
        self.sent = []
        self.incoming = queue.Queue()
        self.voice = voice
        self.closed = False

    def settimeout(self, timeout):
        pass

    def send(self, raw):
        event = json.loads(raw)
        self.sent.append(event)
        kind = event["type"]
        if kind == "session.update":
            self.incoming.put({"type": "session.updated"})
        elif kind == "conversation.item.create" and not self.voice:
            self.incoming.put({"type": "conversation.item.added", "item": event["item"]})
        elif kind == "response.create" and not self.voice:
            self.incoming.put({"type": "response.done", "response": {
                "status": "completed", "output": [{"id": "call1", "type": "function_call",
                "name": "propose_action", "arguments": decision("done", message="Finished").model_dump_json()}]}})
        elif kind == "response.cancel" and self.voice:
            self.incoming.put({"type": "response.done", "response": {"id": "r1", "status": "cancelled"}})
        elif kind == "input_audio_buffer.append" and self.voice:
            self.incoming.put({"type": "response.created", "response": {"id": "r1"}})
            self.incoming.put({"type": "response.output_audio.delta", "response_id": "r1",
                               "item_id": "i1", "content_index": 0,
                               "delta": base64.b64encode(b"\0\0" * 480).decode()})
            self.incoming.put({"type": "input_audio_buffer.speech_started"})
            self.incoming.put({"type": "conversation.item.input_audio_transcription.completed",
                               "transcript": "Use another window"})

    def recv(self):
        try:
            return json.dumps(self.incoming.get(timeout=0.01))
        except queue.Empty:
            raise websocket.WebSocketTimeoutException()

    def close(self, **kwargs):
        self.closed = True


class SteeringTests(unittest.TestCase):
    def test_update_interrupts_and_drains_atomically(self):
        control = Control()
        steering = Steering(control)
        control.pause()
        self.assertTrue(steering.request("Use a different window", 0))
        with self.assertRaises(ReplanRequested):
            control.check_active()
        updates = steering.drain()
        self.assertEqual((updates[0].text, updates[0].hwnd), ("Use a different window", 0))
        control.check_active()
        self.assertFalse(steering.request())
        control.stop()
        self.assertFalse(steering.request("Too late"))

    def test_pending_request_cancels_on_pause(self):
        started = threading.Event()
        closed = threading.Event()

        class Provider:
            def decide(self, *args, cancel=None):
                cancel.register(closed.set)
                started.set()
                closed.wait(2)
                return decision("done", message="Old")

        request = ProviderRequest(Provider(), "goal", None, [], (), lambda value: None)
        self.assertTrue(started.wait(1))
        control = Control()
        control.pause()
        with self.assertRaises(ActionInterrupted):
            request.wait(control)
        self.assertTrue(closed.wait(1))

    def test_manual_input_ignores_expected_cursor_positions(self):
        control = Control()
        control.expect_move((20, 30))
        control.mouse_moved((20, 30))
        self.assertTrue(control.running.is_set())
        control.mouse_moved((80, 90))
        self.assertFalse(control.running.is_set())
        self.assertEqual(control.poll(), "takeover")

    def test_correction_interrupts_action_before_next_decision(self):
        from agent.orchestrator import Agent
        from app.settings import Settings, SessionCredentials
        events = MagicMock()
        agent = Agent(Settings(capture_enabled=True, send_screen=True, gemini_routing=False,
                              approval_mode="Autonomous"), SessionCredentials(), events)
        observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"", bytes(128 * 96), [])
        stream = MagicMock()
        frame = stream.snapshot.return_value
        frame.observation.return_value = observation
        frame.bounds, frame.fingerprint = observation.bounds, observation.fingerprint
        provider = MagicMock()
        provider.decide.side_effect = [decision("move", x=10, y=10), decision("done", message="Updated")]
        started = threading.Event()
        driver = MagicMock()

        def action(*args):
            started.set()
            agent.control.sleep(5)
            return 0

        driver.execute.side_effect = action
        with patch("agent.orchestrator.create_provider", return_value=provider), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.DesktopDriver", return_value=driver), \
             patch("agent.orchestrator.InputMonitor"):
            agent.start("Original", 0, [])
            self.assertTrue(started.wait(2))
            self.assertTrue(agent.add_feedback("Use the other approach"))
            agent.thread.join(3)
        self.assertFalse(agent.thread.is_alive())
        self.assertEqual(driver.execute.call_count, 1)
        self.assertIn("Use the other approach", provider.decide.call_args.args[0])
        events.finished.emit.assert_called_once_with("complete", "Updated")


class ObservationTests(unittest.TestCase):
    def test_small_local_change_is_detected(self):
        from computer.capture import scene_changed
        before = bytes(128 * 96)
        after = bytearray(before)
        for y in range(4):
            after[y * 128:y * 128 + 4] = b"\xff" * 4
        self.assertTrue(scene_changed(before, bytes(after)))
        self.assertFalse(scene_changed(before, before))

    def test_stream_keeps_latest_and_switches_target(self):
        from contextlib import nullcontext
        from PIL import Image
        from computer.observation_stream import DesktopStream
        seen = []
        def grab(_, hwnd, width, fast=False):
            return Bounds(0, 0, 100, 100), Image.new("RGB", (100, 100), "white" if hwnd else "black")
        with patch("computer.observation_stream.grab_image", side_effect=grab):
            stream = DesktopStream(100, seen.append, lambda: nullcontext(object()))
            stream.set_busy(True)
            stream.start(0)
            try:
                first = stream.snapshot()
                stream.set_target(42)
                second = stream.snapshot(after=first.captured_at)
                self.assertEqual(second.hwnd, 42)
                self.assertGreater(second.generation, first.generation)
                self.assertTrue(wait_for(lambda: len(seen) >= 2))
            finally:
                stream.stop()
                stream.thread.join(1)
        self.assertFalse(stream.thread.is_alive())


class VisionTests(unittest.TestCase):
    def test_changed_frame_sent_during_action(self):
        from PIL import Image
        socket = Socket()
        notices = []
        observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [],
                                  captured_at=time.monotonic())
        with patch("providers.realtime_vision.websocket.create_connection", return_value=socket):
            session = VisionSession("test", "gpt-realtime", notices.append)
            result = session.submit(observation, "context", ())
            self.assertEqual(result.result(timeout=2).kind, "done")
            frame = SimpleNamespace(image=Image.new("RGB", (100, 100), "red"),
                                    captured_at=time.monotonic() + 1)
            session.publish(frame)
            self.assertTrue(wait_for(lambda: bool(notices), 3))
            session.close()
            session.thread.join(1)
        items = [e for e in socket.sent if e["type"] == "conversation.item.create"]
        self.assertEqual(len(items), 2)
        self.assertEqual(items[-1]["item"]["content"][-1]["type"], "input_image")
        self.assertTrue(socket.closed)

    def test_numbered_annotations_validate(self):
        from agent.validation import validate
        observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"", b"", [])
        mark = dict(style="line", color="green", number=2, label="Connect", x=10, y=20, x2=100, y2=200)
        validate(decision("highlight", annotations=[mark]), observation)
        mark["number"] = 0
        with self.assertRaises(ValueError):
            validate(decision("highlight", annotations=[mark]), observation)


class AudioTests(unittest.TestCase):
    def test_playback_interrupt_tracks_consumed_audio(self):
        playback = AudioPlayback()
        playback.enqueue("item", 0, b"\1\0" * 2400)
        output = bytearray(960)
        playback.callback(output, 480, None, None)
        self.assertEqual(playback.interrupt(), ("item", 0, 20))
        output = bytearray(960)
        playback.callback(output, 480, None, None)
        self.assertFalse(any(output))

    def test_voice_interrupts_and_returns_transcript(self):
        socket, events = Socket(voice=True), Events()

        class Input:
            def __init__(self, **kwargs):
                self.callback = kwargs["callback"]

            def __enter__(self):
                self.callback(b"\0\0" * 480, 480, None, None)
                return self

            def __exit__(self, *args):
                pass

        class Output:
            def __init__(self, **kwargs):
                pass

            def __enter__(self):
                return self

            def __exit__(self, *args):
                pass

        with patch("audio.realtime.input_config", return_value=(0, 24000)), \
             patch("audio.realtime.websocket.create_connection", return_value=socket), \
             patch("sounddevice.RawInputStream", Input), patch("sounddevice.RawOutputStream", Output):
            voice = RealtimeVoice(events)
            voice.start("test")
            self.assertTrue(wait_for(lambda: bool(events.final.values)))
            from PIL import Image
            voice.publish(SimpleNamespace(image=Image.new("RGB", (20, 20), "white")))
            self.assertTrue(wait_for(lambda: any(
                any(p.get("type") == "input_image" for p in e.get("item", {}).get("content", []))
                for e in socket.sent)))
            voice.stop()
            voice.thread.join(2)
        self.assertTrue(events.speech_started.values)
        self.assertEqual(events.final.values[0], ("Use another window",))
        self.assertIn("response.cancel", [e["type"] for e in socket.sent])
        self.assertIn("conversation.item.truncate", [e["type"] for e in socket.sent])
        self.assertTrue(events.ended.values)


if __name__ == "__main__":
    unittest.main()
