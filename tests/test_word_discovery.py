import os
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from agent.contracts import Decision
from computer import driver


class WordDiscoveryTests(unittest.TestCase):
    def test_word_aliases_launch_same_discovered_executable(self):
        with tempfile.TemporaryDirectory() as folder:
            exe = Path(folder) / "Microsoft Office" / "root" / "Office16" / "WINWORD.EXE"
            exe.parent.mkdir(parents=True)
            exe.touch()
            with patch("computer.driver.winreg", None), \
                 patch.dict(os.environ, {"ProgramFiles": folder, "ProgramFiles(x86)": "", "ProgramW6432": ""}, clear=False), \
                 patch("computer.driver.subprocess.Popen") as popen:
                for name in ("Word", "Microsoft Word", "MS Word", "WINWORD", "WINWORD.EXE"):
                    driver.launch_app(name)
                self.assertEqual(popen.call_count, 5)
                self.assertEqual(popen.call_args.args[0], [str(exe.resolve())])
                self.assertEqual(popen.call_args.kwargs["cwd"], str(exe.resolve().parent))

    def test_standard_installation_location_is_discovered(self):
        with tempfile.TemporaryDirectory() as folder:
            exe = Path(folder) / "Microsoft Office" / "root" / "Office16" / "WINWORD.EXE"
            exe.parent.mkdir(parents=True)
            exe.touch()
            with patch("computer.driver.winreg", None), \
                 patch.dict(os.environ, {"ProgramFiles": folder, "ProgramFiles(x86)": "", "ProgramW6432": ""}, clear=False), \
                 patch("computer.driver.shutil.which", return_value=None):
                self.assertEqual(driver.find_word_executable(), exe.resolve())

    def test_contract_allows_word_open_action(self):
        decision = Decision(kind="open_app", message="Open Word", plan=[], annotation_style="box",
                            annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                            text="", key=None, app="word", amount=0)
        self.assertEqual(decision.app, "word")

    def test_missing_and_found_but_unlaunchable_are_distinct(self):
        with patch("computer.driver.find_word_executable", return_value=None), \
             self.assertRaisesRegex(FileNotFoundError, "was not found"):
            driver.launch_app("word")
        with patch("computer.driver.find_word_executable", return_value=Path("C:/Office/WINWORD.EXE")), \
             patch("computer.driver.subprocess.Popen", side_effect=OSError("blocked")), \
             self.assertRaisesRegex(RuntimeError, "is installed.*could not launch"):
            driver.launch_app("word")


if __name__ == "__main__":
    unittest.main()
