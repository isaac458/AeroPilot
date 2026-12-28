import unittest
from agent import mcp_runtime as m


class V18(unittest.TestCase):
    def test_only_creative_requests_use_the_design_model(self):
        for text in ("سوي مجسم سحرة", "ارسم بيت", "design a castle"):
            self.assertTrue(m.DESIGN.search(text), text)
        for text in ("افتح يوتيوب", "سكر الوورد"):
            self.assertFalse(m.DESIGN.search(text), text)
