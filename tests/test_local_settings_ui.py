"""Offscreen checks for local voice settings."""
import os
import tempfile
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtWidgets import QApplication, QComboBox, QPushButton
from app.settings import Settings, SessionCredentials
from audio.voice import VoiceEvents
from ui.settings_dialog import SettingsDialog
from ui.main_window import MainWindow


class LocalSettingsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def make_dialog(self):
        with patch("ui.settings_dialog.input_devices", return_value=[]):
            return SettingsDialog(Settings(), SessionCredentials(), VoiceEvents(), None)

    def test_local_voice_controls_and_save(self):
        with tempfile.TemporaryDirectory() as root:
            for name in ("model.bin", "config.json", "tokenizer.json"):
                (Path(root) / name).touch()
            dialog = self.make_dialog()
            self.assertEqual(dialog.provider.currentText(), "Gemini")
            self.assertEqual(dialog.voice_engine.currentText(), "Gemini Live")
            dialog.voice_engine.setCurrentText("Local Whisper")
            self.assertFalse(dialog.audio.isEnabled())
            self.assertTrue(dialog.whisper_path.isEnabled())
            dialog.voice_engine.setCurrentText("OpenAI")
            self.assertTrue(dialog.audio.isEnabled())
            dialog.audio.setChecked(True)
            dialog.voice_engine.setCurrentText("Local Whisper")
            dialog.whisper_path.setText(root)
            dialog.save()
            self.assertEqual(dialog.result_settings.local_whisper_path, root)
            self.assertFalse(dialog.result_settings.send_audio)
            dialog.close()

    def test_live_speech_output_is_always_muted_on_save(self):
        dialog = self.make_dialog()
        self.assertFalse(hasattr(dialog, "live_speech"))
        self.assertFalse(hasattr(dialog, "gemini_voice"))
        dialog.save()
        self.assertFalse(dialog.result_settings.live_speech_output)
        dialog.close()

    def test_invalid_model_is_rejected(self):
        dialog = self.make_dialog()
        with tempfile.TemporaryDirectory() as root, patch("ui.settings_dialog.QMessageBox.warning") as warning:
            dialog.voice_engine.setCurrentText("Local Whisper")
            dialog.whisper_path.setText(root)
            dialog.save()
            self.assertIsNone(dialog.result_settings)
            warning.assert_called_once()
        dialog.close()

    def test_gemini_preset_requires_new_screen_consent(self):
        dialog = self.make_dialog()
        dialog.capture.setChecked(True)
        dialog.share.setChecked(True)
        dialog.provider.setCurrentText("OpenAI")
        dialog.share.setChecked(True)
        dialog.provider.setCurrentText("Gemini")
        self.assertEqual(dialog.model.text(), "")  # the user picks it from the list
        self.assertFalse(dialog.share.isChecked())
        self.assertFalse(dialog.transport.isEnabled())
        dialog.close()

    def test_local_voice_controls_disable_cloud_conversation(self):
        mode = QComboBox()
        mode.addItems(["Push to talk", "Live voice", "Realtime conversation"])
        mode.setCurrentIndex(2)
        window = SimpleNamespace(settings=Settings(voice_engine="Local Whisper", local_whisper_path="local-model"), voice_mode=mode,
                                 mic_button=QPushButton(), auto_voice=QPushButton(), update_voice_ui=Mock())
        MainWindow.refresh_voice_controls(window)
        self.assertEqual(mode.currentIndex(), 1)
        self.assertFalse(mode.model().item(2).isEnabled())
        self.assertTrue(window.mic_button.isEnabled())
        self.assertTrue(window.voice_available)
        window.settings.local_whisper_path = ""
        MainWindow.refresh_voice_controls(window)
        self.assertTrue(window.mic_button.isEnabled())
        self.assertFalse(window.voice_available)
        window.settings = Settings(provider="OpenAI", endpoint="https://api.openai.com/v1",
                                   voice_engine="OpenAI", send_audio=True)
        MainWindow.refresh_voice_controls(window)
        self.assertTrue(mode.model().item(2).isEnabled())
        self.assertTrue(window.mic_button.isEnabled())
        self.assertFalse(window.voice_available)
        mode.close()
