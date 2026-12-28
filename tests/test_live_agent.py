import threading
import unittest
import time
from types import SimpleNamespace
from unittest.mock import Mock, patch

from PIL import Image
from PySide6.QtWidgets import QApplication

from agent.control import ReplanRequested
from agent.contracts import Bounds, Observation
from agent.openskydive_bridge import parse_command
from agent.live_agent import LIVE_TOOLS, LiveAgent, _is_blockbench_outliner_heading
from app.settings import Settings


_APP = QApplication.instance() or QApplication([])


class LiveAgentTests(unittest.TestCase):
    def make_agent(self, **settings):
        values = Settings(**{"approval_mode": "Autonomous", **settings})
        with patch("agent.live_agent.DesktopDriver") as driver_type:
            driver = driver_type.return_value
            agent = LiveAgent(values, Mock(), parent=_APP)
        return agent, driver

    @staticmethod
    def source_frame():
        bounds = Bounds(-100, 0, 100, 80)
        return SimpleNamespace(
            image=Image.new("RGB", (100, 80), "white"), bounds=bounds,
            fingerprint=b"screen", captured_at=time.monotonic(), sequence=1,
            observation=lambda with_elements=False: Observation(0, "Desktop", bounds, b"", b"", []),
        )

    def test_declares_live_tool_bridge(self):
        self.assertEqual({tool["name"] for tool in LIVE_TOOLS},
                         {"act", "find", "check", "say", "draw", "task"})
        act = next(tool for tool in LIVE_TOOLS if tool["name"] == "act")
        self.assertIn("lines", act["parameters"]["properties"])
        self.assertEqual(act["parameters"]["properties"]["lines"]["items"]["type"], "string")
        task = next(tool for tool in LIVE_TOOLS if tool["name"] == "task")
        self.assertIn("delegate", task["parameters"]["properties"]["op"]["enum"])
        self.assertIn("long", task["description"])
        self.assertIn("CapCut", task["description"])
        self.assertIn("Blockbench", task["description"])
        self.assertIn("Never use act as a substitute", act["description"])

    def test_complex_creative_request_is_explicitly_delegated_first(self):
        from agent.live_agent import OPEN_SKYDIVE_SYSTEM_INSTRUCTION

        self.assertIn('call task(op="delegate", text=...)', OPEN_SKYDIVE_SYSTEM_INSTRUCTION)
        self.assertIn("new CapCut project", OPEN_SKYDIVE_SYSTEM_INSTRUCTION)
        self.assertIn("Blockbench model", OPEN_SKYDIVE_SYSTEM_INSTRUCTION)
        self.assertIn("After three failed searches", OPEN_SKYDIVE_SYSTEM_INSTRUCTION)

    def test_visual_explanations_are_only_drawn_when_user_asks(self):
        from agent.live_agent import OPEN_SKYDIVE_SYSTEM_INSTRUCTION

        draw_tool = next(tool for tool in LIVE_TOOLS if tool["name"] == "draw")
        self.assertIn("only when the user explicitly asks", draw_tool["description"])
        self.assertIn("Never draw around a routine action", OPEN_SKYDIVE_SYSTEM_INSTRUCTION)

        from vendor.openskydive.openskydive.brain.prompt import system_prompt

        task_prompt = system_prompt(platform="windows", draw=True)
        self.assertIn("only when the user explicitly asks", task_prompt)
        self.assertIn("Never draw before or after a routine action", task_prompt)
        self.assertNotIn("Just before a step the user should see coming", task_prompt)

    def test_blockbench_outliner_heading_is_not_accepted_as_its_menu_button(self):
        heading = {"name": "OUTLINER", "type": "Text"}
        menu_button = {"name": "More options", "type": "Button"}
        self.assertTrue(_is_blockbench_outliner_heading(heading, "Blockbench.exe"))
        self.assertFalse(_is_blockbench_outliner_heading(menu_button, "Blockbench.exe"))
        self.assertFalse(_is_blockbench_outliner_heading(heading, "CapCut.exe"))

    def test_blockbench_task_click_on_outliner_title_is_rejected_with_recovery_hint(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.target_hwnd = 123
        command = parse_command("click 50 30", 100, 80)
        action = {"action": "click", "x": 500, "y": 375}
        target = {"name": "OUTLINER", "names": ["OUTLINER"], "type": "Text"}
        with patch("agent.live_agent.element_at_point", return_value=target), \
             patch("agent.live_agent.win.title_of", return_value="Blockbench"), \
             patch("agent.live_agent.win.process_name", return_value="Blockbench.exe"):
            result = agent._execute_openskydive_command(
                command, action, self.source_frame(), "click 50 30", from_task=True)
        self.assertFalse(result["ok"])
        self.assertIn("heading text", result["error"])
        self.assertIn("three-dot icon", result["error"])
        driver.execute.assert_not_called()

    def test_repeated_failed_find_is_bounded_and_reports_alternative(self):
        agent, _ = self.make_agent(capture_enabled=True, send_screen=True)
        observation = self.source_frame().observation()
        with patch.object(agent, "_consent_blocker", return_value=None), \
             patch.object(agent, "_fresh", return_value=observation), \
             patch.object(agent, "_scan_controls", return_value=(0, [])) as scan, \
             patch.object(agent, "_scan_taskbar_controls", return_value=(0, [])) as taskbar_scan:
            results = [agent._find("Save button") for _ in range(3)]
            self.assertTrue(results[2]["loop_prevented"])
            self.assertIn("three searches", results[2]["error"])
            self.assertFalse(results[2]["found"])

            blocked = agent._find("Save button")

            self.assertTrue(blocked["loop_prevented"])
            self.assertIn("different target", blocked["error"])
            self.assertEqual(scan.call_count, 3)
            self.assertEqual(taskbar_scan.call_count, 3)

            # A different query is allowed to proceed immediately.
            next_target = agent._find("Open button")
            self.assertFalse(next_target["found"])
            self.assertEqual(scan.call_count, 4)

    def test_start_does_not_capture_without_saved_mic_consent(self):
        agent, _ = self.make_agent(send_audio=False)
        agent.credentials.get.return_value = "credential-present"
        with patch("agent.live_agent.DesktopStream") as stream_type, \
             patch("agent.live_agent.InputMonitor") as monitor_type, \
             patch("agent.live_agent.OpenSkydiveVoice") as voice_type:
            with self.assertRaisesRegex(PermissionError, "Microphone sharing is off"):
                agent.start()
        stream_type.assert_not_called()
        monitor_type.assert_not_called()
        voice_type.assert_not_called()

    def test_start_with_consent_starts_capture_and_live_transport_once(self):
        agent, _driver = self.make_agent(capture_enabled=True, send_screen=True,
                                         send_audio=True, audio_device=23)
        agent.credentials.get.return_value = "credential-present"
        stream, monitor, voice = Mock(), Mock(), Mock()
        with patch("agent.live_agent.DesktopStream", return_value=stream) as stream_type, \
             patch("agent.live_agent.InputMonitor", return_value=monitor), \
             patch("agent.live_agent.OpenSkydiveVoice", return_value=voice) as voice_type:
            agent.start()
        stream_type.assert_called_once()
        stream.start.assert_called_once_with(0)
        monitor.start.assert_called_once_with()
        voice_type.assert_called_once()
        self.assertTrue(voice_type.call_args.kwargs["share_screen"])
        self.assertFalse(voice_type.call_args.kwargs["conversation"])
        voice.start.assert_called_once_with("credential-present", continuous=True, device=23)
        with patch("agent.live_agent.threading.Thread"):
            agent.stop()
        voice.stop.assert_called_once_with(cancel=True)
        monitor.stop.assert_called_once_with()

    def test_live_visual_decider_uses_openskydive_streaming_provider_contract(self):
        agent, _driver = self.make_agent(
            provider="Gemini",
            endpoint="https://generativelanguage.googleapis.com/v1beta/openai",
            model="gemini-3.1-flash-lite",
            gemini_routing=False,
        )
        agent.credentials.get.return_value = "placeholder-credential"

        decider = agent._openskydive_decider()

        self.assertEqual(decider.name, "structured:gemini:gemini-3.1-flash-lite")
        self.assertTrue(callable(decider.provider.stream))
        self.assertTrue(decider.provider.supports_images)
        self.assertEqual(
            decider.provider.base_url,
            "https://generativelanguage.googleapis.com/v1beta",
        )
        agent.credentials.get.assert_called_once()

    def test_openskydive_live_command_reaches_native_execution_adapter(self):
        agent, driver = self.make_agent()
        frame = type("CapturedFrame", (), {
            "image": Image.new("RGB", (100, 80), "white"),
            "bounds": Bounds(-100, 0, 100, 80),
            "fingerprint": b"screen",
            "captured_at": time.monotonic(),
            "sequence": 1,
        })()
        agent.stream = Mock()
        agent.stream.snapshot.return_value = frame
        expected = {"ok": True, "engine": "OpenSkydive Executor"}
        with patch.object(agent, "_execute_openskydive_command", return_value=expected) as execute:
            result = agent._execute_openskydive_line("click 25 20")

        self.assertIs(result, expected)
        command, action, captured, raw = execute.call_args.args
        self.assertEqual(command.verb, "click")
        self.assertEqual(action["action"], "click")
        self.assertIs(captured, frame)
        self.assertEqual(raw, "click 25 20")
        driver.execute.assert_not_called()

    def test_native_pointer_path_still_requires_screen_sharing_consent(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=False)
        command = parse_command("click 25 20", 100, 80)
        result = agent._execute_openskydive_command(
            command, {"action": "click", "x": 253, "y": 253}, self.source_frame(), "click 25 20")
        self.assertFalse(result["ok"])
        self.assertIn("send_screen", result["blocked_by"])
        driver.execute.assert_not_called()
        self.assertIsNone(agent._openskydive_executor)

    def test_native_pointer_path_keeps_manual_approval_before_input(self):
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True,
                                        approval_mode="Manual")
        command = parse_command("click 25 20", 100, 80)
        with patch("agent.live_agent.element_at_point", return_value=None), \
             patch.object(agent, "_approve", return_value=False) as approve:
            result = agent._execute_openskydive_command(
                command, {"action": "click", "x": 253, "y": 253}, self.source_frame(), "click 25 20")
        self.assertFalse(result["ok"])
        self.assertEqual(result["error"], "The action was not approved.")
        approve.assert_called_once()
        driver.execute.assert_not_called()
        self.assertIsNone(agent._openskydive_executor)

    def test_open_app_tool_uses_existing_driver_and_checks_window(self):
        agent, driver = self.make_agent()
        driver.execute.return_value = 71
        with patch("agent.live_agent.win.window_available", return_value=True), \
             patch("agent.live_agent.win.title_of", return_value="Untitled - Notepad"):
            result = agent.handle_tool("act", {"action": "open_app", "app": "notepad"})
        driver.execute.assert_called_once()
        self.assertTrue(result["ok"])
        self.assertEqual(result["window"], "Untitled - Notepad")
        self.assertTrue(result["window_exists"])
        self.assertFalse(agent.control.in_action)

    def test_close_app_tool_uses_shared_driver_and_reports_normal_close(self):
        agent, driver = self.make_agent()
        driver.execute.return_value = 0
        with patch("agent.live_agent.win.window_available", return_value=False):
            result = agent.handle_tool("act", {"action": "close_app", "app": "notepad"})
        driver.execute.assert_called_once()
        self.assertEqual(driver.execute.call_args.args[0].kind, "close_app")
        self.assertTrue(result["ok"])
        self.assertTrue(result["closed"])
        self.assertFalse(agent.control.in_action)

    def test_repeated_click_is_blocked_after_two_attempts_without_visual_change(self):
        agent, _ = self.make_agent()
        signature = (420, 510)
        frame = b"same-screen"
        observation = type("Observation", (), {"fingerprint": frame})()
        agent._record_click_result(signature, observation, changed=False)
        with patch("agent.live_agent.region_difference", return_value=0.0):
            self.assertFalse(agent._repeated_click_blocked(signature, observation))
        agent._record_click_result(signature, observation, changed=False)
        with patch("agent.live_agent.region_difference", return_value=0.0):
            self.assertTrue(agent._repeated_click_blocked(signature, observation))

    def test_click_guard_allows_same_location_after_screen_region_changes(self):
        agent, _ = self.make_agent()
        signature = (420, 510)
        agent._record_click_result(signature, type("Observation", (), {"fingerprint": b"before"})(), False)
        with patch("agent.live_agent.region_difference", return_value=0.5):
            self.assertFalse(agent._repeated_click_blocked(
                signature, type("Observation", (), {"fingerprint": b"after"})()))
        self.assertEqual(agent._same_click_count, 0)

    def test_cancelled_direct_tool_wakes_driver_checkpoint(self):
        agent, _ = self.make_agent()
        agent.control.in_action = True
        agent.cancel_tool("call-1")
        self.assertTrue(agent.control.running.is_set())
        self.assertTrue(agent.control.replanning.is_set())
        with self.assertRaises(ReplanRequested):
            agent.control.checkpoint()

    def test_cancelled_tool_reports_failure_and_clears_only_its_replan_flag(self):
        agent, _ = self.make_agent()
        agent.cancel_tool("call-1")
        result = agent.handle_tool("act", {"action": "wait", "seconds": 1})
        self.assertFalse(result["ok"])
        self.assertTrue(result["cancelled"])
        self.assertFalse(agent.control.replanning.is_set())

    def test_voice_pause_resume_and_stop_commands(self):
        agent, driver = self.make_agent()
        agent.voice = Mock()
        agent._heard_text("pause")
        self.assertFalse(agent.control.running.is_set())
        agent._heard_text("resume")
        self.assertTrue(agent.control.running.is_set())
        agent._heard_text("stop")
        self.assertTrue(agent.control.cancelled.is_set())
        driver.release_held.assert_called_once()
        agent.voice.stop.assert_called_once_with(cancel=True)

    def test_silent_live_reply_is_sent_as_a_notice_instead_of_played(self):
        agent, _ = self.make_agent(live_speech_output=False)
        notices = []
        agent.notice.connect(notices.append)
        agent._assistant_text("The desktop action finished.")
        self.assertEqual(notices, ["The desktop action finished."])

    def test_interrupted_direct_action_resumes_after_correction_transcription(self):
        agent, _ = self.make_agent()
        agent._voice_paused = True
        agent.control.pause()
        agent._heard_text("open Notepad")
        self.assertFalse(agent._voice_paused)
        self.assertTrue(agent.control.running.is_set())

    def test_task_agent_receives_shared_desktop_components(self):
        stream, monitor = object(), object()
        agent, driver = self.make_agent(capture_enabled=True, send_screen=True)
        agent.stream, agent.input_monitor = stream, monitor
        observed = {}

        class ImmediateAgent:
            def __init__(self, settings, credentials, events, **kwargs):
                observed.update(kwargs)
                self.events = events
                self.thread = None

            def start(self, goal, hwnd, history, attachments):
                self.events.finished.emit("complete", "done")

        with patch("agent.live_agent.OpenSkydiveTaskAgent", ImmediateAgent):
            result = agent._task({"operation": "delegate", "goal": "Open Notepad"})
        self.assertTrue(result["ok"])
        self.assertIs(observed["host"], agent)
        self.assertIs(observed["host"].control, agent.control)
        self.assertIs(observed["host"].driver, driver)
        self.assertIs(observed["host"].stream, stream)
        self.assertIs(observed["host"].input_monitor, monitor)
        self.assertFalse(agent.task_approved)

    def test_live_stop_records_task_as_stopped_for_upstream_delegation(self):
        agent, driver = self.make_agent()
        finished = threading.Event()
        thread = threading.Thread(target=finished.wait, daemon=True)
        thread.start()

        class Runner:
            def __init__(self):
                self.thread = thread
                self.aborted = threading.Event()

            def abort(self):
                self.aborted.set()
                finished.set()

        agent.task_runner = Runner()
        agent._active_task_id = "task-stop"
        agent._active_task_goal = "Test stop status"
        result = agent.handle_tool("stop", {})
        thread.join(1)

        self.assertTrue(result["ok"])
        self.assertEqual(agent._last_task_result["task_id"], "task-stop")
        self.assertEqual(agent._last_task_result["outcome"], "stopped")
        driver.release_held.assert_called_once_with()


if __name__ == "__main__":
    unittest.main()
