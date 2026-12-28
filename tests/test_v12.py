import tempfile
import unittest
from pathlib import Path
from unittest import mock
from agent import integrations, mcp_runtime, office_com


class V12(unittest.TestCase):
    def test_every_office_tool_has_handler_and_category(self):
        for name in office_com.NAMES:
            self.assertIn(name, office_com.HANDLERS)
            self.assertIn(name, mcp_runtime.CATEGORY)

    def test_asks_once_and_keeps_the_answer(self):
        with tempfile.TemporaryDirectory() as d, \
                mock.patch.object(office_com, "consent_file", lambda: Path(d) / "i.json"), \
                mock.patch.object(integrations.sys, "platform", "win32"), \
                mock.patch.object(integrations, "find_blockbench", lambda: Path("bb.exe")), \
                mock.patch.object(office_com, "ask", return_value=False) as ask:
            integrations.ensure_blockbench()
            integrations.ensure_blockbench()
            self.assertEqual(ask.call_count, 1)

    def test_color(self):
        self.assertEqual(office_com._color("#FF0000"), 255)
