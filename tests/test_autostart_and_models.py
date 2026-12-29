from unittest import mock

from app import autostart
from providers.catalog import _runs_tasks


def test_autostart_does_nothing_from_source():
    with mock.patch.object(autostart, "available", return_value=False):
        assert autostart.is_enabled() is False
        autostart.set_enabled(True)


def test_speech_and_picture_models_are_hidden():
    assert not _runs_tasks("Gemini", "models/gemini-2.5-flash-preview-tts")
    assert not _runs_tasks("OpenAI", "whisper-1")
    assert _runs_tasks("Gemini", "models/gemini-3.1-flash-lite")
    assert _runs_tasks("OpenAI", "gpt-4.1")
