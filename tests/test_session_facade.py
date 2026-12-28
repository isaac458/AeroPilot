import threading
import time
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

from agent.session_facade import AgentSessionFacade
from agent.task_journal import TaskJournal
from app.settings import Settings


class _Signal:
    def __init__(self):
        self.values = []

    def emit(self, *args):
        self.values.append(args)


class _Events:
    def __init__(self):
        for name in ("phase", "draft", "event", "finished"):
            setattr(self, name, _Signal())


class _Credentials:
    def __init__(self, key="selected-test-key"):
        self.key = key
        self.lookups = []

    def get(self, settings):
        self.lookups.append((settings.provider, settings.model))
        return self.key


class SessionFacadeTests(unittest.TestCase):
    def setUp(self):
        self.journal = TaskJournal(":memory:")
        self._journal_patch = patch("agent.session_facade.TaskJournal", return_value=self.journal)
        self._journal_patch.start()

    def tearDown(self):
        self._journal_patch.stop()
        self.journal.close()

    def settings(self):
        return Settings(
            provider="Gemini",
            endpoint="https://generativelanguage.googleapis.com/v1beta/openai",
            model="gemini-3.1-flash-lite",
            gemini_routing=False,
            send_screen=True,
            capture_enabled=True,
        )

    def test_task_lifecycle_uses_one_session_id_and_a_distinct_task_id(self):
        events = _Events()
        credentials = _Credentials()
        observed = []

        def runtime(**kwargs):
            observed.append(kwargs)
            for event in (
                {"type": "worker_ready"},
                {"type": "task_started"},
                {"type": "agent_state", "agent": "HostAgent", "status": "ASSIGN"},
                {"type": "agent_state", "agent": "AppAgent", "status": "CONTINUE"},
                {"type": "task_completed"},
            ):
                kwargs["on_event"](event)
            return SimpleNamespace(ok=True, cancelled=False, timed_out=False)

        facade = AgentSessionFacade(
            self.settings(), credentials, target_hwnd=123, events=events, runtime=runtime,
        )
        session_id = facade.open_session()
        task_id = facade.submit_task("Type a harmless test line.")
        facade.thread.join(2)

        self.assertEqual(session_id, facade.session_id)
        self.assertNotEqual(session_id, task_id)
        self.assertEqual(observed[0]["session_id"], session_id)
        self.assertEqual(observed[0]["task_id"], task_id)
        self.assertEqual(observed[0]["api_key"], "selected-test-key")
        self.assertEqual(facade.snapshot().state, "Unverified")
        self.assertEqual(events.finished.values[-1][0], "unverified")
        self.assertIn("did not independently verify", events.finished.values[-1][1])
        self.assertEqual(self.journal.get_task(task_id)["status"], "unverified")
        phases = [args[0] for args in events.phase.values]
        self.assertIn("Thinking", phases)
        self.assertIn("Verifying", phases)

    def test_missing_consent_or_credential_prevents_worker_start(self):
        no_consent = self.settings()
        no_consent.send_screen = False
        facade = AgentSessionFacade(no_consent, _Credentials(), target_hwnd=123, runtime=lambda **_: self.fail())
        with self.assertRaises(PermissionError):
            facade.open_session()
        facade = AgentSessionFacade(self.settings(), _Credentials(""), target_hwnd=123,
                                    runtime=lambda **_: self.fail())
        with self.assertRaises(PermissionError):
            facade.open_session()

    def test_autonomous_simple_open_uses_verified_local_route(self):
        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=0,
                                    observation_scope="desktop")
        facade._run_task = Mock()
        with patch.object(AgentSessionFacade, "_prewarm_mcp"), \
                patch("agent.session_facade.fast_open_target", return_value="notepad") as fast_open, \
                patch("agent.session_facade.open_and_verify", return_value="verified") as verify:
            facade.open_session()
            facade.submit_task("open notepad")
            facade.thread.join(2)
        fast_open.assert_called_once_with("open notepad", "Autonomous")
        verify.assert_called_once()
        facade._run_task.assert_not_called()
        self.assertTrue(facade.uses_windows_mcp)

    def test_windows_mcp_fails_early_for_window_only_observation_scope(self):
        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    observation_scope="window")
        with self.assertRaisesRegex(PermissionError, "Desktop"):
            facade.open_session()

    def test_task_errors_are_not_reported_as_completion(self):
        events = _Events()

        def runtime(**kwargs):
            kwargs["on_event"]({"type": "worker_failed", "stage": "provider"})
            return SimpleNamespace(ok=False, cancelled=False, timed_out=True)

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime)
        facade.submit_task("A bounded test task")
        facade.thread.join(2)
        self.assertEqual(facade.snapshot().state, "Error")
        self.assertEqual(events.finished.values[-1][0], "outcome_unknown")

    def test_worker_exception_marks_unknown_and_blocks_new_task_until_review(self):
        events = _Events()

        def runtime(**kwargs):
            kwargs["on_event"]({
                "type": "tool_call_started", "step_sequence": 1, "tool_category": "pointer_input",
            })
            raise RuntimeError("synthetic worker crash")

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime)
        task_id = facade.submit_task("A private synthetic request")
        facade.thread.join(2)
        self.assertEqual(self.journal.get_task(task_id)["status"], "outcome_unknown")
        event_types = [event["type"] for event in self.journal.events(task_id)]
        self.assertIn("tool_call_started", event_types)
        self.assertIn("facade_failed", event_types)
        self.assertNotIn("tool_call_returned", event_types)
        self.assertEqual(events.finished.values[-1][0], "outcome_unknown")
        with self.assertRaisesRegex(RuntimeError, "unknown outcome"):
            facade.submit_task("A second task")
        facade.resolve_unknown_task(task_id, "failed", "fresh-observation-1")
        self.assertEqual(self.journal.get_task(task_id)["status"], "failed")

    def test_worker_failure_after_tool_return_is_still_unknown_and_not_replayed(self):
        events = _Events()

        def runtime(**kwargs):
            kwargs["on_event"]({
                "type": "tool_call_started", "step_sequence": 1, "tool_category": "text_input",
            })
            kwargs["on_event"]({
                "type": "tool_call_returned", "step_sequence": 1,
                "tool_category": "text_input", "ok": True,
            })
            raise RuntimeError("synthetic crash after tool return")

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime)
        task_id = facade.submit_task("A bounded synthetic task")
        facade.thread.join(2)
        event_types = [event["type"] for event in self.journal.events(task_id)]
        self.assertIn("tool_call_returned", event_types)
        self.assertIn("facade_failed", event_types)
        self.assertEqual(self.journal.get_task(task_id)["status"], "outcome_unknown")
        with self.assertRaisesRegex(RuntimeError, "unknown outcome"):
            facade.submit_task("Must not replay the previous task")

    def test_cancel_sets_worker_event_and_releases_input(self):
        entered = threading.Event()
        releases = []
        events = _Events()

        def runtime(**kwargs):
            entered.set()
            self.assertTrue(kwargs["cancel_event"].wait(1))
            return SimpleNamespace(ok=False, cancelled=True, timed_out=False)

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime, release_inputs=lambda: releases.append(True))
        facade.submit_task("A cancellable test task")
        self.assertTrue(entered.wait(1))
        self.assertTrue(facade.cancel_task())
        facade.thread.join(2)
        self.assertEqual(releases, [True])
        self.assertEqual(events.finished.values[-1][0], "stopped")

    def test_health_check_is_queued_for_the_active_worker(self):
        entered = threading.Event()
        events = _Events()

        def runtime(**kwargs):
            entered.set()
            command = kwargs["control_queue"].get(timeout=1)
            self.assertEqual(command, "health")
            kwargs["on_event"]({"type": "worker_health", "running": True})
            return SimpleNamespace(ok=True, cancelled=False, timed_out=False)

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime)
        facade.submit_task("A liveness test")
        self.assertTrue(entered.wait(1))
        self.assertTrue(facade.health_check())
        facade.thread.join(2)
        self.assertIn("Windows-MCP worker health checked", [args[0] for args in events.event.values])
        self.assertEqual(events.finished.values[-1][0], "unverified")

    def test_close_requests_typed_worker_shutdown_and_releases_input(self):
        entered = threading.Event()
        releases = []
        events = _Events()

        def runtime(**kwargs):
            entered.set()
            command = kwargs["control_queue"].get(timeout=1)
            self.assertEqual(command, "shutdown")
            kwargs["on_event"]({"type": "task_cancelled"})
            return SimpleNamespace(ok=False, cancelled=True, timed_out=False)

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime,
                                    release_inputs=lambda: releases.append(True))
        facade.submit_task("A shutdown test")
        self.assertTrue(entered.wait(1))
        facade.close_session(timeout=2)
        self.assertEqual(releases, [True])
        self.assertEqual(facade.snapshot().state, "Closed")
        self.assertEqual(events.finished.values[-1][0], "stopped")

    def test_live_feedback_pause_resume_approval_are_not_falsely_acknowledged(self):
        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123)
        self.assertFalse(facade.add_feedback("correction"))
        self.assertFalse(facade.pause_task())
        self.assertFalse(facade.resume_task())
        self.assertFalse(facade.answer_approval(True))

    def test_typed_approval_response_only_answers_the_current_request(self):
        entered = threading.Event()
        events = _Events()
        approval_id = "c" * 32
        seen = []

        def runtime(**kwargs):
            entered.set()
            kwargs["on_event"]({
                "type": "approval_requested", "approval_id": approval_id,
                "summary": "Windows-MCP paused before a sensitive action.",
            })
            response = kwargs["control_queue"].get(timeout=1)
            seen.append(response)
            kwargs["on_event"]({
                "type": "approval_resolved", "approval_id": approval_id,
                "approved": response["payload"]["approved"],
            })
            kwargs["on_event"]({"type": "task_completed"})
            return SimpleNamespace(ok=True, cancelled=False, timed_out=False)

        facade = AgentSessionFacade(self.settings(), _Credentials(), target_hwnd=123,
                                    events=events, runtime=runtime)
        facade.submit_task("A sensitive action test")
        self.assertTrue(entered.wait(1))
        for _ in range(100):
            if facade.snapshot().state == "Waiting for approval":
                break
            time.sleep(0.01)
        self.assertTrue(facade.answer_approval(False))
        self.assertFalse(facade.answer_approval(True))
        facade.thread.join(2)
        self.assertEqual(seen[0]["command"], "approval_response")
        self.assertEqual(seen[0]["payload"], {"approval_id": approval_id, "approved": False})
        self.assertFalse(facade.answer_approval(True))
        self.assertEqual(events.finished.values[-1][0], "unverified")


if __name__ == "__main__":
    unittest.main()
