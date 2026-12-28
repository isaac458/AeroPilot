import unittest
import tempfile
from pathlib import Path
from unittest.mock import Mock

from app.settings import Settings, SessionCredentials
from audio.commands import voice_command
from audio.manager import create_voice
from audio.local_voice import LocalVoice
from audio.gemini_live import GeminiLiveVoice


class VoiceInteractionTests(unittest.TestCase):
    def test_voice_auto_send_defaults_on_and_persists(self):
        settings = Settings()
        self.assertTrue(settings.voice_auto_send)
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "settings.json"
            settings.voice_auto_send = False
            settings.save(path)
            loaded = Settings.load(path)
        self.assertFalse(loaded.voice_auto_send)

    def test_voice_task_commands(self):
        for text in ("stop", "Stop task!", "توقف"):
            self.assertEqual(voice_command(text), "stop")
        for text in ("pause", "interrupT", "إيقاف مؤقت"):
            self.assertEqual(voice_command(text), "pause")
        for text in ("resume", "تابع المهمة"):
            self.assertEqual(voice_command(text), "resume")
        self.assertIsNone(voice_command("Open the browser and search"))

    def test_offline_voice_requires_local_whisper(self):
        settings = Settings(offline_mode=True)
        with self.assertRaisesRegex(ValueError, "Offline voice"):
            create_voice("Live voice", Mock(), settings)
        settings.voice_engine = "Local Whisper"
        self.assertIsInstance(create_voice("Live voice", Mock(), settings), LocalVoice)

    def test_gemini_voice_profile_uses_selected_provider_and_voice(self):
        settings = Settings(provider="Gemini", voice_engine="Gemini Live", gemini_voice="Aoede")
        events = Mock()
        voice = create_voice("Realtime conversation", events, settings)
        self.assertIsInstance(voice, GeminiLiveVoice)
        self.assertEqual(voice.voice, "Aoede")
        self.assertFalse(voice.share_screen)

    def test_credentials_are_looked_up_for_routed_voice_provider(self):
        from app.provider_profiles import make_profile, voice_settings
        profile = make_profile("Voice", "OpenAI", "https://api.openai.com/v1", "audio-model")
        settings = Settings(provider_profiles=[profile], role_profiles={"audio": profile["id"]})
        routed = voice_settings(settings)
        credentials = SessionCredentials()
        credentials.set(routed, "session credential")
        self.assertEqual(credentials.get(routed), "session credential")


if __name__ == "__main__":
    unittest.main()
