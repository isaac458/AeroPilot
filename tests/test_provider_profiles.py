import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from PySide6.QtWidgets import QApplication, QMessageBox

from app.provider_profiles import make_profile, profile_settings, voice_settings, supports_audio
from app.settings import Settings
from agent.contracts import Bounds, Observation
from computer.local_test import decision
from providers.profile_router import ProfileRouter
from ui.provider_profiles import ProviderProfilesPage


class ProviderProfileTests(unittest.TestCase):
    def setUp(self):
        self.vision = make_profile("Vision", "Chat Completions", "https://example.org/v1", "vision-model")
        self.reason = make_profile("Reason", "Anthropic", "https://example.net/v1", "reason-model")
        self.audio = make_profile("Voice", "Gemini",
                                  "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-live-1")
        self.settings = Settings(provider_profiles=[self.vision, self.reason, self.audio],
                                 role_profiles={"vision": self.vision["id"], "reasoning": self.reason["id"],
                                                "audio": self.audio["id"]})
        self.observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [])

    def test_profiles_round_trip(self):
        with TemporaryDirectory() as root:
            path = Path(root) / "settings.json"
            self.settings.save(path)
            loaded = Settings.load(path)
        self.assertEqual(loaded.provider_profiles, self.settings.provider_profiles)
        self.assertEqual(loaded.role_profiles, self.settings.role_profiles)

    def test_profile_routing(self):
        configs = []
        def factory(settings, credentials):
            configs.append(settings)
            provider = Mock()
            provider.decide.return_value = decision("answer")
            provider.last_timings = {"model": settings.model, "response_ms": 120}
            return provider
        router = ProfileRouter(self.settings, Mock(), lambda _: None, factory)
        router.decide("Summarize the window", self.observation, [])
        self.assertEqual(configs[-1].model, "vision-model")
        self.assertEqual(router.last_timings["model"], "vision-model")
        router.reset_turn_state()
        self.assertEqual(router.steps, 0)
        self.assertEqual(router.last_timings, {})
        router.decide("Open then compare the results", self.observation, [])
        self.assertEqual(configs[-1].model, "reason-model")
        router.close()

    def test_action_role_and_stall_timeout_and_prose_json(self):
        from app.provider_profiles import ROLES
        from providers.chat_compatible import parse_decision
        from providers.gemini_provider import GeminiProvider

        self.assertIn("action", ROLES)
        action_profile = make_profile("FastFree", "Chat Completions", "https://openrouter.ai/api/v1", "openrouter/free")
        settings = Settings(
            provider_profiles=[action_profile],
            role_profiles={"action": action_profile["id"]},
        )
        seen = []
        def factory(cfg, _creds):
            seen.append(cfg.model)
            p = Mock()
            p.decide.return_value = decision("answer", message="ok")
            p.last_timings = {"model": cfg.model, "first_byte_ms": 50}
            return p
        router = ProfileRouter(settings, Mock(), lambda _: None, factory)
        router.decide("Click the Skip button", self.observation, [])
        self.assertEqual(seen, ["openrouter/free"])
        router.close()

        self.assertEqual(GeminiProvider._request_timeout("gemini-3.1-flash-lite"), 9.0)
        self.assertEqual(GeminiProvider._request_timeout("gemini-3.6-flash"), 14.0)

        sample = decision("done", message="Finished").model_dump_json()
        parsed = parse_decision(f"Here is the action:\n{sample}\nDone.")
        self.assertEqual(parsed.kind, "done")
        self.assertEqual(parsed.message, "Finished")

    def test_audio_profile_and_protocol(self):
        self.assertTrue(supports_audio(self.audio))
        self.assertFalse(supports_audio(self.vision))
        voice = voice_settings(self.settings)
        self.assertEqual(voice.voice_engine, "Gemini Live")
        self.assertEqual(voice.gemini_live_model, "gemini-live-1")
        config = profile_settings(self.settings, self.reason)
        self.assertEqual((config.provider, config.model), ("Anthropic", "reason-model"))

    def test_invalid_profile(self):
        with self.assertRaises(ValueError):
            make_profile("", "Gemini", "https://example.org", "model")
        with self.assertRaises(ValueError):
            make_profile("Name", "Unknown", "https://example.org", "model")

    def test_local_commands_is_registered_without_a_profile(self):
        from providers.registry import PROVIDERS
        self.assertEqual(PROVIDERS.get("Local commands").kind, "Local")
        with self.assertRaises(ValueError):
            make_profile("Local", "Local commands", "https://example.org", "model")


class ProviderProfilePageTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def make_page(self):
        profile = make_profile("Vision", "Chat Completions", "https://example.org/v1", "vision-model")
        settings = Settings(provider_profiles=[profile])
        credentials = Mock()
        page = ProviderProfilesPage(settings, Mock(), credentials=credentials)
        return page, profile, credentials

    def test_profile_actions_are_disabled_until_a_profile_is_selected(self):
        page, _, _ = self.make_page()
        self.assertFalse(page.edit_button.isEnabled())
        self.assertFalse(page.remove_button.isEnabled())
        self.assertFalse(page.use_button.isEnabled())
        page.list.setCurrentRow(0)
        self.assertTrue(page.edit_button.isEnabled())
        self.assertTrue(page.remove_button.isEnabled())
        self.assertTrue(page.use_button.isEnabled())
        page.deleteLater()
        self.app.processEvents()

    def test_remove_requires_confirmation_before_deleting_profile_credentials(self):
        page, profile, credentials = self.make_page()
        page.list.setCurrentRow(0)
        with patch("ui.provider_profiles.QMessageBox.question",
                   return_value=QMessageBox.StandardButton.No) as question:
            page.remove()
        question.assert_called_once()
        credentials.delete.assert_not_called()
        self.assertEqual(page.profiles, [profile])

        with patch("ui.provider_profiles.QMessageBox.question",
                   return_value=QMessageBox.StandardButton.Yes):
            page.remove()
        credentials.delete.assert_called_once_with(profile["id"])
        self.assertEqual(page.profiles, [])
        self.assertFalse(page.remove_button.isEnabled())
        page.deleteLater()
        self.app.processEvents()

    def test_use_as_main_applies_only_to_the_selected_profile(self):
        page, profile, _ = self.make_page()
        page.list.setCurrentRow(0)
        page.use_profile.assert_not_called()
        page.use_button.click()
        page.use_profile.assert_called_once_with(profile)
        page.deleteLater()
        self.app.processEvents()


if __name__ == "__main__":
    unittest.main()
