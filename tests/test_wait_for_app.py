import threading
import unittest
from unittest import mock

from agent import mcp_runtime as m, system_tools

LATE = {"content": [{"type": "text", "text": "Launching Capcut sent, but window not detected yet."}]}


class WaitForAppTest(unittest.TestCase):
    def test_waits_until_the_window_appears(self):
        answers = [[], [(1, "CapCut")]]
        with mock.patch.object(system_tools, "open_windows", lambda: answers.pop(0)):
            result = m.wait_for_app("CapCut", LATE, threading.Event())
        self.assertIn("is now open", result["content"][0]["text"])

    def test_gives_up_without_claiming_it_opened(self):
        with mock.patch.object(system_tools, "open_windows", lambda: []):
            result = m.wait_for_app("CapCut", LATE, threading.Event(), seconds=0.6)
        self.assertIn("no window appeared", result["content"][0]["text"])
