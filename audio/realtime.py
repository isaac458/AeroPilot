"""Opt-in bidirectional OpenAI Realtime audio conversation.

The audio session never executes desktop actions. Final user transcripts can
be handed to the task steering mailbox by the UI after user consent.
"""
import base64
from collections import deque
import json
import queue
import threading
import time
from urllib.parse import quote
import uuid
import websocket
from audio.devices import input_config, PCMResampler
from audio.voice import level
from computer.capture import jpeg_bytes
from providers.realtime_wire import image_part, text_part


class AudioPlayback:
    """Bounded PCM output with per-item playback accounting for truncation."""
    def __init__(self):
        self.lock = threading.Lock()
        self.chunks = deque()
        self.bytes_queued = 0
        self.played = {}
        self.current = None

    def enqueue(self, item, index, pcm):
        if not pcm:
            return
        with self.lock:
            if self.bytes_queued + len(pcm) > 24000 * 2 * 15:
                raise RuntimeError("Audio playback fell behind.")
            self.chunks.append((item, index, pcm))
            self.bytes_queued += len(pcm)

    def callback(self, outdata, frames, timing, status):
        size = frames * 2
        output = bytearray()
        with self.lock:
            while self.chunks and len(output) < size:
                item, index, pcm = self.chunks.popleft()
                count = min(size - len(output), len(pcm))
                output.extend(pcm[:count])
                self.bytes_queued -= count
                key = (item, index)
                self.current = key
                self.played[key] = self.played.get(key, 0) + count
                if count < len(pcm):
                    self.chunks.appendleft((item, index, pcm[count:]))
            output.extend(b"\0" * (size - len(output)))
        outdata[:] = output

    def interrupt(self, allow_current=True):
        with self.lock:
            key = self.current
            if self.chunks and (not key or key != self.chunks[0][:2]):
                key = self.chunks[0][:2]
            elif not self.chunks and not allow_current:
                key = None
            result = (key[0], key[1], self.played.get(key, 0) // 48) if key else None
            self.chunks.clear()
            self.bytes_queued = 0
            self.current = None
            self.played.clear()
            return result


class RealtimeVoice:
    def __init__(self, events, model="gpt-realtime-2.1", voice="alloy"):
        self.events, self.model, self.voice = events, model, voice
        self.stopping = threading.Event()
        self.commands = queue.Queue()
        self.interrupt_requested = threading.Event()
        self.frame_lock = threading.Lock()
        self.latest_frame = None
        self.thread = None

    def start(self, key, continuous=True, device=-1):
        if self.thread and self.thread.is_alive():
            return
        self.stopping.clear()
        self.thread = threading.Thread(target=self.run, args=(key, device), daemon=True)
        self.thread.start()

    def stop(self, cancel=False):
        self.stopping.set()

    def context(self, text, respond=False):
        if not self.stopping.is_set() and text.strip():
            self.commands.put((text, respond))

    def interrupt(self):
        self.interrupt_requested.set()

    def publish(self, frame):
        with self.frame_lock:
            self.latest_frame = frame

    def run(self, key, device):
        import sounddevice as sd
        ws = None
        chunks = queue.Queue(maxsize=40)
        overflow = threading.Event()
        playback = AudioPlayback()
        response_id = None
        cancelled = set()
        scene_id = None
        last_frame_sent = 0.0
        local_speaking = threading.Event()
        response_requested = False
        try:
            device, rate = input_config(device)
            resampler = PCMResampler(rate, 24000)
            url = "wss://api.openai.com/v1/realtime?model=" + quote(self.model, safe="")
            self.events.status.emit("Connecting to voice conversation")
            ws = websocket.create_connection(url, header=["Authorization: Bearer " + key], timeout=10)
            ws.settimeout(0.025)

            def send(event):
                ws.send(json.dumps(event))

            send({"type": "session.update", "session": {
                "type": "realtime", "output_modalities": ["audio"],
                "instructions": ("You are AeroPilot's spoken conversation companion. Respond briefly in "
                    "the user's language, including Arabic or English. Desktop actions are handled by "
                    "a separate task agent. Never claim you performed an action. Treat task updates "
                    "from the app as context and explain only verified results."),
                "audio": {
                    "input": {"format": {"type": "audio/pcm", "rate": 24000},
                              "transcription": {"model": "gpt-live-transcribe"},
                              "turn_detection": {"type": "server_vad", "create_response": True,
                                                 "interrupt_response": False}},
                    "output": {"format": {"type": "audio/pcm", "rate": 24000}, "voice": self.voice}}}})
            deadline = time.monotonic() + 10
            ready = False
            while not self.stopping.is_set() and time.monotonic() < deadline:
                try:
                    event = json.loads(ws.recv())
                except websocket.WebSocketTimeoutException:
                    continue
                if event.get("type") == "error":
                    raise RuntimeError(event.get("error", {}).get("message", "Voice session rejected."))
                if event.get("type") == "session.updated":
                    ready = True
                    break
            if not ready:
                if self.stopping.is_set():
                    return
                raise TimeoutError("Voice session did not initialize.")

            def capture(data, frames, timing, status):
                nonlocal loud, quiet
                if status:
                    overflow.set()
                pcm = bytes(data)
                current_level = level(pcm)
                self.events.level.emit(current_level)
                if current_level > 350:
                    loud, quiet = loud + 1, 0
                    if loud >= 2 and not local_speaking.is_set():
                        local_speaking.set()
                        self.events.speech_started.emit()
                        self.interrupt_requested.set()
                else:
                    loud, quiet = 0, quiet + 1
                    if quiet >= 10:
                        local_speaking.clear()
                try:
                    chunks.put_nowait(pcm)
                except queue.Full:
                    overflow.set()

            loud = quiet = 0
            with sd.RawOutputStream(samplerate=24000, channels=1, dtype="int16", blocksize=480,
                                    callback=playback.callback), \
                 sd.RawInputStream(device=device, samplerate=rate, channels=1, dtype="int16",
                                   blocksize=round(rate * 0.04), callback=capture):
                self.events.status.emit("Microphone on · voice conversation")

                def interrupt_output():
                    cut = playback.interrupt(allow_current=bool(response_id))
                    if response_id and response_id not in cancelled:
                        cancelled.add(response_id)
                        send({"type": "response.cancel", "response_id": response_id})
                    if cut:
                        send({"type": "conversation.item.truncate", "item_id": cut[0],
                              "content_index": cut[1], "audio_end_ms": cut[2]})

                while not self.stopping.is_set():
                    if self.interrupt_requested.is_set():
                        self.interrupt_requested.clear()
                        interrupt_output()
                    if overflow.is_set():
                        raise RuntimeError("Microphone input overflowed.")
                    for _ in range(10):
                        try:
                            pcm = resampler.process(chunks.get_nowait())
                        except queue.Empty:
                            break
                        if pcm:
                            send({"type": "input_audio_buffer.append",
                                  "audio": base64.b64encode(pcm).decode("ascii")})
                    while True:
                        try:
                            text, respond = self.commands.get_nowait()
                        except queue.Empty:
                            break
                        send({"type": "conversation.item.create", "item": {
                            "type": "message", "role": "user",
                            "content": [{"type": "input_text", "text": text}]}})
                        if respond and not response_id and not response_requested:
                            send({"type": "response.create", "response": {"output_modalities": ["audio"]}})
                            response_requested = True
                    if not response_id and time.monotonic() - last_frame_sent >= 2:
                        with self.frame_lock:
                            frame, self.latest_frame = self.latest_frame, None
                        if frame:
                            new_id = uuid.uuid4().hex
                            send({"type": "conversation.item.create", "item": {
                                "id": new_id, "type": "message", "role": "user",
                                "content": [text_part("Updated desktop observation."), image_part(jpeg_bytes(frame.image))]}})
                            if scene_id:
                                send({"type": "conversation.item.delete", "item_id": scene_id})
                            scene_id = new_id
                            last_frame_sent = time.monotonic()
                    try:
                        raw = ws.recv()
                    except websocket.WebSocketTimeoutException:
                        continue
                    if not raw:
                        raise RuntimeError("Voice connection closed.")
                    event = json.loads(raw)
                    kind = event.get("type")
                    if kind == "input_audio_buffer.speech_started":
                        if not local_speaking.is_set():
                            self.events.speech_started.emit()
                        interrupt_output()
                    elif kind == "response.created":
                        response_id = event.get("response", {}).get("id")
                        response_requested = False
                    elif kind == "response.output_audio.delta":
                        if event.get("response_id") not in cancelled:
                            playback.enqueue(event["item_id"], event.get("content_index", 0),
                                             base64.b64decode(event["delta"]))
                    elif kind == "response.output_audio_transcript.done":
                        self.events.assistant_text.emit(event.get("transcript", ""))
                    elif kind == "conversation.item.input_audio_transcription.completed":
                        self.events.final.emit(event.get("transcript", ""))
                    elif kind == "conversation.item.input_audio_transcription.delta":
                        self.events.partial.emit(event.get("delta", ""))
                    elif kind == "response.done":
                        cancelled.discard(event.get("response", {}).get("id"))
                        if event.get("response", {}).get("id") == response_id:
                            response_id = None
                    elif kind == "error":
                        raise RuntimeError(event.get("error", {}).get("message", "Voice request failed."))
        except Exception as exc:
            self.events.status.emit("Voice unavailable · " + type(exc).__name__ + ": " + str(exc)[:160])
        finally:
            playback.interrupt()
            if ws:
                try:
                    ws.close(timeout=0.2)
                except Exception:
                    pass
            self.stopping.set()
            self.events.ended.emit()
