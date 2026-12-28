import tempfile
import unittest
from pathlib import Path
from unittest import mock

from agent import approval, file_tools, office_com


class FileToolsTest(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp())
        for name in file_tools.PLACES:
            (self.root / name).mkdir()
        patch = mock.patch.object(file_tools, "place", lambda key: self.root / key)
        patch.start()
        self.addCleanup(patch.stop)
        self.desk = self.root / "desktop"
        (self.desk / "a.txt").write_text("x")

    def call(self, tool, **args):
        return office_com.call(tool, {"folder": "desktop", **args})

    def test_rename_copy_move(self):
        self.assertFalse(self.call("rename_item", name="a.txt", new_name="b")["isError"])
        self.assertFalse(self.call("copy_item", name="b.txt", to_folder="documents")["isError"])
        self.assertFalse(self.call("move_item", name="b.txt", to_folder="downloads")["isError"])
        self.assertTrue((self.root / "documents" / "b.txt").exists())
        self.assertTrue((self.root / "downloads" / "b.txt").exists())
        self.assertEqual(list(self.desk.iterdir()), [])

    def test_refuses_to_overwrite_escape_or_change_type(self):
        (self.desk / "b.txt").write_text("keep")
        for name, args in (("rename_item", {"name": "a.txt", "new_name": "b.txt"}),
                           ("rename_item", {"name": "a.txt", "new_name": "a.bat"}),
                           ("move_item", {"name": "../documents", "to_folder": "desktop"}),
                           ("delete_item", {"name": ""})):
            with self.subTest(tool=name, args=args):
                self.assertTrue(self.call(name, **args)["isError"])
        self.assertEqual((self.desk / "b.txt").read_text(), "keep")

    def test_delete_always_asks(self):
        self.assertEqual(approval.risk("delete_item", {"name": "a.txt"}, ""), "delete")
