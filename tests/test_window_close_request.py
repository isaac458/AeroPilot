import unittest
from unittest.mock import patch

from computer import windows


class WindowCloseRequestTests(unittest.TestCase):
    def test_request_close_posts_wm_close_without_sending_alt_f4(self):
        with patch.object(windows.user, "IsWindow", return_value=True), \
             patch.object(windows.user, "PostMessageW", return_value=1) as post:
            windows.request_close(101)
        post.assert_called_once_with(101, 0x0010, 0, 0)

    def test_request_close_rejects_a_window_that_is_already_gone(self):
        with patch.object(windows.user, "IsWindow", return_value=False), \
             patch.object(windows.user, "PostMessageW") as post:
            with self.assertRaisesRegex(windows.WindowUnavailable, "already closed"):
                windows.request_close(0)
        post.assert_not_called()

    def test_request_close_reports_windows_post_failure(self):
        with patch.object(windows.user, "IsWindow", return_value=True), \
             patch.object(windows.user, "PostMessageW", return_value=0):
            with self.assertRaisesRegex(RuntimeError, "could not request"):
                windows.request_close(101)


if __name__ == "__main__":
    unittest.main()
