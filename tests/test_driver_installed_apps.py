import os
import subprocess
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from computer import driver


class InstalledWindowsAppTests(unittest.TestCase):
    def test_chatgpt_appx_start_entry_is_resolved_and_activated(self):
        app_id = "OpenAI.ChatGPT-Desktop_2p2nqsd0c76g0!ChatGPT"
        completed = SimpleNamespace(stdout=app_id + "\n", returncode=0)
        with patch("computer.driver.shutil.which", return_value="powershell.exe"), \
                patch("computer.driver.subprocess.run", return_value=completed) as run, \
                patch("computer.driver.subprocess.Popen") as popen, \
                patch.dict(os.environ, {"WINDIR": r"C:\Windows"}):
            self.assertEqual(driver.launch_installed_app("ChatGPT"), "chatgpt")

        self.assertEqual(run.call_args.kwargs["timeout"], 5)
        self.assertIn("Get-StartApps", run.call_args.args[0][-1])
        popen.assert_called_once_with([
            r"C:\Windows\explorer.exe", rf"shell:AppsFolder\{app_id}",
        ])

    def test_start_app_id_rejects_non_aumid_output(self):
        completed = SimpleNamespace(stdout="unexpected private output\n", returncode=0)
        with patch("computer.driver.shutil.which", return_value="powershell.exe"), \
                patch("computer.driver.subprocess.run", return_value=completed):
            self.assertIsNone(driver._find_start_app_id("ChatGPT"))

    def test_start_app_lookup_rejects_unavailable_app(self):
        with patch("computer.driver._find_start_app_id", return_value=None):
            with self.assertRaises(FileNotFoundError):
                driver.launch_start_app("ChatGPT")


if __name__ == "__main__":
    unittest.main()
