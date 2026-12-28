import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import httpx

from agent.contracts import Bounds, Observation
from app.provider_profiles import make_profile, profile_settings
from app.settings import Settings, SessionCredentials
from computer.local_test import decision
from providers.catalog import discover_models
from providers.chat_compatible import CompatibleChatProvider
from providers.connection import check_provider_connection
from providers.manager import create_provider


class CustomProviderTests(unittest.TestCase):
    def setUp(self):
        self.profile = make_profile("Example", "Chat Completions", "https://example.test/v1",
                                    "manual-model", capabilities={"image_input": False, "streaming": False})
        self.settings = profile_settings(Settings(), self.profile)
        self.obs = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"", [])

    def test_profile_edit_and_round_trip(self):
        edited = make_profile("Edited", "Chat Completions", "https://example.test/v1",
                              "another-model", self.profile["id"], {"image_input": True})
        self.assertEqual(edited["id"], self.profile["id"])
        with TemporaryDirectory() as folder:
            path = Path(folder) / "settings.json"
            Settings(provider_profiles=[edited]).save(path)
            self.assertEqual(Settings.load(path).provider_profiles, [edited])
        self.assertTrue(profile_settings(Settings(), edited).model_capabilities["image_input"])

    def test_capability_evidence_round_trip(self):
        profile = make_profile("Evidence", "Chat Completions", "https://example.test/v1", "model",
                               capabilities={"image_input": False},
                               evidence={"discovered": {"streaming": True},
                                         "verified": {"text_input": True, "text_output": True}})
        with TemporaryDirectory() as folder:
            path = Path(folder) / "settings.json"
            Settings(provider_profiles=[profile]).save(path)
            loaded = Settings.load(path).provider_profiles[0]
        self.assertEqual(loaded, profile)
        caps = profile_settings(Settings(), loaded).model_capabilities
        self.assertTrue(caps["streaming"])
        self.assertFalse(caps["image_input"])
        self.assertNotIn("audio_input", caps)

    def test_manual_model_routes_and_text_completion(self):
        def handle(request):
            payload = json.loads(request.content)
            self.assertEqual(request.url.path, "/v1/chat/completions")
            self.assertEqual(payload["model"], "manual-model")
            self.assertFalse(payload["stream"])
            self.assertEqual(len(payload["messages"][1]["content"]), 1)
            return httpx.Response(200, json={"choices": [{"message": {
                "content": decision("answer", message="Hello").model_dump_json()}}]})
        provider = create_provider(self.settings, SessionCredentials())
        self.assertIsInstance(provider, CompatibleChatProvider)
        provider.close()
        with httpx.Client(transport=httpx.MockTransport(handle)) as client:
            provider = CompatibleChatProvider(self.settings, client=client)
            self.assertEqual(provider.decide("Hello", self.obs, []).message, "Hello")

    def test_streaming_completion(self):
        self.settings.model_capabilities["streaming"] = True
        answer = decision("answer", message="Hello").model_dump_json()
        events = [{"choices": [{"delta": {"content": answer}, "finish_reason": None}]},
                  {"choices": [{"delta": {}, "finish_reason": "stop"}]}]
        body = "".join("data: " + json.dumps(e) + "\n\n" for e in events) + "data: [DONE]\n\n"
        with httpx.Client(transport=httpx.MockTransport(lambda r: httpx.Response(200, text=body))) as client:
            provider = CompatibleChatProvider(self.settings, client=client)
            self.assertEqual(provider.decide("Hello", self.obs, []).message, "Hello")

    def test_discovery_does_not_infer_capabilities(self):
        with httpx.Client(transport=httpx.MockTransport(
            lambda r: httpx.Response(200, json={"data": [{"id": "model"}]})
        )) as client:
            model = discover_models("Chat Completions", self.settings.endpoint, client=client).models[0]
        self.assertEqual(model.source, "discovered")
        self.assertIsNone(model.capabilities.image_input)
        self.assertIsNone(model.capabilities.streaming)

    def test_connection_and_errors(self):
        with httpx.Client(transport=httpx.MockTransport(
            lambda r: httpx.Response(200, json={"choices": [{"message": {"content": "OK"}}]})
        )) as client:
            self.assertTrue(check_provider_connection(self.settings.endpoint, self.settings.model, client=client))
        with httpx.Client(transport=httpx.MockTransport(lambda r: httpx.Response(503))) as client:
            with self.assertRaises(httpx.HTTPStatusError):
                check_provider_connection(self.settings.endpoint, self.settings.model, client=client)
        def timeout(request):
            raise httpx.ReadTimeout("Timed out", request=request)
        with httpx.Client(transport=httpx.MockTransport(timeout)) as client:
            with self.assertRaises(httpx.ReadTimeout):
                check_provider_connection(self.settings.endpoint, self.settings.model, client=client)

    def test_existing_providers_remain_registered(self):
        from providers.registry import PROVIDERS
        self.assertEqual(PROVIDERS.get("Gemini").kind, "Cloud")


class CustomProviderDialogTests(unittest.TestCase):
    def test_manual_profile_editor(self):
        from PySide6.QtWidgets import QApplication
        from ui.provider_profiles import ProviderProfileDialog
        app = QApplication.instance() or QApplication([])
        dialog = ProviderProfileDialog(Settings(), SessionCredentials())
        dialog.name.setText("My provider")
        dialog.endpoint.setText("https://example.test/v1")
        dialog.model.setText("manual")
        dialog.capabilities["image_input"].setCurrentIndex(2)
        dialog.accept()
        self.assertEqual(dialog.result_profile["model"], "manual")
        self.assertFalse(dialog.result_profile["capabilities"]["image_input"])
        dialog.deleteLater()
