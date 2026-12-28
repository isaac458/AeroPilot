import unittest
from unittest import mock

from agent import quick_commands as q


class QuickCommandTests(unittest.TestCase):
    def test_wordings_and_languages(self):
        for text in ("افتح النوت", "افتح المفكرة لو سمحت", "Open Notepad.", "ouvre le bloc-notes"):
            self.assertEqual(q.match(text), ("app", "notepad.exe"), text)
        for text in ("علّي الصوت", "volume up", "Monte le son"):
            self.assertEqual(q.match(text), ("keys", "volume_up"), text)
        self.assertEqual(q.match("افتح كروم"), ("url", "https://www.google.com"))

    def test_searches(self):
        for text in ("ابحث في يوتيوب عن أبو الصادق", "دور على أبو الصادق في اليوتيوب"):
            kind, url = q.match(text)
            self.assertIn("youtube.com/results?search_query=%D8%A3", url, text)
        self.assertIn("google.com/search?q=rock+and+roll", q.match("search google for rock and roll")[1])

    def test_longer_requests_go_to_the_model(self):
        for text in ("افتح النوت واكتب قصة", "اغلق النوت واحفظها", "سوي له اشتراك",
                     "ابحث في يوتيوب عن قناة ثم اشترك", "open notepad and type hello"):
            self.assertIsNone(q.match(text), text)

    def test_keys_need_a_suitable_window(self):
        with mock.patch.object(q, "press") as press:
            for window in ("", "python.exe: AeroPilot", "explorer.exe: Program Manager"):
                self.assertFalse(q.run("close window", window, None), window)
            self.assertFalse(q.run("new tab", "notepad.exe: x", None))
            press.assert_not_called()
            self.assertTrue(q.run("new tab", "chrome.exe: x", None))
            press.assert_called_once_with("ctrl+t")
