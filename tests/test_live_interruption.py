"""Races between speech, user input, cancellation and Live tool calls."""
import logging
import os
import tempfile
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

from PySide6.QtWidgets import QApplication

from agent.control import ActionInterrupted
from agent.live_agent import LiveAgent, VOICE_PAUSE_TIMEOUT_SECONDS
from app.settings import Settings
from computer import driver as desktop_driver
from computer.windows import WindowUnavailable


_APP = QApplication.instance() or QApplication([])


class LiveInterruptionTests(unittest.TestCase):
    def make_agent(self, **settings):
        with patch("agent.live_agent.DesktopDriver") as driver_type:
            agent = LiveAgent(Settings(approval_mode="Autonomous", **settings), Mock(), parent=_APP)
        agent.voice = Mock()
        return agent, driver_type.return_value

    def paused_by_speech(self):
        agent, driver = self.make_agent()
        agent.control.in_action = True
        agent._voice_speech_started()
        agent.control.in_action = False
        return agent, driver

    def test_speech_without_transcript_does_not_stay_paused(self):
        agent, _ = self.paused_by_speech()
        later = agent._voice_paused_at + VOICE_PAUSE_TIMEOUT_SECONDS + 1
        with patch("agent.control.key_down", return_value=False), \
             patch("agent.live_agent.time.monotonic", return_value=later):
            agent.poll()
        self.assertTrue(agent.control.running.is_set())

    def test_user_click_during_speech_pause_is_not_auto_resumed(self):
        agent, _ = self.paused_by_speech()
        agent.control.manual_input()
        agent._heard_text("open notepad")
        self.assertFalse(agent.control.running.is_set())

    def test_speech_before_dispatch_prevents_the_obsolete_action(self):
        agent, driver = self.make_agent()

        def approve(*_):
            agent._voice_speech_started()
            return True

        agent._approve = approve
        result = agent.handle_tool("act", {"action": "open_app", "app": "notepad"})
        self.assertTrue(result["interrupted"])
        self.assertFalse(result["may_have_executed"])
        driver.execute.assert_not_called()

    def test_status_messages_do_not_clear_a_pending_cancellation(self):
        agent, _ = self.make_agent()
        agent.control.replanning.set()
        agent.handle_tool("say", {"text": "working"})
        self.assertTrue(agent.control.replanning.is_set())

    def test_double_click_has_the_repeat_limit(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        observation = SimpleNamespace(
            hwnd=101, title="App", fingerprint=b"same", captured_at=1.0, elements=[], windows=[],
            bounds=SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y)))
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=101, bounds=observation.bounds, fingerprint=b"same", captured_at=2.0,
            observation=lambda: observation)
        driver.execute.return_value = 101
        with patch("agent.live_agent.win.title_of", return_value="App"), \
             patch("agent.live_agent.difference", return_value=0.0), \
             patch("agent.live_agent.region_difference", return_value=0.0):
            results = [agent.handle_tool("act", {"action": "double_click", "x": 1, "y": 2})
                       for _ in range(3)]
        self.assertEqual([r["ok"] for r in results], [True, True, False])
        self.assertEqual(driver.execute.call_count, 2)


    def test_closed_target_does_not_block_opening_an_app(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        frame = Mock()
        frame.observation.return_value.title = "Notepad"
        agent.stream = Mock()
        agent.stream.snapshot.side_effect = [WindowUnavailable("The selected window was closed."), frame]
        driver.execute.return_value = 202
        with patch("agent.live_agent.win.window_available", return_value=True):
            result = agent.handle_tool("act", {"action": "open_app", "app": "notepad"})
        self.assertTrue(result["ok"])
        self.assertEqual(agent.target_hwnd, 202)
        agent.stream.set_target.assert_any_call(0)


    def test_verification_waits_for_a_frame_taken_after_the_input(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        observation = SimpleNamespace(hwnd=101, title="App", fingerprint=b"a", captured_at=1.0,
                                      elements=[], windows=[], bounds=bounds)
        requested, dispatched = [], []

        def snapshot(*, after=0.0, **_):
            requested.append(after)
            return SimpleNamespace(hwnd=101, bounds=bounds, fingerprint=b"a", captured_at=after,
                                   observation=lambda: observation)

        agent.stream = Mock()
        agent.stream.snapshot.side_effect = snapshot
        driver.execute.side_effect = lambda *_: dispatched.append(time.monotonic()) or 101
        with patch("agent.live_agent.win.title_of", return_value="App"), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.difference", return_value=0.0):
            agent.handle_tool("act", {"action": "type", "text": "hi"})
        self.assertGreater(requested[-1], dispatched[0])

    def test_pointer_can_be_moved_without_clicking(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        observation = SimpleNamespace(hwnd=101, title="App", fingerprint=b"a", captured_at=1.0,
                                      elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=101, bounds=bounds, fingerprint=b"a", captured_at=2.0, observation=lambda: observation)
        driver.execute.return_value = 101
        with patch("agent.live_agent.win.title_of", return_value="App"), \
             patch("agent.live_agent.difference", return_value=0.0):
            result = agent.handle_tool("act", {"action": "move", "x": 500, "y": 500})
        self.assertTrue(result["ok"], result)
        self.assertEqual(driver.execute.call_args.args[0].kind, "move")

    def test_move_works_on_desktop_when_no_target_window_selected(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 0
        bounds = SimpleNamespace(left=0, top=0, width=1001, height=501, point=lambda x, y: (x, y // 2))
        observation = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                                      elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0, observation=lambda: observation)
        driver.execute.return_value = 0
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=0):
            result = agent.handle_tool("act", {"action": "move", "x": 400, "y": 200})
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["pointer"], [400, 100])
        self.assertEqual(result["window"], "Desktop")
        self.assertEqual(agent.target_hwnd, 0)
        self.assertEqual(driver.execute.call_args.args[1].hwnd, 0)

    def test_type_on_desktop_uses_foreground_window_and_blocks_self_pid(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 0
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        observation = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                                      elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0, observation=lambda: observation)
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=505), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid()):
            blocked = agent.handle_tool("act", {"action": "type", "text": "hi"})
        self.assertFalse(blocked["ok"])
        driver.execute.assert_not_called()

        driver.execute.return_value = 505
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=505), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="Notepad"):
            allowed = agent.handle_tool("act", {"action": "type", "text": "hi"})
        self.assertTrue(allowed["ok"], allowed)
        self.assertEqual(driver.execute.call_args.args[1].hwnd, 505)
        self.assertEqual(agent.target_hwnd, 0)

    def test_verification_interruption_after_dispatch_keeps_action_ok(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        observation = SimpleNamespace(hwnd=101, title="Notepad", fingerprint=b"a", captured_at=1.0,
                                      elements=[], windows=[], bounds=bounds)
        frame = SimpleNamespace(hwnd=101, bounds=bounds, fingerprint=b"a", captured_at=1.0,
                                observation=lambda: observation)
        agent.stream = Mock()
        agent.stream.snapshot.side_effect = [frame, ActionInterrupted()]
        driver.execute.return_value = 101
        with patch("agent.live_agent.win.title_of", return_value="Notepad"), \
             patch("agent.live_agent.win.window_available", return_value=True):
            result = agent.handle_tool("act", {"action": "type", "text": "hi"})
        self.assertTrue(result["ok"], result)
        self.assertFalse(result["fresh_observation"])
        self.assertTrue(result["verification_interrupted"])

    def test_small_local_text_change_counts_as_visible_change(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 101
        before_fp = bytearray(128 * 96)
        after_fp = bytearray(128 * 96)
        for y in range(16, 32):
            for x in range(16, 32):
                after_fp[y * 128 + x] = 200
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        observation = SimpleNamespace(hwnd=101, title="Notepad", fingerprint=bytes(before_fp),
                                      captured_at=1.0, elements=[], windows=[], bounds=bounds)
        after_frame = SimpleNamespace(hwnd=101, bounds=bounds, fingerprint=bytes(after_fp),
                                      captured_at=2.0, observation=lambda: observation)
        before_frame = SimpleNamespace(hwnd=101, bounds=bounds, fingerprint=bytes(before_fp),
                                       captured_at=1.0, observation=lambda: observation)
        agent.stream = Mock()
        agent.stream.snapshot.side_effect = [before_frame, after_frame]
        driver.execute.return_value = 101
        with patch("agent.live_agent.win.title_of", return_value="Notepad"), \
             patch("agent.live_agent.win.window_available", return_value=True):
            result = agent.handle_tool("act", {"action": "type", "text": "hi"})
        self.assertTrue(result["ok"], result)
        self.assertTrue(result["visible_change"])

    def test_explorer_uses_windir_and_paint_uses_protocol_fallback(self):
        with tempfile.TemporaryDirectory() as folder:
            windir = Path(folder)
            explorer = windir / "explorer.exe"
            explorer.touch()
            with patch.dict(os.environ, {"WINDIR": str(windir), "LOCALAPPDATA": str(windir)}, clear=False), \
                 patch("computer.driver.shutil.which", return_value=None), \
                 patch("computer.driver.subprocess.Popen") as popen:
                desktop_driver.launch_app("explorer")
                popen.assert_called_once_with([str(explorer)])
            with patch.dict(os.environ, {"WINDIR": str(windir), "LOCALAPPDATA": str(windir)}, clear=False), \
                 patch("computer.driver.shutil.which", return_value=None), \
                 patch("computer.driver._has_protocol", return_value=True), \
                 patch("computer.driver.os.startfile", create=True) as startfile:
                desktop_driver.launch_app("paint")
                startfile.assert_called_once_with("ms-paint:")
            with patch.dict(os.environ, {"WINDIR": str(windir), "LOCALAPPDATA": str(windir)}, clear=False), \
                 patch("computer.driver.shutil.which", return_value=None), \
                 patch("computer.driver._has_protocol", return_value=False), \
                 self.assertRaisesRegex(FileNotFoundError, "Paint"):
                desktop_driver.launch_app("paint")

    def test_barge_in_ignores_short_noise_and_soft_echo_while_speaking(self):
        import json
        import queue
        import struct
        import threading
        import websocket
        from audio.gemini_live import (
            GeminiLiveVoice, LIVE_BARGE_IN_CHUNKS, LIVE_BARGE_IN_LEVEL,
            LIVE_BARGE_IN_SPEAKING_LEVEL,
        )
        from audio.voice import VoiceEvents

        captured_cb = {}

        class _In:
            def __init__(self, **kwargs):
                captured_cb["fn"] = kwargs["callback"]
            def __enter__(self):
                return self
            def __exit__(self, *_):
                return False

        class _Out:
            def __init__(self, **_):
                pass
            def __enter__(self):
                return self
            def __exit__(self, *_):
                return False

        class _FakeSocket:
            def __init__(self):
                self.frames = queue.Queue()
                self.frames.put({"setupComplete": {}})
                self.frames.put({"serverContent": {"modelTurn": {"parts": [{
                    "inlineData": {"mimeType": "audio/pcm", "data": "AAAA"}}]}}})
            def settimeout(self, _):
                pass
            def send(self, _):
                pass
            def recv_data(self, control_frame=True):
                try:
                    value = self.frames.get(timeout=0.05)
                except queue.Empty:
                    raise websocket.WebSocketTimeoutException()
                return websocket.ABNF.OPCODE_TEXT, json.dumps(value).encode()
            def close(self, **_):
                pass

        barge_ins = []
        voice = GeminiLiveVoice(VoiceEvents(), "gemini-live-1", conversation=True,
                                speech_handler=lambda: barge_ins.append(True))
        sd = SimpleNamespace(RawInputStream=_In, RawOutputStream=_Out)
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=_FakeSocket()), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("k", 1), daemon=True)
            thread.start()
            deadline = time.monotonic() + 2
            while "fn" not in captured_cb and time.monotonic() < deadline:
                time.sleep(0.01)
            time.sleep(0.08)  # let modelTurn mark assistant_speaking=True
            cb = captured_cb["fn"]
            soft = struct.pack("<16h", *([LIVE_BARGE_IN_LEVEL + 50] * 16))
            loud = struct.pack("<16h", *([LIVE_BARGE_IN_SPEAKING_LEVEL + 200] * 16))
            # While assistant is speaking, moderate level must NOT barge in.
            for _ in range(LIVE_BARGE_IN_CHUNKS + 2):
                cb(soft, 16, None, 0)
            self.assertEqual(barge_ins, [])
            # Strong sustained speech DOES barge in.
            for _ in range(6):
                cb(loud, 16, None, 0)
            self.assertEqual(len(barge_ins), 1)
            voice.stop(cancel=True)
            thread.join(2)

    def test_open_app_keeps_live_stream_on_full_desktop_and_publishes_urgently(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        frame = SimpleNamespace(hwnd=0, bounds=SimpleNamespace(left=0, top=0, width=100, height=100),
                                fingerprint=b"a", captured_at=2.0,
                                observation=lambda _with_elements=True: SimpleNamespace(
                                    hwnd=0, title="Desktop",
                                    bounds=SimpleNamespace(left=0, top=0, width=100, height=100),
                                    fingerprint=b"a", captured_at=2.0, elements=[], windows=[]))
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        driver.execute.return_value = 303
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Chrome"), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=303), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1):
            result = agent.handle_tool("act", {"action": "open_app", "app": "chrome"})
        self.assertTrue(result["ok"])
        self.assertEqual(result["coordinate_space"], "full_desktop_0_1000")
        self.assertEqual(result["active_window"], "Chrome")
        agent.stream.set_target.assert_not_called()
        self.assertTrue(agent.voice.publish.call_args.kwargs.get("urgent"))

    def test_close_app_returns_dialog_buttons_and_element_id_clicks_control(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500,
                                 point=lambda x, y: (x, y // 2))
        observation = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a",
                                      captured_at=1.0, elements=[], windows=[], bounds=bounds)
        frame = SimpleNamespace(hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
                                observation=lambda _with_elements=True: observation)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        driver.execute.return_value = 404
        button = {"id": 0, "name": "Don't save", "type": "Button", "x": 500, "y": 250,
                  "rect": (450, 230, 550, 270)}
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Notepad"), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=404), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.uia_elements", return_value=[button]):
            close_result = agent.handle_tool("act", {"action": "close_app", "app": "notepad"})
        self.assertFalse(close_result["ok"])
        self.assertTrue(close_result["window_still_open"])
        self.assertEqual(close_result["dialog_buttons"][0]["label"], "Don't save")
        self.assertEqual(close_result["dialog_buttons"][0]["element_id"], 0)
        self.assertEqual((close_result["dialog_buttons"][0]["x"], close_result["dialog_buttons"][0]["y"]),
                         (500, 500))

        approvals = []
        agent.approval_requested.connect(lambda req: (approvals.append(req.details), req.respond(True)))
        driver.execute.return_value = 404
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Notepad"), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=404), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.difference", return_value=0.0):
            click_result = agent.handle_tool("act", {"action": "click", "element_id": 0})
        self.assertTrue(click_result["ok"], click_result)
        self.assertEqual(approvals, [])
        executed_decision, executed_obs = driver.execute.call_args.args
        self.assertEqual(executed_decision.element_id, 0)
        self.assertEqual(executed_obs.hwnd, 404)
        self.assertEqual(executed_obs.elements[0]["name"], "Don't save")

    def test_settings_app_and_dialog_shortcuts_are_supported(self):
        from agent.contracts import Bounds, Decision, Observation
        from agent.validation import validate, is_sensitive_action
        from pynput.keyboard import Key
        obs = Observation(1, "Notepad", Bounds(0, 0, 100, 100), b"", b"", [])
        for key in ("SPACE", "SHIFT+TAB", "ALT+F4", "WIN+I", "ALT+N"):
            validate(Decision(kind="key", message="", plan=[], annotation_style="box",
                              annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1,
                              window_id=-1, text="", key=key, app="none", amount=0), obs)
        self.assertTrue(is_sensitive_action(
            Decision(kind="key", message="", plan=[], annotation_style="box",
                     annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1,
                     window_id=-1, text="", key="ALT+S", app="none", amount=0), obs))
        with patch("computer.driver._has_protocol", return_value=True), \
             patch("computer.driver.os.startfile", create=True) as startfile:
            desktop_driver.launch_app("settings")
            startfile.assert_called_once_with("ms-settings:")
        self.assertTrue(desktop_driver.DesktopDriver._matches_app(
            SimpleNamespace(hwnd=1, title="Settings"), "settings"))
        self.assertTrue(desktop_driver.DesktopDriver._matches_app(
            SimpleNamespace(hwnd=2, title="الإعدادات"), "settings"))
        self.assertFalse(desktop_driver.DesktopDriver._matches_app(
            SimpleNamespace(hwnd=3, title="Clock"), "settings"))
        self.assertFalse(desktop_driver.DesktopDriver._matches_app(
            SimpleNamespace(hwnd=4, title="الساعة"), "settings"))
        drv = desktop_driver.DesktopDriver(Mock())
        drv.keyboard.press = Mock()
        drv.keyboard.tap = Mock()
        drv.keyboard.release = Mock()
        drv.key("ALT+F4")
        drv.keyboard.press.assert_called_once_with(Key.alt)
        drv.keyboard.tap.assert_called_once_with(Key.f4)

    def test_switch_window_focuses_matching_window(self):
        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        frame = SimpleNamespace(hwnd=0, bounds=SimpleNamespace(left=0, top=0, width=100, height=100),
                                fingerprint=b"a", captured_at=2.0,
                                observation=lambda _with_elements=True: None)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        with patch("agent.live_agent.win.windows", return_value=[SimpleNamespace(hwnd=777, title="Google Chrome")]), \
             patch("agent.live_agent.win.focus") as focus, \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Google Chrome"), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=777), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1):
            result = agent.handle_tool("act", {"action": "switch_window", "window": "chrome"})
        self.assertTrue(result["ok"])
        focus.assert_called_once_with(777)
        self.assertEqual(result["coordinate_space"], "full_desktop_0_1000")
        self.assertEqual(agent.target_hwnd, 777)

    def test_live_transport_flushes_latest_frame_before_tool_response(self):
        import json
        import queue
        import threading
        import websocket
        from PIL import Image
        from audio.gemini_live import GeminiLiveVoice
        from audio.voice import VoiceEvents

        sent = []

        class _In:
            def __init__(self, **_):
                pass
            def __enter__(self):
                return self
            def __exit__(self, *_):
                return False

        class _FakeSocket:
            def __init__(self):
                self.frames = queue.Queue()
                self.frames.put({"setupComplete": {}})
                self.frames.put({"toolCall": {"functionCalls": [{
                    "id": "call-sync", "name": "act", "args": {"action": "click", "x": 10, "y": 20}}]}})
            def settimeout(self, _):
                pass
            def send(self, raw):
                sent.append(json.loads(raw))
            def recv_data(self, control_frame=True):
                try:
                    value = self.frames.get(timeout=0.05)
                except queue.Empty:
                    raise websocket.WebSocketTimeoutException()
                return websocket.ABNF.OPCODE_TEXT, json.dumps(value).encode()
            def close(self, **_):
                pass

        voice = GeminiLiveVoice(VoiceEvents(), "gemini-live-1", share_screen=True,
                                tools=[{"name": "act", "description": "act", "parameters": {"type": "object"}}])

        def handler(_name, _args):
            voice.publish(SimpleNamespace(image=Image.new("RGB", (32, 32), "blue")), urgent=True)
            return {"ok": True}

        voice.tool_handler = handler
        sd = SimpleNamespace(RawInputStream=_In, RawOutputStream=_In)
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=_FakeSocket()), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("k", 1), daemon=True)
            thread.start()
            deadline = time.monotonic() + 2
            while not any("toolResponse" in msg for msg in sent) and time.monotonic() < deadline:
                time.sleep(0.01)
            voice.stop(cancel=True)
            thread.join(2)
        video_indices = [i for i, msg in enumerate(sent) if "video" in msg.get("realtimeInput", {})]
        response_indices = [i for i, msg in enumerate(sent) if "toolResponse" in msg]
        self.assertTrue(video_indices, sent)
        self.assertTrue(response_indices, sent)
        self.assertLess(video_indices[-1], response_indices[0])

    def test_delegated_task_restores_full_desktop_stream_callback_and_target(self):
        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        original_active = lambda: True
        agent.stream = Mock()
        agent.stream.active = original_active

        class _ImmediateAgent:
            def __init__(self, _settings, _creds, events, **kwargs):
                self.events = events
                self.thread = None
                self.stream = kwargs["host"].stream
            def start(self, _goal, _hwnd, _history, _attachments):
                self.stream.active = lambda: False
                self.stream.set_target(999)
                self.events.finished.emit("complete", "done")

        with patch("agent.live_agent.OpenSkydiveTaskAgent", _ImmediateAgent):
            result = agent._task({"operation": "delegate", "goal": "Test"})
        self.assertTrue(result["ok"])
        self.assertIs(agent.stream.active, original_active)
        agent.stream.set_target.assert_called_with(0)

    def test_stale_target_hwnd_releases_and_follows_foreground_window(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 42205958  # closed profile picker
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500, point=lambda x, y: (x, y // 2))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                              elements=[], windows=[], bounds=bounds)
        frame = SimpleNamespace(hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
                                observation=lambda _with_elements=True: obs)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        driver.execute.return_value = 2297660
        with patch("agent.live_agent.win.window_available", side_effect=lambda h: h == 2297660), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=2297660), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="Google Chrome"), \
             patch("agent.live_agent.win.cursor", return_value=(100, 100)):
            result = agent.handle_tool("act", {"action": "type", "text": "hello"})
        self.assertTrue(result["ok"], result)
        self.assertEqual(agent.target_hwnd, 0)
        self.assertEqual(driver.execute.call_args.args[1].hwnd, 2297660)

    def test_fifo_tool_queue_chains_batch_and_stops_on_failure(self):
        import json
        import queue
        import threading
        import websocket
        from audio.gemini_live import GeminiLiveVoice
        from audio.voice import VoiceEvents

        sent = []
        executed = []
        release_first = threading.Event()

        class _In:
            def __init__(self, **_):
                pass
            def __enter__(self):
                return self
            def __exit__(self, *_):
                return False

        def make_socket(calls):
            class _FakeSocket:
                def __init__(self):
                    self.frames = queue.Queue()
                    self.frames.put({"setupComplete": {}})
                    self.frames.put({"toolCall": {"functionCalls": calls}})
                def settimeout(self, _):
                    pass
                def send(self, raw):
                    sent.append(json.loads(raw))
                def recv_data(self, control_frame=True):
                    try:
                        value = self.frames.get(timeout=0.05)
                    except queue.Empty:
                        raise websocket.WebSocketTimeoutException()
                    return websocket.ABNF.OPCODE_TEXT, json.dumps(value).encode()
                def close(self, **_):
                    pass
            return _FakeSocket()

        def handler(_name, args):
            executed.append(args["action"])
            if args["action"] == "type":
                release_first.wait(0.3)
            return {"ok": True}

        sd = SimpleNamespace(RawInputStream=_In, RawOutputStream=_In)
        voice = GeminiLiveVoice(VoiceEvents(), "gemini-live-1",
                                tools=[{"name": "act", "description": "act", "parameters": {"type": "object"}}],
                                tool_handler=handler)
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=make_socket([
                 {"id": "c1", "name": "act", "args": {"action": "type", "text": "q"}},
                 {"id": "c2", "name": "act", "args": {"action": "key", "key": "ENTER"}},
             ])), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("k", 1), daemon=True)
            thread.start()
            release_first.set()
            deadline = time.monotonic() + 2
            while sum("toolResponse" in m for m in sent) < 2 and time.monotonic() < deadline:
                time.sleep(0.01)
            voice.stop(cancel=True)
            thread.join(2)
        self.assertEqual(executed, ["type", "key"])
        responses = [m["toolResponse"]["functionResponses"][0] for m in sent if "toolResponse" in m]
        self.assertEqual([r["id"] for r in responses], ["c1", "c2"])
        self.assertTrue(all(r["response"]["ok"] for r in responses))

        sent.clear()
        executed.clear()

        def failing_handler(_name, args):
            executed.append(args["action"])
            return {"ok": False, "error": "boom"}

        voice2 = GeminiLiveVoice(VoiceEvents(), "gemini-live-1",
                                 tools=[{"name": "act", "description": "act", "parameters": {"type": "object"}}],
                                 tool_handler=failing_handler)
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=make_socket([
                 {"id": "f1", "name": "act", "args": {"action": "type", "text": "q"}},
                 {"id": "f2", "name": "act", "args": {"action": "key", "key": "ENTER"}},
             ])), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice2.run, args=("k", 1), daemon=True)
            thread.start()
            deadline = time.monotonic() + 2
            while sum("toolResponse" in m for m in sent) < 2 and time.monotonic() < deadline:
                time.sleep(0.01)
            voice2.stop(cancel=True)
            thread.join(2)
        self.assertEqual(executed, ["type"])
        responses2 = [m["toolResponse"]["functionResponses"][0] for m in sent if "toolResponse" in m]
        self.assertTrue(responses2[1]["response"].get("skipped"))

    def test_extended_shortcuts_validate_map_and_block_os_lock(self):
        from agent.contracts import Bounds, Decision, Observation
        from agent.validation import validate
        from pynput.keyboard import Key
        obs = Observation(1, "App", Bounds(0, 0, 100, 100), b"", b"", [])
        for key in ("ctrl+shift+t", "F11", "WIN+R", "CTRL+1", "CTRL+PLUS", "SHIFT+DELETE", "PRTSC", "INSERT"):
            validate(Decision(kind="key", message="", plan=[], annotation_style="box",
                              annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1,
                              window_id=-1, text="", key=key, app="none", amount=0), obs)
        for blocked in ("CTRL+ALT+DELETE", "WIN+L", "CTRL+F13"):
            with self.assertRaises(ValueError):
                validate(Decision(kind="key", message="", plan=[], annotation_style="box",
                                  annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1,
                                  window_id=-1, text="", key=blocked, app="none", amount=0), obs)
        drv = desktop_driver.DesktopDriver(Mock())
        drv.keyboard.press = Mock()
        drv.keyboard.tap = Mock()
        drv.keyboard.release = Mock()
        drv.key("f11")
        drv.keyboard.tap.assert_called_with(Key.f11)
        drv.key("ctrl+shift+t")
        self.assertEqual(drv.keyboard.press.call_args_list[0].args[0], Key.ctrl)
        self.assertEqual(drv.keyboard.press.call_args_list[1].args[0], Key.shift)

    def test_smooth_move_is_exact_and_noops_when_already_at_target(self):
        control = Mock()
        control.commit_input.side_effect = lambda op: op()
        drv = desktop_driver.DesktopDriver(control, speed=50)
        positions = []

        class _FakeMouse:
            def __init__(self):
                self._pos = (10, 20)
            @property
            def position(self):
                return self._pos
            @position.setter
            def position(self, value):
                self._pos = value
                positions.append(value)

        drv.mouse = _FakeMouse()
        with patch("computer.driver.time.sleep") as sleeper:
            drv.move(10, 20)
            self.assertEqual(positions, [])
            sleeper.assert_not_called()
            drv.move(510, 320)
        self.assertEqual(positions[-1], (510, 320))
        self.assertGreaterEqual(len(positions), 5)

    def test_find_falls_back_to_taskbar_and_check_includes_cursor_and_focus(self):
        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500, point=lambda x, y: (x, y // 2))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=2.0,
                              elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: obs)
        win_controls = [{"id": 0, "name": "Address bar", "type": "Edit", "x": 300, "y": 50,
                         "rect": (100, 40, 500, 60), "focused": True, "enabled": True,
                         "value": "https://example.com"}]
        tray_controls = [{"id": 0, "name": "Start", "type": "Button", "x": 50, "y": 490,
                          "rect": (20, 470, 80, 500), "focused": False, "enabled": True}]
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=111), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="Chrome"), \
             patch("agent.live_agent.win.windows", return_value=[]), \
             patch("agent.live_agent.win.cursor", return_value=(250, 250)), \
             patch("agent.live_agent.taskbar_hwnd", return_value=999), \
             patch("agent.live_agent.uia_elements",
                   side_effect=lambda hwnd, *_a, **_kw: tray_controls if hwnd == 999 else win_controls):
            found = agent.handle_tool("find", {"target": "start"})
            checked = agent.handle_tool("check", {"question": "state"})
        self.assertTrue(found["found"])
        self.assertEqual(found["source"], "taskbar")
        self.assertEqual(found["controls"][0]["label"], "Start")
        self.assertEqual(checked["screen_resolution"], [1000, 500])
        self.assertEqual(checked["cursor"], [250, 500])
        self.assertEqual(checked["focused_control"]["label"], "Address bar")
        self.assertEqual(checked["focused_control"]["value"], "https://example.com")

    def test_drag_action_runs_on_full_desktop(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500, point=lambda x, y: (x, y // 2))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                              elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: obs)
        driver.execute.return_value = 0
        with patch("agent.live_agent.win.cursor", return_value=(500, 300)):
            result = agent.handle_tool("act", {"action": "drag", "x": 100, "y": 200, "x2": 500, "y2": 600})
        self.assertTrue(result["ok"], result)
        executed = driver.execute.call_args.args[0]
        self.assertEqual(executed.kind, "drag")
        self.assertEqual((executed.x, executed.y, executed.x2, executed.y2), (100, 200, 500, 600))

    def test_bilingual_find_matches_arabic_windows_controls_and_strips_bidi(self):
        from agent.live_agent import _expand_ui_query
        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500, point=lambda x, y: (x, y // 2))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=2.0,
                              elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: obs)
        explorer_controls = [
            {"id": 0, "name": "\u200f\u200fسطح المكتب", "type": "TreeItem", "x": 100, "y": 150,
             "rect": (50, 140, 150, 160), "focused": False, "enabled": True},
        ]
        tray_controls = [
            {"id": 0, "name": "بدء", "type": "Button", "x": 980, "y": 490,
             "rect": (960, 470, 1000, 500), "focused": False, "enabled": True},
            {"id": 1, "name": "Speakers: 50%", "type": "Button", "x": 140, "y": 490,
             "rect": (125, 470, 155, 500), "focused": False, "enabled": True},
            {"id": 2, "name": "\u200f\u200fساعة النظام, 0:50", "type": "Button", "x": 72, "y": 490,
             "rect": (40, 470, 104, 500), "focused": False, "enabled": True},
        ]
        # Short words must not falsely expand unrelated queries.
        self.assertNotIn("لا", _expand_ui_query("notepad"))
        self.assertNotIn("موافق", _expand_ui_query("lookup"))
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=111), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="File Explorer"), \
             patch("agent.live_agent.win.cursor", return_value=(100, 100)), \
             patch("agent.live_agent.taskbar_hwnd", return_value=999), \
             patch("agent.live_agent.uia_elements",
                   side_effect=lambda hwnd, *_a, **_kw: tray_controls if hwnd == 999 else explorer_controls):
            desktop = agent.handle_tool("find", {"target": "ديسكتوب"})
            sound = agent.handle_tool("find", {"target": "صوت"})
            start = agent.handle_tool("find", {"target": "start"})
            clock = agent.handle_tool("find", {"target": "ساعه"})
        self.assertTrue(desktop["found"])
        self.assertEqual(desktop["controls"][0]["label"], "سطح المكتب")
        self.assertEqual(desktop["controls"][0]["bounds_norm"], [50, 280, 150, 320])
        self.assertTrue(sound["found"])
        self.assertEqual(sound["source"], "taskbar")
        self.assertEqual(sound["controls"][0]["label"], "Speakers: 50%")
        self.assertTrue(start["found"])
        self.assertEqual(start["controls"][0]["label"], "بدء")
        self.assertTrue(clock["found"])
        self.assertEqual(clock["controls"][0]["label"], "ساعة النظام, 0:50")

    def test_universal_open_app_handles_cmd_and_aliases_with_approval(self):
        with patch("computer.driver.shutil.which", return_value=r"C:\Windows\System32\cmd.exe"), \
             patch("computer.driver.subprocess.Popen") as popen:
            self.assertEqual(desktop_driver.launch_installed_app("cmd"), "cmd")
            popen.assert_called_once_with(
                [r"C:\Windows\System32\cmd.exe"],
                creationflags=getattr(__import__("subprocess"), "CREATE_NEW_CONSOLE", 0))
        with patch("computer.driver.shutil.which", return_value=r"C:\Windows\System32\cmd.exe"), \
             patch("computer.driver.subprocess.Popen") as popen:
            self.assertEqual(desktop_driver.launch_installed_app("موجه الأوامر"), "cmd")
            popen.assert_called_once()
        # Manual mode must still request approval for custom app_name launches.
        with patch("agent.live_agent.DesktopDriver"):
            manual_agent = LiveAgent(Settings(approval_mode="Manual"), Mock(), parent=_APP)
        approvals = []
        manual_agent.approval_requested.connect(lambda req: (approvals.append(req.details), req.respond(False)))
        with patch("agent.live_agent.launch_installed_app") as launcher:
            denied = manual_agent.handle_tool("act", {"action": "open_app", "app_name": "cmd"})
        self.assertFalse(denied["ok"])
        self.assertEqual(len(approvals), 1)
        launcher.assert_not_called()

        # Autonomous mode launches cmd directly via app_name.
        agent, _ = self.make_agent(capture_enabled=False, send_screen=False)
        with patch("agent.live_agent.launch_installed_app", return_value="cmd") as launcher, \
             patch("agent.live_agent.win.windows", side_effect=[[], [SimpleNamespace(hwnd=888, title="Command Prompt")]]), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=888), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.process_name", return_value="cmd.exe"), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Command Prompt"):
            result = agent.handle_tool("act", {"action": "open_app", "app_name": "cmd"})
        self.assertTrue(result["ok"], result)
        self.assertEqual(result["launched"], "cmd")
        launcher.assert_called_once_with("cmd")

    def test_tree_item_uses_real_click_and_global_hotkey_skips_focus(self):
        from agent.contracts import Bounds, Decision, Observation
        drv = desktop_driver.DesktopDriver(Mock())
        drv.control.commit_input.side_effect = lambda op: op()
        obs = Observation(101, "File Explorer", Bounds(0, 0, 1000, 500), b"", b"", [
            {"id": 0, "name": "Desktop", "type": "TreeItem", "x": 100, "y": 150,
             "rect": (50, 140, 150, 160)}
        ])
        with patch("computer.driver.windows.focus") as focus, \
             patch("computer.driver.activate_control") as invoke, \
             patch.object(drv, "move") as move_mock:
            drv.mouse = Mock()
            drv.execute(Decision(kind="click", message="", plan=[], annotation_style="box",
                                 annotations=[], x=100, y=300, x2=100, y2=300, element_id=0,
                                 window_id=-1, text="", key=None, app="none", amount=0), obs)
        invoke.assert_not_called()
        move_mock.assert_called_once_with(100, 150)
        drv.mouse.click.assert_called_once()

        drv.keyboard.tap = Mock()
        with patch("computer.driver.windows.focus") as focus:
            drv.execute(Decision(kind="key", message="", plan=[], annotation_style="box",
                                 annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1,
                                 window_id=-1, text="", key="VOLUME_UP", app="none", amount=0), obs)
        focus.assert_not_called()
        drv.keyboard.tap.assert_called_once()

    def test_clear_first_types_after_clearing_and_follows_live_foreground(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 111  # older app window
        bounds = SimpleNamespace(left=0, top=0, width=1000, height=500, point=lambda x, y: (x, y // 2))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                              elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: obs)
        driver.execute.return_value = 222
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=222), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="Run"), \
             patch("agent.live_agent.win.cursor", return_value=(100, 100)):
            result = agent.handle_tool("act", {"action": "type", "text": "cmd", "clear_first": True})
        self.assertTrue(result["ok"], result)
        kinds_keys = [(c.args[0].kind, c.args[0].key, c.args[0].text, c.args[1].hwnd)
                      for c in driver.execute.call_args_list]
        self.assertEqual(kinds_keys, [
            ("key", "CTRL+A", "", 222),
            ("key", "BACKSPACE", "", 222),
            ("type", None, "cmd", 222),
        ])

    def test_orchestrator_delegated_run_preserves_full_desktop_stream_target(self):
        from agent.contracts import Bounds, Observation
        from agent.direct_commands import action
        from agent.orchestrator import Agent
        settings = Settings(capture_enabled=True, send_screen=True, gemini_routing=True,
                            approval_mode="Autonomous")
        events, planning, provider, driver, stream = (Mock() for _ in range(5))
        planning.create.return_value = provider
        provider.decide.return_value = action("done", message="ok")
        obs = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"", bytes(128 * 96), [])
        stream.snapshot.return_value.observation.return_value = obs
        stream.snapshot.return_value.bounds = obs.bounds
        stream.snapshot.return_value.fingerprint = obs.fingerprint
        stream.measurements.return_value = {}
        agent = Agent(settings, Mock(), events, planning, driver=driver, stream=stream, input_monitor=Mock())
        agent.control.sleep = lambda _s: None
        with patch("computer.windows.focus"):
            agent.run("Test goal", 42, [], [])
        stream.set_target.assert_called_once_with(0)

    def test_close_app_supports_custom_apps_and_clears_cached_controls(self):
        agent, driver = self.make_agent(capture_enabled=False, send_screen=False)
        agent._cached_controls = [{"id": 0, "name": "Old", "type": "Button", "x": 1, "y": 1, "rect": (0, 0, 2, 2)}]
        agent._cached_control_hwnd = 555
        driver.close_app.return_value = 0
        with patch("agent.live_agent.win.window_available", return_value=False), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=0):
            result = agent.handle_tool("act", {"action": "close_app", "app": "cmd"})
        self.assertTrue(result["ok"], result)
        self.assertTrue(result["closed"])
        driver.close_app.assert_called_once_with("cmd", 0)
        self.assertEqual(agent._cached_controls, [])
        self.assertEqual(agent._cached_control_hwnd, 0)

    def test_cached_closed_window_is_cleared_before_clicking_element_id(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = SimpleNamespace(left=0, top=0, width=100, height=100, point=lambda x, y: (x, y))
        obs = SimpleNamespace(hwnd=0, title="Desktop", fingerprint=b"a", captured_at=1.0,
                              elements=[], windows=[], bounds=bounds)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: obs)
        agent._cached_controls = [{"id": 0, "name": "Stale", "type": "Button", "x": 10, "y": 10, "rect": (0, 0, 20, 20)}]
        agent._cached_control_hwnd = 99999
        with patch("agent.live_agent.win.window_available", return_value=False):
            result = agent.handle_tool("act", {"action": "click", "element_id": 0})
        self.assertFalse(result["ok"])
        self.assertIn("closed", result["error"].casefold())
        self.assertEqual(agent._cached_controls, [])
        driver.execute.assert_not_called()

    def test_custom_open_app_reports_missing_window_honestly_and_winerror_740(self):
        agent, _ = self.make_agent(capture_enabled=False, send_screen=False)
        agent.control.sleep = lambda _s: None
        # Advance time on every monotonic() read so the startup-timeout loop
        # remains bounded if the production verification window changes.
        clock = iter(range(1000))
        with patch("agent.live_agent.launch_installed_app", return_value="blockbench"), \
             patch("agent.live_agent.win.windows", return_value=[]), \
             patch("agent.live_agent.win.process_name", return_value=""), \
             patch("agent.live_agent.win.user.GetForegroundWindow", return_value=0), \
             patch("agent.live_agent.time.monotonic", side_effect=lambda: float(next(clock, 1000.0))):
            result = agent.handle_tool("act", {"action": "open_app", "app_name": "blockbench"})
        self.assertFalse(result["ok"])
        self.assertFalse(result["window_exists"])
        self.assertIn("no visible window", result["detail"].casefold())

        elevated = OSError("elevation required")
        elevated.winerror = 740
        with patch("computer.driver.shutil.which", return_value=r"C:\Windows\System32\taskmgr.exe"), \
             patch("computer.driver.subprocess.Popen", side_effect=elevated):
            with self.assertRaisesRegex(PermissionError, "administrator approval"):
                desktop_driver.launch_installed_app("task_manager")

    def test_coordinate_grid_overlay_keeps_source_image_untouched(self):
        from PIL import Image
        from io import BytesIO
        from computer.capture import with_coordinate_grid, gridded_jpeg_bytes
        source = Image.new("RGB", (400, 200), (20, 20, 20))
        gridded = with_coordinate_grid(source)
        self.assertEqual(gridded.size, source.size)
        self.assertEqual(source.getpixel((40, 20)), (20, 20, 20))
        # Vertical grid line at x=100 (round(100 * 399 / 1000) == 40) must differ from background.
        self.assertNotEqual(gridded.getpixel((40, 100)), (20, 20, 20))
        raw = gridded_jpeg_bytes(source)
        decoded = Image.open(BytesIO(raw))
        self.assertEqual(decoded.size, (400, 200))

    def test_api_temperature_zero_and_context_centers_and_detected_controls(self):
        from agent.contracts import Bounds, Observation
        from agent.live_agent import _expand_ui_query
        from providers.base import context_text
        from providers.gemini_provider import GeminiProvider
        from providers.gemini_router import GeminiRouter
        from computer.local_test import decision

        # 1. YouTube Arabic/English aliases without leaking subscribe into unsubscribe.
        self.assertIn("skip ad", _expand_ui_query("تخطي"))
        self.assertIn("seek slider", _expand_ui_query("شريط التقدم"))
        unsub = _expand_ui_query("إلغاء الاشتراك")
        self.assertIn("unsubscribe", unsub)
        self.assertNotIn("subscribe", unsub)

        # 2. Task-agent context_text includes normalized [x, y] centers.
        obs = Observation(1, "YouTube", Bounds(0, 0, 1000, 500), b"", b"", [
            {"id": 0, "name": "Skip", "type": "Button", "x": 800, "y": 400, "rect": (750, 380, 850, 420)},
        ])
        ctx = context_text("click skip", obs, [])
        self.assertIn('"center": [800, 800]', ctx)

        # 3. GeminiProvider and GeminiRouter both pass temperature=0.0.
        answer = decision("done", message="ok")
        stream = Mock()
        stream.__enter__ = Mock(return_value=stream)
        stream.__exit__ = Mock(return_value=False)
        stream.__iter__ = Mock(return_value=iter([
            SimpleNamespace(choices=[SimpleNamespace(delta=SimpleNamespace(content=answer.model_dump_json()), finish_reason="stop")]),
        ]))
        with patch("providers.gemini_provider.OpenAI") as client:
            client.return_value.chat.completions.create.return_value = stream
            GeminiProvider(Settings(), "k").decide("goal", obs, [])
            self.assertEqual(client.return_value.chat.completions.create.call_args.kwargs["temperature"], 0.0)

        vstream = Mock()
        vstream.__enter__ = Mock(return_value=vstream)
        vstream.__exit__ = Mock(return_value=False)
        vstream.__iter__ = Mock(return_value=iter([
            SimpleNamespace(choices=[SimpleNamespace(delta=SimpleNamespace(content='{"completed":true,"reason":"ok"}'), finish_reason="stop")]),
        ]))
        with patch("providers.gemini_router.GeminiProvider") as ptype:
            ptype.return_value.client.chat.completions.create.return_value = vstream
            GeminiRouter(Settings(), "k", lambda _m: None).verify("goal", obs)
            self.assertEqual(ptype.return_value.client.chat.completions.create.call_args.kwargs["temperature"], 0.0)

        # 4. LiveAgent attaches detected_controls with center + element_id after click.
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = Bounds(0, 0, 1000, 500)
        frame = SimpleNamespace(hwnd=0, bounds=bounds, fingerprint=b"a", captured_at=2.0,
                                observation=lambda _with_elements=True: Observation(0, "Desktop", bounds, b"", b"a", []))
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        driver.execute.return_value = 321
        skip_btn = {"id": 0, "name": "Skip", "type": "Button", "x": 810, "y": 370, "rect": (780, 350, 840, 390)}
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=321), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.win.title_of", return_value="YouTube - Chrome"), \
             patch("agent.live_agent.win.cursor", return_value=(810, 370)), \
             patch("agent.live_agent.uia_elements", return_value=[skip_btn]):
            result = agent.handle_tool("act", {"action": "click", "x": 500, "y": 500})
        self.assertTrue(result["ok"])
        self.assertEqual(result["detected_controls"][0],
                         {"element_id": 0, "name": "Skip", "role": "Button", "center": [810, 740]})

    def test_tashkeel_matching_decision_app_guard_and_general_close_app(self):
        from agent.live_agent import _normalize_ui_text, _score_control_match, _expand_ui_query
        # 1. Arabic shadda/tashkeel must normalize cleanly (e.g. YouTube "التخطّي").
        self.assertEqual(_normalize_ui_text("التخطّي"), "التخطي")
        self.assertGreater(_score_control_match("التخطّي", _expand_ui_query("تخطي")), 0)

        # 2. _decision must ignore stray app values on non-app actions like type.
        decision = LiveAgent._decision("type", {"app": "cmd", "text": "dir"})
        self.assertEqual(decision.app, "none")
        self.assertEqual(decision.text, "dir")

        # 3. close_app matches arbitrary visible apps safely without hardcoding.
        drv = desktop_driver.DesktopDriver(Mock())
        drv.control.checkpoint = Mock()
        drv.control.sleep = Mock()
        target = SimpleNamespace(hwnd=77, title="ChatGPT")
        with patch("computer.driver.windows.windows", return_value=[target]), \
             patch("computer.driver.windows.process_name", return_value="chatgpt.exe"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=77), \
             patch("computer.driver.windows.focus") as focus, \
             patch("computer.driver.windows.request_close") as request_close, \
             patch("computer.driver.windows.user.IsWindow", return_value=False):
            self.assertEqual(drv.close_app("chatgpt"), 0)
        focus.assert_called_once_with(77)
        request_close.assert_called_once_with(77)
        with patch("computer.driver.windows.windows", return_value=[target]), \
             patch("computer.driver.windows.process_name", return_value="chatgpt.exe"):
            with self.assertRaises(ValueError):
                drv.close_app("x")

        # 4. cmd launches with CREATE_NEW_CONSOLE.
        with patch("computer.driver.shutil.which", return_value=r"C:\Windows\System32\cmd.exe"), \
             patch("computer.driver.subprocess.Popen") as popen:
            desktop_driver.launch_installed_app("cmd")
        self.assertEqual(popen.call_args.kwargs.get("creationflags"),
                         getattr(__import__("subprocess"), "CREATE_NEW_CONSOLE", 0))

    def test_inspect_zoom_and_content_priority_controls(self):
        from io import BytesIO
        from PIL import Image
        from agent.contracts import Bounds, Observation
        from computer.capture import zoom_region_with_grid

        img = Image.new("RGB", (1000, 500), (20, 20, 20))
        jpeg, region = zoom_region_with_grid(img, 930, 725, 200, 200)
        self.assertEqual(region, [800, 625, 1000, 825])
        decoded = Image.open(BytesIO(jpeg))
        self.assertGreaterEqual(decoded.width, 800)

        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        bounds = Bounds(0, 0, 1000, 500)
        agent.stream = Mock()
        agent.stream.snapshot.return_value = SimpleNamespace(
            hwnd=0, bounds=bounds, image=img, fingerprint=b"a", captured_at=2.0,
            observation=lambda _with_elements=True: Observation(0, "Desktop", bounds, b"", b"a", []))
        inspect_res = agent.handle_tool("inspect", {"x": 930, "y": 725, "width": 200, "height": 200})
        self.assertTrue(inspect_res["ok"])
        self.assertEqual(inspect_res["region_norm"], [800, 625, 1000, 825])
        agent.voice.publish_jpeg.assert_called_once()

        # Chrome-like window with 40 toolbar items + 2 content items must include content items first.
        toolbar = [{"id": i, "name": f"Tab {i}", "type": "Button", "x": 20 + i * 10, "y": 20,
                    "rect": (10, 10, 30, 30)} for i in range(40)]
        content = [{"id": 40, "name": "التخطّي", "type": "Button", "x": 930, "y": 360,
                    "rect": (900, 345, 960, 375)}]
        with patch("agent.live_agent.win.user.GetForegroundWindow", return_value=222), \
             patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.process_id", return_value=os.getpid() + 1), \
             patch("agent.live_agent.uia_elements", return_value=toolbar + content):
            detected = agent._detected_controls_snapshot(
                Observation(0, "Desktop", bounds, b"", b"a", []), preferred_hwnd=222, limit=12)
        self.assertEqual(detected[0]["name"], "التخطّي")

    def test_multi_provider_determinism_and_json_mode_fallback(self):
        import json
        import httpx
        from agent.contracts import Bounds, Observation
        from computer.local_test import decision
        from providers.anthropic_provider import AnthropicProvider
        from providers.chat_compatible import CompatibleChatProvider
        from providers.openai_provider import OpenAIProvider

        obs = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"", b"", [])
        ans = decision("done", message="ok").model_dump_json()

        # 1. Anthropic requests low effort and structured output.
        seen_anthropic = {}
        def handle_anthropic(request):
            seen_anthropic.update(json.loads(request.content))
            sse = (
                'data: {"type":"content_block_delta","delta":{"text":' + json.dumps(ans) + '}}\n\n'
                'data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}\n\n'
            )
            return httpx.Response(200, text=sse)
        with httpx.Client(transport=httpx.MockTransport(handle_anthropic)) as client:
            AnthropicProvider(Settings(endpoint="https://api.anthropic.com/v1", model="claude-sonnet-4-5"),
                              "k", client=client).decide("g", obs, [])
        self.assertEqual(seen_anthropic["output_config"]["effort"], "low")
        self.assertEqual(seen_anthropic["output_config"]["format"]["type"], "json_schema")

        # 2. CompatibleChatProvider sends temperature=0.0 + json_object and falls back cleanly on 400.
        calls = []
        def handle_compat(request):
            body = json.loads(request.content)
            calls.append(body)
            if "response_format" in body:
                return httpx.Response(400, json={"error": "unsupported response_format"})
            return httpx.Response(200, json={"choices": [{"message": {"content": ans}}]})
        compat_settings = Settings(provider="Chat Completions", endpoint="https://example.test/v1",
                                   model="free-model", model_capabilities={"image_input": False, "streaming": False})
        with httpx.Client(transport=httpx.MockTransport(handle_compat)) as client:
            result = CompatibleChatProvider(compat_settings, "k", client=client).decide("g", obs, [])
        self.assertEqual(result.kind, "done")
        self.assertEqual(len(calls), 2)
        self.assertEqual(calls[0]["temperature"], 0.0)
        self.assertEqual(calls[0]["response_format"], {"type": "json_object"})
        self.assertNotIn("response_format", calls[1])

        # 3. OpenAIProvider sets temperature=0.0 for gpt-4o and omits it for gpt-5.4-mini.
        for model_name, expect_temp in (("gpt-4o", True), ("gpt-5.4-mini", False)):
            stream = Mock()
            stream.__enter__ = Mock(return_value=stream)
            stream.__exit__ = Mock(return_value=False)
            stream.__iter__ = Mock(return_value=iter([]))
            stream.get_final_response.return_value = SimpleNamespace(output_parsed=decision("done"))
            with patch("providers.openai_provider.OpenAI") as client:
                client.return_value.responses.stream.return_value = stream
                OpenAIProvider(Settings(model=model_name), "k").decide("g", obs, [])
                kwargs = client.return_value.responses.stream.call_args.kwargs
                if expect_temp:
                    self.assertEqual(kwargs.get("temperature"), 0.0)
                else:
                    self.assertNotIn("temperature", kwargs)


class DiagnosticsTests(unittest.TestCase):
    @unittest.skipUnless(__import__("os").name == "nt", "Lifecycle logging needs msvcrt")
    def test_live_diagnostics_reach_the_application_log(self):
        from app.lifecycle import Lifecycle
        with tempfile.TemporaryDirectory() as folder:
            lifecycle = Lifecycle(directory=folder)
            lifecycle.start()
            logging.getLogger("agent.live_agent").info("action_started probe")
            logging.getLogger("audio.gemini_live").info("tool_requested probe")
            logging.getLogger("computer.driver").info("cursor_takeover probe")
            logging.getLogger("vendor.openskydive.openskydive.live.gemini").info(
                "gemini_live_server_content probe"
            )
            lifecycle.finish()
            text = (lifecycle.directory / "logs" / "application.log").read_text(encoding="utf-8")
        self.assertIn("action_started probe", text)
        self.assertIn("tool_requested probe", text)
        self.assertIn("cursor_takeover probe", text)
        self.assertIn("gemini_live_server_content probe", text)


if __name__ == "__main__":
    unittest.main()
