import base64
from io import BytesIO
import json
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import httpx
from PIL import Image

from agent.contracts import Bounds, Decision, Observation
from app.settings import Settings
from providers.openai_provider import OpenAIProvider
from providers.request_telemetry import ProviderRequestTelemetry


def jpeg(width=37, height=19):
    buffer = BytesIO()
    Image.new("RGB", (width, height), "#225577").save(buffer, "JPEG")
    return buffer.getvalue()


class FakeStream:
    def __init__(self, events=(), response=None, wait_for_close=False):
        self.events = list(events)
        self.response = response
        self.wait_for_close = wait_for_close
        self.closed = False

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def __iter__(self):
        if self.wait_for_close:
            while not self.closed:
                self.closed_event.wait(0.01)
            return
        yield from self.events

    def close(self):
        self.closed = True
        self.closed_event.set()

    @property
    def closed_event(self):
        if not hasattr(self, "_closed_event"):
            from threading import Event
            self._closed_event = Event()
        return self._closed_event

    def get_final_response(self):
        return self.response


class FakeResponses:
    def __init__(self, provider, stream):
        self.provider, self.stream_value = provider, stream
        self.last_kwargs = None

    def stream(self, **kwargs):
        self.last_kwargs = kwargs
        payload = {"model": kwargs["model"], "stream": True, "input": kwargs["input"],
                   "text": kwargs.get("text")}
        request = httpx.Request("POST", "https://openrouter.ai/api/v1/responses",
                                content=json.dumps(payload).encode("utf-8"))
        self.provider._observe_serialized_request(request)
        return self.stream_value


class OpenRouterVisionTelemetryTests(unittest.TestCase):
    def setUp(self):
        self.settings = Settings(provider="OpenRouter", endpoint="https://openrouter.ai/api/v1",
                                 model="nvidia/nemotron-3.5-super-vl:free")
        self.provider = OpenAIProvider(self.settings, "test-key-never-sent")
        self.jpeg = jpeg()
        self.observation = Observation(0, "Notepad", Bounds(0, 0, 37, 19), self.jpeg,
                                       b"", [], [])
        self.records = []
        logger = SimpleNamespace(info=lambda value: self.records.append(json.loads(value)))
        self.logger_patch = patch("providers.request_telemetry._logger", return_value=logger)
        self.logger_patch.start()

    def tearDown(self):
        self.logger_patch.stop()
        self.provider.close()

    def install_stream(self, stream):
        self.provider.client.responses = FakeResponses(self.provider, stream)

    def test_serialized_image_metadata_and_routed_model_are_logged_without_content(self):
        parsed = Decision(kind="answer", message="A test response", plan=[], annotation_style="box",
                          annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                          text="", key="", app="none", amount=0)
        response = SimpleNamespace(id="gen-safe-id", model="nvidia/nemotron-3.5-super-vl:free",
                                   provider="nvidia", status="completed", output_parsed=parsed)
        stream = FakeStream([SimpleNamespace(type="response.created", response=response)], response)
        self.install_stream(stream)

        result = self.provider.decide("private prompt text", self.observation, [])

        self.assertEqual(result.message, "A test response")
        record = self.records[-1]
        self.assertEqual(record["request_id"], "gen-safe-id")
        self.assertEqual(record["actual_model"], "nvidia/nemotron-3.5-super-vl:free")
        self.assertEqual(record["actual_provider"], "nvidia")
        self.assertEqual(record["serialized_image_part_count"], 1)
        self.assertEqual(record["image_mime_types"], ["image/jpeg"])
        self.assertEqual(record["image_dimensions"], [{"width": 37, "height": 19}])
        self.assertEqual(record["encoded_image_byte_count"], len(self.jpeg))
        self.assertTrue(record["stream_requested"])
        self.assertTrue(record["stream_complete"])
        serialized = json.dumps(record)
        self.assertNotIn("private prompt text", serialized)
        self.assertNotIn(base64.b64encode(self.jpeg).decode("ascii"), serialized)
        self.assertNotIn("test-key-never-sent", serialized)

    def test_absolute_vision_deadline_closes_stalled_stream(self):
        self.provider.vision_request_deadline_seconds = 0.02
        stream = FakeStream(wait_for_close=True)
        self.install_stream(stream)

        with self.assertRaisesRegex(TimeoutError, "deadline"):
            self.provider.decide("read the visible code", self.observation, [])

        record = self.records[-1]
        self.assertEqual(record["completion_status"], "timeout")
        self.assertEqual(record["cancel_or_timeout_reason"], "absolute_vision_deadline")
        self.assertFalse(record["stream_complete"])
        self.assertTrue(stream.closed)

    def test_http_failure_telemetry_keeps_request_id_and_error_code_only(self):
        class ProviderError(Exception):
            body = {"error": {"code": 503, "type": "upstream_unavailable",
                              "message": "The upstream is unavailable."}}

        telemetry = ProviderRequestTelemetry("test-model")
        telemetry.observe_http_response(httpx.Response(
            503, headers={"x-request-id": "gen-safe-id"}, request=httpx.Request("GET", "https://example.test")))
        telemetry.finish("error", exception=ProviderError("no details"), http_status=503)

        record = self.records[-1]
        self.assertEqual(record["http_status"], 503)
        self.assertEqual(record["request_id"], "gen-safe-id")
        self.assertEqual(record["provider_error_code"], 503)
        self.assertEqual(record["provider_error_type"], "upstream_unavailable")
        serialized = json.dumps(record)
        self.assertIn("The upstream is unavailable.", serialized)

    def test_http_response_captures_sanitized_json_headers_and_retry_after(self):
        secret = "sk-or-test-secret-never-log"
        telemetry = ProviderRequestTelemetry("openrouter/free", secret_values=(secret,))
        response = httpx.Response(
            503,
            headers={
                "x-request-id": "req-safe-id",
                "x-generation-id": "gen-safe-id",
                "x-openrouter-model": "provider/model-image",
                "x-openrouter-provider": "provider-name",
                "retry-after": "3",
            },
            json={
                "error": {
                    "code": 503,
                    "type": "no_eligible_provider",
                    "message": "No eligible endpoint. " + secret,
                    "metadata": {
                        "prompt": "private prompt",
                        "route": "safe-detail",
                        "raw": json.dumps({"message": "nested upstream detail", "user_id": "private-user"}),
                    },
                },
            },
            request=httpx.Request("POST", "https://openrouter.ai/api/v1/responses"),
        )

        telemetry.observe_http_response(response)
        telemetry.finish("error", http_status=503)
        record = self.records[-1]

        self.assertEqual(record["http_status"], 503)
        self.assertEqual(record["retry_after"], "3")
        self.assertEqual(record["request_id"], "req-safe-id")
        self.assertEqual(record["generation_id"], "gen-safe-id")
        self.assertEqual(record["actual_model"], "provider/model-image")
        self.assertEqual(record["actual_provider"], "provider-name")
        self.assertEqual(record["provider_error_code"], 503)
        self.assertEqual(record["provider_error_type"], "no_eligible_provider")
        self.assertIn("No eligible endpoint", record["provider_error_message"])
        serialized = json.dumps(record)
        self.assertNotIn(secret, serialized)
        self.assertNotIn("private prompt", serialized)
        self.assertNotIn("private-user", serialized)
        self.assertIn("safe-detail", serialized)
        self.assertIn("nested upstream detail", serialized)

    def test_gemma_uses_json_mode_and_keeps_local_decision_validation(self):
        decision = Decision(kind="answer", message="APV-TEST", plan=[], annotation_style="box",
                            annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                            text="", key="", app="none", amount=0)
        response = SimpleNamespace(id="gen-json", model="google/gemma-4-31b-it:free",
                                   provider="google-ai-studio", status="completed",
                                   output_parsed=None, output_text=decision.model_dump_json())
        stream = FakeStream([SimpleNamespace(type="response.created", response=response)], response)
        self.provider.model = "google/gemma-4-31b-it:free"
        self.install_stream(stream)

        result = self.provider.decide("read the visible code", self.observation, [])

        self.assertEqual(result, decision)
        self.assertEqual(self.provider.client.responses.last_kwargs["text"],
                         {"format": {"type": "json_object"}})
        self.assertNotIn("text_format", self.provider.client.responses.last_kwargs)

    def test_gemma_json_mode_rejects_invalid_decision_contract(self):
        response = SimpleNamespace(id="gen-invalid", model="google/gemma-4-31b-it:free",
                                   provider="google-ai-studio", status="completed",
                                   output_parsed=None, output_text='{"kind":"click"}')
        stream = FakeStream([SimpleNamespace(type="response.created", response=response)], response)
        self.provider.model = "google/gemma-4-31b-it:free"
        self.install_stream(stream)

        with self.assertRaisesRegex(RuntimeError, "does not match the AeroPilot decision contract"):
            self.provider.decide("read the visible code", self.observation, [])


if __name__ == "__main__":
    unittest.main()
