import unittest

from computer.target_resolver import match_candidates


class SubscriptionTargetResolutionTests(unittest.TestCase):
    def test_subscribe_does_not_match_existing_or_unsubscribe_state(self):
        candidates = [
            {"name": "Subscribed", "type": "Button", "x": 10, "y": 10},
            {"name": "Unsubscribe", "type": "Button", "x": 20, "y": 10},
        ]
        status, match, _score = match_candidates("Subscribe button", candidates)
        self.assertEqual(status, "miss")
        self.assertIsNone(match)

    def test_subscribe_matches_the_action_button(self):
        candidates = [
            {"name": "Subscribed", "type": "Button", "x": 10, "y": 10},
            {"name": "Subscribe", "type": "Button", "x": 20, "y": 10},
            {"name": "Unsubscribe", "type": "Button", "x": 30, "y": 10},
        ]
        status, match, _score = match_candidates("Subscribe button", candidates)
        self.assertEqual(status, "matched")
        self.assertEqual(match["name"], "Subscribe")

    def test_arabic_subscribe_does_not_match_subscribed_state(self):
        candidates = [
            {"name": "مشترك", "type": "Button", "x": 10, "y": 10},
            {"name": "اشتراك", "type": "Button", "x": 20, "y": 10},
        ]
        status, match, _score = match_candidates("زر اشتراك", candidates)
        self.assertEqual(status, "matched")
        self.assertEqual(match["name"], "اشتراك")


if __name__ == "__main__":
    unittest.main()
