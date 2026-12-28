import sys
import threading
import types
import unittest
from unittest import mock

from agent.fast_open import fast_open_target, open_and_verify


class FastOpenTests(unittest.TestCase):
    def test_pure_open_requests(self):
        for text in ("افتح المفكرة", "افتح برنامج المفكرة.", "Open Notepad",
                     "Open the Notepad application.", "open notepad app please"):
            self.assertEqual(fast_open_target(text, "Review sensitive actions"), "notepad", text)

    def test_compound_requests_go_to_the_model(self):
        for text in ("افتح المفكرة واكتب مرحبا", "open notepad and type hi",
                     "افتح المفكرة ثم احفظ", "open the browser", "delete my files"):
            self.assertIsNone(fast_open_target(text, "Autonomous"), text)

    def test_manual_approval_is_not_bypassed(self):
        self.assertIsNone(fast_open_target("open notepad", "Manual"))

    def test_cancel_before_launch_starts_nothing(self):
        launch = mock.Mock()
        windows = types.SimpleNamespace(windows=lambda: [], process_name=lambda h: "")
        driver = types.SimpleNamespace(APP_PROCESSES={"notepad": {"notepad.exe"}}, launch_app=launch)
        cancel = threading.Event()
        cancel.set()
        import computer
        with mock.patch.dict(sys.modules, {"computer.windows": windows, "computer.driver": driver}), \
                mock.patch.object(computer, "windows", windows, create=True):
            self.assertEqual(open_and_verify("notepad", cancel), "stopped")
        launch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
