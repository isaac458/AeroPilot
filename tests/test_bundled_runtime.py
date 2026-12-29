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
        self.assertNotIn("--no-control", command)
        self.assertEqual(command[command.index("--tools") + 1], "Click,Type")


def test_helper_processes_start_without_a_console_window(monkeypatch):
    import subprocess

    import pytest

    from agent import mcp_runtime

    seen = {}

    def fake_popen(command, **kwargs):
        seen.update(kwargs)
        raise OSError("stop here")

    monkeypatch.setattr(subprocess, "CREATE_NO_WINDOW", 0x08000000, raising=False)
    monkeypatch.setattr(mcp_runtime.subprocess, "Popen", fake_popen)
    with pytest.raises(OSError):
        mcp_runtime.Server(["helper"])
    assert seen["creationflags"] == 0x08000000
