"""Push-to-talk and optional live transcription. Audio stays in memory."""
from array import array
import base64
from collections import deque
import json
import math
import queue
import threading
import time
from PySide6.QtCore import QObject, Signal
from audio.devices import input_config, PCMResampler


class VoiceEvents(QObject):
    status = Signal(str)
    partial = Signal(str)
    final = Signal(str)
    ended = Signal()
    mic_test = Signal(str)
    speech_error = Signal(str)
    level = Signal(float)
    speech_started = Signal()
    assistant_text = Signal(str)


def level(pcm):
    samples = array("h")
    samples.frombytes(pcm)
    subset = samples[::8]
    return math.sqrt(sum(x * x for x in subset) / max(1, len(subset)))


class Transcriber:
    def __init__(self, events):
        self.events = events
        self.finish = threading.Event()
        self.cancel = threading.Event()
        self.thread = None

    def start(self, key, continuous=False, device=-1):
        if self.thread and self.thread.is_alive():
            return
        self.finish.clear()
        self.cancel.clear()
        self.thread = threading.Thread(target=self.run, args=(key, continuous, device), daemon=True)
        self.thread.start()

    def stop(self, cancel=False):
        if cancel:
            self.cancel.set()
        self.finish.set()

    def run(self, key, continuous, device):
        import sounddevice as sd
        import websocket
        ws = None
        pending = 0
        chunks = queue.Queue(maxsize=50)
        overflow = threading.Event()
        try:
            device, rate = input_config(device)
            resampler = PCMResampler(rate, 24000)
            self.events.status.emit("Connecting to transcription")
            ws = websocket.create_connection(
                "wss://api.openai.com/v1/realtime?intent=transcription",
                header=["Authorization: Bearer " + key], timeout=10)
            ws.send(json.dumps({"type": "session.update", "session": {
                "type": "transcription", "audio": {"input": {
                    "format": {"type": "audio/pcm", "rate": 24000},
                    "transcription": {"model": "gpt-live-transcribe"},
                    "turn_detection": None}}}}))
            deadline = time.monotonic() + 10
            while not self.finish.is_set() and time.monotonic() < deadline:
                event = json.loads(ws.recv())
                if event["type"] == "error":
                    raise RuntimeError("The transcription session was rejected.")
                if event["type"] == "session.updated":
                    break
            else:
                if self.finish.is_set():
                    return
                raise RuntimeError("Transcription session timed out.")
            ws.settimeout(0.015)

            def callback(data, frames, timing, status):
                if status:
                    overflow.set()
                self.events.level.emit(level(bytes(data)))
                try:
                    chunks.put_nowait(bytes(data))
                except queue.Full:
                    overflow.set()

            def append(data):
                ws.send(json.dumps({"type": "input_audio_buffer.append",
                                    "audio": base64.b64encode(data).decode("ascii")}))

            def commit():
                nonlocal pending
                ws.send(json.dumps({"type": "input_audio_buffer.commit"}))
                pending += 1

            def receive(event):
                nonlocal pending
                self.handle_event(event)
                if event.get("type") == "conversation.item.input_audio_transcription.completed":
                    pending = max(0, pending - 1)

            preroll = deque(maxlen=3)
            active = False
            silent = 0
            sent = 0
            started = time.monotonic()
            with sd.RawInputStream(device=device, samplerate=rate, channels=1, dtype="int16",
                                   blocksize=round(rate * 0.1), callback=callback):
                self.events.status.emit("Microphone on · streaming audio")
                while not self.finish.is_set() and time.monotonic() - started < 300:
                    if overflow.is_set():
                        raise RuntimeError("Microphone input overflowed. Please try again.")
                    try:
                        data = chunks.get(timeout=0.05)
                    except queue.Empty:
                        data = None
                    if data:
                        data = resampler.process(data)
                    if data:
                        if continuous:
                            speech = level(data) > 350
                            if not active:
                                preroll.append(data)
                                if speech:
                                    self.events.speech_started.emit()
                                    for part in preroll:
                                        append(part)
                                        sent += len(part)
                                    preroll.clear()
                                    active = True
                                    silent = 0
                            else:
                                append(data)
                                sent += len(data)
                                silent = 0 if speech else silent + 1
                                if silent >= 8 or sent >= 24000 * 2 * 25:
                                    if sent >= 4800:
                                        commit()
                                    active, sent, silent = False, 0, 0
                        else:
                            append(data)
                            sent += len(data)
                    try:
                        event = json.loads(ws.recv())
                        receive(event)
                    except websocket.WebSocketTimeoutException:
                        pass
            self.events.status.emit("Microphone off · finishing transcription")
            if self.cancel.is_set():
                return
            if sent >= 4800:
                commit()
            deadline = time.monotonic() + 4
            while pending and time.monotonic() < deadline and not self.cancel.is_set():
                try:
                    event = json.loads(ws.recv())
                    receive(event)
                except websocket.WebSocketTimeoutException:
                    continue
        except Exception as exc:
            self.events.status.emit("Voice unavailable · " + type(exc).__name__ + ": " + str(exc)[:200])
        finally:
            if ws:
                try:
                    ws.close()
                except Exception:
                    pass
            self.events.ended.emit()

    def handle_event(self, event):
        kind = event.get("type", "")
        if kind == "conversation.item.input_audio_transcription.delta":
            self.events.partial.emit(event.get("delta", ""))
        elif kind == "conversation.item.input_audio_transcription.completed":
            self.events.final.emit(event.get("transcript", ""))
        elif kind in ("error", "conversation.item.input_audio_transcription.failed"):
            raise RuntimeError("The transcription service reported an error.")


def test_microphone(events, device=-1):
    def run():
        try:
            import sounddevice as sd
            peak = 0
            selected, rate = input_config(device)
            frames = round(rate * 0.1)
            def callback(data, frame_count, timing, status):
                nonlocal peak
                current = level(bytes(data))
                peak = max(peak, current)
                events.level.emit(current)
            with sd.RawInputStream(device=selected, samplerate=rate, channels=1, dtype="int16",
                                   blocksize=frames, callback=callback):
                time.sleep(4)
            events.mic_test.emit("✓ The microphone works: your voice was heard." if peak > 100 else
                                 "✗ Almost no sound. Check the input device and that it is not muted.")
        except Exception as exc:
            events.mic_test.emit("No usable microphone could be opened. Choose an input device and retry. "
                                 + str(exc)[:100])
    threading.Thread(target=run, daemon=True).start()


class SpeechOutput:
    """Use installed Windows voices, with interruptible playback."""
    def __init__(self, events):
        self.events = events
        self.stop_event = threading.Event()
        self.lock = threading.Lock()
        self.thread = None

    def stop(self):
        self.stop_event.set()

    def speak(self, text):
        self.stop()
        previous = self.thread

        def run():
            if previous and previous.is_alive():
                previous.join(timeout=2)
            with self.lock:
                self.stop_event.clear()
                try:
                    import pythoncom
                    import win32com.client
                    pythoncom.CoInitialize()
                    try:
                        voice = win32com.client.Dispatch("SAPI.SpVoice")
                        if not voice.GetVoices().Count:
                            raise RuntimeError("No Windows voices are installed.")
                        voice.Speak(text[:2000], 1)
                        while not voice.WaitUntilDone(50):
                            if self.stop_event.is_set():
                                voice.Speak("", 3)
                                break
                    finally:
                        pythoncom.CoUninitialize()
                except Exception as exc:
                    self.events.speech_error.emit("Speech unavailable · " + str(exc)[:160])

        self.thread = threading.Thread(target=run, daemon=True)
        self.thread.start()

