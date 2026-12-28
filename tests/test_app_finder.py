import tempfile
import unittest
from pathlib import Path
from unittest import mock

from agent import app_finder as f, mcp_runtime as m

INDEX = {}
for title in ("CapCut", "Adobe Premiere Pro 2024", "Adobe Premiere Pro 2025", "Sticky Notes",
              "Visual Studio Code", "Visual Studio 2022", "Uninstall CapCut"):
    f._add(INDEX, title, title + ".lnk")


class AppFinderTest(unittest.TestCase):
    def opened(self, request):
        name = f.spoken_name(request)
        found = f.find(name, INDEX) if name else None
        return found and found[0]

    def test_many_phrasings(self):
        for said in ("افتح CapCut", "افتحلي كاب كات", "لو سمحت ممكن تفتح لي برنامج كاب كات",
                     "بدي اياك تشغل تطبيق CapCut بسرعة", "open the capcut app please"):
            self.assertEqual(self.opened(said), "CapCut", said)
        self.assertEqual(self.opened("افتح Notes"), "Sticky Notes")
        self.assertEqual(self.opened("open premiere"), "Adobe Premiere Pro 2025")

    def test_leaves_everything_else_to_the_model(self):
        for said in ("سوي مشروع جديد على CapCut", "افتح CapCut وسوي مشروع جديد", "لا تفتح CapCut",
                     "open visual", "افتح ملف التقرير", "كبر النافذة"):
            self.assertIsNone(self.opened(said), said)


class RestartTest(unittest.TestCase):
    def run_tool(self, name):
        dead, new = mock.Mock(tools=[], errors=["boom"]), mock.Mock(tools=[])
        dead.request.side_effect = RuntimeError("Windows-MCP exited.")
        dead.proc.wait.return_value = 1
        new.request.return_value = {"content": []}
        hub = m.Hub(dead, None, "model", "key")
        with mock.patch.object(m, "server", lambda: new):
            return hub.request("tools/call", {"name": name, "arguments": {}}), new

    def test_screenshot_is_repeated_but_a_click_is_not(self):
        _, new = self.run_tool("Screenshot")
        new.request.assert_called_once()
        result, new = self.run_tool("Click")
        self.assertTrue(result["isError"])
        new.request.assert_not_called()

    def test_type_without_a_place_uses_the_last_click(self):
        desktop = mock.Mock(tools=[])
        desktop.request.return_value = {"content": []}
        hub = m.Hub(desktop, None, "model", "key")
        hub.request("tools/call", {"name": "Click", "arguments": {"loc": [5, 6]}})
        hub.request("tools/call", {"name": "Type", "arguments": {"text": "a"}})
        self.assertEqual(desktop.request.call_args.args[1]["arguments"]["loc"], [5, 6])


class PoliteWordTest(unittest.TestCase):
    def test_a_leading_polite_word_does_not_loop_forever(self):
        for said in ("لو سمحت افتح كروم", "please open chrome"):
            self.assertEqual(f.quick_commands.match(said), ("url", "https://www.google.com"))


class ImportFilesTest(unittest.TestCase):
    def run_import(self, dialogs):
        from agent import system_tools as s
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "a.mp4").write_bytes(b"x")
            with mock.patch.object(s.file_tools, "place", lambda key: Path(folder)), \
                    mock.patch.object(s, "_dialog", side_effect=dialogs), \
                    mock.patch.object(s, "_type_and_confirm") as typed, \
                    mock.patch.object(s.time, "sleep"):
                return s.import_files({"folder": "desktop", "names": ["a.mp4"]}), typed

    def test_fills_an_open_dialog(self):
        result, typed = self.run_import([(1, "#32770", "Open"), (2, "Qt", "CapCut")])
        self.assertIn("dialog closed", result)
        self.assertIn("a.mp4", typed.call_args.args[0])

    def test_never_types_into_a_save_dialog_or_another_window(self):
        for front in ((1, "#32770", "Save As"), (1, "Qt", "CapCut")):
            result, typed = self.run_import([front] * 20)
            self.assertTrue(result.startswith("Not done"))
            typed.assert_not_called()
