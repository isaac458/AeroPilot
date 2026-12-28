import asyncio
import unittest
from types import SimpleNamespace

from agent.openskydive_bridge import _Resolver


def find(target, *controls):
    owner = SimpleNamespace(_find=lambda *_: {"ok": True, "found": True, "controls": list(controls)})
    ring = SimpleNamespace(newest=lambda: SimpleNamespace(width=1001, height=1001))
    return asyncio.run(_Resolver(owner, ring).find(target))


def button(label, x):
    return {"label": label, "role": "Button", "x": x, "y": 100}


class ResolverAmbiguityTests(unittest.TestCase):
    def test_two_identical_buttons_are_not_guessed(self):
        self.assertIsNone(find("Export", button("Export", 100), button("Export", 700)))

    def test_exact_match_beats_partial_match_listed_first(self):
        found = find("Export", button("Export settings", 100), button("Export", 700))
        self.assertEqual((found.x, found.score), (700, 1.0))

    def test_weak_match_is_a_miss(self):
        self.assertIsNone(find("export video file", button("Video", 100)))


if __name__ == "__main__":
    unittest.main()
