"""Nonsecret provider profiles and role selections."""
from dataclasses import replace
from urllib.parse import urlparse
from uuid import uuid4

from providers.registry import PROVIDERS
from providers.registry import Capabilities

ROLES = ("action", "vision", "reasoning", "verification", "audio")


def make_profile(name, protocol, endpoint, model, profile_id=None, capabilities=None, evidence=None):
    name, endpoint, model = name.strip(), endpoint.strip().rstrip("/"), model.strip()
    address = urlparse(endpoint)
    if not name or not model or protocol not in {p.name for p in PROVIDERS.all() if p.kind != "Local"}:
        raise ValueError("Enter a name, protocol and model.")
    if address.scheme not in ("http", "https") or not address.netloc or address.username or address.password:
        raise ValueError("Enter a valid API base URL.")
    profile = {"id": profile_id or uuid4().hex, "name": name, "protocol": protocol,
               "endpoint": endpoint, "model": model}
    if capabilities:
        allowed = Capabilities.__dataclass_fields__
        profile["capabilities"] = {k: v for k, v in capabilities.items()
                                   if k in allowed and isinstance(v, bool)}
    if isinstance(evidence, dict):
        allowed = Capabilities.__dataclass_fields__
        clean = {source: {k: v for k, v in values.items() if k in allowed and isinstance(v, bool)}
                 for source, values in evidence.items()
                 if source in ("discovered", "verified") and isinstance(values, dict)}
        if clean:
            profile["capability_evidence"] = clean
    return profile


def profile_settings(settings, profile):
    evidence = profile.get("capability_evidence", {})
    capabilities = {**evidence.get("discovered", {}), **profile.get("capabilities", {}),
                    **evidence.get("verified", {})}
    result = replace(settings, provider=profile["protocol"], endpoint=profile["endpoint"],
                     model=profile["model"], model_capabilities=capabilities,
                     vision_transport="Per step", gemini_routing=False,
                     fallback_model="")
    result._profile_id = profile["id"]
    return result


def find_profile(settings, profile_id):
    return next((p for p in settings.provider_profiles if p.get("id") == profile_id), None)


def supports_audio(profile):
    return ((profile["protocol"] == "Gemini" and
             profile["endpoint"] == "https://generativelanguage.googleapis.com/v1beta/openai") or
            (profile["protocol"] == "OpenAI" and profile["endpoint"] == "https://api.openai.com/v1"))


def supports_voice_transport(settings):
    """Check the selected voice engine against its actual service endpoint."""
    endpoint = settings.endpoint.rstrip("/")
    if settings.voice_engine == "Gemini Live":
        return endpoint == "https://generativelanguage.googleapis.com/v1beta/openai"
    if settings.voice_engine == "OpenAI":
        return settings.provider == "OpenAI" and endpoint == "https://api.openai.com/v1"
    return False


_GEMINI = "https://generativelanguage.googleapis.com/v1beta/openai"
# engine: (provider for the key, endpoint, default model)
SPEECH_ENGINES = {
    "Gemini Live": ("Gemini", _GEMINI, "gemini-live-1"),
    "Gemini": ("Gemini", _GEMINI, "gemini-3.1-flash-lite"),
    "OpenAI": ("OpenAI", "https://api.openai.com/v1", "gpt-transcribe"),
    "Groq": ("Compatible", "https://api.groq.com/openai/v1", "whisper-large-v3"),
    "Custom": ("Compatible", "", "whisper-1"),
    "Local Whisper": ("Local commands", "", ""),
}


def voice_settings(settings):
    engine = getattr(settings, "stt_engine", "")
    if engine in SPEECH_ENGINES:
        provider, endpoint, default = SPEECH_ENGINES[engine]
        model = settings.stt_model or default
        live = engine == "Gemini Live"
        return replace(settings, provider=provider, endpoint=endpoint or settings.stt_endpoint,
                       model=model, gemini_live_model=model if live else settings.gemini_live_model,
                       voice_engine=engine if engine in ("Gemini Live", "Local Whisper") else "OpenAI")
    profile = find_profile(settings, settings.role_profiles.get("audio", ""))
    if not profile or not supports_audio(profile):
        return settings
    if profile["protocol"] == "Gemini":
        result = replace(settings, provider="Gemini", endpoint=profile["endpoint"],
                         voice_engine="Gemini Live", gemini_live_model=profile["model"])
    else:
        result = replace(settings, provider="OpenAI", endpoint=profile["endpoint"],
                         voice_engine="OpenAI", realtime_model=profile["model"])
    result._profile_id = profile["id"]
    return result
