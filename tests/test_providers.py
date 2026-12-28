import json
import unittest
from io import BytesIO
from types import SimpleNamespace
from unittest.mock import patch, MagicMock
from agent.contracts import Bounds, Observation
from computer.local_test import decision
from app.settings import Settings
from providers.base import partial_message
from providers.openai_provider import OpenAIProvider
from providers.gemini_provider import GeminiProvider


class StreamingTests(unittest.TestCase):
    def test_partial_message(self):
        self.assertEqual(partial_message('{"kind":"done","message":"Hello'), "Hello")
        self.assertEqual(partial_message('{"message":"Hello \\"there\\""}'), 'Hello "there"')
        self.assertEqual(partial_message('{"message":"abc\\u00'), "abc")
        self.assertEqual(partial_message('{"kind":"done"'), "")

    def test_openai_stream_adapter(self):
        answer = decision("done", message="Finished")
        stream = MagicMock()
        stream.__enter__.return_value = stream
        stream.__iter__.return_value = iter([
            SimpleNamespace(type="response.output_text.delta", delta='{"message":"Fin'),
            SimpleNamespace(type="response.output_text.delta", delta='ished"}'),
        ])
        stream.get_final_response.return_value = SimpleNamespace(output_parsed=answer)
        with patch("providers.openai_provider.OpenAI") as client:
            client.return_value.responses.stream.return_value = stream
            provider = OpenAIProvider(Settings(), "test")
            messages = []
            result = provider.decide("goal", self.obs(), [], (), messages.append)
        self.assertEqual(result, answer)
        self.assertEqual(messages, ["Fin", "Finished"])

    def test_gemini_stream_adapter(self):
        answer = decision("done", message="Finished")
        stream = MagicMock()
        stream.__enter__.return_value = stream
        stream.__iter__.return_value = iter([
            SimpleNamespace(choices=[SimpleNamespace(finish_reason="stop",
                delta=SimpleNamespace(content=answer.model_dump_json()))])])
        with patch("providers.gemini_provider.OpenAI") as client:
            client.return_value.chat.completions.create.return_value = stream
            result = GeminiProvider(Settings(), "test").decide("goal", self.obs(), [])
        self.assertEqual(result, answer)

    def obs(self):
        return Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [])


if __name__ == "__main__":
    unittest.main()

