"""Non-secret preferences and persistent/session-only provider credentials."""
from dataclasses import asdict, dataclass, fields, field
import json
import logging
import os
import sys
from pathlib import Path

log = logging.getLogger(__name__)
SERVICE_NAME = "AeroPilot"
_UNSET = object()

ROOT = Path(__file__).resolve().parent.parent
SETTINGS_PATH = (Path(os.environ.get("LOCALAPPDATA", Path.home())) / "AeroPilot" / "settings.json"
                 if getattr(sys, "frozen", False) else ROOT / "config" / "settings.json")


@dataclass
class Settings:
    provider: str = "Gemini"
    provider_profiles: list[dict] = field(default_factory=list)
    role_profiles: dict[str, str] = field(default_factory=dict)
    endpoint: str = "https://generativelanguage.googleapis.com/v1beta/openai"
    model: str = "gemini-3.1-flash-lite"
    model_capabilities: dict = field(default_factory=dict)
    fallback_model: str = ""
    gemini_routing: bool = True
    gemini_vision_model: str = "gemini-3.1-flash-lite"
    gemini_reasoning_model: str = "gemini-3.6-flash"
    gemini_verify_model: str = "gemini-3.1-flash-lite"
    gemini_live_model: str = "gemini-live-1"
    gemini_voice: str = "Kore"
    gemini_verify: bool = True
    vision_transport: str = "Per step"
    realtime_model: str = "gpt-realtime-2.1"
    realtime_voice: str = "alloy"
    max_steps: int = 40
    retry_limit: int = 2
    requests_per_minute: int = 60
    approval_mode: str = "Autonomous"
    image_width: int = 1920
    performance_profile: str = "Balanced"
    observation_interval_ms: int = 250
    mouse_speed: int = 50
    capture_enabled: bool = True
    # External screen and microphone sharing are separate opt-in permissions.
    send_screen: bool = False
    send_audio: bool = False
    offline_mode: bool = False
    voice_engine: str = "Gemini Live"
    # Who handles speech, independent of the model that runs tasks. Empty: not chosen yet.
    stt_engine: str = ""
    stt_model: str = ""
    stt_endpoint: str = ""
    live_speech_output: bool = False
    local_whisper_path: str = ""
    audio_device: int = -1
    voice_auto_send: bool = True
    read_aloud: bool = False
    preview: bool = False
    always_on_top: bool = False
    # Persist a stable window signature, never a HWND (which changes on restart).
    target_window_title: str = ""
    target_window_process: str = ""
    # Desktop is the product default; screen sharing remains separately opted in.
    observation_scope: str = "desktop"
    accent: str = "Mono"
    glass_level: int = 70
    reduced_motion: bool = False
    compact_on_start: bool = True
    recover_conversation: bool = False
    check_updates_on_startup: bool = True
    language: str = "en"  # "en" or "ar"
    settings_revision: int = 1

    @classmethod
    def fresh(cls):
        """A new install: no model is chosen until the user picks one."""
        return cls(model="", gemini_routing=False, gemini_vision_model="",
                   gemini_reasoning_model="", gemini_verify=False, gemini_verify_model="")

    @classmethod
    def load(cls, path=SETTINGS_PATH):
        try:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
            if "voice_engine" not in data:
                data["voice_engine"] = "OpenAI"
            allowed = {field.name for field in fields(cls)}
            result = cls(**{k: v for k, v in data.items() if k in allowed})
            # OpenAI retires these names in early 2027.
            if result.realtime_model == "gpt-realtime":
                result.realtime_model = "gpt-realtime-2.1"
            if "api.openai.com" in result.endpoint and getattr(result, "stt_model", "") == "whisper-1":
                result.stt_model = "gpt-transcribe"
            if "observation_scope" not in data:
                saved_target = str(data.get("target_window_title", "") or "").strip()
                result.observation_scope = (
                    "window" if saved_target and saved_target.casefold() != "__desktop__"
                    else "desktop"
                )
            from app.provider_profiles import make_profile, ROLES
            profiles = []
            for item in result.provider_profiles if isinstance(result.provider_profiles, list) else []:
                try:
                    profile = make_profile(item["name"], item["protocol"], item["endpoint"], item["model"],
                                           item["id"], item.get("capabilities"), item.get("capability_evidence"))
                    if profile["id"] and all(p["id"] != profile["id"] for p in profiles):
                        profiles.append(profile)
                except (KeyError, TypeError, ValueError, AttributeError):
                    continue
            result.provider_profiles = profiles
            ids = {p["id"] for p in profiles}
            result.role_profiles = {role: value for role, value in
                                    (result.role_profiles.items() if isinstance(result.role_profiles, dict) else [])
                                    if role in ROLES and isinstance(value, str) and value in ids}
            if "gemini_routing" not in data and result.requests_per_minute == 12:
                result.requests_per_minute = 60
            if "gemini_routing" not in data and result.provider == "Gemini":
                result.voice_engine = "Gemini Live"
                result.send_audio = False
            if result.provider == "Ollama":
                defaults = cls()
                result.provider, result.endpoint, result.model = defaults.provider, defaults.endpoint, defaults.model
                result.fallback_model = ""
                result.vision_transport = "Per step"
                result.send_screen = False
                result.send_audio = False
                result.voice_engine = defaults.voice_engine
            from providers.registry import PROVIDERS
            if result.provider not in {p.name for p in PROVIDERS.all()}:
                return cls()
            if result.vision_transport not in ("Per step", "Realtime images"):
                result.vision_transport = "Per step"
            if result.observation_scope not in {"window", "desktop"}:
                result.observation_scope = "desktop"
            if result.voice_engine not in ("OpenAI", "Local Whisper", "Gemini Live"):
                result.voice_engine = "Gemini Live"
            if getattr(sys, "frozen", False) and result.voice_engine == "Local Whisper":
                result.voice_engine = "Gemini Live" if result.provider == "Gemini" else "OpenAI"
                result.send_audio = False
            # Older files hold limits that never reached the engine: applying the
            # old defaults now would make it weaker than before.
            if data.get("settings_revision", 0) < 1:
                if result.max_steps == 20:
                    result.max_steps = 40
                if result.image_width == 1400:
                    result.image_width = 1920
                result.settings_revision = 1
            # The one-window option was removed: the engine needs the whole desktop.
            result.observation_scope = "desktop"
            result.max_steps = max(1, min(100, int(result.max_steps)))
            result.retry_limit = max(0, min(5, int(result.retry_limit)))
            result.requests_per_minute = max(1, min(60, int(result.requests_per_minute)))
            # Approval prompts were removed at the owner's request.
            result.approval_mode = "Autonomous"
            result.image_width = max(640, min(2560, int(result.image_width)))
            result.observation_interval_ms = max(125, min(2000, int(result.observation_interval_ms)))
            if result.performance_profile not in ("Low Resource", "Balanced", "High Performance", "Custom"):
                result.performance_profile = "Custom"
            result.mouse_speed = max(1, min(100, int(result.mouse_speed)))
            result.audio_device = int(result.audio_device)
            # Keep older saved configurations online-only; the UI no longer
            # exposes a global offline switch.
            result.offline_mode = False
            from ui.design import ACCENTS
            if result.accent not in ACCENTS:
                result.accent = "Indigo"
            result.glass_level = max(0, min(100, int(result.glass_level)))
            return result
        except (OSError, ValueError, TypeError, AttributeError):
            return cls()

    def save(self, path=SETTINGS_PATH):
        path = Path(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(".tmp")
        temporary.write_text(json.dumps(asdict(self), indent=2), encoding="utf-8")
        temporary.replace(path)


def _default_credential_backend():
    """Return a verified Windows Credential Manager keyring backend, or None."""
    try:
        import keyring
        backend = keyring.get_keyring()
    except Exception:
        log.warning("Secure credential storage is unavailable; using session-only storage.")
        return None
    name = f"{type(backend).__module__}.{type(backend).__qualname__}"
    if "Windows" in name and "WinVault" in name:
        return backend
    log.warning("Verified Windows Credential Manager backend unavailable; using session-only storage.")
    return None


class SessionCredentials:
    def __init__(self, backend=_UNSET):
        self.keys = {}
        self._backend = _default_credential_backend() if backend is _UNSET else backend

    @property
    def persistent(self):
        return self._backend is not None

    @staticmethod
    def _scope(settings):
        profile_id = getattr(settings, "_profile_id", "")
        if profile_id:
            return ("profile", profile_id)
        return (settings.provider, settings.endpoint.rstrip("/"))

    @staticmethod
    def _account_key(scope):
        if scope[0] == "profile":
            return f"profile:{scope[1]}"
        return f"main:{scope[0]}:{scope[1]}"

    def set(self, settings, key):
        scope = self._scope(settings)
        self.keys[scope] = key
        if self._backend is not None:
            try:
                self._backend.set_password(SERVICE_NAME, self._account_key(scope), key)
            except Exception as exc:
                log.warning("Could not persist credential (%s); kept for current session only.",
                            type(exc).__name__)

    def get(self, settings):
        scope = self._scope(settings)
        if self.keys.get(scope):
            return self.keys[scope]
        if self._backend is not None:
            try:
                value = self._backend.get_password(SERVICE_NAME, self._account_key(scope))
            except Exception as exc:
                log.warning("Could not read credential (%s).", type(exc).__name__)
                value = None
            if value:
                self.keys[scope] = value
                return value
        if scope == ("Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"):
            return os.environ.get("GEMINI_API_KEY", "")
        if settings.provider == "Compatible":
            return os.environ.get("AEROPILOT_API_KEY", "")
        if scope == ("OpenAI", "https://api.openai.com/v1"):
            return os.environ.get("OPENAI_API_KEY", "")
        return ""

    def delete(self, target):
        scope = ("profile", target) if isinstance(target, str) else self._scope(target)
        self.keys.pop(scope, None)
        if self._backend is not None:
            try:
                self._backend.delete_password(SERVICE_NAME, self._account_key(scope))
            except Exception as exc:
                if type(exc).__name__ not in ("PasswordDeleteError", "KeyError"):
                    log.warning("Could not delete credential (%s).", type(exc).__name__)

