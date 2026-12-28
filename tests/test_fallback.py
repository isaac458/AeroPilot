import unittest
import httpx
from providers.fallback import FallbackPlanner


class FallbackTests(unittest.TestCase):
    def test_transient_failure_switches_once(self):
        calls, notices = [], []
        class Primary:
            def decide(self):
                calls.append("primary")
                raise httpx.ConnectError("unavailable")
        class Secondary:
            model = "backup:free"
            def decide(self):
                calls.append("fallback")
                return "ok"
        planner = FallbackPlanner(Primary(), Secondary(), "backup:free", notices.append)
        self.assertEqual(planner.decide(), "ok")
        self.assertEqual(planner.decide(), "ok")
        self.assertEqual(calls, ["primary", "fallback", "fallback"])
        self.assertEqual(len(notices), 1)

    def test_transient_failure_does_not_switch_to_unverified_or_paid_model(self):
        calls = []
        class Primary:
            def decide(self):
                calls.append("primary")
                raise httpx.ConnectError("unavailable")
        class Secondary:
            def decide(self):
                calls.append("fallback")
                return "ok"
        planner = FallbackPlanner(Primary(), Secondary(), "backup-model", lambda _: None)
        with self.assertRaises(httpx.ConnectError):
            planner.decide()
        self.assertEqual(calls, ["primary"])

    def test_invalid_response_does_not_switch(self):
        class Primary:
            def decide(self):
                raise ValueError("invalid")
        planner = FallbackPlanner(Primary(), None, "second", lambda _: None)
        with self.assertRaises(ValueError):
            planner.decide()
        self.assertFalse(planner.using_fallback)
