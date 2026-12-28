"""Offline tests for NOCA-adapted argument repair, model compat, compaction, and schema retry."""
import json
import unittest
from unittest.mock import Mock, patch

from pydantic import ValidationError

from agent.contracts import Bounds, Decision, Observation
from computer.local_test import decision
from providers.argument_repair import repair_decision_payload
from providers.base import context_text
from providers.chat_compatible import parse_decision
from providers.compaction import compact_history
from providers.model_compat import model_compat_for


class NocaAdaptationsTests(unittest.TestCase):
    def test_argument_repair_decodes_stringified_containers_and_defaults(self):
        raw = {
            "kind": "click",
            "message": None,
            "plan": json.dumps(["open", "click"]),
            "annotation_style": "invalid_style",
            "annotations": "[]",
            "x": "420.4",
            "y": 310.7,
            "x2": None,
            "y2": None,
            "element_id": "5",
            "window_id": None,
            "text": None,
            "key": "   ",
            "app": "",
            "amount": None,
            "steps": json.dumps([{"kind": "wait", "amount": 2}]),
        }
        repaired, tags = repair_decision_payload(raw)
        parsed = Decision.model_validate(repaired)
        self.assertEqual(parsed.kind, "click")
        self.assertEqual(parsed.annotation_style, "box")
        self.assertEqual(parsed.app, "none")
        self.assertEqual((parsed.x, parsed.y, parsed.element_id, parsed.window_id), (420, 311, 5, -1))
        self.assertEqual(parsed.plan, ["open", "click"])
        self.assertEqual(len(parsed.steps), 1)
        self.assertIsNone(parsed.key)
        self.assertTrue(tags)

    def test_parse_decision_rejects_missing_key_for_key_action(self):
        bad = decision("key", key="ENTER").model_dump()
        bad["key"] = None
        with self.assertRaises(ValidationError):
            parse_decision(json.dumps(bad))

    def test_model_compat_and_compaction_bound_groq_payload(self):
        groq_compat = model_compat_for("openai/gpt-oss-120b", "https://api.groq.com/openai/v1")
        self.assertTrue(groq_compat.text_only_known)
        self.assertTrue(groq_compat.omit_strict_schema)
        self.assertLessEqual(groq_compat.compact_controls_limit, 50)

        or_compat = model_compat_for("nvidia/nemotron-3.5-super-vl:free", "https://openrouter.ai/api/v1")
        self.assertEqual(or_compat.ignore_providers, ("azure",))

        history = [f"Executed: step {i} | view changed." for i in range(10)]
        history.insert(1, "User update: make headings larger")
        compacted = compact_history(history, max_items=4, max_chars=400)
        self.assertLessEqual(len(compacted), 5)
        self.assertIn("Earlier 7 step(s) compacted", compacted[0])
        self.assertIn("make headings larger", compacted[0])

        elements = [{"id": i, "name": f"Button {i}", "type": "Button", "x": i * 10, "y": 50} for i in range(90)]
        obs = Observation(1, "Chrome", Bounds(0, 0, 1000, 600), b"", b"", elements)
        payload = json.loads(context_text("Goal", obs, history, controls_limit=40, history_max_items=4, history_max_chars=400))
        self.assertEqual(len(payload["controls"]), 40)
        self.assertLessEqual(len(payload["recent_events"]), 5)

    def test_orchestrator_retries_on_validation_error_instead_of_aborting(self):
        from agent.orchestrator import Agent
        from app.settings import SessionCredentials, Settings

        obs = Observation(0, "Desktop", Bounds(0, 0, 1000, 600), b"jpg", bytes([1] * (128 * 96)), [])
        frame = Mock()
        frame.hwnd = 0
        frame.bounds = obs.bounds
        frame.image = None
        frame.fingerprint = obs.fingerprint
        frame.captured_at = 1.0
        frame.observation.return_value = obs

        stream = Mock()
        stream.snapshot.return_value = frame
        stream.measurements.return_value = {}

        provider = Mock()
        provider.last_timings = {}
        bad_error = None
        try:
            Decision.model_validate({
                **decision("key", key="ENTER").model_dump(),
                "key": None,
            })
        except ValidationError as exc:
            bad_error = exc
        self.assertIsNotNone(bad_error)
        provider.decide.side_effect = [bad_error, decision("done", message="Recovered")]

        events = Mock()
        settings = Settings(capture_enabled=True, send_screen=True, approval_mode="Autonomous",
                            gemini_routing=False, retry_limit=2, max_steps=5)
        agent = Agent(settings, SessionCredentials(), events, stream=stream,
                      driver=Mock(), input_monitor=Mock(), provider=provider)
        agent.run("Select all and delete", 0, [], ())
        self.assertEqual(provider.decide.call_count, 2)
        self.assertEqual(events.finished.emit.call_args.args, ("complete", "Recovered"))


if __name__ == "__main__":
    unittest.main()
