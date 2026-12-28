import os
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtWidgets import QApplication

from agent import mcp_runtime
from app.settings import Settings
from ui.settings_dialog import SettingsDialog


class V29Tests(unittest.TestCase):
    def test_old_limits_are_raised_and_scope_is_desktop(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "s.json"
            path.write_text('{"max_steps":20,"image_width":1400,"observation_scope":"window"}', encoding="utf-8")
            loaded = Settings.load(path)
        self.assertEqual((loaded.max_steps, loaded.image_width, loaded.observation_scope), (40, 1920, "desktop"))

    def test_image_width_becomes_a_screenshot_scale(self):
        with patch.object(mcp_runtime, "screen_width", return_value=1920), patch.dict(os.environ):
            mcp_runtime.set_image_width(960)
            self.assertEqual(os.environ["WINDOWS_MCP_SCREENSHOT_SCALE"], "0.500")

    def test_request_rate_waits_and_stop_interrupts(self):
        cancel = threading.Event()
        cancel.set()
        mcp_runtime._SENT.clear()
        mcp_runtime.wait_for_slot(1, cancel)
        with self.assertRaises(mcp_runtime.Cancelled):
            mcp_runtime.wait_for_slot(1, cancel)
        mcp_runtime._SENT.clear()

    def test_capsule_buttons_stay_round_under_the_app_style(self):
        from ui.theme import stylesheet
        from ui.live_window import LiveWindow
        self.app = QApplication.instance() or QApplication([])
        before = self.app.styleSheet()
        self.app.setStyleSheet(stylesheet(Settings()))
        window = LiveWindow(Settings(), Mock(), self.app)
        try:
            window.show()
            self.app.processEvents()
            for button in (window.start_button, window.stop_button):
                self.assertEqual((button.width(), button.height()), (44, 44))
        finally:
            window.close()
            self.app.setStyleSheet(before)

    def test_settings_save_without_a_window_option(self):
        self.app = QApplication.instance() or QApplication([])
        credentials = Mock()
        credentials.get.return_value = ""
        dialog = SettingsDialog(Settings(), credentials, Mock(), 0)
        self.assertFalse(hasattr(dialog, "target_window"))
        dialog.steps.setValue(55)
        dialog.save()
        self.assertEqual(dialog.result_settings.max_steps, 55)
        self.assertEqual(dialog.result_settings.observation_scope, "desktop")


if __name__ == "__main__":
    unittest.main()
