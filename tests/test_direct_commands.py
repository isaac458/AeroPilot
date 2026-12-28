"""Tests for explicit local commands without touching the desktop."""
from contextlib import ExitStack
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, Mock, patch

from agent.direct_commands import (
    DirectCommand, parse_direct_command, run_direct, run_direct_open, verified_notepad_result,
)
from agent.orchestrator import Agent
from app.settings import Settings, SessionCredentials


class DirectParsingTests(unittest.TestCase):
    def test_explicit_commands(self):
        cases = {
            "Open Notepad and type hi ishak": DirectCommand("notepad", "hi ishak"),
            "افتح نوت وكتب hi ishak": DirectCommand("notepad", "hi ishak"),
            'Please launch Notepad and write "hello and goodbye"': DirectCommand("notepad", "hello and goodbye"),
            "افتح المفكرة واكتب مرحبا": DirectCommand("notepad", "مرحبا"),
            "افتح النوت": DirectCommand("notepad"),
            "افتح وورد": DirectCommand("word"),
            "START Calculator.": DirectCommand("calculator"),
            "افتح مستكشف الملفات": DirectCommand("explorer"),
        }
        for message, expected in cases.items():
            with self.subTest(message=message):
                self.assertEqual(parse_direct_command(message), expected)

    def test_ambiguous_or_unsupported_commands_use_planner(self):
        for message in (
            "Open Notepad and type hi and save it",
            "Open Notepad and type hi then close it",
            "افتح نوت واكتب مرحبا واحفظ",
            "Open Chrome and type hello",
            "Open Notepad and type hello\nworld",
            "Open Notepad and type " + "a" * 1001,
            "Open Notepad and close it",
            "Summarize the current window",
            "Open a random app",
        ):
            with self.subTest(message=message[:60]):
                self.assertIsNone(parse_direct_command(message))


class DirectExecutionTests(unittest.TestCase):
    def setUp(self):
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.agent = SimpleNamespace(
            control=MagicMock(), events=MagicMock(), approve=MagicMock(return_value=True),
            settings=SimpleNamespace(mouse_speed=50, approval_mode="Review actions"),
        )
        self.agent.control.commit_input.side_effect = lambda operation: operation()
        self.driver = self.stack.enter_context(patch("computer.driver.DesktopDriver")).return_value
        self.driver.wait_for_app.return_value = 123
        self.launch = self.stack.enter_context(patch("computer.driver.launch_app"))
        self.stack.enter_context(patch("computer.windows.windows", return_value=[SimpleNamespace(hwnd=10)]))
        self.process = self.stack.enter_context(patch("computer.windows.process_name", return_value="notepad.exe"))
        self.stack.enter_context(patch("computer.windows.focus"))
        self.foreground = self.stack.enter_context(patch("computer.windows.user.GetForegroundWindow", return_value=123))
        self.editor = self.stack.enter_context(patch("computer.local_test.editor_state"))
        bounds = (0, 0, 100, 100)
        self.editor.side_effect = [("", bounds), ("", bounds), ("hi ishak", bounds)]

    def test_open_and_type_with_review_and_verification(self):
        result = run_direct(self.agent, DirectCommand("notepad", "hi ishak"))
        self.assertEqual(result[0], "complete")
        self.launch.assert_called_once_with("notepad")
        self.driver.wait_for_app.assert_called_once_with("notepad", {10}, require_new=True)
        self.assertEqual(self.agent.approve.call_count, 2)
        decision, target = self.driver.execute.call_args.args
        self.assertEqual((decision.kind, decision.text, target.hwnd), ("type", "hi ishak", 123))

    def test_declining_launch_does_nothing(self):
        self.agent.approve.return_value = False
        self.assertEqual(run_direct(self.agent, DirectCommand("notepad", "hi ishak"))[0], "stopped")
        self.launch.assert_not_called()
        self.driver.execute.assert_not_called()

    def test_declining_text_leaves_window_open(self):
        self.agent.approve.side_effect = [True, False]
        self.assertEqual(run_direct(self.agent, DirectCommand("notepad", "hi ishak"))[0], "stopped")
        self.launch.assert_called_once()
        self.driver.execute.assert_not_called()

    def test_nonblank_editor_is_never_typed_into(self):
        self.editor.side_effect = None
        self.editor.return_value = ("existing text", (0, 0, 100, 100))
        with self.assertRaisesRegex(RuntimeError, "not blank"):
            run_direct(self.agent, DirectCommand("notepad", "hi ishak"))
        self.driver.execute.assert_not_called()

    def test_wrong_process_or_focus_prevents_typing(self):
        self.process.return_value = "other.exe"
        with self.assertRaisesRegex(RuntimeError, "could not be verified"):
            run_direct(self.agent, DirectCommand("notepad", "hi ishak"))
        self.driver.execute.assert_not_called()
        self.process.return_value = "notepad.exe"
        self.foreground.return_value = 456
        with self.assertRaisesRegex(RuntimeError, "lost focus"):
            run_direct(self.agent, DirectCommand("notepad", "hi ishak"))
        self.driver.execute.assert_not_called()

    def test_unverified_result_is_reported(self):
        self.editor.side_effect = [("", (0, 0, 100, 100)), ("", (0, 0, 100, 100)),
                                   ("different", (0, 0, 100, 100))]
        self.assertEqual(run_direct(self.agent, DirectCommand("notepad", "hi ishak"))[0], "question")

    def test_open_only_does_not_inspect_editor(self):
        self.assertEqual(run_direct(self.agent, DirectCommand("calculator"))[0], "complete")
        self.editor.assert_not_called()
        self.driver.execute.assert_not_called()


class DirectOpenFastPathTests(unittest.TestCase):
    def test_single_app_open_launches_and_verifies_window(self):
        control = MagicMock()
        control.commit_input.side_effect = lambda operation: operation()
        settings = Settings(approval_mode="Autonomous")
        approve = Mock(return_value=True)
        with patch("computer.driver.DesktopDriver") as driver_type, \
             patch("computer.driver.launch_app") as launch, \
             patch("computer.windows.windows", return_value=[SimpleNamespace(hwnd=11)]), \
             patch("computer.windows.user.IsWindow", return_value=True):
            driver_type.return_value.wait_for_app.return_value = 22
            outcome, message = run_direct_open(
                control, settings, DirectCommand("notepad"), approve,
            )
        self.assertEqual(outcome, "complete")
        self.assertIn("verified", message)
        launch.assert_called_once_with("notepad")
        driver_type.return_value.wait_for_app.assert_called_once_with(
            "notepad", {11}, require_new=False,
        )
        approve.assert_not_called()
        self.assertFalse(control.in_action)

    def test_app_open_is_not_reported_as_complete_without_a_real_window(self):
        control = MagicMock()
        control.commit_input.side_effect = lambda operation: operation()
        with patch("computer.driver.DesktopDriver") as driver_type, \
             patch("computer.driver.launch_app"), \
             patch("computer.windows.windows", return_value=[]), \
             patch("computer.windows.user.IsWindow", return_value=False):
            driver_type.return_value.wait_for_app.return_value = 0
            with self.assertRaisesRegex(RuntimeError, "window could not be verified"):
                run_direct_open(
                    control, Settings(approval_mode="Autonomous"),
                    DirectCommand("notepad"), Mock(return_value=True),
                )

    def test_manual_mode_still_requires_approval_before_launch(self):
        control = MagicMock()
        approve = Mock(return_value=False)
        with patch("computer.driver.launch_app") as launch:
            outcome, _message = run_direct_open(
                control, Settings(approval_mode="Manual"),
                DirectCommand("notepad"), approve,
            )
        self.assertEqual(outcome, "stopped")
        approve.assert_called_once()
        launch.assert_not_called()


class DirectRoutingTests(unittest.TestCase):
    def test_direct_command_needs_no_provider_or_screen_consent(self):
        settings = Settings(capture_enabled=False, send_screen=False, gemini_routing=False,
                            approval_mode="Autonomous")
        events = MagicMock()
        with patch("agent.orchestrator.InputMonitor") as monitor, \
             patch("agent.orchestrator.run_direct", return_value=("complete", "done")) as direct, \
             patch("agent.orchestrator.create_provider") as provider, \
             patch("agent.orchestrator.DesktopStream") as stream:
            agent = Agent(settings, SessionCredentials(), events)
            agent.run("Open Notepad and type hi ishak", 0, [], ())
        direct.assert_called_once_with(agent, DirectCommand("notepad", "hi ishak"))
        provider.assert_not_called()
        stream.assert_not_called()
        monitor.return_value.stop.assert_called_once()
        events.finished.emit.assert_called_once_with("complete", "done")

    def test_attachments_do_not_use_direct_path(self):
        settings = Settings(capture_enabled=False, send_screen=False)
        events = MagicMock()
        with patch("agent.orchestrator.run_direct") as direct:
            Agent(settings, SessionCredentials(), events).run("Open Notepad", 0, [], (object(),))
        direct.assert_not_called()
        self.assertEqual(events.finished.emit.call_args.args[0], "error")


class VerifiedNotepadTests(unittest.TestCase):
    def test_finishes_only_for_exact_visible_text(self):
        command = DirectCommand("notepad", "hello")
        decision = SimpleNamespace(kind="type", text="hello")
        with patch("computer.windows.process_name", return_value="notepad.exe"), \
             patch("computer.local_test.editor_state", return_value=("hello\r\n", (0, 0, 1, 1))) as editor:
            self.assertTrue(verified_notepad_result(command, decision, 42))
            editor.return_value = ("hello again", (0, 0, 1, 1))
            self.assertFalse(verified_notepad_result(command, decision, 42))
            editor.side_effect = RuntimeError("Unavailable")
            self.assertFalse(verified_notepad_result(command, decision, 42))

    def test_unmatched_requests_keep_planning(self):
        command = DirectCommand("notepad", "hello")
        with patch("computer.local_test.editor_state") as editor:
            self.assertFalse(verified_notepad_result(None, SimpleNamespace(kind="type", text="hello"), 42))
            self.assertFalse(verified_notepad_result(command, SimpleNamespace(kind="type", text="other"), 42))
            self.assertFalse(verified_notepad_result(command, SimpleNamespace(kind="key", text="hello"), 42))
            with patch("computer.windows.process_name", return_value="other.exe"):
                self.assertFalse(verified_notepad_result(command, SimpleNamespace(kind="type", text="hello"), 42))
            editor.assert_not_called()

    def test_planned_typing_finishes_without_another_model_request(self):
        from agent.contracts import Bounds, Observation
        from agent.direct_commands import action
        settings = Settings(capture_enabled=True, send_screen=True, gemini_routing=True,
                            approval_mode="Autonomous")
        events, planning, provider, driver, stream = (MagicMock() for _ in range(5))
        planning.create.return_value = provider
        provider.decide.return_value = action("type", text="hello")
        driver.execute.return_value = 42
        obs = Observation(42, "Notepad", Bounds(0, 0, 100, 100), b"", bytes(128 * 96), [])
        stream.snapshot.return_value.observation.return_value = obs
        stream.snapshot.return_value.bounds = obs.bounds
        stream.snapshot.return_value.fingerprint = obs.fingerprint
        agent = Agent(settings, SessionCredentials(), events, planning)
        agent.approve = MagicMock(return_value=True)
        agent.control.sleep = lambda seconds: None
        with patch("agent.orchestrator.DesktopDriver", return_value=driver), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.InputMonitor"), patch("computer.windows.focus"), \
             patch("computer.windows.user.GetForegroundWindow", return_value=42), \
             patch("computer.windows.process_name", return_value="notepad.exe"), \
             patch("computer.local_test.editor_state", return_value=("hello", (0, 0, 1, 1))):
            agent.run("Open Notepad and type hello", 42, [], [])
        self.assertEqual(provider.decide.call_count, 1)
        self.assertEqual(driver.execute.call_count, 1)
        self.assertEqual(events.finished.emit.call_args.args[0], "complete")
