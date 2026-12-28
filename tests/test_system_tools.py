import unittest
from unittest import mock

from agent import app_finder, mcp_runtime, quick_commands, system_tools


class SystemToolsTest(unittest.TestCase):
    def test_every_tool_has_a_handler_and_category(self):
        for name in system_tools.NAMES:
            self.assertTrue(callable(getattr(system_tools, name)))
            self.assertIn(name, mcp_runtime.CATEGORY)

    def test_every_shortcut_can_be_typed_and_none_sends_or_deletes(self):
        for action, (keys, _) in system_tools.KEYS.items():
            with self.subTest(action=action):
                self.assertTrue(all(k in quick_commands.VK or len(k) == 1 for k in keys.split("+")))
                self.assertFalse({"enter", "delete"} & set(keys.split("+")))

    def test_window_keys_are_not_sent_to_aeropilot(self):
        with mock.patch.object(quick_commands, "press") as press:
            result = system_tools.call("window_action", {"action": "close_window"}, "python.exe: AeroPilot")
        self.assertTrue(result["isError"])
        press.assert_not_called()

    def test_close_window_closes_only_one_clear_match(self):
        windows = [(1, "إعدادات"), (2, "Notes - Notepad"), (3, "Log - Notepad"), (4, "AeroPilot")]
        def shut(handle):
            windows[:] = [w for w in windows if w[0] != handle]

        with mock.patch.object(system_tools, "open_windows", lambda: list(windows)), \
                mock.patch.object(system_tools, "post_close", side_effect=shut) as close:
            self.assertFalse(system_tools.call("close_window", {"title": "إعدادات"})["isError"])
            for title in ("notepad", "aeropilot"):
                self.assertTrue(system_tools.call("close_window", {"title": title})["isError"])
        close.assert_called_once_with(1)

    def test_named_window_is_the_one_acted_on(self):
        chrome = "\u202aGitHub - Google Chrome\u202c"
        windows = [(1, "GraveModel - Blockbench"), (2, chrome)]
        with mock.patch.object(system_tools, "open_windows", lambda: windows), \
                mock.patch.object(system_tools, "focus", return_value=True) as focus, \
                mock.patch.object(system_tools, "show_window") as show:
            front = "blockbench.exe: GraveModel"
            for action in ("focus", "minimize"):
                args = {"action": action, "title": "Chrome"}
                self.assertFalse(system_tools.call("window_action", args, front)["isError"])
            focus.assert_called_once_with(2)
            show.assert_called_once_with("minimize", 2)
            self.assertEqual(app_finder.window_of("Google Chrome"), 2)

    def test_opening_something_is_not_design_work(self):
        self.assertTrue(mcp_runtime.only_opening("افتح موديل الأجهزة"))
        for request in ("افتح بلوك بنش وسوي مجسم", "صمم مجسم صاروخ", "open blockbench"):
            self.assertFalse(mcp_runtime.only_opening(request), request)
