"""Focused Qt regressions for the reorganized AeroPilot shell."""
import os
import sys
import unittest
from unittest.mock import patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtCore import Qt
from PySide6.QtWidgets import QApplication

from app.settings import Settings, SessionCredentials
from ui.main_window import MainWindow


class WorkspaceShellTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def make_window(self):
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            return MainWindow(Settings(approval_mode="Autonomous"), SessionCredentials(), self.app)

    def close_window(self, window):
        window.active = False
        window.quitting = True
        window.stop_task = lambda: None
        window.close()
        self.app.processEvents()

    def test_sidebar_history_and_tools_reuse_existing_interfaces(self):
        window = self.make_window()
        try:
            self.assertEqual(window.nav_panel.width(), 200)
            self.assertEqual(window.side_scroller.width(), 360)
            self.assertEqual(window.body_row.stretch(1), 1)
            self.assertEqual(window.body_row.stretch(2), 0)
            for button in (window.nav_workspace, window.nav_history, window.nav_tools, window.nav_settings):
                self.assertEqual(button.toolButtonStyle(), Qt.ToolButtonStyle.ToolButtonTextOnly)
            self.assertGreater(window.nav_panel.layout().indexOf(window.status),
                               window.nav_panel.layout().indexOf(window.compact_button))
            self.assertTrue(window.control_panel.isHidden())
            self.assertIsNone(window.main.findChild(type(window.view_title), "heading"))
            self.assertEqual(window.chat.welcome_widget.title.text(), "What should we do?")
            self.assertEqual(window.execution_tabs.tabText(0), "Timeline")
            self.assertEqual(window.execution_tabs.tabText(1), "Plan")
            self.assertEqual(window.execution_tabs.tabText(2), "Log")
            window.nav_history.click()
            self.assertIsNotNone(window.history_dialog)
            self.assertIs(window.history_button, window.nav_history)
            menu = window.nav_tools.menu()
            self.assertEqual([item.text() for item in menu.actions()[:3]],
                             ["Local workflow test", "Preview guidance", "Test stop"])
            self.assertEqual(menu.actions()[4].text(), "Voice controls")
            window.toggle_sidebar()
            self.assertEqual(window.nav_panel.width(), 56)
            self.assertEqual(window.nav_history.text(), "")
            window.toggle_sidebar()
            self.assertEqual(window.nav_panel.width(), 200)
        finally:
            self.close_window(window)

    def test_screen_preview_turn_on_uses_existing_checkbox(self):
        settings = Settings(approval_mode="Autonomous", compact_on_start=False, capture_enabled=True,
                            target_window_title="__desktop__", preview=False)
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            window = MainWindow(settings, SessionCredentials(), self.app)
        try:
            self.assertEqual(window.target.currentData(), 0)
            self.assertTrue(window.preview_on_button.isEnabled())
            window.show()
            self.app.processEvents()
            self.assertTrue(window.preview_on_button.isVisible())
            self.assertGreater(window.preview_container.layout().geometry().width(), 0)
            with patch.object(window.preview, "start") as start_preview, patch.object(Settings, "save"):
                window.preview_on_button.click()
                self.assertTrue(window.preview_check.isChecked())
                self.assertTrue(window.preview_overlay.isHidden())
                start_preview.assert_called_once_with(0)
                window.preview_check.setChecked(False)
                self.assertFalse(window.preview_overlay.isHidden())
        finally:
            self.close_window(window)

    def test_task_controls_are_hidden_when_idle_and_grid_aligned_when_active(self):
        window = self.make_window()
        try:
            self.assertTrue(window.control_panel.isHidden())
            grid = window.control_panel.layout().itemAt(0).layout()
            expected = {
                window.resume_button: (0, 0),
                window.pause_button: (0, 1),
                window.takeover_button: (1, 0),
                window.stop_button: (1, 1),
            }
            for button, position in expected.items():
                index = grid.indexOf(button)
                self.assertGreaterEqual(index, 0)
                self.assertEqual(grid.getItemPosition(index)[:2], position)
        finally:
            self.close_window(window)

    def test_composer_shows_only_attachments_and_send_while_voice_controls_remain_available(self):
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            window = MainWindow(Settings(approval_mode="Autonomous", compact_on_start=False),
                                SessionCredentials(), self.app)
        try:
            window.show()
            self.app.processEvents()
            self.assertTrue(window.attach_button.isVisible())
            self.assertTrue(window.send_button.isVisible())
            self.assertTrue(window.mic_button.isVisible())
            self.assertFalse(window.wave.isVisible())
            self.assertFalse(window.voice_mode.isVisible())
            self.assertFalse(window.auto_voice.isVisible())
            self.assertEqual(window.voice_menu.actions()[0].text(), "Start microphone")
            self.assertEqual(window.voice_mode_actions[0].text(), "Push to talk")
            self.assertEqual(window.send_button.text(), "")
            popup_actions = [item.text() for item in window.voice_options_button.menu().actions()
                             if not item.isSeparator()]
            self.assertEqual(popup_actions,
                             ["Push to talk", "Live voice", "Realtime conversation", "Auto-send"])
            window.auto_voice.setEnabled(True)
            window.auto_voice_action.setEnabled(True)
            self.assertTrue(window.auto_voice.isChecked())
            with patch.object(Settings, "save"):
                window.auto_voice_action.trigger()
                self.assertFalse(window.auto_voice.isChecked())
                window.auto_voice_action.trigger()
                self.assertTrue(window.auto_voice.isChecked())
        finally:
            self.close_window(window)

    def test_composer_grows_for_multiple_lines_and_shrinks_again(self):
        window = self.make_window()
        try:
            window.show()
            self.app.processEvents()
            initial = window.input.height()
            window.input.setPlainText("first line\nsecond line\nthird line\nfourth line")
            self.app.processEvents()
            expanded = window.input.height()
            self.assertGreater(expanded, initial)
            window.input.setPlainText("one line")
            self.app.processEvents()
            self.assertLess(window.input.height(), expanded)
            self.assertEqual(window.input.height(), initial)
        finally:
            self.close_window(window)

    def test_unconfigured_microphone_stays_clickable_and_routes_to_voice_settings(self):
        settings = Settings(approval_mode="Autonomous", compact_on_start=False, send_audio=False)
        with (patch.object(MainWindow, "register_stop_hotkey"),
              patch("ui.main_window.windows", return_value=[]),
              patch.object(Settings, "save")):
            window = MainWindow(settings, SessionCredentials(), self.app)
        try:
            self.assertFalse(window.voice_available)
            self.assertTrue(window.mic_button.isEnabled())
            with patch.object(window, "open_voice_settings") as open_voice_settings:
                window.mic_button.click()
                open_voice_settings.assert_called_once_with()
        finally:
            self.close_window(window)

    def test_voice_popup_opens_existing_settings_on_voice_page(self):
        window = self.make_window()
        try:
            item = object()
            with patch("ui.main_window.SettingsDialog") as dialog_type:
                dialog = dialog_type.return_value
                dialog.nav.findItems.return_value = [item]
                dialog.exec.return_value = 0
                window.open_voice_settings()
                dialog.nav.findItems.assert_called_once_with("Voice", Qt.MatchFlag.MatchExactly)
                dialog.nav.setCurrentItem.assert_called_once_with(item)
        finally:
            self.close_window(window)

    def test_waveform_only_appears_for_live_voice_levels(self):
        window = self.make_window()
        try:
            self.assertTrue(window.wave.isHidden())
            window.voice_level(2000)
            self.assertTrue(window.wave.isHidden())
            window.voice_active = True
            window.voice_state = "Listening"
            window.voice_level(2000)
            self.assertFalse(window.wave.isHidden())
            window.reset_waveform()
            self.assertTrue(window.wave.isHidden())
        finally:
            self.close_window(window)

    def test_preview_fullscreen_has_a_visible_exit(self):
        window = self.make_window()
        try:
            window.preview_check.blockSignals(True)
            window.preview_check.setChecked(True)
            window.preview_check.blockSignals(False)
            window.open_preview()
            self.app.processEvents()
            self.assertTrue(window.preview_dialog.isFullScreen())
            self.assertTrue(window.preview_dialog.exit_fullscreen.isVisible())
            window.preview_dialog.exit_fullscreen.click()
            self.app.processEvents()
            self.assertFalse(window.preview_dialog.isFullScreen())
        finally:
            self.close_window(window)

    def test_taskbar_toggle_minimizes_without_stopping_active_task(self):
        window = self.make_window()
        try:
            stopped = []
            window.active = True
            window.runner = object()
            window.stop_task = lambda: stopped.append(True)
            with patch.object(window, "isVisible", return_value=True), \
                 patch.object(window, "isMinimized", return_value=False), \
                 patch.object(window, "isActiveWindow", return_value=True), \
                 patch.object(window, "showMinimized") as minimize:
                window._minimize_after_taskbar_click()
            minimize.assert_called_once_with()
            self.assertTrue(window.active)
            self.assertEqual(stopped, [])
        finally:
            self.close_window(window)

    def test_taskbar_toggle_does_not_minimize_when_not_active(self):
        window = self.make_window()
        try:
            with patch.object(window, "isVisible", return_value=True), \
                 patch.object(window, "isMinimized", return_value=False), \
                 patch.object(window, "isActiveWindow", return_value=False), \
                 patch.object(window, "showMinimized") as minimize:
                window._minimize_after_taskbar_click()
            minimize.assert_not_called()
        finally:
            self.close_window(window)

    @unittest.skipUnless(sys.platform == "win32", "Windows taskbar state is Windows-specific")
    def test_minimize_restore_does_not_stop_active_task_or_lose_maximized_state(self):
        window = self.make_window()
        try:
            window.showMaximized()
            self.app.processEvents()
            self.assertTrue(window.isMaximized())
            self.assertTrue(window.windowFlags() & Qt.WindowType.Window)
            stopped = []
            window.active = True
            window.runner = object()
            window.stop_task = lambda: stopped.append(True)
            window.showMinimized()
            self.app.processEvents()
            self.assertTrue(window.isMinimized())
            self.assertTrue(window.active)
            self.assertEqual(stopped, [])
            window.show_window()
            self.app.processEvents()
            self.assertTrue(window.isMaximized())
            self.assertEqual(stopped, [])
        finally:
            self.close_window(window)


if __name__ == "__main__":
    unittest.main()
