import queue
import threading
import unittest

from agent import approval, mcp_runtime as m


class ApprovalTest(unittest.TestCase):
    def test_sensitive_calls_are_recognised(self):
        cases = [("Click", {}, "Click the Subscribe button", "subscribe"),
                 ("Click", {}, "اضغط زر الإرسال", "send"),
                 ("Click", {}, "احذف الملف", "delete"),
                 ("browser_click", {"element": "Buy now"}, "continue", "purchase"),
                 ("Shortcut", {"shortcut": "shift+delete"}, "", "delete"),
                 ("Type", {"text": "hi", "press_enter": True}, "send the message", "send"),
                 ("App", {"name": "vlc-setup.exe"}, "", "install"),
                 ("word_delete", {}, "", "delete")]
        for name, args, intent, kind in cases:
            with self.subTest(intent=intent, tool=name):
                self.assertEqual(approval.risk(name, args, intent), kind)

    def test_ordinary_calls_run_at_once(self):
        cases = [("Click", {}, "Open the Subscriptions link"),
                 ("Click", {}, "افتح الإعدادات"),
                 ("Type", {"text": "please send and delete"}, "write the note"),
                 ("Shortcut", {"shortcut": "ctrl+s"}, "save"),
                 ("Snapshot", {}, "look before deleting")]
        for name, args, intent in cases:
            with self.subTest(intent=intent):
                self.assertIsNone(approval.risk(name, args, intent))

    def test_only_a_matching_yes_counts(self):
        answers = queue.Queue()
        answers.put({"payload": {"approval_id": "old", "approved": True}})
        self.assertFalse(m.wait_for_answer("new", answers, threading.Event(), timeout=0.3))
        answers.put({"payload": {"approval_id": "new", "approved": True}})
        self.assertTrue(m.wait_for_answer("new", answers, threading.Event(), timeout=1))
