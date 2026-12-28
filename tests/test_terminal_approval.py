import unittest
from unittest import mock

from agent import approval, mcp_runtime as m
from tests import test_mcp_runtime as base

PS = "powershell.exe: Windows PowerShell"


class TerminalApprovalTests(unittest.TestCase):
    def check(self, name, args, window=PS, typed=""):
        return approval.terminal_command(name, args, window, typed)

    def test_typed_command_with_enter_asks(self):
        self.assertEqual(self.check("Type", {"text": "dir", "press_enter": True})[0], "dir")

    def test_typing_then_enter_shows_the_command(self):
        command, typed = self.check("Type", {"text": "Remove-Item x"})
        self.assertIsNone(command)
        self.assertEqual(self.check("Shortcut", {"shortcut": "enter"}, typed=typed)[0], "Remove-Item x")

    def test_other_programs_do_not_ask(self):
        window = "notepad.exe: cmd notes"
        self.assertIsNone(self.check("Type", {"text": "dir", "press_enter": True}, window)[0])
        self.assertIsNone(self.check("Shortcut", {"shortcut": "enter"}, window)[0])

    def test_shell_line_in_run_box_asks(self):
        window = "explorer.exe: Run"
        self.assertTrue(self.check("Type", {"text": "cmd /c del x", "press_enter": True}, window)[0])
        self.assertIsNone(self.check("Type", {"text": "cmd", "press_enter": True}, window)[0])

    def test_power_asks_only_when_the_request_did_not(self):
        off = {"action": "shutdown"}
        for request in ("طفي الجهاز", "احفظ الملف وبعدين أطفئ الكمبيوتر", "shut down"):
            self.assertFalse(approval.power_unasked("power", off, request), request)
        self.assertTrue(approval.power_unasked("power", off, "طفي الصوت"))
        self.assertFalse(approval.power_unasked("power", {"action": "lock"}, "x"))

    def test_quick_power_phrases(self):
        from agent import quick_commands as q
        self.assertEqual(q.KEYS[q.normalize("إطفي الجهاز")], "shutdown")
        self.assertEqual(q.KEYS[q.normalize("ريستارت")], "restart")

    def test_long_command_keeps_its_end_visible(self):
        text = approval.summary("command", "Type", {"text": "a" * 400 + " END"}, "", PS)
        self.assertIn("END", text)


class TerminalApprovalLoopTests(unittest.TestCase):
    setUp = base.McpRuntimeTests.setUp
    run_task = base.McpRuntimeTests.run_task

    def test_refused_command_is_not_run(self):
        call = {"parts": [{"functionCall": {"name": "Type", "args": {
            "text": "dir", "press_enter": True, "intent": "list"}}}]}
        with mock.patch.object(m, "active_window", return_value=PS), mock.patch.object(m, "refocus"):
            result = self.run_task([call, {"parts": [{"text": "FAILED: refused"}]}], "Autonomous",
                                   approve=False)
        self.assertIn("approval_requested", [e["type"] for e in result.events])
        returned = [e for e in result.events if e["type"] == "tool_call_returned"]
        self.assertEqual([e["ok"] for e in returned], [False])  # refused, never sent


if __name__ == "__main__":
    unittest.main()
