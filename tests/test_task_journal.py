import tempfile
import unittest
from pathlib import Path

from agent.task_journal import TaskJournal


SESSION_ID = "a" * 32
TASK_ID = "b" * 32


class TaskJournalTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / "tasks.sqlite3"
        self.journal = TaskJournal(self.path)
        self.journal.create_task(SESSION_ID, TASK_ID, "Gemini", "gemini-test-model")

    def tearDown(self):
        self.journal.close()
        self.temp.cleanup()

    def test_task_refs_provider_model_and_upstream_pin_are_recorded(self):
        task = self.journal.get_task(TASK_ID)
        self.assertEqual(task["session_id"], SESSION_ID)
        self.assertEqual(task["status"], "submitted")
        self.assertEqual(task["provider"], "Gemini")
        self.assertEqual(task["model"], "gemini-test-model")
        self.assertEqual(task["worker_version"], "aeropilot-task-protocol-2")
        self.assertEqual(task["upstream_ref"], "windows-mcp")

    def test_worker_event_metadata_never_persists_prompt_keys_or_payloads(self):
        self.journal.append_worker_event(TASK_ID, {
            "type": "agent_state", "agent": "HostAgent", "status": "ASSIGN",
            "prompt": "PRIVATE_TASK_TEXT", "api_key": "PRIVATE_API_KEY",
            "image": "PRIVATE_SCREENSHOT_DATA", "authorization": "Bearer PRIVATE_API_KEY",
        })
        self.assertEqual(self.journal.events(TASK_ID)[-1]["metadata"], {
            "agent": "HostAgent", "status": "ASSIGN",
        })
        self.journal.close()
        raw = self.path.read_bytes()
        for secret in (b"PRIVATE_TASK_TEXT", b"PRIVATE_API_KEY", b"PRIVATE_SCREENSHOT_DATA"):
            self.assertNotIn(secret, raw)
        self.journal = TaskJournal(self.path)

    def test_restart_marks_inflight_task_outcome_unknown_without_replay(self):
        self.journal.set_status(TASK_ID, "running")
        self.journal.append_worker_event(TASK_ID, {
            "type": "tool_call_started", "step_sequence": 1, "tool_category": "pointer_input",
        })
        self.journal.close()
        self.journal = TaskJournal(self.path)
        recovered = self.journal.recover_unfinished()
        self.assertEqual(len(recovered), 1)
        self.assertEqual(recovered[0]["task_id"], TASK_ID)
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "outcome_unknown")
        self.assertEqual([item["task_id"] for item in self.journal.unresolved()], [TASK_ID])
        events = self.journal.events(TASK_ID)
        event_types = [event["type"] for event in events]
        self.assertIn("tool_call_started", event_types)
        self.assertIn("process_interrupted", event_types)
        self.assertNotIn("tool_call_returned", event_types)

    def test_tool_return_before_task_result_still_recovers_as_unknown(self):
        self.journal.set_status(TASK_ID, "running")
        self.journal.append_worker_event(TASK_ID, {
            "type": "tool_call_started", "step_sequence": 1, "tool_category": "text_input",
        })
        self.journal.append_worker_event(TASK_ID, {
            "type": "tool_call_returned", "step_sequence": 1,
            "tool_category": "text_input", "ok": True,
        })
        self.journal.close()
        self.journal = TaskJournal(self.path)
        self.journal.recover_unfinished()
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "outcome_unknown")
        self.assertNotIn("task_completed", [event["type"] for event in self.journal.events(TASK_ID)])

    def test_unknown_outcome_requires_fresh_opaque_evidence_and_has_no_resume_choice(self):
        self.journal.set_status(TASK_ID, "outcome_unknown")
        with self.assertRaises(ValueError):
            self.journal.resolve_after_review(TASK_ID, "resume", "fresh-1")
        with self.assertRaises(ValueError):
            self.journal.resolve_after_review(TASK_ID, "failed", "C:\\private\\screenshot.png")
        with self.assertRaises(ValueError):
            self.journal.resolve_after_review(TASK_ID, "failed", "")
        self.journal.resolve_after_review(TASK_ID, "verified_manual", "observation-1")
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "verified_manual")
        self.assertEqual(self.journal.get_task(TASK_ID)["evidence_ref"], "observation-1")

    def test_completion_event_alone_does_not_mark_task_verified(self):
        self.journal.set_status(TASK_ID, "running")
        self.journal.append_worker_event(TASK_ID, {"type": "task_completed", "ok": True})
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "running")
        self.journal.set_status(TASK_ID, "unverified", event_type="task_result")
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "unverified")

    def test_tool_boundary_events_keep_only_step_number_category_and_result_flag(self):
        self.journal.append_worker_event(TASK_ID, {
            "type": "tool_call_started", "step_sequence": 4, "tool_category": "text_input",
            "arguments": "private text", "window_title": "private document",
        })
        self.journal.append_worker_event(TASK_ID, {
            "type": "tool_call_returned", "step_sequence": 4, "tool_category": "text_input",
            "ok": False, "result": "private text echoed by tool",
        })
        events = self.journal.events(TASK_ID)[-2:]
        self.assertEqual(events[0]["metadata"], {"step_sequence": 4, "tool_category": "text_input"})
        self.assertEqual(events[1]["metadata"], {
            "step_sequence": 4, "tool_category": "text_input", "ok": False,
        })
        self.assertEqual(self.journal.get_task(TASK_ID)["status"], "submitted")


if __name__ == "__main__":
    unittest.main()
