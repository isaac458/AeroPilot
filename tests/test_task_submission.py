"""Focused coverage for typed and spoken task dispatch through the agent."""
import os
import types
import unittest
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtCore import Qt
from PySide6.QtTest import QTest
from PySide6.QtWidgets import QApplication, QPushButton

from ui.main_window import MainWindow
from ui.widgets import Composer


class _Target:
    def __init__(self, value=0):
        self.value = value

    def currentData(self):
        return self.value


class TaskSubmissionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def make_window_harness(self, target=0):
        w = types.SimpleNamespace()
        w.settings = types.SimpleNamespace(
            offline_mode=False, provider="Gemini", gemini_routing=True,
            capture_enabled=True, send_screen=True, role_profiles=[])
        w.credentials = types.SimpleNamespace(get=lambda _settings: "configured")
        w.input = Composer()
        w.target = _Target(target)
        w.attachments = []
        w.active = False
        w.runner = None
        w.history = []
        w.say_calls = []
        w.log_calls = []
        w.say = lambda who, message: w.say_calls.append((who, message))
        w.log = w.log_calls.append
        w.submission_error = lambda message: (w.log(message), w.say("AeroPilot", message))
        w.voice_context = lambda *_args, **_kwargs: None
        w.events = object()
        w.speech = types.SimpleNamespace(stop=Mock())
        w.timeline = types.SimpleNamespace(reset=Mock())
        w.plan_list = types.SimpleNamespace(clear=Mock())
        w.status = types.SimpleNamespace(setText=Mock())
        w.update_controls = Mock()
        w.record_history = Mock()
        w.update_attachment_label = Mock()
        w.submit_message = lambda message, source="text": MainWindow.submit_message(
            w, message, source=source)
        return w

    def submit_with_button(self, w):
        button = QPushButton("Send")
        button.clicked.connect(lambda _checked=False: MainWindow.send(w))
        button.click()
        button.close()

    def test_send_button_starts_agent_once_and_clears_after_dispatch(self):
        w = self.make_window_harness()
        w.input.setPlainText("Perform a multi-step Notepad task.")
        agent = Mock()
        with patch("ui.main_window.Agent", return_value=agent) as factory:
            self.submit_with_button(w)

        factory.assert_called_once_with(w.settings, w.credentials, unittest.mock.ANY)
        agent.start.assert_called_once_with(
            "Perform a multi-step Notepad task.", 0, [], [])
        self.assertEqual(w.input.toPlainText(), "")
        self.assertTrue(w.active)
        self.assertEqual(w.say_calls, [("You", "Perform a multi-step Notepad task.")])
        w.input.close()

    def test_enter_submits_once_through_composer_signal(self):
        w = self.make_window_harness()
        w.input.setPlainText("Ask Gemini to inspect the selected window.")
        w.input.submit.connect(lambda: MainWindow.send(w))
        agent = Mock()
        with patch("ui.main_window.Agent", return_value=agent):
            QTest.keyClick(w.input, Qt.Key.Key_Return)

        agent.start.assert_called_once_with(
            "Ask Gemini to inspect the selected window.", 0, [], [])
        self.assertEqual(w.input.toPlainText(), "")
        w.input.close()

    def test_start_exception_preserves_composer_and_resets_busy_state(self):
        w = self.make_window_harness()
        w.input.setPlainText("Run this task once.")
        agent = Mock()
        agent.start.side_effect = RuntimeError("internal detail")
        with patch("ui.main_window.Agent", return_value=agent):
            self.submit_with_button(w)

        agent.start.assert_called_once()
        self.assertEqual(w.input.toPlainText(), "Run this task once.")
        self.assertFalse(w.active)
        self.assertIsNone(w.runner)
        self.assertEqual(w.say_calls, [("AeroPilot", "Could not start the task (RuntimeError).")])
        w.input.close()

    def test_missing_target_keeps_text_and_shows_actionable_error(self):
        w = self.make_window_harness(target=None)
        w.input.setPlainText("Summarize the selected window.")
        with patch("ui.main_window.Agent") as factory:
            MainWindow.send(w)

        factory.assert_not_called()
        self.assertEqual(w.input.toPlainText(), "Summarize the selected window.")
        self.assertEqual(w.say_calls, [(
            "AeroPilot", "Select a target window or Desktop before starting a task.")])
        self.assertEqual(w.log_calls, ["Select a target window or Desktop before starting a task."])
        w.input.close()

    def test_auto_sent_voice_transcript_bypasses_composer_once(self):
        auto_voice = QPushButton()
        auto_voice.setCheckable(True)
        auto_voice.setChecked(True)
        composer = Composer()
        composer.setPlainText("Keep my typed draft")
        submit = Mock()
        w = types.SimpleNamespace(active=False, auto_voice=auto_voice,
                                  input=composer, submit_message=submit)
        MainWindow.voice_final(w, "افتح المفكرة")
        self.assertEqual(composer.toPlainText(), "Keep my typed draft")
        submit.assert_called_once_with("افتح المفكرة", source="voice")
        composer.close()

    def test_voice_submission_uses_agent_without_clearing_typed_draft(self):
        w = self.make_window_harness()
        w.input.setPlainText("Draft I have not sent")
        agent = Mock()
        with patch("ui.main_window.Agent", return_value=agent):
            MainWindow.submit_message(w, "Do this by voice", source="voice")

        agent.start.assert_called_once_with("Do this by voice", 0, [], [])
        self.assertEqual(w.input.toPlainText(), "Draft I have not sent")
        self.assertEqual(w.say_calls, [("You", "Do this by voice")])
        w.input.close()


if __name__ == "__main__":
    unittest.main()
