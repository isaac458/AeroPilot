from datetime import datetime, timedelta, timezone
from email.utils import format_datetime
import threading
import time
import unittest
from types import SimpleNamespace

import httpx
from openai import APITimeoutError

from agent.control import Cancelled, Control
from providers.retry import (ProviderRetryPolicy, explicitly_free_model,
                             is_transient_provider_error, provider_error_message,
                             retry_after_seconds)


class StatusError(Exception):
    def __init__(self, status, headers=None):
        self.status_code = status
        self.response = SimpleNamespace(status_code=status, headers=headers or {})


class ProviderRetryTests(unittest.TestCase):
    def test_retries_rate_limit_server_errors_and_timeouts_only(self):
        for status in (429, 500, 502, 503, 504):
            self.assertTrue(is_transient_provider_error(StatusError(status)))
        self.assertTrue(is_transient_provider_error(httpx.ReadTimeout("timeout")))
        self.assertTrue(is_transient_provider_error(httpx.ConnectError("offline")))
        self.assertTrue(is_transient_provider_error(TimeoutError()))
        self.assertTrue(is_transient_provider_error(APITimeoutError(
            httpx.Request("GET", "https://provider.test"))))
        self.assertFalse(is_transient_provider_error(StatusError(400)))
        self.assertFalse(is_transient_provider_error(ValueError("bad input")))

    def test_exponential_backoff_is_bounded_by_retry_limit_and_cap(self):
        policy = ProviderRetryPolicy(retry_limit=4, base_delay=1, max_backoff=2)
        error = StatusError(503)
        self.assertEqual([policy.next_delay(error) for _ in range(4)], [1, 2, 2, 2])
        self.assertIsNone(policy.next_delay(error))
        policy.recovered()
        self.assertEqual(policy.next_delay(error), 1)

    def test_retry_after_seconds_and_http_date_take_precedence(self):
        self.assertEqual(retry_after_seconds(StatusError(429, {"Retry-After": "7"})), 7)
        future = datetime.now(timezone.utc) + timedelta(seconds=5)
        error = StatusError(503, {"Retry-After": format_datetime(future, usegmt=True)})
        self.assertGreaterEqual(retry_after_seconds(error), 3)

        policy = ProviderRetryPolicy(retry_limit=1, base_delay=1)
        self.assertEqual(policy.next_delay(StatusError(429, {"Retry-After": "7"})), 7)
        too_long = ProviderRetryPolicy(retry_limit=2, max_retry_after=10)
        self.assertIsNone(too_long.next_delay(StatusError(503, {"Retry-After": "11"})))

    def test_wait_uses_control_sleep_and_can_be_cancelled(self):
        class CancellableControl:
            def __init__(self):
                self.cancelled = threading.Event()
                self.replanning = threading.Event()
                self.running = threading.Event()
                self.running.set()
                self.in_action = False

            check_active = Control.check_active
            checkpoint = Control.checkpoint
            sleep = Control.sleep

        control = CancellableControl()
        timer = threading.Timer(0.08, control.cancelled.set)
        timer.start()
        started = time.monotonic()
        with self.assertRaises(Cancelled):
            ProviderRetryPolicy.wait(control, 5)
        timer.join()
        self.assertLess(time.monotonic() - started, 1)

    def test_provider_errors_are_user_safe_and_fallback_requires_free_marker(self):
        self.assertIn("rate limit", provider_error_message(StatusError(429)).lower())
        self.assertIn("HTTP 503", provider_error_message(StatusError(503)))
        self.assertIn("timed out", provider_error_message(httpx.ReadTimeout("timeout")).lower())
        self.assertIn("timed out", provider_error_message(APITimeoutError(
            httpx.Request("GET", "https://provider.test"))).lower())
        self.assertTrue(explicitly_free_model("openrouter/free"))
        self.assertTrue(explicitly_free_model("google/gemma-4-31b-it:free"))
        self.assertFalse(explicitly_free_model("google/gemini-pro"))


if __name__ == "__main__":
    unittest.main()
