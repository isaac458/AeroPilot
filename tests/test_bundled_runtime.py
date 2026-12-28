import unittest
from pathlib import Path
from unittest import mock

from app import bundled_runtime


class WindowsCommandTests(unittest.TestCase):
    def test_starts_without_the_control_consent_dialog(self):
        python = Path("python.exe")
        with mock.patch.object(Path, "glob", return_value=[python]), \
                mock.patch.object(Path, "is_file", return_value=True):
            command = bundled_runtime.windows_command(("Click", "Type"))
        self.assertIn("--no-control", command)
        self.assertEqual(command[command.index("--tools") + 1], "Click,Type")
