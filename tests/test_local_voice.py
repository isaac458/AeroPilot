"""Local voice tests with simulated audio and inference."""
from array import array
from contextlib import ExitStack
from pathlib import Path
import json
import sys
import tempfile
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

from app.settings import Settings
from audio.local_voice import LocalVoice, UtteranceBuffer, validate_model_path
from audio.manager import create_voice


def pcm(value):
    return array("h", [value] * 1600).tobytes()


class EventRecorder:
    def __init__(self):
        self.calls = []
        self.spoken = threading.Event()
        self.transcribed = threading.Event()
        self.ended_event = threading.Event()
        for name in ("status", "level", "speech_started", "final", "ended"):
            setattr(self, name, SimpleNamespace(emit=self.emit_for(name)))

    def emit_for(self, name):
        def emit(*args):
            self.calls.append((name, args))
            if name == "speech_started":
                self.spoken.set()
            elif name == "final":
                self.transcribed.set()
            elif name == "ended":
                self.ended_event.set()
        return emit


class LocalVoiceTests(unittest.TestCase):
    def model_dir(self, root):
        path = Path(root)
        for name in ("model.bin", "config.json", "tokenizer.json"):
            (path / name).touch()
        return path

    def test_model_requires_all_local_files(self):
        with tempfile.TemporaryDirectory() as root:
            with self.assertRaises(ValueError):
                validate_model_path(root)
            path = self.model_dir(root)
            self.assertEqual(validate_model_path(root), path.resolve())
            (path / "tokenizer.json").unlink()
            with self.assertRaises(ValueError):
                validate_model_path(root)

    def test_silence_and_speech_boundaries(self):
        buffer = UtteranceBuffer()
        self.assertEqual(buffer.feed(pcm(0)), (False, None))
        started, completed = buffer.feed(pcm(1000))
        self.assertTrue(started)
        self.assertIsNone(completed)
        for _ in range(7):
            started, completed = buffer.feed(pcm(0))
            self.assertFalse(started)
        self.assertIsNotNone(completed)
        self.assertTrue(completed.startswith(pcm(0) + pcm(1000)))
        self.assertIsNone(buffer.flush())

    def test_maximum_utterance_and_flush(self):
        buffer = UtteranceBuffer(max_seconds=0.2)
        self.assertEqual(buffer.feed(pcm(1000)), (True, None))
        started, completed = buffer.feed(pcm(1000))
        self.assertFalse(started)
        self.assertEqual(completed, pcm(1000) * 2)
        buffer.feed(pcm(1000))
        self.assertEqual(buffer.flush(), pcm(1000))

    def test_factory_and_legacy_settings(self):
        settings = Settings()
        self.assertEqual(settings.provider, "Gemini")
        settings.voice_engine = "Local Whisper"
        self.assertIsInstance(create_voice("Live voice", EventRecorder(), settings), LocalVoice)
        with self.assertRaises(ValueError):
            create_voice("Realtime conversation", EventRecorder(), settings)
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "settings.json"
            path.write_text(json.dumps({"provider": "OpenAI", "endpoint": "https://api.openai.com/v1",
                                        "model": "existing"}), encoding="utf-8")
            self.assertEqual(Settings.load(path).voice_engine, "OpenAI")
            settings.save(path)
            self.assertEqual(Settings.load(path), settings)

    def run_simulated(self, continuous, cancel_during_decode=False):
        events = EventRecorder()
        decoding = threading.Event()
        release = threading.Event()
        model = MagicMock()

        def transcribe(samples, **kwargs):
            decoding.set()
            if cancel_during_decode:
                release.wait(3)
            return iter([SimpleNamespace(text="مرحبا")]), None

        model.transcribe.side_effect = transcribe
        constructor = MagicMock(return_value=model)

        class Stream:
            def __init__(self, **kwargs):
                self.callback = kwargs["callback"]

            def __enter__(self):
                for block in [pcm(1000)] + ([pcm(0)] * 8 if continuous else []):
                    self.callback(block, 1600, None, None)
                return self

            def __exit__(self, *args):
                return False

        modules = {"faster_whisper": SimpleNamespace(WhisperModel=constructor),
                   "numpy": MagicMock(), "sounddevice": SimpleNamespace(RawInputStream=Stream)}
        with tempfile.TemporaryDirectory() as root, ExitStack() as stack:
            path = self.model_dir(root)
            stack.enter_context(patch.dict(sys.modules, modules))
            stack.enter_context(patch("audio.local_voice.input_config", return_value=(0, 16000)))
            voice = LocalVoice(events, str(path))
            voice.start("", continuous, 0)
            try:
                self.assertTrue(events.spoken.wait(3))
                if not continuous:
                    voice.stop()
                if cancel_during_decode:
                    self.assertTrue(decoding.wait(3))
                    voice.stop(cancel=True)
                    release.set()
                else:
                    self.assertTrue(events.transcribed.wait(3))
                    voice.stop()
            finally:
                release.set()
                voice.stop(cancel=True)
                voice.thread.join(3)
            self.assertFalse(voice.thread.is_alive())
            self.assertTrue(events.ended_event.is_set())
            self.assertTrue(constructor.call_args.kwargs["local_files_only"])
            self.assertEqual(constructor.call_args.kwargs["compute_type"], "int8")
            self.assertEqual(events.transcribed.is_set(), not cancel_during_decode)
            if not cancel_during_decode:
                self.assertIn(("final", ("مرحبا",)), events.calls)

    def test_push_to_talk(self):
        self.run_simulated(False)

    def test_live_voice(self):
        self.run_simulated(True)

    def test_cancel_during_decode_suppresses_transcript(self):
        self.run_simulated(True, cancel_during_decode=True)

    def test_missing_model_ends_without_loading(self):
        events = EventRecorder()
        voice = LocalVoice(events, "")
        voice.start()
        self.assertTrue(events.ended_event.wait(3))
        voice.thread.join(3)
        self.assertFalse(events.transcribed.is_set())
        self.assertTrue(any(name == "status" and "model directory" in args[0]
                            for name, args in events.calls))
