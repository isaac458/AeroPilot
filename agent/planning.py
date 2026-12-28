"""Resolve the selected planning model before constructing its adapter."""
from providers.catalog import MODELS
from providers.manager import create_provider
from providers.routing import CapabilityResolver, ModelRoute


class PlanningServices:
    def __init__(self, models=MODELS, provider_factory=create_provider):
        self.models = models
        self.provider_factory = provider_factory

    def planner(self, settings, credentials, notify, required):
        route = ModelRoute(settings.provider, settings.endpoint, settings.model)
        resolver = CapabilityResolver(self.models.snapshot())
        result = resolver.resolve([route], required)
        if result.unknown:
            notify("Model capabilities not reported: " + ", ".join(result.unknown))
        fallback_settings = None
        if settings.fallback_model and settings.fallback_model != settings.model:
            from dataclasses import replace
            fallback_settings = replace(settings, model=settings.fallback_model)
            resolver.resolve([ModelRoute(settings.provider, settings.endpoint, settings.fallback_model)], required)
        primary = self.provider_factory(settings, credentials)
        if fallback_settings:
            from providers.fallback import FallbackPlanner
            return FallbackPlanner(primary, self.provider_factory(fallback_settings, credentials),
                                   settings.fallback_model, notify)
        return primary

    def create(self, settings, credentials, notify):
        route = ModelRoute(settings.provider, settings.endpoint, settings.model)
        if settings.fallback_model and settings.vision_transport != "Per step":
            raise ValueError("Model fallback requires per-step planning.")
        if settings.role_profiles:
            from providers.profile_router import ProfileRouter
            return ProfileRouter(settings, credentials, notify)
        if settings.provider == "Gemini" and settings.gemini_routing:
            from providers.gemini_router import GeminiRouter
            return GeminiRouter(settings, credentials.get(settings), notify)
        return self.planner(settings, credentials, notify, ("image_input", "structured_output"))
