"""Catalog and routing integration tests using HTTP transports."""
import json
import unittest
import httpx

from agent.contracts import Bounds, Observation
from app.settings import Settings
from computer.local_test import decision
from providers.anthropic_provider import AnthropicProvider
from providers.catalog import discover_models, ModelRegistry
from providers.registry import Capabilities, ModelInfo, PROVIDERS
from providers.routing import CapabilityResolver, ModelRoute


class CatalogTests(unittest.TestCase):
    def test_gemini_catalog_pagination(self):
        def handle(request):
            if request.url.params.get("pageToken"):
                return httpx.Response(200, json={"models": [{"name": "models/second",
                    "supportedGenerationMethods": ["generateContent"]}]})
            return httpx.Response(200, json={"models": [{"name": "models/first",
                "supportedGenerationMethods": ["generateContent"]}], "nextPageToken": "next"})
        with httpx.Client(transport=httpx.MockTransport(handle)) as client:
            result = discover_models("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai",
                                     "test", client)
        self.assertEqual([m.id for m in result.models], ["first", "second"])
        self.assertIsNone(result.models[0].capabilities.image_input)

    def test_openrouter_and_anthropic_metadata(self):
        for provider, record in (
            ("OpenRouter", {"id": "model", "architecture": {"input_modalities": ["text", "image"]},
                            "supported_parameters": ["response_format", "tools"]}),
            ("Anthropic", {"id": "model", "capabilities": {"image_input": {"supported": True},
                            "structured_outputs": {"supported": False}}}),
        ):
            with self.subTest(provider=provider), httpx.Client(transport=httpx.MockTransport(
                lambda request: httpx.Response(200, json={"data": [record]})
            )) as client:
                model = discover_models(provider, "https://example.test/v1", "test", client).models[0]
                self.assertTrue(model.capabilities.image_input)
                self.assertEqual(model.capabilities.structured_output, provider == "OpenRouter")

    def test_resolver_uses_only_explicit_routes(self):
        cache = ModelRegistry()
        from providers.catalog import CatalogResult
        cache.update("Gemini", "https://example.test", CatalogResult((
            ModelInfo("text", "text", Capabilities(image_input=False)),
            ModelInfo("vision", "vision", Capabilities(image_input=True)),
        ), "Gemini"))
        resolver = CapabilityResolver(cache.snapshot())
        bad = ModelRoute("Gemini", "https://example.test", "text")
        good = ModelRoute("Gemini", "https://example.test", "vision")
        with self.assertRaises(ValueError):
            resolver.resolve([bad], ("image_input",))
        result = resolver.resolve([bad, good], ("image_input", "structured_output"))
        self.assertEqual(result.route, good)
        self.assertEqual(result.unknown, ("structured_output",))

    def test_anthropic_stream(self):
        answer = decision("done", message="Finished")
        events = [
            {"type": "content_block_delta", "delta": {"text": answer.model_dump_json()}},
            {"type": "message_delta", "delta": {"stop_reason": "end_turn"}},
        ]
        stream = "".join("data: " + json.dumps(e) + "\n\n" for e in events)
        with httpx.Client(transport=httpx.MockTransport(
            lambda request: httpx.Response(200, text=stream)
        )) as client:
            provider = AnthropicProvider(Settings(model="test", endpoint="https://example.test/v1"), "test", client)
            obs = Observation(0, "Desktop", Bounds(0, 0, 10, 10), b"image", b"", [])
            self.assertEqual(provider.decide("goal", obs, []), answer)
        self.assertIn("Anthropic", {p.name for p in PROVIDERS.all()})
