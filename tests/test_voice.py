import unittest
from array import array
from audio.voice import level


class VoiceLevelTests(unittest.TestCase):
    def test_levels(self):
        self.assertEqual(level(array("h", [0] * 2400).tobytes()), 0)
        self.assertAlmostEqual(level(array("h", [1000] * 2400).tobytes()), 1000)


if __name__ == "__main__":
    unittest.main()

