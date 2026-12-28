"""Regression coverage for the task and sensitive-action approval policies."""
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

from agent.direct_commands import action
from agent.orchestrator import Agent
from agent.validation import is_sensitive_action, requires_approval
from app.settings import Settings, SessionCredentials


class ApprovalModeTests(unittest.TestCase):
    def test_manual_reviews_every_action(self):
        self.assertTrue(requires_approval(action("open_app", app="notepad"), "Manual"))
        self.assertTrue(requires_approval(action("type", text="hello"), "Manual"))
        self.assertFalse(requires_approval(action("answer", message="Done"), "Manual"))

    def test_task_approval_is_one_gate_then_sensitive_actions_still_review(self):
        ordinary = action("click", x=20, y=20, message="Click the next control")
        sensitive = action("click", x=20, y=20, message="Click Send message")
        self.assertTrue(requires_approval(ordinary, "Task Approval", task_approved=False))
        self.assertFalse(requires_approval(ordinary, "Task Approval", task_approved=True))
        self.assertTrue(requires_approval(sensitive, "Task Approval", task_approved=True))

    def test_autonomous_skips_confirmation_prompts_while_keeping_detection_intact(self):
        self.assertFalse(requires_approval(action("type", text="ordinary text"), "Autonomous"))
        self.assertFalse(requires_approval(action("key", key="CTRL+S"), "Autonomous"))
        self.assertFalse(requires_approval(action("open_app", app="word", message="Install software"), "Autonomous"))
        self.assertTrue(is_sensitive_action(action("key", key="CTRL+S")))
        self.assertTrue(is_sensitive_action(action("open_app", app="word", message="Install software")))

    def test_sensitive_action_examples_are_separate(self):
        obs = SimpleNamespace(title="Word", elements=[{"name": "Overwrite document"}])
        self.assertTrue(is_sensitive_action(action("click", element_id=0), obs))
        self.assertTrue(is_sensitive_action(action("click", message="Send email"), obs))
        self.assertTrue(is_sensitive_action(action("open_app", app="word", message="Install software"), obs))
        self.assertFalse(is_sensitive_action(action("type", text="ordinary paragraph"), obs))

    def test_new_default_and_legacy_settings_migrate_safely(self):
        self.assertEqual(Settings().approval_mode, "Autonomous")
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "settings.json"
            path.write_text(json.dumps({"approval_mode": "Review actions"}), encoding="utf-8")
            self.assertEqual(Settings.load(path).approval_mode, "Autonomous")
            path.write_text(json.dumps({"approval_mode": "Review sensitive actions"}), encoding="utf-8")
            self.assertEqual(Settings.load(path).approval_mode, "Autonomous")

    def test_task_permission_is_revoked_when_run_finishes(self):
        settings = Settings(provider="Local commands", offline_mode=True, approval_mode="Task Approval")
        events = MagicMock()
        agent = Agent(settings, SessionCredentials(), events)
        agent.request_confirmation = MagicMock(return_value=True)
        with patch("agent.orchestrator.InputMonitor"), \
             patch("agent.orchestrator.run_direct", return_value=("complete", "done")):
            agent.run("Open calculator", 0, [], ())
        agent.request_confirmation.assert_called_once()
        self.assertFalse(agent.task_approved)

    def test_task_permission_is_revoked_after_failure_and_cancellation(self):
        from agent.control import Cancelled
        for failure in (RuntimeError("failed"), Cancelled()):
            settings = Settings(provider="Local commands", offline_mode=True, approval_mode="Task Approval")
            agent = Agent(settings, SessionCredentials(), MagicMock())
            agent.request_confirmation = MagicMock(return_value=True)
            with patch("agent.orchestrator.InputMonitor"), \
                 patch("agent.orchestrator.run_direct", side_effect=failure):
                agent.run("Open calculator", 0, [], ())
            self.assertFalse(agent.task_approved)


if __name__ == "__main__":
    unittest.main()
