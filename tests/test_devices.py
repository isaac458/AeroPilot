from array import array
import unittest
from audio.devices import PCMResampler


class ResamplerTests(unittest.TestCase):
    def test_streaming_matches_one_buffer(self):
        samples = array("h", [round(1000 * (i % 50) / 50) for i in range(44100)])
        whole = PCMResampler(44100, 24000).process(samples.tobytes())
        stream = PCMResampler(44100, 24000)
        chunks = b"".join(stream.process(samples[i:i+4410].tobytes())
                          for i in range(0, len(samples), 4410))
        self.assertEqual(whole, chunks)
        self.assertEqual(len(whole), 24000 * 2)

    def test_passthrough(self):
        data = array("h", [1, -2, 3]).tobytes()
        self.assertEqual(PCMResampler(24000, 24000).process(data), data)

