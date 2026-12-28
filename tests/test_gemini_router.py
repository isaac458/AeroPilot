import base64
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

from agent.contracts import Bounds, Observation
from app.settings import Settings
from audio.gemini_live import audio_message
from computer.local_test import decision
from providers.gemini_router import GeminiRouter, Verification


class GeminiRouterTests(unittest.TestCase):
    def setUp(self):
        self.provider_patch = patch("providers.gemini_router.GeminiProvider")
        self.provider = self.provider_patch.start().return_value
        self.addCleanup(self.provider_patch.stop)
        self.settings = Settings()
        self.events = []
        self.router = GeminiRouter(self.settings, "test", self.events.append)
        self.observation = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"image", b"abc", [])

    def test_action_vision_and_reasoning_routes(self):
        self.provider.decide_for.return_value = decision("answer", message="Ready")
        self.router.decide("Open Notepad", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_args.args[0], self.settings.model)
        self.router.decide("Summarize what is visible", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_args.args[0], self.settings.gemini_vision_model)
        self.router.steps = 0
        self.router.decide("Open a browser then compare the results", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_args.args[0], self.settings.gemini_reasoning_model)
        self.assertTrue(any("s" in event for event in self.events))

    def test_simple_sequence_uses_action_model(self):
        self.provider.decide_for.return_value = decision("answer", message="Ready")
        self.router.decide("Type Alpha, press Enter, then type Beta", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_args.args[0], self.settings.model)

    def test_plan_is_retained(self):
        self.provider.decide_for.side_effect = [
            decision("click", plan=["Open", "Type"]), decision("type")]
        self.router.decide("Open then type", self.observation, [])
        self.router.decide("Open then type", self.observation, ["click: opened"])
        self.assertIn("Current task plan: Open | Type", self.provider.decide_for.call_args.args[3])

    def test_failed_verification_replans(self):
        self.provider.decide_for.side_effect = [decision("done"), decision("type", text="hello")]
        with patch.object(self.router, "verify", return_value=Verification(completed=False, reason="Text missing")):
            result = self.router.decide("Type hello", self.observation, ["type: hello"])
        self.assertEqual(result.kind, "type")
        self.assertEqual(self.provider.decide_for.call_args.args[0], self.settings.gemini_reasoning_model)
        self.assertIn("Completion was not verified: Text missing", self.provider.decide_for.call_args.args[3])

    def test_verification_stream(self):
        stream = MagicMock()
        stream.__enter__.return_value = stream
        stream.__iter__.return_value = iter([SimpleNamespace(choices=[SimpleNamespace(
            delta=SimpleNamespace(content='{"completed":true,"reason":"Visible"}'), finish_reason="stop")])])
        self.provider.client.chat.completions.create.return_value = stream
        self.assertTrue(self.router.verify("Goal", self.observation).completed)

    def test_transient_fallback(self):
        self.settings.fallback_model = "alternate:free"
        self.provider.decide_for.side_effect = [TimeoutError(), decision("answer")]
        self.assertEqual(self.router.decide("Hello", self.observation, []).kind, "answer")
        self.assertEqual(self.provider.decide_for.call_args.args[0], "alternate:free")

    def test_transient_failure_bubbles_to_cancellable_task_retry_policy(self):
        self.provider.decide_for.side_effect = TimeoutError()
        with self.assertRaises(TimeoutError):
            self.router.decide("Hello", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_count, 1)

    def test_transient_failure_does_not_switch_to_paid_fallback(self):
        self.settings.fallback_model = "gemini-paid-model"
        self.provider.decide_for.side_effect = TimeoutError()
        with self.assertRaises(TimeoutError):
            self.router.decide("Hello", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_count, 1)

    def test_nontransient_failure_is_not_retried(self):
        self.provider.decide_for.side_effect = ValueError("Invalid response")
        with self.assertRaises(ValueError):
            self.router.decide("Hello", self.observation, [])
        self.assertEqual(self.provider.decide_for.call_count, 1)

    def test_old_local_settings_migrate(self):
        with TemporaryDirectory() as directory:
            path = Path(directory) / "settings.json"
            path.write_text(json.dumps({"provider": "Ollama", "endpoint": "http://localhost:11434",
                                        "model": "local", "send_screen": True, "send_audio": True}),
                            encoding="utf-8")
            settings = Settings.load(path)
        self.assertEqual(settings.provider, "Gemini")
        self.assertEqual(settings.model, Settings().model)
        self.assertFalse(settings.send_screen)
        self.assertFalse(settings.send_audio)

    def test_audio_message_encodes_pcm(self):
        pcm = b"\x00\x01\x02\x03"
        audio = audio_message(pcm)["realtimeInput"]["audio"]
        self.assertEqual(audio["mimeType"], "audio/pcm;rate=16000")
        self.assertEqual(base64.b64decode(audio["data"]), pcm)


if __name__ == "__main__":
    unittest.main()
