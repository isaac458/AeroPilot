import os
import unittest
import ctypes
from ctypes import wintypes
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtWidgets import QApplication, QLineEdit, QListWidget, QPushButton, QTextEdit, QToolTip

from app.settings import Settings
from ui.live_window import LiveWindow


_APP = QApplication.instance() or QApplication([])


class LiveWindowTests(unittest.TestCase):
    def make_window(self, settings=None, credentials=None):
        return LiveWindow(settings or Settings(), credentials or Mock(), _APP)

    def test_window_contains_only_logo_start_stop_and_settings_controls(self):
        window = self.make_window()
        try:
            self.assertEqual([button.text() for button in window.findChildren(QPushButton)],
                             ["Start", "Stop"])
            self.assertEqual(window.settings_button.text(), "⌄")
            self.assertEqual(window.mark.accessibleName(), "AeroPilot status: Idle")
            self.assertFalse(window.findChildren(QLineEdit))
            self.assertFalse(window.findChildren(QTextEdit))
            self.assertFalse(window.findChildren(QListWidget))
        finally:
            window.close()

    def test_start_preserves_microphone_consent_and_opens_voice_settings(self):
        settings = Settings(provider="Gemini", voice_engine="Gemini Live", send_audio=False)
        credentials = Mock()
        credentials.get.return_value = "credential-present"
        window = self.make_window(settings, credentials)
        try:
            with patch("ui.live_window.QMessageBox.information"), \
                 patch.object(window, "_open_settings_page") as open_page, \
                 patch("ui.live_window.LiveAgent") as live_type:
                window.start_or_resume()
            open_page.assert_called_once_with("Voice")
            live_type.assert_not_called()
            self.assertFalse(window.settings.send_audio)
            self.assertEqual(window.state, "Error")
            self.assertIn("sharing is off", window.detail.casefold())
        finally:
            window.close()

    def test_start_and_stop_drive_live_runtime(self):
        settings = Settings(provider="Gemini", voice_engine="Gemini Live", send_audio=True)
        credentials = Mock()
        credentials.get.return_value = "credential-present"
        window = self.make_window(settings, credentials)
        runtime = Mock()
        runtime.active = True
        runtime.control.running.is_set.return_value = True
        try:
            with patch("ui.live_window.LiveAgent", return_value=runtime):
                window.start_or_resume()
            runtime.start.assert_called_once_with()
            self.assertEqual(window.state, "Thinking")
            self.assertTrue(window.stop_button.isEnabled())
            window.stop_agent()
            runtime.stop.assert_called_once_with()
            self.assertEqual(window.state, "Stopped")
        finally:
            window.live = None
            window.close()

    def test_settings_arrow_opens_existing_settings_dialog(self):
        window = self.make_window()
        try:
            with patch("ui.live_window.SettingsDialog") as dialog_type:
                dialog = dialog_type.return_value
                dialog.nav.count.return_value = 0
                dialog.exec.return_value = 0
                window.settings_button.click()
            dialog_type.assert_called_once()
            dialog.exec.assert_called_once()
        finally:
            window.close()

    def test_saved_settings_are_persisted_by_minimal_shell(self):
        window = self.make_window()
        saved = Settings(send_audio=True)
        saved.save = Mock()
        try:
            with patch("ui.live_window.SettingsDialog") as dialog_type:
                dialog = dialog_type.return_value
                dialog.nav.count.return_value = 0
                dialog.exec.return_value = 1
                dialog.result_settings = saved
                window._open_settings_page("Voice")
            saved.save.assert_called_once_with()
            self.assertIs(window.settings, saved)
        finally:
            window.close()

    def test_live_transport_error_remains_visible_after_worker_ends(self):
        window = self.make_window()
        runtime = Mock()
        runtime.error_detail = "RuntimeError: Gemini Live setup failed (HTTP 400)."
        window.live = runtime
        try:
            with patch("ui.live_window.QMessageBox.warning") as warning:
                window._live_ended(runtime)
            self.assertEqual(window.state, "Error")
            self.assertIn("HTTP 400", window.detail)
            warning.assert_called_once()
            runtime.close.assert_called_once_with()
        finally:
            window.live = None
            window.close()

    def test_live_notice_does_not_show_a_popup_rectangle_at_the_pointer(self):
        window = self.make_window()
        try:
            with patch.object(QToolTip, "showText") as popup:
                window._show_notice("Request received")
            popup.assert_not_called()
            self.assertEqual(window.mark.toolTip(), "Request received")
            self.assertEqual(window.toolTip(), "Request received")
        finally:
            window.close()

    def test_full_live_failure_message_remains_available_without_logging(self):
        window = self.make_window()
        message = ("تعذر إنشاء المجسم بسبب: " + ("تفاصيل الخطأ " * 30)).strip()
        try:
            window._show_notice(message)
            self.assertEqual(window._last_notice, message)
            self.assertEqual(window.status_label.toolTip(), message)
            self.assertTrue(window.status_label.text().endswith("..."))
            with patch("ui.live_window.QMessageBox.information") as details:
                window._show_last_notice()
            details.assert_called_once_with(window, "AeroPilot message", message)
        finally:
            window.close()

    def test_paused_live_session_offers_resume(self):
        window = self.make_window()
        try:
            runtime = Mock()
            runtime.active = True
            runtime.control.running.is_set.return_value = False
            window.live = runtime
            window._set_state("Listening", "Waiting for the user")
            self.assertEqual(window.start_button.text(), "Resume")
            self.assertTrue(window.stop_button.isEnabled())
        finally:
            window.live = None
            window.close()

    @unittest.skipUnless(os.name == "nt", "Windows global hotkey event only")
    def test_registered_emergency_hotkey_routes_to_stop(self):
        window = self.make_window()
        try:
            message = wintypes.MSG()
            message.message = 0x0312  # WM_HOTKEY
            message.wParam = window.HOTKEY_ID
            with patch.object(window, "stop_agent") as stop:
                handled, result = window.nativeEvent(b"windows_generic_MSG", ctypes.addressof(message))
            self.assertTrue(handled)
            self.assertEqual(result, 0)
            stop.assert_called_once_with()
        finally:
            window.close()

    def test_draw_request_reaches_existing_overlay_and_returns_visibility(self):
        with patch("ui.live_window.OverlayManager") as overlay_type:
            window = self.make_window()
            try:
                overlay_type.return_value.show_guide.return_value = 1
                responded = []
                request = {"x": 10, "y": 20, "x2": 30, "y2": 40,
                           "label": "target", "style": "box", "color": "accent",
                           "number": 1, "respond": responded.append}
                window._draw_annotation(request)
                overlay_type.return_value.show_guide.assert_called_once_with(
                    [(10, 20, 30, 40, "target", "box", "accent", 1)],
                    answer_text="",
                    keep=False,
                )
                self.assertEqual(responded, [True])
            finally:
                window.close()


if __name__ == "__main__":
    unittest.main()
