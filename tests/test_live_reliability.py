"""Focused deterministic tests for AeroPilot Live consent, interruption, hooks, and reliability."""
import json
import queue
import threading
import time
import unittest
from contextlib import ExitStack
from types import SimpleNamespace
from unittest.mock import Mock, patch

import websocket
from PySide6.QtWidgets import QApplication

from agent.control import ActionInterrupted, Control
from agent.interruption import InputMonitor
from agent.live_agent import LiveAgent
from app.settings import Settings
from audio.gemini_live import GeminiLiveVoice, SessionDisconnected, enqueue_latest_audio
from audio.voice import VoiceEvents


_APP = QApplication.instance() or QApplication([])


class _Stream:
    def __init__(self, **kwargs):
        self.kwargs = kwargs

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False


class _Socket:
    def __init__(self, frames=()):
        self.frames = queue.Queue()
        for frame in frames:
            self.frames.put(frame)
        self.sent = []
        self.closed = False

    def settimeout(self, _timeout):
        pass

    def send(self, value):
        self.sent.append(json.loads(value))

    def recv_data(self, control_frame=True):
        try:
            value = self.frames.get(timeout=0.05)
        except queue.Empty:
            raise websocket.WebSocketTimeoutException()
        if isinstance(value, BaseException):
            raise value
        return websocket.ABNF.OPCODE_TEXT, json.dumps(value).encode()

    def close(self, **_kwargs):
        self.closed = True


class LiveReliabilityTests(unittest.TestCase):
    def make_agent(self, **settings):
        values = Settings(approval_mode="Autonomous", **settings)
        with patch("agent.live_agent.DesktopDriver") as driver_type:
            driver = driver_type.return_value
            agent = LiveAgent(values, Mock(), parent=_APP)
        return agent, driver

    # 1. Consent and action blockers
    def test_click_blocked_explains_both_missing_observation_and_screen_share(self):
        agent, driver = self.make_agent(capture_enabled=False, send_screen=False)
        agent.target_hwnd = 101
        notices = []
        agent.notice.connect(notices.append)
        result = agent.handle_tool("act", {"action": "click", "x": 100, "y": 200})
        self.assertFalse(result["ok"])
        self.assertEqual(result["blocked_by"], ["capture_enabled", "send_screen"])
        self.assertIn("Allow local screen observation", result["error"])
        self.assertIn("Allow images and window titles to be sent to the provider", result["error"])
        self.assertTrue(notices)
        driver.execute.assert_not_called()
        self.assertFalse(agent.settings.capture_enabled)
        self.assertFalse(agent.settings.send_screen)

    def test_type_blocked_explains_missing_observation_only(self):
        agent, driver = self.make_agent(capture_enabled=False, send_screen=False)
        agent.target_hwnd = 101
        result = agent.handle_tool("act", {"action": "type", "text": "hello"})
        self.assertFalse(result["ok"])
        self.assertEqual(result["blocked_by"], ["capture_enabled"])
        self.assertIn("Allow local screen observation", result["error"])
        driver.execute.assert_not_called()

    # 2. Tool execution vs spoken replies sanitized diagnostics
    def test_spoken_reply_without_tool_is_logged_separately_from_tool_execution(self):
        socket = _Socket([
            {"setupComplete": {}},
            {"serverContent": {
                "inputTranscription": {"text": "open notepad", "finished": True},
                "outputTranscription": {"text": "Okay, doing it."},
                "turnComplete": True,
            }},
        ])
        events = VoiceEvents()
        voice = GeminiLiveVoice(events, "gemini-live-1", conversation=False)
        started = threading.Event()

        class _In(_Stream):
            def __enter__(self):
                started.set()
                return self

        sd = SimpleNamespace(RawInputStream=lambda **kw: _In(**kw), RawOutputStream=_Stream)
        with self.assertLogs("audio.gemini_live", level="INFO") as logs, \
             patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=socket), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("secret-key-value", 1), daemon=True)
            thread.start()
            self.assertTrue(started.wait(2))
            deadline = time.monotonic() + 2
            while not any("spoken_reply_without_tool" in m for m in logs.output) and time.monotonic() < deadline:
                time.sleep(0.02)
            voice.stop(cancel=True)
            thread.join(2)
        joined = "\n".join(logs.output)
        self.assertIn("transcript_received finished=true chars=12", joined)
        self.assertIn("spoken_reply_without_tool chars=15", joined)
        self.assertNotIn("open notepad", joined)
        self.assertNotIn("secret-key-value", joined)

    # 3. Voice interruption and cancellation races
    def test_interrupted_type_reports_interrupted_and_partial_input_possible(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        obs = SimpleNamespace(
            hwnd=101, title="Notepad",
            bounds=SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y)),
            fingerprint=b"before", captured_at=1.0, elements=[], windows=[],
        )
        frame = Mock()
        frame.observation.return_value = obs
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        driver.execute.side_effect = ActionInterrupted()
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Notepad"):
            result = agent.handle_tool("act", {"action": "type", "text": "hello world"})
        self.assertFalse(result["ok"])
        self.assertTrue(result["interrupted"])
        self.assertTrue(result["partial_input_possible"])
        self.assertFalse(agent.control.in_action)

    def test_cancel_tool_clears_voice_paused_state(self):
        agent, _ = self.make_agent()
        agent._voice_paused = True
        agent.control.pause()
        agent.cancel_tool("call-99")
        self.assertFalse(agent._voice_paused)
        self.assertTrue(agent.control.running.is_set())
        self.assertTrue(agent.control.replanning.is_set())

    # 4. Mouse takeover and InputMonitor hook failure
    def test_input_monitor_surfaces_hook_failure_and_sets_control_error(self):
        control = Control()
        errors = []
        monitor = InputMonitor(control, on_error=errors.append)
        with patch("agent.interruption.keyboard.Listener", side_effect=OSError("hook denied")):
            monitor.start()
        self.assertFalse(control.manual_tracking)
        self.assertIn("hook denied", control.hook_error)
        self.assertTrue(errors)
        self.assertIn("coarse idle detection", errors[0])

    def test_input_monitor_ignores_pointer_move_and_injected_events_but_pauses_on_real_click_or_key(self):
        control = Control()
        captured = {}

        class _FakeListener:
            def __init__(self, win32_event_filter):
                if "kb" not in captured:
                    captured["kb"] = win32_event_filter
                else:
                    captured["mouse"] = win32_event_filter

            def start(self):
                pass

            def stop(self):
                pass

            def is_alive(self):
                return True

        monitor = InputMonitor(control)
        with patch("agent.interruption.keyboard.Listener", _FakeListener), \
             patch("agent.interruption.mouse.Listener", _FakeListener), \
             patch("agent.interruption.threading.Thread"):
            monitor.start()
        try:
            # Pointer movement (WM_MOUSEMOVE = 0x0200) must NOT pause
            captured["mouse"](0x0200, SimpleNamespace(flags=0))
            self.assertTrue(control.running.is_set())
            # Injected key (LLKHF_INJECTED = 0x10) must NOT pause
            captured["kb"](0x0100, SimpleNamespace(flags=0x10))
            self.assertTrue(control.running.is_set())
            # Real left click (WM_LBUTTONDOWN = 0x0201, flags=0) MUST pause
            captured["mouse"](0x0201, SimpleNamespace(flags=0))
            self.assertFalse(control.running.is_set())
            self.assertEqual(control.poll(), "takeover")
            # Resume works
            control.resume()
            self.assertTrue(control.running.is_set())
            # Real physical key (WM_KEYDOWN = 0x0100, flags=0) MUST pause
            captured["kb"](0x0100, SimpleNamespace(flags=0))
            self.assertFalse(control.running.is_set())
        finally:
            monitor.stop()

    def test_control_fallback_respects_intentional_flag_and_records_reason(self):
        control = Control()
        control.manual_tracking = False
        control.grace_until = 0.0
        control.baseline = 100
        with patch("agent.control.last_input", return_value=200), \
             patch("agent.control.key_down", return_value=False):
            control.fallback_takeover_enabled = False
            self.assertIsNone(control.poll())
            self.assertTrue(control.running.is_set())
            control.fallback_takeover_enabled = True
            self.assertEqual(control.poll(), "takeover")
            self.assertEqual(control.last_takeover_reason, "idle_fallback_pointer_or_input")
            self.assertFalse(control.running.is_set())

    # 5. Audio continuity: bounded reconnect stops after 2 attempts
    def test_reconnect_stops_after_two_attempts(self):
        first = _Socket([{"setupComplete": {}}, websocket.WebSocketConnectionClosedException("drop")])
        events = VoiceEvents()
        voice = GeminiLiveVoice(events, "gemini-live-1")
        started = threading.Event()

        class _In(_Stream):
            def __enter__(self):
                started.set()
                return self

        sd = SimpleNamespace(RawInputStream=lambda **kw: _In(**kw), RawOutputStream=_Stream)
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection",
                   side_effect=[first, OSError("fail-1"), OSError("fail-2")]) as connect, \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("k", 1), daemon=True)
            thread.start()
            self.assertTrue(started.wait(2))
            thread.join(5)
        self.assertFalse(thread.is_alive())
        self.assertEqual(connect.call_count, 3)  # initial + 2 retries
        self.assertIn("could not reconnect after two attempts", voice.last_error)

    # 6. Click reliability: verification timeout still reports driver ran & counts toward repeat limit
    def test_click_verification_timeout_reports_ok_without_verified_change_and_counts_attempt(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        obs = SimpleNamespace(
            hwnd=101, title="App",
            bounds=SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y)),
            fingerprint=b"same", captured_at=1.0, elements=[], windows=[],
        )
        frame = Mock()
        frame.observation.return_value = obs
        agent.stream = Mock()
        # First snapshot succeeds (pre-click), second times out (post-click verification)
        agent.stream.snapshot.side_effect = [frame, TimeoutError("capture stalled")]
        driver.execute.return_value = 101
        with patch("agent.live_agent.win.title_of", return_value="App"):
            result = agent.handle_tool("act", {"action": "click", "x": 200, "y": 300})
        self.assertTrue(result["ok"])
        self.assertFalse(result["fresh_observation"])
        self.assertFalse(result["visible_change"])
        self.assertIn("capture stalled", result["verification_error"])
        self.assertEqual(agent._same_click_count, 1)

    def test_interrupted_click_after_driver_return_is_marked_uncertain_and_not_repeated(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        obs = SimpleNamespace(
            hwnd=101, title="App",
            bounds=SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y)),
            fingerprint=b"same", captured_at=1.0, elements=[], windows=[],
        )
        frame = Mock()
        frame.observation.return_value = obs
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame

        def click_then_pause(_decision, _observation):
            agent.control.pause()
            return 101

        driver.execute.side_effect = click_then_pause
        with patch("agent.live_agent.win.title_of", return_value="App"):
            result = agent.handle_tool("act", {"action": "click", "x": 200, "y": 300})
        self.assertFalse(result["ok"])
        self.assertTrue(result["interrupted"])
        self.assertTrue(result["may_have_executed"])
        self.assertEqual(agent._same_click_count, 2)
        with patch("agent.live_agent.region_difference", return_value=0.0):
            self.assertTrue(agent._repeated_click_blocked((200, 300), obs))


if __name__ == "__main__":
    unittest.main()
