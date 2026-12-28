import json
import logging
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

from agent.contracts import Bounds, Observation
from app.provider_profiles import make_profile, profile_settings, voice_settings
from app.settings import SERVICE_NAME, SessionCredentials, Settings
from computer.local_test import decision
from providers.profile_router import ProfileRouter


class FakeBackend:
    """In-memory mock of a keyring Windows Credential Manager backend."""

    def __init__(self):
        self.store = {}

    def set_password(self, service, account, password):
        self.store[(service, account)] = password

    def get_password(self, service, account):
        return self.store.get((service, account))

    def delete_password(self, service, account):
        if (service, account) not in self.store:
            raise KeyError(account)
        del self.store[(service, account)]


class CredentialStorageTests(unittest.TestCase):
    def setUp(self):
        self.backend = FakeBackend()
        self.profile_a = make_profile("Profile A", "Chat Completions", "https://example.org/v1", "shared-model")
        self.profile_b = make_profile("Profile B", "Chat Completions", "https://example.org/v1", "shared-model")
        self.audio = make_profile(
            "Voice Profile", "Gemini",
            "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-live-1",
        )
        self.settings = Settings(
            provider_profiles=[self.profile_a, self.profile_b, self.audio],
            role_profiles={
                "vision": self.profile_a["id"],
                "reasoning": self.profile_b["id"],
                "audio": self.audio["id"],
            },
        )
        self.observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [])

    def test_persistent_storage_across_restarts(self):
        creds_first = SessionCredentials(backend=self.backend)
        cfg_a = profile_settings(self.settings, self.profile_a)
        creds_first.set(cfg_a, "secret-persist-123")
        self.assertTrue(creds_first.persistent)

        # Simulate app restart with a fresh SessionCredentials sharing the same backend.
        creds_restarted = SessionCredentials(backend=self.backend)
        self.assertEqual(creds_restarted.get(cfg_a), "secret-persist-123")
        self.assertEqual(
            self.backend.store.get((SERVICE_NAME, f"profile:{self.profile_a['id']}")),
            "secret-persist-123",
        )

    def test_different_keys_for_same_endpoint_and_model(self):
        creds = SessionCredentials(backend=self.backend)
        cfg_a = profile_settings(self.settings, self.profile_a)
        cfg_b = profile_settings(self.settings, self.profile_b)
        creds.set(cfg_a, "key-profile-a")
        creds.set(cfg_b, "key-profile-b")

        self.assertEqual(creds.get(cfg_a), "key-profile-a")
        self.assertEqual(creds.get(cfg_b), "key-profile-b")
        self.assertNotEqual(creds.get(cfg_a), creds.get(cfg_b))

    def test_profile_router_isolates_credentials_and_cache(self):
        creds = SessionCredentials(backend=self.backend)
        creds.set(profile_settings(self.settings, self.profile_a), "key-vision")
        creds.set(profile_settings(self.settings, self.profile_b), "key-reason")

        seen = []

        def factory(settings, credentials):
            seen.append((getattr(settings, "_profile_id", ""), credentials.get(settings)))
            provider = Mock()
            provider.decide.return_value = decision("answer")
            return provider

        router = ProfileRouter(self.settings, creds, lambda _: None, factory)
        router.decide("Summarize the window", self.observation, [])
        router.steps = 0
        router.decide("Open then compare the results", self.observation, [])
        router.close()

        self.assertEqual(len(seen), 2)
        self.assertEqual(seen[0], (self.profile_a["id"], "key-vision"))
        self.assertEqual(seen[1], (self.profile_b["id"], "key-reason"))

    def test_audio_profile_credential_lookup(self):
        creds = SessionCredentials(backend=self.backend)
        creds.set(self.settings, "main-gemini-key")
        creds.set(profile_settings(self.settings, self.audio), "audio-profile-key")

        voice = voice_settings(self.settings)
        self.assertEqual(getattr(voice, "_profile_id", ""), self.audio["id"])
        self.assertEqual(creds.get(voice), "audio-profile-key")
        self.assertEqual(creds.get(self.settings), "main-gemini-key")

    def test_delete_profile_credential_preserves_others_and_handles_missing(self):
        creds = SessionCredentials(backend=self.backend)
        cfg_a = profile_settings(self.settings, self.profile_a)
        cfg_b = profile_settings(self.settings, self.profile_b)
        creds.set(cfg_a, "key-a")
        creds.set(cfg_b, "key-b")

        creds.delete(self.profile_a["id"])
        self.assertEqual(creds.get(cfg_a), "")
        self.assertEqual(creds.get(cfg_b), "key-b")

        # Deleting a missing credential must not raise.
        creds.delete("nonexistent-profile-id")

    def test_main_provider_credential_compatibility(self):
        creds = SessionCredentials(backend=self.backend)
        creds.set(self.settings, "main-secret")
        restarted = SessionCredentials(backend=self.backend)
        self.assertEqual(restarted.get(self.settings), "main-secret")

        with patch.dict(os.environ, {"GEMINI_API_KEY": "env-gemini-key"}, clear=False):
            empty_creds = SessionCredentials(backend=FakeBackend())
            self.assertEqual(empty_creds.get(self.settings), "env-gemini-key")

    def test_session_only_fallback(self):
        creds = SessionCredentials(backend=None)
        self.assertFalse(creds.persistent)
        cfg_a = profile_settings(self.settings, self.profile_a)
        creds.set(cfg_a, "session-only-secret")
        self.assertEqual(creds.get(cfg_a), "session-only-secret")

        restarted = SessionCredentials(backend=None)
        self.assertEqual(restarted.get(cfg_a), "")

    def test_no_plaintext_secrets_in_json_or_logs(self):
        secret = "super-secret-value-xyz"
        creds = SessionCredentials(backend=self.backend)
        cfg_a = profile_settings(self.settings, self.profile_a)
        creds.set(cfg_a, secret)

        with TemporaryDirectory() as root:
            path = Path(root) / "settings.json"
            self.settings.save(path)
            content = path.read_text(encoding="utf-8")
            self.assertNotIn(secret, content)
            self.assertNotIn("_profile_id", json.loads(content))

        failing_backend = Mock()
        failing_backend.set_password.side_effect = RuntimeError("backend failed")
        failing_creds = SessionCredentials(backend=failing_backend)
        with self.assertLogs("app.settings", level=logging.WARNING) as captured:
            failing_creds.set(cfg_a, secret)
        combined = "\n".join(captured.output)
        self.assertNotIn(secret, combined)


if __name__ == "__main__":
    unittest.main()
