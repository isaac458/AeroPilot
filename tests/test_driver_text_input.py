"""Regression coverage for separating text insertion from keyboard actions."""
import unittest
from unittest.mock import MagicMock, patch

from agent.control import Cancelled
from agent.contracts import Bounds, Observation
from computer.driver import DesktopDriver
from computer.local_test import decision
from agent.validation import validate
from pynput.keyboard import Key, KeyCode


class _Control:
    def __init__(self, cancel_on_checkpoint=None):
        self.calls = 0
        self.cancel_on_checkpoint = cancel_on_checkpoint

    def checkpoint(self):
        self.calls += 1
        if self.calls == self.cancel_on_checkpoint:
            raise Cancelled()

    def commit_input(self, operation):
        return operation()

    def expect_move(self, _point):
        pass


class DesktopTextInputTests(unittest.TestCase):
    def setUp(self):
        self.control = _Control()
        self.driver = DesktopDriver(self.control)
        self.driver.mouse.position = (20, 20)
        self.observation = Observation(42, "Notepad", Bounds(0, 0, 100, 100), b"", b"", [])

    def run_text(self, text):
        inserted = []
        keys = []
        self.driver.keyboard.tap = MagicMock(side_effect=lambda key: keys.append(key))
        with patch("computer.driver.windows.focus"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=42), \
             patch("computer.driver.send_unicode_text", side_effect=inserted.append), \
             patch("computer.driver.time.sleep"):
            self.driver.execute(decision("type", text=text), self.observation)
        return inserted, keys

    def test_printable_text_spaces_and_punctuation_are_text(self):
        inserted, keys = self.run_text("R&D: test, v2.0!")
        self.assertEqual("".join(inserted), "R&D: test, v2.0!")
        self.assertEqual(keys, [])

    def test_multiline_text_maps_line_breaks_to_enter_without_losing_lines(self):
        inserted, keys = self.run_text("Title\nFirst line\r\nSecond line")
        self.assertEqual("".join(inserted), "TitleFirst lineSecond line")
        self.assertEqual(len(keys), 2)
        self.assertTrue(all(key == Key.enter for key in keys))

    def test_unicode_text_is_inserted_as_unicode_scalars(self):
        inserted, keys = self.run_text("مرحبا café 😀")
        self.assertEqual("".join(inserted), "مرحبا café 😀")
        self.assertEqual(keys, [])

    def test_long_text_is_sent_as_bounded_chunks_without_truncation(self):
        text = "ع" * 700 + " end"
        inserted, keys = self.run_text(text)
        self.assertEqual("".join(inserted), text)
        self.assertTrue(all(len(chunk) <= 256 for chunk in inserted))
        self.assertEqual(keys, [])

    def test_arabic_paragraphs_punctuation_and_mixed_numbers_are_preserved(self):
        text = "الحرب العالمية الثانية، ١٩٣٩–١٩٤٥.\n\nالفصل الأول: الأسباب (1939)."
        inserted, keys = self.run_text(text)
        self.assertEqual("".join(inserted), text.replace("\n", ""))
        self.assertEqual(len(keys), 2)

    def test_cancellation_stops_between_text_chunks(self):
        control = _Control(cancel_on_checkpoint=4)
        driver = DesktopDriver(control)
        driver.mouse.position = (20, 20)
        inserted = []
        with patch("computer.driver.windows.focus"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=42), \
             patch("computer.driver.send_unicode_text", side_effect=inserted.append), \
             patch("computer.driver.time.sleep"), self.assertRaises(Cancelled):
            driver.execute(decision("type", text="a" * 600), self.observation)
        self.assertEqual(inserted, ["a" * 256])

    def test_special_shortcut_remains_a_keyboard_action(self):
        self.driver.keyboard.press = MagicMock()
        self.driver.keyboard.tap = MagicMock()
        self.driver.keyboard.release = MagicMock()
        with patch("computer.driver.windows.focus"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=42):
            self.driver.execute(decision("key", key="CTRL+H"), self.observation)
        self.driver.keyboard.press.assert_called_once_with(Key.ctrl)
        self.driver.keyboard.tap.assert_called_once_with(KeyCode.from_vk(ord("H")))
        self.driver.keyboard.release.assert_called_once_with(Key.ctrl)

    def test_supported_keyboard_shortcut_validates_and_unknown_key_is_clear(self):
        validate(decision("key", key="CTRL+H"), self.observation)
        validate(decision("key", key="CTRL+S"), self.observation)
        validate(decision("key", key="CTRL+ALT+1"), self.observation)
        validate(decision("key", key="CTRL+RSHIFT"), self.observation)
        with self.assertRaisesRegex(ValueError, r"Unsupported keyboard action 'CTRL\+F13'\."):
            validate(decision("key", key="CTRL+F13"), self.observation)

    def test_word_style_shortcut_supports_multiple_modifiers(self):
        self.driver.keyboard.press = MagicMock()
        self.driver.keyboard.tap = MagicMock()
        self.driver.keyboard.release = MagicMock()
        with patch("computer.driver.windows.focus"), \
             patch("computer.driver.windows.user.GetForegroundWindow", return_value=42):
            self.driver.execute(decision("key", key="CTRL+ALT+1"), self.observation)
        self.assertEqual(self.driver.keyboard.press.call_args_list,
                         [unittest.mock.call(Key.ctrl), unittest.mock.call(Key.alt)])
        self.driver.keyboard.tap.assert_called_once_with(KeyCode.from_vk(ord("1")))
        self.assertEqual(self.driver.keyboard.release.call_args_list,
                         [unittest.mock.call(Key.alt), unittest.mock.call(Key.ctrl)])


class WindowsUnicodeEventTests(unittest.TestCase):
    def test_supplementary_unicode_uses_a_utf16_surrogate_pair(self):
        from computer import text_input
        captured = {}

        def send_input(count, buffer, size):
            captured["count"] = count
            captured["size"] = size
            captured["units"] = [buffer[i].value.ki.wScan for i in range(count)]
            captured["flags"] = [buffer[i].value.ki.dwFlags for i in range(count)]
            return count

        with patch.object(text_input, "_send_input", side_effect=send_input):
            text_input.send_unicode_text("مرحبا😀")
        self.assertEqual(captured["count"], (5 * 2) + 4)
        self.assertEqual(captured["size"], __import__("ctypes").sizeof(text_input._Input))

    def test_single_unicode_helper_preserves_legacy_behavior(self):
        from computer import text_input
        with patch.object(text_input, "_send_input", return_value=2) as send:
            text_input.send_unicode("A")
        self.assertEqual(send.call_args.args[0], 2)


if __name__ == "__main__":
    unittest.main()
