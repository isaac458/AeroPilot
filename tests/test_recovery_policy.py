import unittest

from agent.recovery import RecoveryPolicy


class RecoveryPolicyTests(unittest.TestCase):
    def test_retry_limit_is_bounded_and_resets_after_success(self):
        policy = RecoveryPolicy(2)
        self.assertTrue(policy.retry())
        self.assertTrue(policy.retry())
        self.assertFalse(policy.retry())
        policy.recovered()
        self.assertTrue(policy.retry())

    def test_repeated_action_loop_limit(self):
        policy = RecoveryPolicy(1, repeat_limit=3)
        signature = ("click", 500, 500)
        self.assertFalse(policy.repeated(signature))
        self.assertFalse(policy.repeated(signature))
        self.assertTrue(policy.repeated(signature))
        policy.progress()
        self.assertFalse(policy.repeated(signature))

    def test_retry_limit_zero(self):
        self.assertFalse(RecoveryPolicy(0).retry())


if __name__ == "__main__":
    unittest.main()
