"""Bounded retry timing and safe user-facing provider error summaries."""
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
import httpx
from openai import APIConnectionError, APITimeoutError
from urllib.error import HTTPError, URLError


def status_code(error):
    return (getattr(error, "status_code", None) or
            getattr(getattr(error, "response", None), "status_code", None) or
            getattr(error, "code", None))


def retry_after_seconds(error):
    response = getattr(error, "response", None)
    headers = getattr(response, "headers", None) or getattr(error, "headers", None) or {}
    value = (headers.get("retry-after") or headers.get("Retry-After")) if hasattr(headers, "get") else None
    if value is None:
        return None
    try:
        return max(0.0, float(value.strip()))
    except (ValueError, AttributeError):
        try:
            moment = parsedate_to_datetime(str(value))
            if moment.tzinfo is None:
                moment = moment.replace(tzinfo=timezone.utc)
            return max(0.0, (moment - datetime.now(timezone.utc)).total_seconds())
        except (TypeError, ValueError, OverflowError):
            return None


def is_transient_provider_error(error):
    status = status_code(error)
    if isinstance(status, int):
        return status == 429 or 500 <= status <= 599
    return isinstance(error, (APIConnectionError, httpx.TransportError, HTTPError,
                              URLError, TimeoutError))


class ProviderRetryPolicy:
    """A finite retry budget with Retry-After and capped exponential backoff."""

    def __init__(self, retry_limit=2, base_delay=1.0, max_backoff=30.0,
                 max_retry_after=300.0):
        self.retry_limit = max(0, min(5, int(retry_limit)))
        self.base_delay = max(0.0, float(base_delay))
        self.max_backoff = max(0.0, float(max_backoff))
        self.max_retry_after = max(0.0, float(max_retry_after))
        self.retries = 0

    def next_delay(self, error):
        if self.retries >= self.retry_limit or not is_transient_provider_error(error):
            return None
        requested = retry_after_seconds(error)
        if requested is not None:
            # Never retry before the provider's requested delay. If it is too long,
            # stop and surface the error instead of ignoring Retry-After.
            if requested > self.max_retry_after:
                return None
            delay = requested
        else:
            delay = min(self.max_backoff, self.base_delay * (2 ** self.retries))
        self.retries += 1
        return delay

    def recovered(self):
        self.retries = 0

    @staticmethod
    def wait(control, delay):
        # Control.sleep checkpoints stop, steering and pause while waiting.
        control.sleep(delay)


def provider_error_message(error):
    """Return a useful, non-sensitive status message for AeroPilot's chat UI."""
    status = status_code(error)
    if isinstance(error, (APITimeoutError, httpx.TimeoutException, TimeoutError)):
        return "The provider request timed out. AeroPilot stopped after its bounded retries."
    if status == 429:
        return "The provider rate limit was reached (HTTP 429). AeroPilot stopped after its bounded retries."
    if isinstance(status, int) and 500 <= status <= 599:
        return f"The provider is temporarily unavailable (HTTP {status}). AeroPilot stopped after its bounded retries."
    if isinstance(error, (APIConnectionError, httpx.TransportError, URLError)):
        return "AeroPilot could not connect to the provider after its bounded retries. Check the connection and try again."
    if isinstance(status, int):
        return f"The provider rejected the request (HTTP {status}). Check the provider settings and try again."
    return "The provider request failed. Check the provider settings and connectivity."


def explicitly_free_model(model):
    """Only auto-fallback to IDs that explicitly identify a free route."""
    value = (model or "").strip().lower()
    return value == "openrouter/free" or value.endswith(":free")
