import json
import logging
import tempfile
import unittest
from pathlib import Path

from agent.task_diagnostics import emit
from agent.openskydive_task import _DiagnosticProvider
from app.settings import Settings
from vendor.openskydive.openskydive.providers import ProviderError


class TaskDiagnosticsTests(unittest.TestCase):
    def test_event_contains_only_allowlisted_content_free_fields(self):
        logger = logging.getLogger("aeropilot.diagnostics")
        with self.assertLogs(logger, level="INFO") as captured:
            emit(
                "desktop_action_finished",
                task_id="task-42",
                action="double",
                elapsed_ms=187,
                ok=True,
                prompt="private task text",
                api_key="never-log-this",
                screenshot="base64-image-data",
                arbitrary="private content",
            )

        record = json.loads(captured.output[0].split(":", 2)[2])
        self.assertEqual(record["event"], "desktop_action_finished")
        self.assertEqual(record["task_id"], "task-42")
        self.assertEqual(record["action"], "double")
        self.assertEqual(record["elapsed_ms"], 187)
        self.assertTrue(record["ok"])
        self.assertNotIn("prompt", record)
        self.assertNotIn("api_key", record)
        self.assertNotIn("screenshot", record)
        self.assertNotIn("arbitrary", record)
        self.assertNotIn("private task text", captured.output[0])
        self.assertNotIn("never-log-this", captured.output[0])
        self.assertNotIn("base64-image-data", captured.output[0])

    def test_unknown_events_and_invalid_identifiers_are_dropped(self):
        logger = logging.getLogger("aeropilot.diagnostics")
        with self.assertLogs(logger, level="INFO") as captured:
            emit("unknown_event", task_id="task-1")
            emit("desktop_action_started", task_id="task-1", action="click button with text")

        self.assertEqual(len(captured.output), 1)
        record = json.loads(captured.output[0].split(":", 2)[2])
        self.assertEqual(record, {"event": "desktop_action_started", "task_id": "task-1"})

    def test_desktop_scope_is_default_and_old_desktop_sentinel_migrates(self):
        self.assertEqual(Settings().observation_scope, "desktop")
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "settings.json"
            path.write_text('{"target_window_title":"__desktop__"}', encoding="utf-8")
            self.assertEqual(Settings.load(path).observation_scope, "desktop")
            path.write_text(
                '{"target_window_title":"Notepad","target_window_process":"notepad.exe"}',
                encoding="utf-8",
            )
            migrated = Settings.load(path)
            self.assertEqual(migrated.observation_scope, "desktop")
            self.assertEqual(migrated.target_window_process, "notepad.exe")

    def test_provider_http_status_is_kept_without_logging_error_body(self):
        class FailingProvider:
            name = "gemini:test"
            supports_images = True
            supports_audio_in = False

            async def stream(self, *_args, **_kwargs):
                raise ProviderError("HTTP 429 from provider.test: PRIVATE_RESPONSE_BODY")
                yield ""

        async def consume():
            provider = _DiagnosticProvider(FailingProvider(), "Gemini", "test-model", "task-9")
            async for _delta in provider.stream([], images=[object()]):
                pass

        logger = logging.getLogger("aeropilot.diagnostics")
        with self.assertLogs(logger, level="INFO") as captured:
            with self.assertRaises(ProviderError):
                import asyncio
                asyncio.run(consume())

        failed = [json.loads(line.split(":", 2)[2]) for line in captured.output]
        event = next(record for record in failed if record["event"] == "provider_request_failed")
        self.assertEqual(event["http_status"], 429)
        self.assertEqual(event["image_count"], 1)
        self.assertNotIn("PRIVATE_RESPONSE_BODY", captured.output[0])


if __name__ == "__main__":
    unittest.main()
