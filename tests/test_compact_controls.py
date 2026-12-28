"""Tests for compact controls and action review."""
import os
import unittest
from unittest.mock import patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtWidgets import QApplication
from PySide6.QtCore import Qt
from agent.contracts import Bounds, Observation
from agent.validation import requires_approval
from app.settings import Settings, SessionCredentials
from computer.local_test import decision
from ui.main_window import MainWindow
from computer.windows import Window


class ReviewTests(unittest.TestCase):
    def test_routine_and_sensitive_actions(self):
        mode = "Review sensitive actions"
        obs = Observation(1, "Editor", Bounds(0, 0, 100, 100), b"", b"",
                          [{"name": "File"}, {"name": "Send message"}])
        self.assertFalse(requires_approval(decision("open_app", app="notepad"), mode, obs))
        self.assertFalse(requires_approval(decision("type", text="hello"), mode, obs))
        self.assertFalse(requires_approval(decision("click", element_id=0), mode, obs))
        self.assertTrue(requires_approval(decision("click", element_id=1), mode, obs))
        self.assertTrue(requires_approval(decision("click", element_id=-1), mode, obs))
        self.assertTrue(requires_approval(decision("type", text="hello\n"), mode, obs))
        self.assertTrue(requires_approval(decision("key", key="ENTER"), mode, obs))


class CompactTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_compact_and_expand(self):
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            window = MainWindow(Settings(compact_on_start=True), SessionCredentials(), self.app)
            self.assertTrue(window.compact)
            self.assertFalse(window.main.isVisible())
            window.toggle_compact(animate=False, persist=False)
            self.assertFalse(window.compact)
            window.quitting = True
            window.close()

    def test_compact_mode_does_not_force_window_on_top(self):
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            window = MainWindow(Settings(compact_on_start=True, always_on_top=False), SessionCredentials(), self.app)
            self.assertFalse(bool(window.windowFlags() & Qt.WindowType.WindowStaysOnTopHint))
            window.quitting = True
            window.close()

    def test_target_window_is_restored_by_title_and_process(self):
        settings = Settings(compact_on_start=False, target_window_title="Document1 - Word",
                            target_window_process="winword.exe")
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[Window(456, "Document1 - Word")]),
              patch("ui.main_window.process_name", return_value="winword.exe"),
              patch("ui.main_window.title_of", return_value="Document1 - Word"),
              patch.object(Settings, "save")):
            window = MainWindow(settings, SessionCredentials(), self.app)
            self.assertEqual(window.target.currentData(), 456)
            window.quitting = True
            window.close()
