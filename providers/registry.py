"""Provider definitions and model capabilities shared by the UI and runtime."""
from dataclasses import dataclass, fields
from typing import Callable


@dataclass(frozen=True)
class Capabilities:
    text_input: bool | None = None
    text_output: bool | None = None
    image_input: bool | None = None
    structured_output: bool | None = None
    streaming: bool | None = None
    tool_calling: bool | None = None
    audio_input: bool | None = None
    audio_output: bool | None = None
    realtime_audio: bool | None = None
    video_streaming: bool | None = None
    native_video: bool | None = None

    def describe(self):
        return ", ".join(
            f"{field.name.replace('_', ' ')}: "
            + ("unknown" if getattr(self, field.name) is None else
               "yes" if getattr(self, field.name) else "no")
            for field in fields(self)
        )


@dataclass(frozen=True)
class ModelInfo:
    id: str
    name: str
    capabilities: Capabilities = Capabilities()
    size_bytes: int | None = None
    source: str = "catalog"


@dataclass(frozen=True)
class ProviderDefinition:
    name: str
    kind: str
    endpoint: str
    default_model: str
    factory: Callable


class ProviderRegistry:
    def __init__(self):
        self._providers = {}

    def register(self, definition: ProviderDefinition):
        if definition.name in self._providers:
            raise ValueError("Provider already registered: " + definition.name)
        self._providers[definition.name] = definition

    def get(self, name):
        try:
            return self._providers[name]
        except KeyError:
            raise ValueError("Unknown provider: " + name) from None

    def all(self):
        return tuple(self._providers.values())


def _responses(settings, key):
    from providers.openai_provider import OpenAIProvider
    return OpenAIProvider(settings, key)


def _gemini(settings, key):
    from providers.gemini_provider import GeminiProvider
    return GeminiProvider(settings, key)


def _chat(settings, key):
    from providers.chat_compatible import CompatibleChatProvider
    return CompatibleChatProvider(settings, key)


def _anthropic(settings, key):
    from providers.anthropic_provider import AnthropicProvider
    return AnthropicProvider(settings, key)


def _local(settings, key):
    raise ValueError("Local commands support opening applications and typing in a new Notepad window.")


PROVIDERS = ProviderRegistry()
for definition in (
    ProviderDefinition("OpenAI", "Cloud", "https://api.openai.com/v1", "gpt-5.4-mini", _responses),
    ProviderDefinition("Gemini", "Cloud", "https://generativelanguage.googleapis.com/v1beta/openai",
                       "gemini-3.1-flash-lite", _gemini),
    ProviderDefinition("Chat Completions", "Custom", "", "", _chat),
    ProviderDefinition("Local commands", "Local", "", "Direct commands", _local),
    ProviderDefinition("Anthropic", "Cloud", "https://api.anthropic.com/v1", "", _anthropic),
    ProviderDefinition("OpenRouter", "Cloud", "https://openrouter.ai/api/v1", "", _responses),
    ProviderDefinition("Compatible", "Custom", "", "", _responses),
):
    PROVIDERS.register(definition)
