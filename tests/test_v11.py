import unittest
from agent import blockbench_mcp, mcp_runtime, office_com


class V11(unittest.TestCase):
    def test_seek_script_accepts_numbers_only(self):
        self.assertIn("currentTime = 1200;", mcp_runtime.seek_script("1200"))
        with self.assertRaises(ValueError):
            mcp_runtime.seek_script("1;alert(1)")

    def test_new_tools_are_registered(self):
        for name in ("video_seek", "word_headings"):
            self.assertIn(name, mcp_runtime.CATEGORY)
        self.assertIn("word_headings", office_com.HANDLERS)

    def test_blockbench_speech_spelling(self):
        self.assertTrue(blockbench_mcp.RELEVANT.search("افتح بلوك بانس"))
