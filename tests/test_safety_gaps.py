import unittest
from types import SimpleNamespace

from agent.validation import is_sensitive_action, is_supported_key


class SafetyGapTests(unittest.TestCase):
    def test_blocked_keys_ignore_modifier_order(self):
        for key in ("ALT+CTRL+DELETE", "CTRL+SHIFT+ALT+DEL", "SHIFT+WIN+L"):
            self.assertFalse(is_supported_key(key), key)
        self.assertTrue(is_supported_key("CTRL+C"))

    def test_custom_app_installers_are_sensitive(self):
        for name in ("setup.exe", "MyInstaller", "cleanup.BAT"):
            item = SimpleNamespace(kind="open_app", app="none", message="Open " + name)
            self.assertTrue(is_sensitive_action(item), name)
        item = SimpleNamespace(kind="open_app", app="none", message="Open Spotify")
        self.assertFalse(is_sensitive_action(item))


if __name__ == "__main__":
    unittest.main()
