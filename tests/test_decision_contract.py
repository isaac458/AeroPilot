"""Regression coverage for action-specific Decision requirements."""
import unittest

from pydantic import ValidationError

from agent.contracts import Bounds, Decision, Observation
from agent.validation import validate


def payload(kind, **overrides):
    data = dict(kind=kind, message="", plan=[], annotation_style="box", annotations=[],
                x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                text="", app="none", amount=0)
    data.update(overrides)
    return data


class DecisionContractTests(unittest.TestCase):
    def test_type_does_not_require_key(self):
        decision = Decision.model_validate(payload("type", text="Hello, AeroPilot!"))
        self.assertEqual(decision.text, "Hello, AeroPilot!")
        self.assertIsNone(decision.key)

    def test_key_action_requires_key(self):
        with self.assertRaisesRegex(ValidationError, "keyboard key is required"):
            Decision.model_validate(payload("key"))
        self.assertEqual(Decision.model_validate(payload("key", key="ENTER")).key, "ENTER")

    def test_type_empty_text_rejected_by_action_validation(self):
        decision = Decision.model_validate(payload("type", text=""))
        observation = Observation(1, "Test", Bounds(0, 0, 100, 100), b"", b"", [])
        with self.assertRaisesRegex(ValueError, "Text input must contain"):
            validate(decision, observation)

    def test_long_arabic_document_text_is_accepted_without_truncation(self):
        text = ("الحرب العالمية الثانية: ١٩٣٩–١٩٤٥، مقدمة وفصول متعددة.\n\n" * 90)
        decision = Decision.model_validate(payload("type", text=text))
        observation = Observation(1, "Microsoft Word", Bounds(0, 0, 100, 100), b"", b"", [])
        validate(decision, observation)
        self.assertEqual(decision.text, text)

    def test_existing_action_requirements_remain(self):
        with self.assertRaises(ValidationError):
            Decision.model_validate({"kind": "answer"})
        self.assertEqual(Decision.model_validate(payload("done", message="Done")).kind, "done")

    def test_gemini_response_parsing_accepts_type_without_key(self):
        # Exercise the same Pydantic JSON parsing used after Gemini's stream.
        import json
        decision = Decision.model_validate_json(json.dumps(payload("type", text="Line one\nLine two")))
        self.assertEqual(decision.text, "Line one\nLine two")

    def test_gemini_schema_keeps_action_fields_and_makes_key_conditional(self):
        schema = Decision.model_json_schema()
        self.assertIn("kind", schema["required"])
        self.assertIn("text", schema["required"])
        self.assertNotIn("key", schema["required"])
        self.assertIn("key", schema["properties"])

    def test_structured_schema_requires_key_only_for_key_decisions(self):
        schema = Decision.structured_json_schema()
        self.assertEqual(schema["type"], "object")
        key_branch, other_branch = schema["anyOf"]
        self.assertEqual(key_branch["properties"]["kind"]["enum"], ["key"])
        self.assertIn("key", key_branch["required"])
        self.assertNotIn("key", other_branch.get("required", []))
        self.assertNotIn("key", other_branch["properties"]["kind"]["enum"])


if __name__ == "__main__":
    unittest.main()
