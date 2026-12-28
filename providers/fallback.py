"""Opt-in, same-provider fallback for transient inference failures."""
import httpx
from openai import APIConnectionError, APIStatusError
from urllib.error import HTTPError, URLError
from providers.retry import explicitly_free_model


def transient(error):
    if isinstance(error, (APIStatusError, httpx.HTTPStatusError, HTTPError)):
        status = (getattr(error, "status_code", None) or
                  getattr(getattr(error, "response", None), "status_code", None) or
                  getattr(error, "code", None))
        return status == 429 or (status is not None and 500 <= status < 600)
    return isinstance(error, (APIConnectionError, httpx.TransportError, URLError, TimeoutError))


class FallbackPlanner:
    def __init__(self, primary, fallback, name, notify):
        self.primary, self.fallback = primary, fallback
        self.name, self.notify = name, notify
        self.using_fallback = False

    def decide(self, *args, **kwargs):
        if self.using_fallback:
            return self.fallback.decide(*args, **kwargs)
        try:
            return self.primary.decide(*args, **kwargs)
        except Exception as exc:
            cancel = kwargs.get("cancel")
            if (cancel and cancel.event.is_set()) or not transient(exc):
                raise
            if not self.fallback or not explicitly_free_model(self.name):
                raise
            self.using_fallback = True
            self.notify("Primary model unavailable. Switching to configured fallback: " + self.name)
            return self.fallback.decide(*args, **kwargs)

    def close(self):
        for provider in (self.primary, self.fallback):
            if hasattr(provider, "close"):
                provider.close()
