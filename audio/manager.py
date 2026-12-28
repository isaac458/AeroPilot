"""Select a voice transport while preserving the existing transcription modes."""
from typing import Protocol
from audio.voice import Transcriber
from audio.realtime import RealtimeVoice
from audio.local_voice import LocalVoice


class VoiceSession(Protocol):
    def start(self, key: str, continuous: bool, device: int): ...
    def stop(self, cancel: bool = False): ...


def create_voice(mode, events, settings):
    if settings.offline_mode and settings.voice_engine != "Local Whisper":
        raise ValueError("Offline voice requires a configured local Whisper model.")
    if settings.voice_engine == "Gemini Live":
        from audio.gemini_live import GeminiLiveVoice
        return GeminiLiveVoice(events, settings.gemini_live_model, mode == "Realtime conversation",
                               settings.capture_enabled and settings.send_screen, settings.gemini_voice)
    if settings.voice_engine == "Local Whisper":
        if mode == "Realtime conversation":
            raise ValueError("Local Whisper supports push-to-talk and live transcription.")
        return LocalVoice(events, settings.local_whisper_path)
    if mode == "Realtime conversation":
        return RealtimeVoice(events, settings.realtime_model, settings.realtime_voice)
    return Transcriber(events)
