import tempfile
import unittest
from pathlib import Path
from unittest import mock
from agent import integrations, mcp_runtime, office_com


class V16(unittest.TestCase):
    def test_screen_actions_are_refused_when_connected(self):
        self.assertTrue(mcp_runtime.blocked_call("Click", {}, True, "Blockbench"))
        self.assertTrue(mcp_runtime.blocked_call("App", {"name": "Blockbench", "mode": "launch"}, True, ""))
        self.assertIsNone(mcp_runtime.blocked_call("Click", {}, False, "Blockbench"))

    def test_no_question_when_already_working(self):
        with tempfile.TemporaryDirectory() as d, \
                mock.patch.object(office_com, "consent_file", lambda: Path(d) / "i.json"), \
                mock.patch.object(integrations.sys, "platform", "win32"), \
                mock.patch.object(integrations, "server_answers", lambda: True), \
                mock.patch.object(office_com, "ask") as ask:
            integrations.ensure_blockbench()
            ask.assert_not_called()
