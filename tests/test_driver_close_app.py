import unittest
from unittest.mock import Mock, patch

from agent.control import Control
from computer.driver import DesktopDriver
from computer.windows import Window


class DesktopDriverCloseAppTests(unittest.TestCase):
    def make_driver(self):
        driver = DesktopDriver(Control())
        driver.control.checkpoint = Mock()
        driver.control.sleep = Mock()
        return driver

    def test_close_app_requests_close_for_matching_target(self):
        driver = self.make_driver()
        target = Window(101, "Untitled - Notepad")
        with patch("computer.driver.windows.windows", return_value=[target]), \
             patch("computer.driver.windows.process_name", return_value="notepad.exe"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=101), \
             patch("computer.driver.windows.focus") as focus, \
             patch("computer.driver.windows.request_close") as request_close, \
             patch("computer.driver.windows.user.IsWindow", return_value=False):
            result = driver.close_app("notepad", preferred_hwnd=101)
        focus.assert_called_once_with(101)
        request_close.assert_called_once_with(101)
        self.assertEqual(result, 0)
        driver.control.sleep.assert_called_once_with(0.25)

    def test_close_app_leaves_unsaved_changes_prompt_for_the_user(self):
        driver = self.make_driver()
        target = Window(101, "Document1 - Word")
        with patch("computer.driver.windows.windows", return_value=[target]), \
             patch("computer.driver.windows.process_name", return_value="winword.exe"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=101), \
             patch("computer.driver.windows.focus"), \
             patch("computer.driver.windows.request_close") as request_close, \
             patch("computer.driver.windows.user.IsWindow", return_value=True):
            result = driver.close_app("word", preferred_hwnd=101)
        request_close.assert_called_once_with(101)
        self.assertEqual(result, 101)

    def test_close_app_does_not_select_an_unrelated_window_by_title(self):
        driver = self.make_driver()
        with patch("computer.driver.windows.windows", return_value=[Window(111, "Password Manager")]), \
             patch("computer.driver.windows.process_name", return_value="unrelated.exe"):
            with self.assertRaisesRegex(RuntimeError, "No visible notepad"):
                driver.close_app("notepad")


if __name__ == "__main__":
    unittest.main()
