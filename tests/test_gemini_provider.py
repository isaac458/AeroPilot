"""Gemini adapter tests using a simulated stream."""
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

from agent.contracts import Bounds, Observation
from app.settings import Settings, SessionCredentials
from computer.local_test import decision
from providers.gemini_provider import GeminiProvider
from providers.manager import create_provider


def chunk(text="", finish=None):
    return SimpleNamespace(choices=[SimpleNamespace(
        delta=SimpleNamespace(content=text), finish_reason=finish)])


class GeminiTests(unittest.TestCase):
    def setUp(self):
        self.settings = Settings(provider="Gemini", endpoint="https://generativelanguage.googleapis.com/v1beta/openai",
                                 model="gemini-3.1-flash-lite")
        self.observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [])

    def test_stream_and_image(self):
        answer = decision("done", message="Finished")
        stream = MagicMock()
        stream.__enter__.return_value = stream
        stream.__iter__.return_value = iter([chunk(answer.model_dump_json()), chunk(finish="stop")])
        with patch("providers.gemini_provider.OpenAI") as client:
            client.return_value.chat.completions.create.return_value = stream
            provider = GeminiProvider(self.settings, "test")
            self.assertEqual(provider.decide("goal", self.observation, []), answer)
            request = client.return_value.chat.completions.create.call_args.kwargs
            self.assertEqual(request["response_format"]["type"], "json_schema")
            self.assertEqual(request["messages"][1]["content"][1]["type"], "image_url")
            schema = request["response_format"]["json_schema"]["schema"]
            self.assertEqual(schema["type"], "object")
            self.assertNotIn("$defs", schema)
            self.assertNotIn("$ref", str(schema))
            key_schema, other_schema = schema["anyOf"]
            self.assertEqual(key_schema["properties"]["kind"]["enum"], ["key"])
            self.assertIn("key", key_schema["required"])
            self.assertNotIn("key", other_schema.get("required", []))

    def test_incomplete_stream_rejected(self):
        stream = MagicMock()
        stream.__enter__.return_value = stream
        stream.__iter__.return_value = iter([chunk('{"kind":', "length")])
        with patch("providers.gemini_provider.OpenAI") as client:
            client.return_value.chat.completions.create.return_value = stream
            with self.assertRaisesRegex(RuntimeError, "did not complete"):
                GeminiProvider(self.settings, "test").decide("goal", self.observation, [])

    def test_provider_and_session_key(self):
        credentials = SessionCredentials()
        credentials.set(self.settings, "test")
        with patch("providers.gemini_provider.OpenAI"):
            self.assertIsInstance(create_provider(self.settings, credentials), GeminiProvider)
