"""Local, in-memory Whisper transcription for push-to-talk and live voice."""
from collections import deque
import os
from pathlib import Path
import queue
import threading

from audio.devices import input_config, PCMResampler
from audio.voice import level

RATE = 16000
MODEL_FILES = ("model.bin", "config.json", "tokenizer.json")


def validate_model_path(path):
    if not path or not Path(path).is_dir():
        raise ValueError("Choose a local faster-whisper model directory in Settings.")
    folder = Path(path).resolve()
    if any(not (folder / name).is_file() for name in MODEL_FILES):
        raise ValueError("The model directory must contain model.bin, config.json and tokenizer.json.")
    return folder


class UtteranceBuffer:
    """Collect voiced 16 kHz PCM with a short lead-in and a silence timeout."""
    def __init__(self, threshold=350, silence_seconds=0.7, max_seconds=20):
        self.threshold = threshold
        self.silence_bytes = int(RATE * 2 * silence_seconds)
        self.max_bytes = int(RATE * 2 * max_seconds)
        self.pre_limit = int(RATE * 2 * 0.3)
        self.pre = deque()
        self.pre_size = 0
        self.data = bytearray()
        self.silent = 0

    def feed(self, pcm):
        if not pcm:
            return False, None
        voiced = level(pcm) >= self.threshold
        started = False
        if not self.data:
            if not voiced:
                self.pre.append(pcm)
                self.pre_size += len(pcm)
                while self.pre and self.pre_size > self.pre_limit:
                    self.pre_size -= len(self.pre.popleft())
                return False, None
            started = True
            self.data.extend(b"".join(self.pre))
            self.pre.clear()
            self.pre_size = 0
        self.data.extend(pcm)
        self.silent = 0 if voiced else self.silent + len(pcm)
        if self.silent >= self.silence_bytes or len(self.data) >= self.max_bytes:
            return started, self.flush()
        return started, None

    def flush(self):
        result = bytes(self.data) if self.data else None
        self.data.clear()
        self.pre.clear()
        self.pre_size = 0
        self.silent = 0
        return result


class LocalVoice:
    def __init__(self, events, model_path):
        self.events = events
        self.model_path = model_path
        self.finish = threading.Event()
        self.cancel = threading.Event()
        self.thread = None

    def start(self, key="", continuous=False, device=-1):
        if self.thread and self.thread.is_alive():
            return
        self.finish.clear()
        self.cancel.clear()
        self.thread = threading.Thread(target=self.run, args=(continuous, device), daemon=True)
        self.thread.start()

    def stop(self, cancel=False):
        if cancel:
            self.cancel.set()
        self.finish.set()

    def run(self, continuous, device):
        worker = None
        jobs = queue.Queue(maxsize=3)
        chunks = queue.Queue(maxsize=50)
        overflow = threading.Event()
        failed = threading.Event()
        try:
            folder = validate_model_path(self.model_path)
            try:
                from faster_whisper import WhisperModel
                import numpy as np
                import sounddevice as sd
            except ImportError as exc:
                raise RuntimeError("Install requirements-local-voice.txt to use Local Whisper.") from exc
            self.events.status.emit("Loading local Whisper model")
            model = WhisperModel(str(folder), device="cpu", compute_type="int8", local_files_only=True,
                                 cpu_threads=min(4, os.cpu_count() or 2))
            if self.finish.is_set():
                return
            device, rate = input_config(device)
            resampler = PCMResampler(rate, RATE)

            def transcribe():
                try:
                    while True:
                        pcm = jobs.get()
                        if pcm is None:
                            return
                        if self.cancel.is_set():
                            continue
                        samples = np.frombuffer(pcm, dtype=np.int16).astype(np.float32) / 32768.0
                        segments, _ = model.transcribe(samples, beam_size=1, condition_on_previous_text=False)
                        parts = []
                        for segment in segments:
                            if self.cancel.is_set():
                                break
                            parts.append(segment.text.strip())
                        if not self.cancel.is_set() and parts:
                            self.events.final.emit(" ".join(part for part in parts if part))
                except Exception as exc:
                    failed.set()
                    self.finish.set()
                    self.events.status.emit("Local transcription failed · " + str(exc)[:180])

            worker = threading.Thread(target=transcribe, daemon=True)
            worker.start()

            def callback(data, frames, timing, status):
                pcm = bytes(data)
                self.events.level.emit(level(pcm))
                try:
                    chunks.put_nowait(pcm)
                except queue.Full:
                    overflow.set()

            def submit(pcm):
                if pcm and not self.cancel.is_set():
                    try:
                        jobs.put_nowait(pcm)
                    except queue.Full:
                        self.events.status.emit("Local transcription is behind · stopping microphone")
                        self.finish.set()

            utterance = UtteranceBuffer()
            recording = bytearray()
            heard = False

            def consume(raw):
                nonlocal heard
                pcm = resampler.process(raw)
                if continuous:
                    started, completed = utterance.feed(pcm)
                    if started:
                        self.events.speech_started.emit()
                    submit(completed)
                else:
                    if not heard and level(pcm) >= 350:
                        heard = True
                        self.events.speech_started.emit()
                    recording.extend(pcm)
                    if len(recording) >= RATE * 2 * 60:
                        self.finish.set()

            with sd.RawInputStream(device=device, samplerate=rate, channels=1, dtype="int16",
                                   blocksize=round(rate * 0.1), callback=callback):
                self.events.status.emit("Microphone on · local Whisper")
                while not self.finish.is_set():
                    if overflow.is_set():
                        raise RuntimeError("Microphone input overflowed. Try again.")
                    try:
                        consume(chunks.get(timeout=0.1))
                    except queue.Empty:
                        continue
            while not self.cancel.is_set() and not chunks.empty():
                if not continuous and len(recording) >= RATE * 2 * 60:
                    break
                consume(chunks.get_nowait())
            if not self.cancel.is_set() and not failed.is_set():
                submit(utterance.flush() if continuous else bytes(recording) if heard else None)
                self.events.status.emit("Microphone off · finishing local transcription")
        except Exception as exc:
            self.cancel.set()
            self.events.status.emit("Voice unavailable · " + str(exc)[:200])
        finally:
            if worker:
                while worker.is_alive():
                    try:
                        jobs.put(None, timeout=0.1)
                        break
                    except queue.Full:
                        continue
                worker.join()
            self.events.ended.emit()
