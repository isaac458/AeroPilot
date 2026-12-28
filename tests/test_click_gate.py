"""Offline unit tests for the pre-click verification gate and native UIA actions."""
import json
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, Mock, patch

from agent.click_gate import labels_match, verify_click_target
from computer.accessibility import _try_native_uia_action


class ClickGateTests(unittest.TestCase):
    def test_labels_match_normalizes_bidi_and_arabic_marks(self):
        self.assertTrue(labels_match("تخطي", "\u200fالتخطّي"))
        self.assertTrue(labels_match("Don't Save", "Don't save"))
        self.assertFalse(labels_match("Skip", "Subscribe"))

    def test_rejects_snapshot_mismatch(self):
        res = verify_click_target(expected_snapshot_id=5, current_snapshot_id=6)
        self.assertFalse(res.ok)
        self.assertEqual(res.reason, "snapshot_mismatch")

    def test_rejects_region_change(self):
        before = bytes([0] * (128 * 96))
        after = bytes([255] * (128 * 96))
        res = verify_click_target(
            before_fingerprint=before,
            latest_fingerprint=after,
            target_xy=(500, 500),
            region_threshold=0.14,
        )
        self.assertFalse(res.ok)
        self.assertEqual(res.reason, "region_changed")

    def test_rejects_mismatched_or_missing_element_under_point(self):
        missing = verify_click_target(expected_name="Skip", actual_element=None)
        self.assertFalse(missing.ok)
        self.assertEqual(missing.reason, "element_missing")

        shifted = verify_click_target(
            expected_name="Antigravity",
            actual_element={"name": "Chrome"},
        )
        self.assertFalse(shifted.ok)
        self.assertEqual(shifted.reason, "element_mismatch")

    def test_accepts_matching_target(self):
        same = bytes([10] * (128 * 96))
        res = verify_click_target(
            expected_snapshot_id=3,
            current_snapshot_id=3,
            before_fingerprint=same,
            latest_fingerprint=same,
            target_xy=(400, 300),
            expected_name="تخطي",
            actual_element={"name": "التخطّي"},
        )
        self.assertTrue(res.ok)


class NativeUIAActionTests(unittest.TestCase):
    def test_select_toggle_and_invoke_patterns(self):
        item = Mock()
        self.assertTrue(_try_native_uia_action(item, "ListItem"))
        item.iface_selection_item.Select.assert_called_once()

        checkbox = Mock()
        self.assertTrue(_try_native_uia_action(checkbox, "CheckBox"))
        checkbox.iface_toggle.Toggle.assert_called_once()

        button = Mock()
        self.assertTrue(_try_native_uia_action(button, "Button"))
        button.iface_invoke.Invoke.assert_called_once()


class HybridLiveRoutingTests(unittest.TestCase):
    def test_do_task_correct_and_stop_route_cleanly(self):
        from PySide6.QtWidgets import QApplication
        from agent.live_agent import LiveAgent
        from app.settings import Settings

        app = QApplication.instance() or QApplication([])
        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=app)

        with patch.object(agent, "_start_background_task", return_value={
            "ok": True, "status": "accepted", "task_id": "task-1"
        }) as task_mock:
            res = agent.handle_tool("do_task", {"goal": "Open YouTube and skip the ad"})
        self.assertTrue(res["ok"])
        self.assertEqual(res["status"], "accepted")
        task_mock.assert_called_once_with("Open YouTube and skip the ad")

        runner = Mock()
        runner.thread.is_alive.return_value = True
        runner.aborted.is_set.return_value = False
        agent.task_runner = runner
        agent._active_task_id = "task-1"
        agent._active_task_goal = "Open YouTube and skip the ad"

        # Raw delayed ASR transcript must NOT replan/duplicate the running task.
        agent._heard_text("Open YouTube and skip the ad")
        runner.add_feedback.assert_not_called()

        # Direct mouse/keyboard tools must refuse concurrent execution while task-1 runs.
        blocked_click = agent.handle_tool("click_target", {"target": "Skip"})
        self.assertFalse(blocked_click["ok"])
        self.assertEqual(blocked_click["status"], "busy")
        blocked_act = agent.handle_tool("act", {"action": "open_app", "app": "brave"})
        self.assertFalse(blocked_act["ok"])
        self.assertEqual(blocked_act["status"], "busy")

        corrected = agent.handle_tool("correct", {"text": "Click the second video"})
        self.assertTrue(corrected["ok"])
        runner.add_feedback.assert_called_once_with("Click the second video")

        # stop while a background task is running cancels ONLY the task and keeps Live alive.
        task_stopped = agent.handle_tool("stop", {})
        self.assertTrue(task_stopped["ok"])
        self.assertEqual(task_stopped["status"], "task_stopped")
        runner.abort.assert_called_once()
        self.assertFalse(agent.control.cancelled.is_set())

        # stop when idle ends the Live session cleanly.
        idle_stopped = agent.handle_tool("stop", {})
        self.assertTrue(idle_stopped["ok"])
        self.assertEqual(idle_stopped["status"], "stopped")
        self.assertTrue(agent.control.cancelled.is_set())


class LiveResponsivenessRegressionTests(unittest.TestCase):
    def test_do_task_returns_accepted_immediately_suppresses_duplicates_and_notifies_completion(self):
        import threading
        from concurrent.futures import ThreadPoolExecutor
        from PySide6.QtWidgets import QApplication
        from agent.live_agent import LiveAgent
        from app.settings import Settings

        app = QApplication.instance() or QApplication([])
        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=app)
        agent.voice = Mock()
        started = threading.Event()
        release = threading.Event()
        finished = threading.Event()

        class ThreadedAgent:
            def __init__(self, settings, credentials, events, **kwargs):
                self.events = events
                self.thread = None
                self.aborted = threading.Event()

            def abort(self):
                self.aborted.set()

            def start(self, goal, hwnd, history, attachments):
                def worker():
                    started.set()
                    release.wait(1.0)
                    self.events.finished.emit("complete", "Done cleanly")
                    finished.set()
                self.thread = threading.Thread(target=worker, daemon=True)
                self.thread.start()

        with patch("agent.live_agent.OpenSkydiveTaskAgent", ThreadedAgent), \
             patch.object(agent, "_get_shared_planner", return_value=None):
            with ThreadPoolExecutor(max_workers=1) as pool:
                future = pool.submit(agent.handle_tool, "do_task", {"goal": "Click Skip Ad"})
                result = future.result(timeout=2.0)
                self.assertTrue(started.wait(1.0))
                dup = agent.handle_tool("do_task", {"goal": "Click Skip Ad"})
                busy = agent.handle_tool("do_task", {"goal": "Open Notepad instead"})
                release.set()
                self.assertTrue(finished.wait(2.0))
        self.assertTrue(result["ok"])
        self.assertEqual(result["status"], "accepted")
        self.assertEqual(result["task_id"], "task-1")
        self.assertTrue(dup["ok"])
        self.assertEqual(dup["status"], "already_running")
        self.assertFalse(busy["ok"])
        self.assertEqual(busy["status"], "busy")
        self.assertIsNone(agent.task_runner)
        agent.voice.context.assert_called_once()
        self.assertIn("complete", agent.voice.context.call_args.args[0])

    def test_cancel_tool_aborts_do_task_without_stopping_live_session(self):
        import threading
        import time
        from PySide6.QtWidgets import QApplication
        from agent.live_agent import LiveAgent
        from app.settings import Settings

        app = QApplication.instance() or QApplication([])
        with patch("agent.live_agent.DesktopDriver"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                              Mock(), parent=app)
        agent.voice = Mock()
        started = threading.Event()
        done = threading.Event()

        class BlockingAgent:
            def __init__(self, settings, credentials, events, **kwargs):
                self.events = events
                self.control = kwargs["host"].control
                self.aborted = threading.Event()
                self.thread = None

            def abort(self):
                self.aborted.set()
                self.control.replanning.set()
                self.control.running.set()

            def start(self, goal, hwnd, history, attachments):
                def worker():
                    started.set()
                    while not (self.control.cancelled.is_set() or self.aborted.is_set()):
                        time.sleep(0.01)
                    self.events.finished.emit("stopped", "Task stopped.")
                    done.set()
                self.thread = threading.Thread(target=worker, daemon=True)
                self.thread.start()

        with patch("agent.live_agent.OpenSkydiveTaskAgent", BlockingAgent), \
             patch.object(agent, "_get_shared_planner", return_value=None):
            res = agent.handle_tool("do_task", {"goal": "Open something"})
            self.assertEqual(res["status"], "accepted")
            self.assertTrue(started.wait(1.0))
            agent.cancel_tool("fc-cancel-1")
            self.assertTrue(done.wait(2.0))
        self.assertFalse(agent.control.cancelled.is_set())
        self.assertTrue(agent.active)
        self.assertIsNone(agent.task_runner)

    def test_idle_clicks_do_not_pause_live_agent_but_active_task_still_allows_takeover(self):
        from PySide6.QtWidgets import QApplication
        from agent.live_agent import LiveAgent
        from app.settings import Settings

        app = QApplication.instance() or QApplication([])
        with patch("agent.live_agent.DesktopDriver"), \
             patch("agent.live_agent.DesktopStream"), \
             patch("agent.live_agent.InputMonitor"), \
             patch("agent.live_agent.OpenSkydiveVoice"):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True,
                                       send_screen=True, send_audio=True),
                              Mock(), parent=app)
            agent.credentials.get.return_value = "key"
            agent.start()
        self.assertFalse(agent.control.should_takeover_from_hook())
        agent.control.in_action = True
        self.assertTrue(agent.control.should_takeover_from_hook())
        agent.control.in_action = False
        agent.stop()

    def test_desktop_stream_snapshot_wakes_capture_during_quiet_interval(self):
        import time
        from contextlib import nullcontext
        from PIL import Image
        from computer.observation_stream import DesktopStream

        img = Image.new("RGB", (80, 60), "white")
        with patch("computer.observation_stream.grab_image", return_value=((0, 0, 80, 60), img)):
            stream = DesktopStream(80, grabber_factory=lambda: nullcontext(object()), interval_ms=2000)
            stream.start(0)
            try:
                first = stream.snapshot(timeout=2.0)
                started = time.monotonic()
                latest = stream.snapshot(after=first.captured_at + 0.001, timeout=1.0)
                elapsed = time.monotonic() - started
                self.assertGreater(latest.sequence, first.sequence)
                self.assertLess(elapsed, 0.5)
            finally:
                stream.stop()

    def test_observe_image_grounds_foreground_controls_on_desktop_mode(self):
        from PIL import Image
        from agent.contracts import Bounds
        from computer.capture import observe_image

        img = Image.new("RGB", (100, 100), "black")
        fake_controls = [{"id": 0, "name": "Skip", "type": "Button", "x": 50, "y": 50}]
        with patch("computer.windows.user.GetForegroundWindow", return_value=777), \
             patch("computer.windows.process_id", return_value=99999), \
             patch("computer.windows.window_available", return_value=True), \
             patch("computer.windows.windows", return_value=[]), \
             patch("computer.accessibility.elements", return_value=fake_controls) as scan:
            obs = observe_image(0, Bounds(0, 0, 100, 100), img, with_elements=True)
        scan.assert_called_once()
        self.assertEqual(len(obs.elements), 1)
        self.assertEqual(obs.elements[0]["hwnd"], 777)

    def test_maximize_window_resolves_foreground_or_window_id_on_desktop(self):
        from agent.contracts import Bounds, Observation
        from agent.direct_commands import action
        from agent.validation import validate
        from computer.driver import DesktopDriver

        obs = Observation(
            0, "Desktop", Bounds(0, 0, 100, 100), b"", b"", [],
            windows=[{"id": 0, "hwnd": 808, "title": "File Explorer"}],
        )
        validate(action("maximize_window", window_id=0), obs)
        with self.assertRaises(ValueError):
            validate(action("maximize_window", window_id=-1), obs)

        control = Mock()
        driver = DesktopDriver(control)
        with patch("computer.driver.windows.user.IsIconic", return_value=False), \
             patch("computer.driver.windows.user.ShowWindow") as show_win, \
             patch("computer.driver.windows.focus") as focus_win, \
             patch("computer.driver.windows.user.IsZoomed", return_value=True):
            result_hwnd = driver.execute(action("maximize_window", window_id=0), obs)
        self.assertEqual(result_hwnd, 808)
        show_win.assert_called_once_with(808, 3)
        focus_win.assert_called_once_with(808)

    def test_new_tool_call_runs_after_previous_server_cancellation(self):
        import json
        import queue
        import threading
        import time
        from types import SimpleNamespace
        import websocket
        from audio.gemini_live import GeminiLiveVoice
        from audio.voice import VoiceEvents

        sent = []
        executed = []
        first_started = threading.Event()
        release_first = threading.Event()

        class _In:
            def __init__(self, **_):
                pass
            def __enter__(self):
                return self
            def __exit__(self, *_):
                return False

        class _Socket:
            def __init__(self):
                self.frames = queue.Queue()
                self.frames.put({"setupComplete": {}})
                self.frames.put({"toolCall": {"functionCalls": [{"id": "old-1", "name": "do_task", "args": {"goal": "a"}}]}})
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

        sock = _Socket()

        def handler(name, args):
            executed.append((name, args["goal"]))
            if args["goal"] == "a":
                first_started.set()
                release_first.wait(1.0)
            return {"ok": True}

        sd = SimpleNamespace(RawInputStream=_In, RawOutputStream=_In)
        voice = GeminiLiveVoice(
            VoiceEvents(),
            "gemini-live-1",
            tools=[{"name": "do_task", "description": "task", "parameters": {"type": "object"}}],
            tool_handler=handler,
        )
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=sock), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            thread = threading.Thread(target=voice.run, args=("k", 1), daemon=True)
            thread.start()
            self.assertTrue(first_started.wait(2.0))
            sock.frames.put({"toolCallCancellation": {"ids": ["old-1"]}})
            sock.frames.put({"toolCall": {"functionCalls": [{"id": "new-2", "name": "do_task", "args": {"goal": "b"}}]}})
            release_first.set()
            deadline = time.monotonic() + 2.0
            while not any(
                m.get("toolResponse", {}).get("functionResponses", [{}])[0].get("id") == "new-2"
                for m in sent
            ) and time.monotonic() < deadline:
                time.sleep(0.01)
            voice.stop(cancel=True)
            thread.join(2.0)

        new_resp = [
            m["toolResponse"]["functionResponses"][0]["response"]
            for m in sent
            if m.get("toolResponse", {}).get("functionResponses", [{}])[0].get("id") == "new-2"
        ][0]
        self.assertTrue(new_resp["ok"])
        self.assertFalse(new_resp.get("skipped", False))
        self.assertIn(("do_task", "b"), executed)

    def test_batched_steps_schema_and_execution_order(self):
        import json
        from unittest.mock import MagicMock
        from agent.contracts import ActionStep, Bounds, Decision, Observation
        from agent.direct_commands import action
        from agent.orchestrator import Agent
        from app.settings import SessionCredentials, Settings

        batched = Decision(
            kind="click",
            message="Search YouTube",
            plan=["Search"],
            annotation_style="box",
            annotations=[],
            x=0,
            y=0,
            x2=0,
            y2=0,
            element_id=0,
            window_id=-1,
            text="",
            key=None,
            app="none",
            amount=0,
            steps=[
                ActionStep(kind="click", element_id=0),
                ActionStep(kind="type", element_id=0, text="youtube.com"),
                ActionStep(kind="key", key="ENTER"),
            ],
        )
        schema = Decision.structured_json_schema()
        self.assertNotIn("$defs", schema)
        self.assertNotIn("$ref", json.dumps(schema))
        self.assertEqual([s.kind for s in batched.action_steps()], ["click", "type", "key"])

        before_fp = bytes([1] * (128 * 96))
        after_fp = bytes([200] * (128 * 96))
        obs = Observation(
            1, "Chrome", Bounds(0, 0, 1000, 600), b"img", before_fp,
            [{"id": 0, "name": "Address bar", "type": "Edit", "x": 400, "y": 50}],
        )
        after_obs = Observation(1, "YouTube", Bounds(0, 0, 1000, 600), b"img2", after_fp, [])
        f1 = MagicMock()
        f1.bounds, f1.fingerprint = obs.bounds, obs.fingerprint
        f1.observation.return_value = obs
        f2 = MagicMock()
        f2.bounds, f2.fingerprint = after_obs.bounds, after_obs.fingerprint
        f2.observation.return_value = after_obs

        events, planning, provider, driver, stream = (MagicMock() for _ in range(5))
        planning.create.return_value = provider
        provider.decide.side_effect = [batched, action("done", message="Opened YouTube")]
        driver.execute.return_value = 1
        stream.snapshot.side_effect = [f1, f1, f2, f2]

        agent = Agent(
            Settings(capture_enabled=True, send_screen=True, gemini_routing=False, approval_mode="Autonomous"),
            SessionCredentials(),
            events,
            planning,
        )
        agent.control.sleep = lambda _s: None
        with patch("agent.orchestrator.DesktopDriver", return_value=driver), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.InputMonitor"), \
             patch("agent.orchestrator.element_at_point", return_value={"name": "Address bar", "names": ["Address bar"]}), \
             patch("agent.orchestrator.windows.focus"), \
             patch("agent.orchestrator.windows.user.GetForegroundWindow", return_value=1):
            agent.run("Open YouTube", 1, [], [])
        self.assertEqual([c.args[0].kind for c in driver.execute.call_args_list], ["click", "type", "key"])
        self.assertEqual(provider.decide.call_count, 2)

    def test_gate_ancestor_names_and_dom_bridge_and_ocr_worker(self):
        import json
        from PIL import Image
        from agent.contracts import Bounds
        from computer.browser_bridge import BrowserBridge
        from computer.ocr import LocalOcrWorker

        # Ancestor list allows parent ListItem match for nested child element while rejecting unrelated rows.
        ok = verify_click_target(
            expected_name="(1276) Abulsadiq - ابو الصادق",
            actual_element={"name": "YouTube", "names": ["YouTube", "(1276) Abulsadiq - ابو الصادق"]},
        )
        self.assertTrue(ok.ok)
        bad = verify_click_target(
            expected_name="Antigravity",
            actual_element={"name": "Icon", "names": ["Icon", "Google Chrome"]},
        )
        self.assertFalse(bad.ok)
        self.assertEqual(bad.reason, "element_mismatch")

        # Loopback DOM bridge filters by bounds cleanly without network side effects.
        bridge = BrowserBridge(port=0)
        self.assertTrue(bridge.update_snapshot({
            "url": "https://www.youtube.com/",
            "title": "YouTube",
            "elements": [
                {"name": "Skip", "type": "Button", "x": 850, "y": 420, "rect": [820, 405, 880, 435]},
                {"name": "Offscreen", "type": "Button", "x": 2000, "y": 420},
            ],
        }))
        dom = bridge.current_elements(bounds=Bounds(0, 0, 1366, 768))
        self.assertEqual(len(dom), 1)
        self.assertEqual(dom[0]["name"], "Skip")
        self.assertEqual(dom[0]["source"], "dom")

        # LocalOcrWorker decodes mocked WinRT JSON into scaled desktop elements without disk writes.
        worker = LocalOcrWorker()
        worker._disabled = False
        fake_proc = Mock()
        fake_proc.poll.return_value = None
        fake_proc.stdin = Mock()
        fake_proc.stdout = Mock()
        fake_proc.stdout.readline.return_value = json.dumps([{"text": "تخطي", "rect": [80, 70, 95, 75]}]) + "\n"
        worker._proc = fake_proc
        img = Image.new("RGB", (100, 100), "black")
        items = worker.recognize(img, Bounds(0, 0, 1000, 500))
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0]["name"], "تخطي")
        self.assertEqual(items[0]["source"], "ocr")
        self.assertGreater(items[0]["x"], 800)

    def test_no_upscale_1366_and_content_uia_priority_and_frame_reuse(self):
        from PIL import Image
        from agent.contracts import Bounds
        from computer.capture import _collect_controls, grab_image

        class FakeGrabber:
            monitors = [{"left": 0, "top": 0, "width": 1366, "height": 768}]

            @staticmethod
            def grab(_box):
                raw = bytes([0, 0, 0, 255] * (1366 * 768))
                return type("Shot", (), {"size": (1366, 768), "bgra": raw})()

        bounds, img = grab_image(FakeGrabber(), 0, 1400, fast=True)
        self.assertEqual(bounds, Bounds(0, 0, 1366, 768))
        self.assertEqual(img.size, (1366, 768))

        chrome_toolbar = [
            {"id": i, "name": f"Bookmark {i}", "type": "Button", "x": 20 + i * 10, "y": 40}
            for i in range(90)
        ]
        page_controls = [
            {"id": 90, "name": "تخطي الإعلان", "type": "Button", "x": 920, "y": 540},
        ]
        with patch("computer.accessibility.elements", return_value=chrome_toolbar + page_controls), \
             patch("computer.windows.process_name", return_value="chrome.exe"):
            selected = _collect_controls(123, Bounds(0, 0, 1366, 768), img, ocr_fallback=False)
        self.assertEqual(selected[0]["name"], "تخطي الإعلان")

    def test_app_notes_matching_persistence_and_secret_rejection(self):
        import tempfile
        from pathlib import Path
        from computer.app_notes import load_custom_notes, note_for_context, save_custom_note

        with tempfile.TemporaryDirectory() as tmp:
            notes_file = Path(tmp) / "app-notes.json"
            yt_hint = note_for_context(
                window_title="YouTube - Google Chrome",
                process_name="chrome.exe",
                path=notes_file,
            )
            self.assertIn("YouTube:", yt_hint)
            self.assertNotIn("Browser:", yt_hint)

            saved = save_custom_note("Blockbench", "استخدم أدوات التحريك ثم التصدير", path=notes_file)
            self.assertIn("التصدير", saved)
            rows = load_custom_notes(notes_file)
            self.assertEqual(len(rows), 1)
            self.assertEqual(rows[0]["app"], "Blockbench")

            bb_hint = note_for_context(window_title="Blockbench", process_name="blockbench.exe", path=notes_file)
            self.assertIn("استخدم أدوات التحريك", bb_hint)
            self.assertIn("Blockbench:", bb_hint)

            for bad_note in (
                "my password is secret123",
                "use api key ABCDEF12345",
                "sk-proj-ABCDEFGHIJKLMNOPQRSTUVWXYZ12345",
            ):
                with self.assertRaises(ValueError):
                    save_custom_note("Chrome", bad_note, path=notes_file)

    def test_target_resolver_bilingual_ordinals_ambiguity_and_ocr(self):
        from PIL import Image
        from agent.contracts import Bounds, Observation
        from computer.target_resolver import resolve_target

        bounds = Bounds(0, 0, 1000, 600)
        obs = Observation(
            1,
            "YouTube - Google Chrome",
            bounds,
            b"",
            b"",
            [
                {"id": 0, "name": "Skip Ad", "type": "Button", "x": 850, "y": 420, "source": "dom"},
                {"id": 1, "name": "Subscribe", "type": "Button", "x": 200, "y": 500, "source": "dom"},
                {"id": 2, "name": "Subscribe", "type": "Button", "x": 750, "y": 500, "source": "dom"},
                {"id": 3, "name": "فيديو الأول", "type": "Hyperlink", "x": 150, "y": 150, "source": "dom"},
                {"id": 4, "name": "فيديو الثاني", "type": "Hyperlink", "x": 150, "y": 260, "source": "dom"},
                {"id": 5, "name": "فيديو الثالث", "type": "Hyperlink", "x": 150, "y": 370, "source": "dom"},
            ],
        )
        skip_match = resolve_target("تخطي الإعلان", obs, use_ocr=False)
        self.assertEqual(skip_match.status, "matched")
        self.assertEqual(skip_match.via, "dom")
        self.assertEqual(skip_match.element["id"], 0)
        self.assertEqual((skip_match.x_norm, skip_match.y_norm), (850, 700))

        ordinal_match = resolve_target("ثاني فيديو", obs, use_ocr=False)
        self.assertEqual(ordinal_match.status, "matched")
        self.assertEqual(ordinal_match.element["id"], 4)

        ambig = resolve_target("Subscribe", obs, use_ocr=False)
        self.assertEqual(ambig.status, "ambiguous")
        self.assertIsNone(ambig.element)
        self.assertGreaterEqual(len(ambig.candidates), 2)

        img = Image.new("RGB", (100, 60), "black")
        with patch("computer.target_resolver.ocr_elements",
                   return_value=[{"id": -1, "name": "تخطي الإعلان", "type": "OCR", "x": 900, "y": 540, "source": "ocr"}]):
            ocr_match = resolve_target(
                "تخطي الإعلان",
                Observation(1, "Video Player", bounds, b"", b"", []),
                image=img,
                use_ocr=True,
            )
        self.assertEqual(ocr_match.status, "matched")
        self.assertEqual(ocr_match.via, "ocr")
        self.assertEqual((ocr_match.x_norm, ocr_match.y_norm), (900, 900))

    def test_line_dsl_reasoning_options_openrouter_azure_and_streaming_inspect(self):
        from unittest.mock import MagicMock
        from PIL import Image
        from agent.contracts import Bounds, Decision, Observation
        from agent.line_dsl import compact_elements_text, iter_stream_lines, parse_command_line
        from agent.orchestrator import Agent
        from app.settings import SessionCredentials, Settings
        from providers.base import default_reasoning_options
        from providers.chat_compatible import CompatibleChatProvider

        lines = list(iter_stream_lines(["click #", "12\ntype #4 \"ابو الصادق\"", "\ninspect 900 540 240 240\ndone \"ok\""]))
        self.assertEqual(len(lines), 4)
        parsed = [parse_command_line(line) for line in lines]
        self.assertEqual([item[1].kind for item in parsed], ["click", "type", "inspect", "done"])
        self.assertEqual(parsed[0][1].element_id, 12)
        self.assertEqual(parsed[1][1].text, "ابو الصادق")
        self.assertEqual((parsed[2][1].x, parsed[2][1].x2, parsed[2][1].y2), (900, 240, 240))

        self.assertEqual(default_reasoning_options("gemini-3.6-flash"), {"reasoning_effort": "low"})
        self.assertEqual(default_reasoning_options("gemini-3.1-flash-lite"), {"reasoning_effort": "minimal"})
        self.assertEqual(default_reasoning_options("gemini-2.5-flash"), {"reasoning_effort": "none"})
        self.assertEqual(default_reasoning_options("openai/gpt-6.1-terra"), {"reasoning_effort": "low"})

        obs = Observation(
            1, "YouTube", Bounds(0, 0, 1000, 600), b"img", bytes([1] * (128 * 96)),
            [{"id": 7, "name": "Skip", "type": "Button", "x": 900, "y": 540, "source": "dom"}],
        )
        compact = compact_elements_text(obs)
        self.assertEqual(len(compact), 1)
        self.assertIn('#7 Button "Skip" [dom] @900,900', compact[0])

        posted_payloads = []

        class _FakeResp:
            status_code = 200
            def raise_for_status(self):
                pass
            def json(self):
                return {"choices": [{"finish_reason": "stop", "message": {
                    "content": '{"kind":"done","message":"ok","plan":[],"annotation_style":"box",'
                               '"annotations":[],"x":0,"y":0,"x2":0,"y2":0,"element_id":-1,"window_id":-1,'
                               '"text":"","key":null,"app":"none","amount":0,"steps":[]}',
                }}]}

        class _FakeHttp:
            def post(self, _url, json=None, headers=None):
                posted_payloads.append(json)
                return _FakeResp()

        chat_provider = CompatibleChatProvider(
            Settings(
                endpoint="https://openrouter.ai/api/v1",
                model="openai/gpt-4o-mini",
                model_capabilities={"streaming": False},
                capture_enabled=True,
                send_screen=True,
            ),
            key="test-key",
            client=_FakeHttp(),
        )
        chat_provider.decide("Test", obs, [])
        self.assertEqual(len(posted_payloads), 1)
        self.assertEqual(posted_payloads[0].get("provider"), {"ignore": ["azure"]})

        seen_attachments = []

        class _FakeStreamProvider:
            supports_line_stream = True
            def __init__(self):
                self.turns = 0
            def decide_stream(self, goal, observation, history, attachments=(), on_line=None, on_message=None, cancel=None):
                self.turns += 1
                seen_attachments.append(list(attachments or ()))
                if self.turns == 1:
                    on_line(("decision", Decision(
                        kind="inspect", message="Zoom on Skip", plan=[], annotation_style="box",
                        annotations=[], x=900, y=900, x2=240, y2=240, element_id=-1, window_id=-1,
                        text="", key=None, app="none", amount=0, steps=[],
                    )))
                else:
                    on_line(("decision", Decision(
                        kind="done", message="Verified zoom", plan=[], annotation_style="box",
                        annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                        text="", key=None, app="none", amount=0, steps=[],
                    )))

        fake_provider = _FakeStreamProvider()
        planning = MagicMock()
        planning.create.return_value = fake_provider
        zoom_img = Image.new("RGB", (400, 300), "navy")
        frame = MagicMock()
        frame.bounds = Bounds(0, 0, 1000, 600)
        frame.fingerprint = bytes([1] * (128 * 96))
        frame.image = zoom_img
        frame.observation.return_value = obs
        stream = MagicMock()
        stream.snapshot.return_value = frame

        events = MagicMock()
        agent = Agent(
            Settings(capture_enabled=True, send_screen=True, approval_mode="Autonomous"),
            SessionCredentials(),
            events,
            planning,
        )
        agent.control.sleep = lambda _s: None
        with patch("agent.orchestrator.DesktopDriver"), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.InputMonitor"), \
             patch("agent.orchestrator.windows.focus"):
            agent.run("Inspect Skip button", 1, [], [])
        events.finished.emit.assert_called_once_with("complete", "Verified zoom")
        self.assertEqual(fake_provider.turns, 2)
        self.assertEqual(len(seen_attachments[0]), 0)
        self.assertEqual(len(seen_attachments[1]), 1)
        self.assertGreater(len(seen_attachments[1][0].jpeg), 0)

    def test_live_agent_semantic_click_type_escalation_and_diff_box(self):
        from unittest.mock import MagicMock
        from PIL import Image, ImageDraw
        from PySide6.QtWidgets import QApplication
        from agent.contracts import Bounds, Observation
        from agent.live_agent import LiveAgent
        from app.settings import Settings
        from computer.capture import diff_box

        a = Image.new("RGB", (200, 200), "black")
        b = Image.new("RGB", (200, 200), "black")
        self.assertEqual(diff_box(a, b), (0.0, None))
        ImageDraw.Draw(b).rectangle((140, 140, 180, 180), fill="white")
        frac, box = diff_box(a, b)
        self.assertGreater(frac, 0.01)
        self.assertIsNotNone(box)

        app = QApplication.instance() or QApplication([])
        driver = Mock()
        driver.execute.return_value = 101
        with patch("agent.live_agent.DesktopDriver", return_value=driver):
            agent = LiveAgent(
                Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True),
                Mock(),
                parent=app,
            )
        agent.voice = Mock()
        bounds = Bounds(0, 0, 1000, 600)
        obs = Observation(
            101, "Chrome", bounds, b"jpg", bytes([5] * (128 * 96)),
            [
                {"id": 3, "name": "تخطي الإعلان", "type": "Button", "x": 860, "y": 420, "source": "dom"},
                {"id": 4, "name": "Search", "type": "Edit", "x": 400, "y": 80, "source": "dom"},
            ],
        )
        frame = MagicMock()
        frame.hwnd = 101
        frame.bounds = bounds
        frame.sequence = 9
        frame.image = Image.new("RGB", (1000, 600), "black")
        frame.fingerprint = bytes([5] * (128 * 96))
        agent.stream = MagicMock()
        agent.stream.snapshot.return_value = frame

        with patch("agent.live_agent.observe_image", return_value=obs), \
             patch("agent.live_agent.element_at_point", return_value={"name": "تخطي الإعلان", "names": ["تخطي الإعلان"]}), \
             patch("agent.live_agent.uia_elements", return_value=[]):
            res = agent.handle_tool("click_target", {"target": "Skip Ad"})
        self.assertTrue(res["ok"])
        self.assertEqual(res["via"], "dom")
        driver.execute.assert_called_once()
        self.assertEqual(driver.execute.call_args.args[0].kind, "click")

        with patch("agent.live_agent.observe_image", return_value=obs), \
             patch.object(agent, "_start_background_task", return_value={"status": "accepted", "task_id": "bg-1"}) as bg:
            missed = agent.handle_tool("click_target", {"target": "Missing Control"})
        self.assertEqual(missed["status"], "accepted")
        bg.assert_called_once()

        with patch("agent.live_agent.observe_image", return_value=obs), \
             patch("agent.live_agent.element_at_point", return_value={"name": "Search", "names": ["Search"]}), \
             patch.object(agent, "_act", return_value={"ok": True}) as act_mock:
            typed = agent.handle_tool("type_target", {"target": "Search", "text": "ابو الصادق", "submit": True})
        self.assertTrue(typed["ok"])
        self.assertTrue(typed["submitted"])
        self.assertEqual([c.args[0]["action"] for c in act_mock.call_args_list], ["type", "key"])

    def test_youtube_dom_gate_ignores_overlay_badge_and_router_escalates_on_rejection(self):
        from agent.contracts import Bounds, Observation
        from agent.direct_commands import action
        from agent.orchestrator import Agent
        from app.settings import SessionCredentials, Settings
        from computer.browser_bridge import SHARED_BRIDGE
        from providers.gemini_router import GeminiRouter

        bounds = Bounds(0, 0, 1000, 600)
        obs = Observation(
            1, "YouTube", bounds, b"", bytes([2] * (128 * 96)),
            [{"id": 0, "name": "أبو الصادق", "type": "Hyperlink", "x": 300, "y": 400, "source": "dom"}],
        )
        fresh = Mock()
        fresh.bounds = bounds
        fresh.fingerprint = bytes([2] * (128 * 96))
        stream = Mock()
        stream.snapshot.return_value = fresh

        agent = Agent(Settings(capture_enabled=True, send_screen=True), SessionCredentials(), Mock())
        SHARED_BRIDGE.update_snapshot({
            "url": "https://www.youtube.com",
            "title": "YouTube",
            "elements": [{"name": "أبو الصادق", "type": "Hyperlink", "x": 305, "y": 402}],
        })
        try:
            with patch("agent.orchestrator.element_at_point",
                       return_value={"name": "لم تتمّ مشاهدتها", "names": ["لم تتمّ مشاهدتها"]}):
                ok, msg = agent._verify_action_gate(action("click", element_id=0), obs, stream, is_first=True)
            self.assertTrue(ok, msg)
        finally:
            SHARED_BRIDGE._snapshot = None

        with patch("providers.gemini_router.GeminiProvider") as prov_cls:
            prov = prov_cls.return_value
            prov.decide_stream_for.return_value = []
            router = GeminiRouter(Settings(), "key", lambda _m: None)
            router.decide_stream(
                "افتح كروم", obs,
                ["Pre-click gate rejected (element_mismatch): ... Re-observe before clicking."],
            )
            self.assertEqual(prov.decide_stream_for.call_args.args[0], router.settings.gemini_reasoning_model)

    def test_ocr_worker_recovers_from_decode_error_without_deadlock(self):
        from PIL import Image
        from agent.contracts import Bounds
        from computer.ocr import LocalOcrWorker

        worker = LocalOcrWorker()
        worker._disabled = False
        bad_proc = Mock()
        bad_proc.poll.return_value = None
        bad_proc.stdin = Mock()
        bad_proc.stdout = Mock()
        bad_proc.stdout.readline.side_effect = UnicodeDecodeError("utf-8", b"\xae", 0, 1, "invalid")
        worker._proc = bad_proc

        img = Image.new("RGB", (64, 64), "black")
        self.assertEqual(worker.recognize(img, Bounds(0, 0, 64, 64)), [])
        bad_proc.kill.assert_called()

        good_proc = Mock()
        good_proc.poll.return_value = None
        good_proc.stdin = Mock()
        good_proc.stdout = Mock()
        good_proc.stdout.readline.return_value = json.dumps([{"text": "Downloads", "rect": [5, 5, 45, 20]}]) + "\n"
        worker._proc = good_proc
        items = worker.recognize(img, Bounds(0, 0, 64, 64))
        self.assertEqual([i["name"] for i in items], ["Downloads"])

    def test_passive_overlay_bypass_taskbar_fallback_and_router_fast_fallback(self):
        from PIL import Image
        from PySide6.QtWidgets import QApplication
        from agent.contracts import Bounds, Observation
        from agent.live_agent import LiveAgent
        from app.settings import Settings
        from computer.accessibility import element_at_point, is_passive_overlay_element
        from computer.capture import _collect_controls
        from providers.gemini_router import GeminiRouter

        self.assertTrue(is_passive_overlay_element({"name": "NVIDIA GeForce Overlay", "names": ["NVIDIA GeForce Overlay"]}))
        self.assertFalse(is_passive_overlay_element({"name": "Brave", "names": ["Brave"]}))

        bounds = Bounds(0, 0, 1366, 768)
        with patch("computer.windows.user.GetForegroundWindow", return_value=222), \
             patch("computer.windows.process_id", return_value=99999), \
             patch("computer.windows.window_available", return_value=True), \
             patch("computer.capture.title_of", return_value="Program Manager"), \
             patch("computer.windows.process_name", return_value="explorer.exe"), \
             patch("computer.accessibility.taskbar_hwnd", return_value=333), \
             patch("computer.accessibility.elements", return_value=[
                 {"id": 0, "name": "Brave", "type": "Button", "x": 400, "y": 750, "rect": (380, 738, 420, 768)}
             ]) as els_mock:
            controls = _collect_controls(0, bounds, None, ocr_fallback=False)
        self.assertEqual(len(controls), 1)
        self.assertEqual(controls[0]["name"], "Brave")
        els_mock.assert_called_once()

        # element_at_point skips passive overlay and returns underlying element
        fake_item = Mock()
        fake_item.CachedName = "NVIDIA GeForce Overlay"
        fake_item.CachedControlType = 50032
        fake_item.CachedProcessId = 0
        fake_item.CachedBoundingRectangle = SimpleNamespace(left=0, top=0, right=1366, bottom=768)
        fake_uia = Mock()
        fake_uia.ElementFromPointBuildCache.return_value = fake_item
        fake_uia.ControlViewWalker.GetParentElement.return_value = None
        with patch("computer.accessibility._uia_context", return_value=(Mock(), fake_uia, Mock(), Mock(), {50032: "Window"})), \
             patch("computer.accessibility.underlying_element_at_point", return_value={"name": "Brave", "names": ["Brave"]}) as under:
            hit = element_at_point(400, 750)
        under.assert_called_once_with(400, 750)
        self.assertEqual(hit["name"], "Brave")

        # LiveAgent click_target resolves taskbar item cleanly without invoking OCR
        app = QApplication.instance() or QApplication([])
        driver = Mock()
        with patch("agent.live_agent.DesktopDriver", return_value=driver):
            agent = LiveAgent(Settings(approval_mode="Autonomous", capture_enabled=True, send_screen=True), Mock(), parent=app)
        frame = SimpleNamespace(hwnd=0, bounds=bounds, sequence=1, image=Image.new("RGB", (200, 120), "black"),
                                fingerprint=bytes([1] * (128 * 96)), captured_at=1.0)
        agent.stream = MagicMock()
        agent.stream.snapshot.return_value = frame
        fg_obs = Observation(0, "Desktop", bounds, b"", frame.fingerprint, [{"id": 0, "name": "Other", "type": "Button", "x": 100, "y": 100, "hwnd": 55}])
        with patch("agent.live_agent.observe_image", return_value=fg_obs), \
             patch.object(agent, "_scan_taskbar_controls", return_value=(333, [{"id": 0, "name": "Chrome", "type": "Button", "x": 500, "y": 750, "hwnd": 333}])), \
             patch("agent.live_agent.element_at_point", return_value={"name": "Chrome", "names": ["Chrome"]}), \
             patch("computer.target_resolver.ocr_elements") as ocr_mock:
            res = agent.handle_tool("click_target", {"target": "Chrome"})
        self.assertTrue(res["ok"])
        ocr_mock.assert_not_called()

        # GeminiRouter.decide_stream falls back from timed-out reasoning model to fast model
        with patch("providers.gemini_router.GeminiProvider") as prov_cls:
            prov = prov_cls.return_value
            prov.decide_stream_for.side_effect = [TimeoutError("timed out"), []]
            router = GeminiRouter(Settings(), "key", lambda _m: None)
            router.decide_stream(
                "افتح كروم", fg_obs,
                ["Pre-click gate rejected (element_mismatch): ... Re-observe before clicking."],
            )
            self.assertEqual(prov.decide_stream_for.call_count, 2)
            self.assertEqual(prov.decide_stream_for.call_args_list[0].args[0], router.settings.gemini_reasoning_model)
            self.assertEqual(prov.decide_stream_for.call_args_list[1].args[0], router.settings.model)

    def test_live_spoken_promise_without_tool_sends_correction_nudge_and_skips_plain_qa(self):
        import queue
        import threading
        import time
        from types import SimpleNamespace
        import websocket
        from PySide6.QtWidgets import QApplication
        from audio.gemini_live import GeminiLiveVoice
        from audio.voice import VoiceEvents

        _ = QApplication.instance() or QApplication([])

        class _Stream:
            def __init__(self, **kwargs): pass
            def __enter__(self): return self
            def __exit__(self, *_): return False

        class _Socket:
            def __init__(self, frames):
                self.frames = queue.Queue()
                for f in frames:
                    self.frames.put(f)
                self.sent = []
            def settimeout(self, _): pass
            def send(self, value): self.sent.append(json.loads(value))
            def recv_data(self, control_frame=True):
                try:
                    val = self.frames.get(timeout=0.03)
                except queue.Empty:
                    raise websocket.WebSocketTimeoutException()
                return websocket.ABNF.OPCODE_TEXT, json.dumps(val).encode()
            def close(self, **_): pass

        socket = _Socket([
            {"setupComplete": {}},
            {"serverContent": {
                "inputTranscription": {"text": "اضغط على تخطي", "finished": True},
                "outputTranscription": {"text": "حاضر، سأنقر على زر التخطي الآن."},
                "turnComplete": True,
            }},
        ])
        started = threading.Event()

        class _In(_Stream):
            def __enter__(self):
                started.set()
                return self

        sd = SimpleNamespace(RawInputStream=lambda **kw: _In(**kw), RawOutputStream=_Stream)
        voice = GeminiLiveVoice(
            VoiceEvents(), "gemini-live-1", conversation=False,
            tools=[{"name": "click_target", "description": "click", "parameters": {"type": "object"}}],
            tool_handler=lambda *_: {"ok": True},
        )
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=socket), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": sd}):
            th = threading.Thread(target=voice.run, args=("secret", 1), daemon=True)
            th.start()
            self.assertTrue(started.wait(2), f"voice failed to start: {voice.last_error}")
            deadline = time.monotonic() + 2
            while not any("System correction" in str(m.get("realtimeInput", {}).get("text", ""))
                          for m in socket.sent) and time.monotonic() < deadline:
                time.sleep(0.02)
            voice.stop(cancel=True)
            th.join(2)
        self.assertTrue(any("System correction" in str(m.get("realtimeInput", {}).get("text", ""))
                            for m in socket.sent))

        # Plain Q&A reply without action promise or action intent does NOT send a correction nudge.
        qa_socket = _Socket([
            {"setupComplete": {}},
            {"serverContent": {
                "inputTranscription": {"text": "كم الساعة الآن", "finished": True},
                "outputTranscription": {"text": "الساعة الثانية ظهراً."},
                "turnComplete": True,
            }},
        ])
        qa_started = threading.Event()
        qa_replies = []
        qa_events = VoiceEvents()
        qa_events.assistant_text.connect(qa_replies.append)

        class _QaIn(_Stream):
            def __enter__(self):
                qa_started.set()
                return self

        qa_sd = SimpleNamespace(RawInputStream=lambda **kw: _QaIn(**kw), RawOutputStream=_Stream)
        qa_voice = GeminiLiveVoice(
            qa_events, "gemini-live-1", conversation=False,
            tools=[{"name": "click_target", "description": "click", "parameters": {"type": "object"}}],
            tool_handler=lambda *_: {"ok": True},
        )
        with patch("audio.gemini_live.input_config", return_value=(1, 16000)), \
             patch("audio.gemini_live.websocket.create_connection", return_value=qa_socket), \
             patch("audio.gemini_live.AudioPlayback"), \
             patch.dict("sys.modules", {"sounddevice": qa_sd}):
            th2 = threading.Thread(target=qa_voice.run, args=("secret", 1), daemon=True)
            th2.start()
            self.assertTrue(qa_started.wait(2), f"qa_voice failed: {qa_voice.last_error}")
            deadline = time.monotonic() + 1.5
            while not qa_replies and time.monotonic() < deadline:
                time.sleep(0.02)
            time.sleep(0.1)
            qa_voice.stop(cancel=True)
            th2.join(2)
        self.assertFalse(any("System correction" in str(m.get("realtimeInput", {}).get("text", ""))
                             for m in qa_socket.sent))


if __name__ == "__main__":
    unittest.main()
