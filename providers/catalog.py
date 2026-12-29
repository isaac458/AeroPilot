"""Read model catalogs from explicitly configured provider endpoints."""
from dataclasses import dataclass
from threading import RLock
import httpx

from providers.registry import Capabilities, ModelInfo


def _supported(value):
    if isinstance(value, dict):
        value = value.get("supported")
    return value if isinstance(value, bool) else None


# speech, picture and embedding models cannot run tasks
_NOT_FOR_TASKS = {
    "Gemini": ("-tts", "-image", "embedding", "-live", "native-audio"),
    "OpenAI": ("tts", "whisper", "transcribe", "embedding", "dall-e", "-image", "moderation",
               "realtime", "-audio", "sora"),
}


def _runs_tasks(provider, name):
    return not any(tag in name for tag in _NOT_FOR_TASKS.get(provider, ()))


def _model_from_record(provider, row):
    name = row.get("id") or row.get("name") or ""
    if not name:
        return None
    caps = Capabilities()
    if provider == "Anthropic":
        data = row.get("capabilities") or {}
        caps = Capabilities(image_input=_supported(data.get("image_input")),
                            structured_output=_supported(data.get("structured_outputs")))
    elif provider == "OpenRouter":
        architecture = row.get("architecture") or {}
        inputs = architecture.get("input_modalities")
        params = row.get("supported_parameters")
        caps = Capabilities(
            image_input=("image" in inputs) if isinstance(inputs, list) else None,
            structured_output=("response_format" in params or "structured_outputs" in params)
            if isinstance(params, list) else None,
            tool_calling=("tools" in params) if isinstance(params, list) else None,
        )
    return ModelInfo(name, row.get("display_name") or row.get("name") or name, caps, source="discovered")


@dataclass(frozen=True)
class CatalogResult:
    models: tuple[ModelInfo, ...]
    source: str


class ModelRegistry:
    """In-memory catalogs; entries are replaced only by successful discovery."""
    def __init__(self):
        self._catalogs = {}
        self._lock = RLock()

    def update(self, provider, endpoint, result):
        with self._lock:
            self._catalogs[(provider, endpoint.rstrip("/"))] = result.models

    def snapshot(self):
        with self._lock:
            return dict(self._catalogs)


MODELS = ModelRegistry()


def discover_models(provider, endpoint, key="", client=None):
    """Query only the selected endpoint. No model inference is requested."""
    endpoint = endpoint.rstrip("/")
    if not endpoint:
        raise ValueError("Enter a provider endpoint first.")
    own = client is None
    client = client or httpx.Client(timeout=10)
    try:
        headers = {"Authorization": "Bearer " + key} if key else {}
        url = endpoint + "/models"
        if provider == "Anthropic":
            headers = {"anthropic-version": "2023-06-01", "x-api-key": key}
        if provider == "Gemini" and endpoint == "https://generativelanguage.googleapis.com/v1beta/openai":
            url = "https://generativelanguage.googleapis.com/v1beta/models"
            headers = {"x-goog-api-key": key}
            rows = []
            token = None
            for _ in range(20):
                response = client.get(url, headers=headers, params={"pageToken": token} if token else None)
                response.raise_for_status()
                data = response.json()
                rows.extend(r for r in data.get("models", [])
                            if "generateContent" in r.get("supportedGenerationMethods", [])
                            and _runs_tasks("Gemini", r.get("name", "")))
                token = data.get("nextPageToken")
                if not token:
                    break
            models = tuple(ModelInfo(r["name"].removeprefix("models/"), r.get("displayName") or r["name"],
                                     source="discovered")
                           for r in rows if r.get("name"))
        else:
            rows = []
            params = None
            for _ in range(20):
                response = client.get(url, headers=headers, params=params)
                response.raise_for_status()
                data = response.json()
                rows.extend(data.get("data", []))
                if provider != "Anthropic" or not data.get("has_more") or not data.get("last_id"):
                    break
                params = {"after_id": data["last_id"]}
            models = tuple(m for r in rows if (m := _model_from_record(provider, r))
                           and _runs_tasks(provider, m.id))
        return CatalogResult(models, provider)
    finally:
        if own:
            client.close()
