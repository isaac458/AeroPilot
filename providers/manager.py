"""Construct planner adapters through the provider registry."""
from providers.registry import PROVIDERS


def create_provider(settings, credentials, registry=PROVIDERS):
    if settings.vision_transport == "Realtime images":
        if settings.provider != "OpenAI" or settings.endpoint.rstrip("/") != "https://api.openai.com/v1":
            raise ValueError("Realtime images require the official OpenAI endpoint.")
        from providers.realtime_vision import RealtimeVisionProvider
        return RealtimeVisionProvider(settings, credentials.get(settings))
    definition = registry.get(settings.provider)
    return definition.factory(settings, credentials.get(settings))
