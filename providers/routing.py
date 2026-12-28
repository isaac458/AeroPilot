"""Resolve explicitly configured model routes without implicit provider changes."""
from dataclasses import dataclass
from typing import Iterable
from providers.registry import Capabilities, ModelInfo, PROVIDERS


@dataclass(frozen=True)
class ModelRoute:
    provider: str
    endpoint: str
    model: str


@dataclass(frozen=True)
class RouteResult:
    route: ModelRoute
    unknown: tuple[str, ...] = ()


class CapabilityResolver:
    def __init__(self, catalogs: dict[tuple[str, str], Iterable[ModelInfo]]):
        self.catalogs = catalogs

    def resolve(self, routes: Iterable[ModelRoute], required: tuple[str, ...]) -> RouteResult:
        """Routes are considered in caller-supplied order. Fallback is always explicit."""
        valid = {f for f in Capabilities.__dataclass_fields__}
        if any(name not in valid for name in required):
            raise ValueError("Unknown capability requested.")
        for route in routes:
            PROVIDERS.get(route.provider)
            models = self.catalogs.get((route.provider, route.endpoint.rstrip("/")), ())
            model = next((m for m in models if m.id == route.model), None)
            caps = model.capabilities if model else Capabilities()
            if any(getattr(caps, name) is False for name in required):
                continue
            return RouteResult(route, tuple(name for name in required if getattr(caps, name) is None))
        raise ValueError("No configured model supports the requested capabilities.")
