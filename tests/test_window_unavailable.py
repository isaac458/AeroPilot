import os
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from app.settings import Settings, SessionCredentials
from computer.windows import WindowUnavailable, WindowFocusUnavailable, bounds_of, focus, window_available
from computer.observation_stream import DesktopStream
from agent.orchestrator import Agent
from ui.main_window import MainWindow


class WindowUnavailableTests(unittest.TestCase):
    def test_closed_and_minimized_windows(self):
        with patch("computer.windows.user.IsWindow", return_value=False):
            self.assertFalse(window_available(42))
            with self.assertRaisesRegex(WindowUnavailable, "closed"):
                focus(42)
        with patch("computer.windows.user.IsWindow", return_value=True), \
             patch("computer.windows.user.IsIconic", return_value=True):
            self.assertFalse(window_available(42))
            with self.assertRaisesRegex(WindowUnavailable, "minimized"):
                bounds_of(42)

    def test_stream_preserves_window_error(self):
        stream = DesktopStream(100)
        stream.error = WindowUnavailable("The selected window was closed.")
        with self.assertRaises(WindowUnavailable):
            stream.snapshot()

    def test_focus_retries_and_detaches_queues(self):
        with patch("computer.windows.user") as user, patch("computer.windows.kernel") as kernel:
            foreground = [10]
            user.IsWindow.return_value = True
            user.IsIconic.return_value = False
            user.GetForegroundWindow.side_effect = lambda: foreground[0]
            user.GetWindowThreadProcessId.side_effect = lambda hwnd, _: {10: 2, 42: 3}[hwnd]
            user.AttachThreadInput.return_value = True
            kernel.GetCurrentThreadId.return_value = 1
            calls = []
            def activate(hwnd):
                calls.append(hwnd)
                if len(calls) == 2:
                    foreground[0] = hwnd
            user.SetForegroundWindow.side_effect = activate
            focus(42)
            self.assertEqual(foreground[0], 42)
            self.assertEqual([call.args for call in user.AttachThreadInput.call_args_list],
                             [(1, 2, True), (1, 3, True), (1, 3, False), (1, 2, False)])

    def test_focus_failure_is_actionable(self):
        with patch("computer.windows.user") as user, patch("computer.windows.kernel") as kernel, \
             patch("computer.windows.time.sleep"):
            user.IsWindow.return_value = True
            user.IsIconic.return_value = False
            user.GetForegroundWindow.return_value = 10
            user.GetWindowThreadProcessId.return_value = 2
            user.AttachThreadInput.return_value = False
            kernel.GetCurrentThreadId.return_value = 1
            with self.assertRaisesRegex(WindowFocusUnavailable, "Activate it manually"):
                focus(42)

    def test_agent_reports_focus_failure_without_error(self):
        events, planning = MagicMock(), MagicMock()
        agent = Agent(Settings(capture_enabled=True, send_screen=True), SessionCredentials(), events, planning)
        with patch("agent.orchestrator.windows.focus", side_effect=WindowFocusUnavailable("Activate it manually.")):
            agent.run("Describe the window", 42, [], [])
        events.finished.emit.assert_called_once_with("question", "Activate it manually.")
        events.target_lost.emit.assert_not_called()

    def test_agent_requests_new_selection(self):
        events, planning = MagicMock(), MagicMock()
        agent = Agent(Settings(capture_enabled=True, send_screen=True), SessionCredentials(), events, planning)
        with patch("agent.orchestrator.windows.focus", side_effect=WindowUnavailable("Window closed.")):
            agent.run("Describe the screen", 42, [], [])
        events.target_lost.emit.assert_called_once_with(42)
        outcome, message = events.finished.emit.call_args.args
        self.assertEqual(outcome, "question")
        self.assertIn("Select an open window or Desktop", message)

    def test_old_loss_does_not_clear_new_selection(self):
        window = SimpleNamespace(target=MagicMock(), refresh_windows=MagicMock(), log=MagicMock())
        window.target.currentData.return_value = 99
        MainWindow.target_lost(window, 42)
        window.refresh_windows.assert_not_called()
        MainWindow.target_lost(window, 99)
        window.refresh_windows.assert_called_once_with(clear_selection=True)
