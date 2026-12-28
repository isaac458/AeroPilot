import tempfile
import unittest
from pathlib import Path
from unittest import mock

from agent import office_com


class CreateFileTest(unittest.TestCase):
    def test_creates_on_desktop_without_overwriting_or_running_types(self):
        desk = Path(tempfile.mkdtemp())
        with mock.patch.object(office_com, "desktop_folder", lambda: desk):
            for args in ({"name": "test", "folder": "desktop", "content": "a"},
                         {"name": "test", "folder": "desktop"},
                         {"name": "run.bat", "folder": "desktop"}):
                self.assertFalse(office_com.call("create_file", args)["isError"])
        self.assertEqual(sorted(p.name for p in desk.iterdir()),
                         ["run.bat.txt", "test 2.txt", "test.txt"])
        self.assertEqual((desk / "test.txt").read_text(), "a")

    def test_creates_a_folder_once(self):
        desk = Path(tempfile.mkdtemp())
        with mock.patch.object(office_com, "desktop_folder", lambda: desk):
            for _ in range(2):
                self.assertFalse(office_com.call(
                    "create_folder", {"name": "اسحاق", "folder": "desktop"})["isError"])
        self.assertEqual([p.name for p in desk.iterdir() if p.is_dir()], ["اسحاق"])

    def test_is_offered_on_every_pc(self):
        self.assertIn("create_file", [t["name"] for t in office_com.tools()])
