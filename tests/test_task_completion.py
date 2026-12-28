"""Regression tests for completion after a task correction."""
import unittest
from unittest.mock import MagicMock, patch
import httpx

from agent.contracts import Bounds, Observation
from agent.direct_commands import action
from agent.orchestrator import Agent
from agent.steering import Update
from app.settings import Settings, SessionCredentials


class TaskCompletionTests(unittest.TestCase):
    def run_corrected_task(self, outcome="success"):
        events, planning, provider, driver, stream = (MagicMock() for _ in range(5))
        planning.create.return_value = provider
        provider.decide.side_effect = [action("type", text="hello"), action("key", key="ENTER"),
                                      action("done", message="Both actions completed")]
        driver.execute.return_value = 42
        frames = []
        for changed in range(3):
            pixels = bytearray(128 * 96)
            pixels[:256 * changed] = bytes([255]) * (256 * changed)
            obs = Observation(42, "Notepad", Bounds(0, 0, 100, 100), b"", bytes(pixels), [])
            frame = MagicMock()
            frame.observation.return_value = obs
            frame.bounds, frame.fingerprint = obs.bounds, obs.fingerprint
            frames.append(frame)
        first, second, third = frames
        stream.snapshot.side_effect = [first, first, second, second, second, third, third]
        if outcome == "unverified":
            provider.decide.side_effect = [action("type", text="hello"), action("done", message="Done")]
            stream.snapshot.side_effect = [first, first, first, first]
        if outcome == "provider_retry":
            provider.decide.side_effect = [self.http_failure(503, "0.02"), action("answer", message="Recovered")]
        if outcome == "provider_failure":
            provider.decide.side_effect = [self.http_failure(503, "0.02") for _ in range(3)]
        agent = Agent(Settings(capture_enabled=True, send_screen=True, gemini_routing=True, retry_limit=2,
                              approval_mode="Autonomous"),
                      SessionCredentials(), events, planning)
        agent.approve = MagicMock(return_value=True)
        waits = []
        agent.control.sleep = lambda seconds: waits.append(seconds)
        agent.steering.drain = MagicMock(side_effect=[[Update(text="Then press Enter")], [], [], []])
        if outcome == "failure":
            driver.execute.side_effect = [42, RuntimeError("Second action failed")]
        elif outcome == "cancel":
            def cancel_after_first(decision, observation):
                agent.control.stop()
                return 42
            driver.execute.side_effect = cancel_after_first
        with patch("agent.orchestrator.DesktopDriver", return_value=driver), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.InputMonitor"), patch("computer.windows.focus"), \
             patch("computer.windows.user.GetForegroundWindow", return_value=42), \
             patch("computer.windows.process_name", return_value="notepad.exe"), \
             patch("computer.local_test.editor_state", return_value=("hello", (0, 0, 1, 1))):
            agent.run("Open Notepad and type hello", 42, [], [])
        return events, provider, driver, waits

    @staticmethod
    def http_failure(status, retry_after):
        request = httpx.Request("POST", "https://provider.test/responses")
        response = httpx.Response(status, headers={"Retry-After": retry_after}, request=request)
        return httpx.HTTPStatusError("provider unavailable", request=request, response=response)

    def test_corrected_task_finishes_only_after_second_action(self):
        events, provider, driver, _ = self.run_corrected_task()
        self.assertEqual([call.args[0].kind for call in driver.execute.call_args_list], ["type", "key"])
        self.assertEqual(provider.decide.call_count, 3)
        self.assertEqual(events.finished.emit.call_args.args, ("complete", "Both actions completed"))

    def test_second_action_failure_does_not_complete(self):
        events, provider, driver, _ = self.run_corrected_task("failure")
        self.assertEqual(driver.execute.call_count, 2)
        self.assertEqual(provider.decide.call_count, 2)
        self.assertEqual(events.finished.emit.call_args.args[0], "error")

    def test_cancellation_after_first_action_does_not_complete(self):
        events, provider, driver, _ = self.run_corrected_task("cancel")
        self.assertEqual(driver.execute.call_count, 1)
        self.assertEqual(provider.decide.call_count, 1)
        self.assertEqual(events.finished.emit.call_args.args[0], "stopped")

    def test_unchanged_view_does_not_complete(self):
        events, provider, driver, _ = self.run_corrected_task("unverified")
        self.assertEqual(driver.execute.call_count, 1)
        self.assertEqual(events.finished.emit.call_args.args[0], "question")

    def test_transient_provider_error_waits_then_retries_and_succeeds(self):
        events, provider, driver, waits = self.run_corrected_task("provider_retry")
        self.assertEqual(provider.decide.call_count, 2)
        self.assertEqual(driver.execute.call_count, 0)
        self.assertEqual(waits, [0.02])
        self.assertEqual(events.finished.emit.call_args.args, ("complete", "Recovered"))
        self.assertTrue(any("retry 1/2 in 0.0s" in call.args[0] for call in events.event.emit.call_args_list))

    def test_exhausted_provider_retries_report_error_not_success(self):
        events, provider, _, waits = self.run_corrected_task("provider_failure")
        self.assertEqual(provider.decide.call_count, 3)
        self.assertEqual(waits, [0.02, 0.02])
        outcome, message = events.finished.emit.call_args.args
        self.assertEqual(outcome, "error")
        self.assertIn("HTTP 503", message)


if __name__ == "__main__":
    unittest.main()
