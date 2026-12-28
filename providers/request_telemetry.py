"""Safe metadata-only telemetry for provider requests."""
import base64
from datetime import datetime, timezone
from io import BytesIO
import json
import logging
from logging.handlers import RotatingFileHandler
import os
from pathlib import Path
import re
import time

from PIL import Image


def _timestamp():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def _logger():
    logger = logging.getLogger("aeropilot.provider_request")
    if logger.handlers:
        return logger
    directory = Path(os.environ.get("LOCALAPPDATA", Path.home())) / "AeroPilot" / "logs"
    try:
        directory.mkdir(parents=True, exist_ok=True)
        handler = RotatingFileHandler(directory / "provider-requests.jsonl", maxBytes=1_000_000,
                                      backupCount=2, encoding="utf-8")
        handler.setFormatter(logging.Formatter("%(message)s"))
        logger.addHandler(handler)
        logger.setLevel(logging.INFO)
        logger.propagate = False
    except OSError:
        logger.addHandler(logging.NullHandler())
    return logger


def _image_metadata(data_url):
    result = {"mime_type": None, "width": None, "height": None,
              "encoded_image_byte_count": None, "base64_char_count": None}
    if not isinstance(data_url, str) or not data_url.startswith("data:") or "," not in data_url:
        return result
    header, encoded = data_url.split(",", 1)
    result["mime_type"] = header[5:].split(";", 1)[0] or None
    result["base64_char_count"] = len(encoded)
    try:
        payload = base64.b64decode(encoded, validate=True)
        result["encoded_image_byte_count"] = len(payload)
        with Image.open(BytesIO(payload)) as image:
            result["width"], result["height"] = image.size
    except (ValueError, OSError):
        pass
    return result


class ProviderRequestTelemetry:
    """Collect request shape and response timing without retaining content."""

    def __init__(self, requested_model, started_at=None, monotonic_started=None,
                 secret_values=()):
        self.started_at = started_at or _timestamp()
        self.monotonic_started = monotonic_started if monotonic_started is not None else time.perf_counter()
        self._secret_values = tuple(value for value in secret_values if isinstance(value, str) and value)
        self.first_event_ms = None
        self.record = {
            "event": "provider_request",
            "requested_model": requested_model,
            "actual_model": None,
            "actual_provider": None,
            "request_id": None,
            "request_started_at": self.started_at,
            "first_response_event_at": None,
            "completed_at": None,
            "time_to_first_event_ms": None,
            "total_latency_ms": None,
            "stream_requested": None,
            "stream_complete": False,
            "completion_status": "started",
            "cancel_or_timeout_reason": None,
            "exception_class": None,
            "http_status": None,
            "provider_error_code": None,
            "provider_error_type": None,
            "provider_error_message": None,
            "sanitized_error_body": None,
            "retry_after": None,
            "generation_id": None,
            "serialized_image_part_count": 0,
            "image_content_part_count": 0,
            "image_mime_types": [],
            "image_dimensions": [],
            "encoded_image_byte_count": 0,
            "base64_char_count": 0,
            "serialized_request_seen": False,
        }

    @property
    def has_images(self):
        return self.record["image_content_part_count"] > 0

    def serialized_request(self, body):
        """Inspect the exact serialized request body; never retain image or text."""
        try:
            request = json.loads(body)
        except (TypeError, ValueError, UnicodeDecodeError):
            return
        self.record["serialized_request_seen"] = True
        self.record["stream_requested"] = request.get("stream")
        images = []
        for message in request.get("input", []) if isinstance(request.get("input"), list) else []:
            content = message.get("content", []) if isinstance(message, dict) else []
            if not isinstance(content, list):
                continue
            for part in content:
                if isinstance(part, dict) and part.get("type") == "input_image":
                    images.append(_image_metadata(part.get("image_url")))
        self.record["serialized_image_part_count"] = len(images)
        self.record["image_content_part_count"] = len(images)
        self.record["image_mime_types"] = [image["mime_type"] for image in images]
        self.record["image_dimensions"] = [
            {"width": image["width"], "height": image["height"]} for image in images
        ]
        self.record["encoded_image_byte_count"] = sum(image["encoded_image_byte_count"] or 0
                                                       for image in images)
        self.record["base64_char_count"] = sum(image["base64_char_count"] or 0 for image in images)

    def response_event(self, event):
        if self.first_event_ms is None:
            self.first_event_ms = round((time.perf_counter() - self.monotonic_started) * 1000, 1)
            self.record["time_to_first_event_ms"] = self.first_event_ms
            self.record["first_response_event_at"] = _timestamp()
        response = getattr(event, "response", None)
        if response is not None:
            self.observe_response(response)

    def observe_response(self, response):
        model = getattr(response, "model", None)
        if isinstance(model, str) and model:
            self.record["actual_model"] = model
        request_id = getattr(response, "id", None) or getattr(response, "_request_id", None)
        if isinstance(request_id, str) and request_id:
            self.record["request_id"] = request_id
        provider = (getattr(response, "provider", None) or
                    getattr(response, "provider_name", None))
        extra = getattr(response, "model_extra", None)
        if not isinstance(provider, str) and isinstance(extra, dict):
            provider = extra.get("provider") or extra.get("provider_name")
        if isinstance(provider, str) and provider:
            self.record["actual_provider"] = provider

    def observe_http_response(self, response):
        self.record["http_status"] = getattr(response, "status_code", None)
        headers = getattr(response, "headers", {})
        self.record["retry_after"] = headers.get("retry-after")
        request_id = (headers.get("x-request-id") or headers.get("x-openrouter-request-id") or
                      headers.get("request-id"))
        if request_id:
            self.record["request_id"] = str(request_id)
        generation_id = headers.get("x-generation-id") or headers.get("x-openrouter-generation-id")
        if generation_id:
            self.record["generation_id"] = str(generation_id)
        provider = headers.get("x-openrouter-provider") or headers.get("x-provider-name")
        if provider:
            self.record["actual_provider"] = str(provider)
        model = headers.get("x-openrouter-model") or headers.get("x-model-id")
        if model:
            self.record["actual_model"] = str(model)
        if int(getattr(response, "status_code", 200) or 200) >= 400:
            try:
                response.read()
                body = response.json()
            except Exception:
                body = None
            if isinstance(body, (dict, list)):
                self.record["sanitized_error_body"] = self._sanitize(body)
                error = body.get("error") if isinstance(body, dict) else None
                if isinstance(error, dict):
                    code = error.get("code")
                    error_type = error.get("error_type") or error.get("type")
                    message = error.get("message")
                    if isinstance(code, (str, int)):
                        self.record["provider_error_code"] = code
                    if isinstance(error_type, str):
                        self.record["provider_error_type"] = self._sanitize(error_type)
                    if isinstance(message, str):
                        self.record["provider_error_message"] = self._sanitize(message[:2000])

    def _sanitize(self, value, key_name=""):
        sensitive = ("api_key", "apikey", "authorization", "secret", "password", "prompt",
                     "screenshot", "base64", "image_url", "input", "content", "token", "user_id")
        if any(word in key_name.lower() for word in sensitive):
            return "[REDACTED]"
        if isinstance(value, dict):
            return {str(key): self._sanitize(item, str(key)) for key, item in value.items()}
        if isinstance(value, list):
            return [self._sanitize(item, key_name) for item in value]
        if isinstance(value, str):
            text = value
            for secret in self._secret_values:
                text = text.replace(secret, "[REDACTED]")
            text = re.sub(r"(?i)bearer\s+[^\s,;]+", "Bearer [REDACTED]", text)
            text = re.sub(r"data:image/[^;]+;base64,[A-Za-z0-9+/=]+", "[REDACTED_IMAGE]", text)
            if key_name.lower() == "raw" and text.lstrip().startswith(("{", "[")):
                try:
                    return self._sanitize(json.loads(text))
                except (TypeError, ValueError):
                    pass
            return text
        return value

    def finish(self, status, *, reason=None, exception=None, http_status=None,
               response=None, stream_complete=False):
        if response is not None:
            self.observe_response(response)
        body = getattr(exception, "body", None) if exception is not None else None
        error = body.get("error") if isinstance(body, dict) else None
        if isinstance(error, dict):
            code = error.get("code")
            error_type = error.get("error_type") or error.get("type")
            if isinstance(code, (str, int)):
                self.record["provider_error_code"] = code
            if isinstance(error_type, str):
                self.record["provider_error_type"] = error_type
            message = error.get("message")
            if isinstance(message, str):
                self.record["provider_error_message"] = self._sanitize(message[:2000])
            self.record["sanitized_error_body"] = self._sanitize(body)
        response_obj = getattr(exception, "response", None) if exception is not None else None
        if response_obj is not None:
            try:
                self.observe_http_response(response_obj)
            except Exception:
                pass
        self.record.update({
            "completed_at": _timestamp(),
            "total_latency_ms": round((time.perf_counter() - self.monotonic_started) * 1000, 1),
            "completion_status": status,
            "stream_complete": bool(stream_complete),
            "cancel_or_timeout_reason": reason,
            "exception_class": type(exception).__name__ if exception is not None else None,
            "http_status": http_status or self.record["http_status"],
        })
        try:
            _logger().info(json.dumps(self.record, ensure_ascii=True, separators=(",", ":")))
        except Exception:
            # Diagnostics must never turn a successful provider response into a failure.
            pass
