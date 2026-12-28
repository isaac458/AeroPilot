import asyncio
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

from app.provider_profiles import make_profile
from app.settings import Settings
from agent.openskydive_task import (
    OpenSkydiveTaskAgent, _Executor, _action_failure_reason,
    _application_workflow_feedback, _long_form_feedback,
    _routed_settings, _vendor_endpoint,
)
from agent.openskydive_bridge import parse_command
from vendor.openskydive.openskydive.brain.loop import Brain
from vendor.openskydive.openskydive.clock import SessionClock


class _Events:
    def __init__(self):
        self.phase = SimpleNamespace(emit=Mock())
        self.draft = SimpleNamespace(emit=Mock())
        self.finished = SimpleNamespace(emit=Mock())


class _Credentials:
    def __init__(self):
        self.lookups = []

    def get(self, settings):
        self.lookups.append(settings)
        return "placeholder-credential"


class _Host:
    def __init__(self):
        self.control = SimpleNamespace(
            cancelled=threading.Event(), replanning=threading.Event(),
            running=threading.Event(), last_interrupt_reason="",
        )
        self.control.running.set()
        self.driver = SimpleNamespace(release_held=Mock())
        self._release_openskydive_input = Mock()
        self.target_hwnd = 0
        self.stream = None
        self._execute_openskydive_line = Mock(return_value={"ok": True, "action": "type"})


class OpenSkydiveTaskTests(unittest.TestCase):
    def make_runner(self, settings=None):
        host = _Host()
        credentials = _Credentials()
        runner = OpenSkydiveTaskAgent(settings or Settings(), credentials, _Events(), host=host)
        return runner, host, credentials

    def test_task_provider_uses_selected_gemini_model_and_native_base(self):
        settings = Settings(
            provider="Gemini", endpoint="https://generativelanguage.googleapis.com/v1beta/openai",
            model="gemini-3.1-flash-lite", gemini_routing=False,
        )
        runner, _host, credentials = self.make_runner(settings)
        brain, provider, tasks = runner._build_brain()
        try:
            self.assertIsInstance(brain, Brain)
            self.assertEqual(provider.name, "gemini:gemini-3.1-flash-lite")
            self.assertEqual(provider.base_url, "https://generativelanguage.googleapis.com/v1beta")
            self.assertEqual(credentials.lookups, [settings])
            self.assertTrue(bool(provider._key))
        finally:
            tasks.close()

    def test_action_provider_profile_overrides_main_provider_for_task_brain(self):
        profile = make_profile(
            "Task OpenRouter", "OpenRouter", "https://openrouter.ai/api/v1",
            "openrouter/free", "task-profile",
        )
        settings = Settings(
            provider="Gemini", provider_profiles=[profile],
            role_profiles={"action": "task-profile"},
        )
        routed = _routed_settings(settings)
        self.assertEqual((routed.provider, routed.model), ("OpenRouter", "openrouter/free"))
        self.assertEqual(_vendor_endpoint(routed), ("openrouter", "https://openrouter.ai/api/v1"))

        runner, _host, credentials = self.make_runner(settings)
        brain, provider, tasks = runner._build_brain()
        try:
            self.assertIsInstance(brain, Brain)
            self.assertEqual(provider.name, "openrouter:openrouter/free")
            self.assertEqual(provider.base_url, "https://openrouter.ai/api/v1")
            self.assertEqual(credentials.lookups[0].model, "openrouter/free")
        finally:
            tasks.close()

    def test_custom_compatible_provider_uses_secure_profile_credential(self):
        profile = make_profile(
            "Custom endpoint", "Compatible", "https://ai.example.test/v1",
            "my-manual-model", "compatible-profile",
        )
        settings = Settings(
            provider="Gemini", provider_profiles=[profile],
            role_profiles={"action": "compatible-profile"},
        )
        runner, _host, credentials = self.make_runner(settings)
        brain, provider, tasks = runner._build_brain()
        try:
            self.assertIsInstance(brain, Brain)
            self.assertEqual(provider.name, "openai-compatible:my-manual-model")
            self.assertEqual(provider.base_url, "https://ai.example.test/v1")
            self.assertEqual(credentials.lookups[0].provider, "Compatible")
            self.assertTrue(bool(provider._key))
        finally:
            tasks.close()

    def test_task_brain_uses_local_named_target_pointer_without_parallel_early_check(self):
        settings = Settings(provider="Gemini", gemini_routing=False)
        runner, _host, _credentials = self.make_runner(settings)
        brain, provider, tasks = runner._build_brain()
        try:
            self.assertEqual(brain.pointer.name, "AeroPilot UIA/OCR")
            self.assertIsNone(brain.cfg.early_done_threshold)
            self.assertTrue(brain.cfg.check_steps)
            self.assertTrue(brain.cfg.verify_done)
        finally:
            close = getattr(provider, "close", None)
            if callable(close):
                close()
            tasks.close()

    def test_arabic_story_and_research_get_completion_and_chunk_hints(self):
        story = "اكتب قصة قصيرة في المفكرة"
        story_hint = _long_form_feedback(story)
        self.assertEqual(len(story_hint), 1)
        self.assertIn("opening, developed middle, and ending", story_hint[0])
        self.assertIn("2,000 characters", story_hint[0])
        research_hint = _long_form_feedback("ابحث واكتب بحثاً منظماً")
        self.assertIn("section headings", research_hint[0])

    def test_simple_action_does_not_get_long_form_instruction(self):
        self.assertEqual(_long_form_feedback("افتح المفكرة"), [])

    def test_action_failure_message_is_reduced_to_safe_category(self):
        self.assertEqual(_action_failure_reason("The visible target changed while awaiting approval."),
                         "stale_observation")
        self.assertEqual(_action_failure_reason("The action was not approved."), "approval_denied")
        self.assertEqual(_action_failure_reason("PRIVATE label was not found"), "target_not_found")
        self.assertEqual(_action_failure_reason("Something else"), "other")

    def test_brain_commands_use_shared_host_execution_bridge(self):
        runner, host, _credentials = self.make_runner()
        from agent.openskydive_task import _KillSwitch

        executor = _Executor(runner, SessionClock(), _KillSwitch(runner))
        result = asyncio.run(executor.execute(parse_command('type "hello"', 1280, 720), None))
        self.assertTrue(result.injected)
        host._execute_openskydive_line.assert_called_once_with('type "hello"', from_task=True)

    def test_failed_host_action_is_not_reported_as_injected(self):
        runner, host, _credentials = self.make_runner()
        host._execute_openskydive_line.return_value = {"ok": False, "error": "approval denied"}
        from agent.openskydive_task import _KillSwitch

        executor = _Executor(runner, SessionClock(), _KillSwitch(runner))
        result = asyncio.run(executor.execute(parse_command("click 10 10", 1280, 720), None))
        self.assertFalse(result.injected)
        self.assertEqual(result.error, "approval denied")

    def test_feedback_is_preserved_before_and_during_brain_lifetime(self):
        runner, _host, _credentials = self.make_runner()
        self.assertTrue(runner.add_feedback("Use the second window."))
        brain = SimpleNamespace(feedback=[])
        runner._brain = brain
        self.assertTrue(runner.add_feedback("Keep the existing text."))
        self.assertEqual(len(brain.feedback), 1)
        self.assertIn("second window", runner._feedback[0])
        self.assertIn("existing text", brain.feedback[0])

    def test_creative_app_tasks_get_workflows_and_stop_instead_of_guessing(self):
        feedback = _application_workflow_feedback(
            "Create a rocket model, then make a montage.",
            app_context="Blockbench.exe CapCut",
        )
        self.assertEqual(len(feedback), 2)
        blockbench, capcut = feedback
        self.assertIn("body, nose and fins", blockbench)
        self.assertIn("after two distinct attempts, stop", blockbench)
        self.assertIn("finished geometry is visible", blockbench)
        self.assertIn("click the dots, never the header text", blockbench)
        self.assertIn("verify that its menu visibly opened", blockbench)
        self.assertIn("source media", capcut)
        self.assertIn("timeline and the preview", capcut)
        self.assertEqual(_application_workflow_feedback("Open Notepad and type hello."), [])

    def test_task_workflow_uses_the_already_open_application_context(self):
        runner, host, _credentials = self.make_runner()
        runner.goal = "Create a rocket model."
        host.target_hwnd = 123
        with patch("agent.openskydive_task.win.window_available", return_value=True), \
             patch("agent.openskydive_task.win.title_of", return_value="Blockbench"), \
             patch("agent.openskydive_task.win.process_name", return_value="Blockbench.exe"):
            brain, _provider, tasks = runner._build_brain()
        try:
            self.assertTrue(any("Blockbench creation workflow" in item for item in brain.feedback))
        finally:
            tasks.close()

    def test_abort_cancels_running_brain_and_releases_held_input(self):
        runner, host, _credentials = self.make_runner()
        loop = SimpleNamespace(is_running=lambda: True, call_soon_threadsafe=Mock())
        task = SimpleNamespace(cancel=Mock())
        runner._loop = loop
        runner._task = task
        runner.abort()
        self.assertTrue(runner.aborted.is_set())
        self.assertTrue(host.control.replanning.is_set())
        host.driver.release_held.assert_called_once_with()
        host._release_openskydive_input.assert_called_once_with()
        loop.call_soon_threadsafe.assert_called_once_with(task.cancel)


if __name__ == "__main__":
    unittest.main()
