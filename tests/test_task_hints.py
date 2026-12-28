import ast
import unittest
from pathlib import Path

# Load only the hint function so the test does not need Windows libraries.
_source = (Path(__file__).parents[1] / "agent" / "openskydive_task.py").read_text(encoding="utf-8")
_function = next(n for n in ast.parse(_source).body
                 if isinstance(n, ast.FunctionDef) and n.name == "_application_workflow_feedback")
_scope = {}
exec(compile(ast.Module([_function], []), "hints", "exec"), _scope)
hints = _scope["_application_workflow_feedback"]


class TaskHintTests(unittest.TestCase):
    def test_both_arabic_spellings_of_blockbench(self):
        for goal in ("في بلوك بانش سوي مشروع", "في بلوك بنش سوي مشروع"):
            self.assertIn("Blockbench creation workflow", " ".join(hints(goal, "")), goal)

    def test_browser_task_covers_profile_picker(self):
        self.assertIn("profile picker", " ".join(hints("افتح يوتيوب من كروم", "")))


if __name__ == "__main__":
    unittest.main()
