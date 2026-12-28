import unittest
from unittest import mock

from agent import pointer

TOOLS = [{"name": "Move", "inputSchema": {"properties": {"duration": {}}}}]


class PointerTests(unittest.TestCase):
    def test_speed_changes_the_time(self):
        self.assertEqual(pointer.seconds_for(800, 100), 0)
        self.assertGreater(pointer.seconds_for(800, 1), pointer.seconds_for(800, 50))

    def test_glide_ends_on_the_target(self):
        with mock.patch.object(pointer, "position", return_value=(0, 0)), \
                mock.patch.object(pointer, "move_to") as move, mock.patch.object(pointer.time, "sleep"):
            pointer.prepare("Click", {"loc": "[300, 40]"}, 10, None, TOOLS)
        self.assertGreater(move.call_count, 10)
        self.assertEqual(move.call_args.args, (300, 40))

    def test_drag_gets_a_duration(self):
        args = {"drag": True, "from_loc": [0, 0], "loc": [500, 0]}
        with mock.patch.object(pointer, "position", return_value=(0, 0)), \
                mock.patch.object(pointer, "move_to"), mock.patch.object(pointer.time, "sleep"):
            pointer.prepare("Move", args, 20, None, TOOLS)
        self.assertGreater(args["duration"], 0.1)

    def test_modifier_is_released_when_the_click_fails(self):
        user = mock.Mock()
        user.mouse_event.side_effect = OSError
        with mock.patch.object(pointer, "_user32", return_value=user), self.assertRaises(OSError):
            pointer.modifier_click({"loc": [1, 2], "keys": ["ctrl"]})
        self.assertEqual(user.keybd_event.call_args.args, (0x11, 0, 2, 0))


if __name__ == "__main__":
    unittest.main()
