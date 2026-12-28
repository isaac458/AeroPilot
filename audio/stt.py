"""Record speech and transcribe it with the provider chosen for audio. Nothing is saved to disk."""
import base64
import io
import wave

import httpx

from audio.devices import input_config


class Recorder:
    def __init__(self, device=-1):
        import sounddevice as sd
        selected, self.rate = input_config(device)
        self.data = bytearray()
        self.stream = sd.RawInputStream(device=selected, samplerate=self.rate, channels=1,
                                        dtype="int16", callback=self._add)
        self.stream.start()

    def _add(self, data, *_):
        if len(self.data) < self.rate * 2 * 60:  # at most one minute
            self.data.extend(bytes(data))

    def stop(self):
        self.stream.stop()
        self.stream.close()
        out = io.BytesIO()
        with wave.open(out, "wb") as f:
            f.setnchannels(1)
            f.setsampwidth(2)
            f.setframerate(self.rate)
            f.writeframes(bytes(self.data))
        return out.getvalue()


def transcribe(settings, key, audio):
    """Gemini takes audio directly, Local Whisper stays on the PC, others use the OpenAI shape."""
    if settings.voice_engine == "Local Whisper":
        from faster_whisper import WhisperModel
        model = WhisperModel(settings.local_whisper_path, device="cpu", compute_type="int8")
        segments, _ = model.transcribe(io.BytesIO(audio))
        return " ".join(s.text.strip() for s in segments).strip()
    if settings.provider == "Gemini":
        response = httpx.post(
            f"https://generativelanguage.googleapis.com/v1beta/models/{settings.model}:generateContent",
            headers={"x-goog-api-key": key}, timeout=60,
            json={"contents": [{"parts": [
                {"text": "Transcribe this speech exactly, in its own language and dialect. Reply with the words only."},
                {"inlineData": {"mimeType": "audio/wav", "data": base64.b64encode(audio).decode()}}]}]})
        response.raise_for_status()
        return "".join(p.get("text", "") for p in
                       response.json()["candidates"][0]["content"]["parts"]).strip()
    endpoint = (settings.endpoint or "https://api.openai.com/v1").rstrip("/")
    model = settings.stt_model or ("whisper-large-v3" if "groq.com" in endpoint else "gpt-transcribe" if "api.openai.com" in endpoint else "whisper-1")
    response = httpx.post(f"{endpoint}/audio/transcriptions",
                          headers={"Authorization": f"Bearer {key}"}, timeout=60,
                          files={"file": ("speech.wav", audio, "audio/wav")}, data={"model": model})
    response.raise_for_status()
    return str(response.json().get("text", "")).strip()
