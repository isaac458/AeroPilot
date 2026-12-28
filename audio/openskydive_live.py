"""AeroPilot host for OpenSkydive's unmodified Gemini Live backend.

OpenSkydive owns the Gemini session protocol and Live tool contract. AeroPilot
owns the microphone device selection, UI signals, consent, cancellation and
Windows action host. This adapter is deliberately limited to that boundary.
"""

from __future__ import annotations

import asyncio
import logging
import queue
import ssl
import threading
import time
from urllib.parse import quote, urlencode

import certifi
from websockets.asyncio.client import connect

from audio.devices import PCMResampler, input_config
from audio.commands import voice_command
from audio.realtime import AudioPlayback
from audio.voice import level
from computer.capture import jpeg_bytes
from vendor.openskydive.openskydive.clock import SessionClock
from vendor.openskydive.openskydive.audio.vad import EnergyVAD
from vendor.openskydive.openskydive.live.agent import LiveAgent as OpenSkydiveLiveAgent
from vendor.openskydive.openskydive.live.base import ToolSpec
from vendor.openskydive.openskydive.live.gemini import GeminiLiveBackend
from vendor.openskydive.openskydive.providers.gemini_live import (
    DEFAULT_BASE_URL, GeminiLiveSession, build_setup_message,
)
from vendor.openskydive.openskydive.types import Frame

_log = logging.getLogger(__name__)


def _authenticated_ws_url(url, api_key):
    """Google's raw Gemini Live WebSocket auth is the `key` URL parameter."""
    separator = "&" if "?" in url else "?"
    return f"{url}{separator}{urlencode({'key': str(api_key)})}"


def _redact_error(exc, api_key):
    message = str(exc) or type(exc).__name__
    secret = str(api_key or "")
    if secret:
        for candidate in (secret, quote(secret, safe=""), urlencode({"key": secret}).split("=", 1)[1]):
            if candidate:
                message = message.replace(candidate, "[redacted]")
    return f"{type(exc).__name__}: {message[:180]}"


class _GoogleQueryKeySession(GeminiLiveSession):
    """OpenSkydive session with Google's documented raw-WebSocket auth form.

    The upstream session/config/message/reconnect implementation is retained;
    only the initial handshake authentication is adapted for the Gemini API.
    """

    async def connect(self, timing=None):
        self._closed = False
        url = self.base_url
        if not url.startswith(("ws://", "wss://")):
            from vendor.openskydive.openskydive.providers.gemini_live import build_ws_url
            url = build_ws_url(url)
        url = _authenticated_ws_url(url, self._key)
        ssl_ctx = ssl.create_default_context(cafile=certifi.where()) if url.startswith("wss://") else None
        self._ws_cm = connect(url, ssl=ssl_ctx)
        self._ws = await self._ws_cm.__aenter__()
        if timing is not None:
            timing.mark_headers()
        setup_msg = build_setup_message(
            self.model,
            self.config,
            system_instruction=self.system_instruction,
            tools=self.tools,
            max_tokens=self.max_tokens,
            resumption_handle=self.state.valid_handle(self._clock()),
        )
        await self._send_json(setup_msg)
        await self._await_setup_complete()


class AeroPilotGeminiLiveBackend(GeminiLiveBackend):
    """Use OpenSkydive's backend with Google-correct WebSocket key auth."""

    async def connect(self, system, tools):
        self.session = _GoogleQueryKeySession(
            model=self.model,
            api_key=self._key,
            base_url=self.base_url or DEFAULT_BASE_URL,
            config=self.config,
            system_instruction=(system + "\n\n" + str(getattr(self, "system_suffix", ""))).strip(),
            tools=tools,
        )
        await self.session.connect()


class _FrameRing:
    """OpenSkydive's JPEG frame ring backed by AeroPilot's latest consented frame."""

    def __init__(self, voice):
        self.voice = voice
        self._frame = None
        self._seq = -1
        self._fingerprint = None
        self._changes = 0

    @property
    def changes(self):
        self.newest()
        return self._changes

    def newest(self):
        if not self.voice.share_screen:
            return None
        with self.voice.frame_lock:
            source = self.voice.latest_frame
        if source is None:
            return None
        seq = int(getattr(source, "sequence", 0))
        if self._frame is not None and seq == self._seq:
            return self._frame
        image = getattr(source, "image", None)
        if image is None or not getattr(image, "size", None):
            return None
        width, height = image.size
        if width <= 0 or height <= 0:
            return None
        fingerprint = getattr(source, "fingerprint", None)
        if fingerprint is not None and self._fingerprint is not None and fingerprint != self._fingerprint:
            self._changes += 1
        if fingerprint is not None:
            self._fingerprint = fingerprint
        self._seq = seq
        self._frame = Frame(
            jpeg_bytes(image), int(width), int(height),
            self.voice.clock.from_mono(float(getattr(source, "captured_at", time.monotonic()))),
            seq=seq, changed=bool(getattr(source, "changed", True)),
        )
        return self._frame

    async def wait_for(self, predicate, timeout: float, poll: float = 0.025):
        deadline = asyncio.get_running_loop().time() + max(0.0, timeout)
        while True:
            frame = self.newest()
            if frame is not None and predicate(frame):
                return frame
            remaining = deadline - asyncio.get_running_loop().time()
            if remaining <= 0:
                return None
            await asyncio.sleep(min(poll, remaining))


class _TaskBook:
    """Small in-memory task view required by OpenSkydive's task tool."""

    def __init__(self, host_agent=None):
        self.host_agent = host_agent
        self._items = []
        self._next_id = 1

    def add(self, text):
        from types import SimpleNamespace
        item = SimpleNamespace(id=self._next_id, text=str(text), state="queued", notes=[])
        self._next_id += 1
        if self.host_agent is not None:
            runner, _task_id, _goal = self.host_agent._active_task_runner()
            if runner is not None and str(text).strip():
                runner.add_feedback(str(text))
                item.state = "running"
                item.notes.append("Correction added to the active OpenSkydive Brain task.")
        self._items.append(item)
        return item

    def get(self, task_id):
        return next((item for item in self._items if item.id == task_id), None)

    def list(self):
        return list(self._items)


class _UnavailableResolver:
    """Fail closed when the Windows host bridge was not supplied (tests only)."""

    def __init__(self, ring):
        self.ring = ring
        self.stats = {"ax": 0, "ax_choice": 0, "grounder": 0, "miss": 0}

    async def find(self, _target, *, wait_s=1.5):
        self.stats["miss"] += 1
        return None


class _OpenSkydiveSession:
    """Host boundary: OpenSkydive owns live decisions; AeroPilot owns Windows."""

    def __init__(self, voice, host_agent, ring):
        self.voice = voice
        self.host_agent = host_agent
        self.clock = voice.clock
        self.ring = ring
        self.live = None
        self.job = None
        self.tasks = _TaskBook(host_agent)
        self._delegated = {}
        self._assistant_text = ""

    async def live_act(self, lines):
        results = []
        for line in lines:
            if self.voice.stopping.is_set() or self.voice.finish.is_set():
                results.append(f"{line} (error: session stopping)")
                break
            try:
                result = await asyncio.to_thread(self.host_agent._execute_openskydive_line, line)
            except Exception as exc:
                result = {"ok": False, "error": f"{type(exc).__name__}: {exc}"}
            if result.get("ok"):
                results.append(f"{line} (ok)")
            else:
                results.append(f"{line} (error: {str(result.get('error') or 'action failed')[:180]})")
                break
        return results

    async def emit(self, event: str, **payload):
        if event == "say":
            message = str(payload.get("text", "")).strip()[:180]
            if message and self.host_agent is not None:
                self.host_agent.notice.emit(message)
            return
        if event == "ink.draw" and self.host_agent is not None:
            frame = self.ring.newest()
            params = payload.get("params")
            if frame is None or not isinstance(params, dict):
                return
            x, y = int(params.get("x", 0)), int(params.get("y", 0))
            w, h = max(1, int(params.get("w", 1))), max(1, int(params.get("h", 1)))
            norm = lambda value, size: max(0, min(1000, round(value * 1000 / max(1, size - 1))))
            self.host_agent._draw({"items": [{
                "style": "circle", "color": "blue", "x": norm(x, frame.width),
                "y": norm(y, frame.height), "x2": norm(x + w, frame.width),
                "y2": norm(y + h, frame.height),
            }]})
            return
        if event == "live.transcript":
            role = payload.get("role")
            text = str(payload.get("text", ""))
            final = bool(payload.get("final"))
            if role == "user":
                (self.voice.events.final if final else self.voice.events.partial).emit(text)
            elif role == "agent":
                if final:
                    self.voice.events.assistant_text.emit(text)
                    self._assistant_text = ""
            return
        if event == "live.activity":
            who = payload.get("who")
            if who == "user" and payload.get("active"):
                self.voice._playback.interrupt(allow_current=False)
                self.voice.events.speech_started.emit()
                if self.voice.speech_handler:
                    self.voice.speech_handler()
            elif payload.get("interrupted"):
                self.voice._playback.interrupt(allow_current=False)
            return

    async def emit_media(self, channel: int, data: bytes):
        if channel == 3 and self.voice.conversation and data:
            self.voice.events.status.emit("Speaking · OpenSkydive Live")
            self.voice._playback.enqueue("openskydive-live", 0, data)

    async def start(self, text, *, user=False):
        if self.host_agent is None:
            raise ValueError("AeroPilot task bridge is unavailable.")
        result = await asyncio.to_thread(
            self.host_agent.handle_tool, "task", {"op": "delegate", "text": str(text)}
        )
        if not result.get("ok"):
            raise ValueError(str(result.get("error") or "Task could not be delegated."))
        item = self.tasks.add(text)
        item.state = "running"
        item.notes.append(str(result.get("message") or "Delegated to AeroPilot Task Agent"))
        self._delegated[item.id] = str(result.get("task_id") or "")
        self.job = asyncio.create_task(self._wait_for_task(item))
        return {"task_id": item.id, "state": item.state}

    async def start_from_transcript(self, text):
        """Route a completed voice utterance to the same task bridge once."""
        if voice_command(text):
            # Stop/pause/resume are handled by the existing voice-control path.
            return {"ok": True, "status": "voice_control"}
        return await self.start(text, user=True)

    async def _wait_for_task(self, item):
        expected_id = self._delegated.get(item.id, "")
        while not self.voice.finish.is_set() and not self.voice.stopping.is_set():
            result = getattr(self.host_agent, "_last_task_result", None)
            if isinstance(result, dict) and expected_id and result.get("task_id") == expected_id:
                outcome = str(result.get("outcome") or "failed")
                item.state = {
                    "complete": "complete", "question": "asked", "stopped": "stopped",
                }.get(outcome, "failed")
                item.notes.append(str(result.get("message") or "Delegated task ended without a result.")[:220])
                return
            with self.host_agent._lock:
                active_id = self.host_agent._active_task_id
                runner = self.host_agent.task_runner
            if active_id == expected_id and runner is not None:
                await asyncio.sleep(0.25)
                continue
            item.state = "failed"
            item.notes.append("Delegated task ended without a recorded completion result.")
            return
        item.state = "stopped"
        item.notes.append("Delegated task was stopped.")

    async def stop(self):
        if self.host_agent is not None:
            await asyncio.to_thread(self.host_agent.handle_tool, "task", {"op": "stop"})

    async def publish_tasks(self):
        return None

    @staticmethod
    def describe(task):
        if task is None:
            return {"state": "unknown", "notes": ["Task record was not found."]}
        return {"state": task.state, "notes": list(task.notes)}

    async def live_stop(self, disconnected=False):
        if disconnected:
            self.voice.events.status.emit("Gemini Live connection closed.")
        self.voice.finish.set()


class OpenSkydiveVoice:
    """Run the upstream Gemini Live backend behind AeroPilot's voice API."""

    MAX_AUDIO_CHUNKS = 20
    MAX_PENDING_TOOLS = 6
    FRAME_KEEPALIVE_SECONDS = 25.0

    def __init__(self, events, model, conversation=False, share_screen=False, voice="Kore",
                 tools=(), tool_handler=None, tool_cancel_handler=None, speech_handler=None,
                 system_instruction="", backend_factory=None, host_agent=None, decider_factory=None,
                 agent_prompt=None, transcript_task_fallback=False):
        self.events = events
        self.model = str(model or "").removeprefix("models/")
        self.conversation = bool(conversation)
        self.share_screen = bool(share_screen)
        self.voice = voice
        self.tools = tuple(tools)
        self.tool_handler = tool_handler
        self.tool_cancel_handler = tool_cancel_handler
        self.speech_handler = speech_handler
        self.system_instruction = str(system_instruction or "")
        self.agent_prompt = str(agent_prompt or "")
        self.transcript_task_fallback = bool(transcript_task_fallback)
        self.backend_factory = backend_factory or AeroPilotGeminiLiveBackend
        self.host_agent = host_agent
        self.decider_factory = decider_factory
        self.stopping = threading.Event()
        self.finish = threading.Event()
        self.audio_chunks = queue.Queue(maxsize=self.MAX_AUDIO_CHUNKS)
        self.frame_lock = threading.Lock()
        self.latest_frame = None
        self.thread = None
        self.loop = None
        self._main_task = None
        self._backend = None
        self._live_agent = None
        self._session = None
        self._decider = None
        self.clock = SessionClock()
        self._playback = AudioPlayback()
        self._last_error = ""
        self._credential = ""
        self.audio_dropped_chunks = 0

    @property
    def last_error(self):
        return self._last_error

    @staticmethod
    def _tool_specs(tools):
        return tuple(ToolSpec(
            name=str(tool["name"]),
            description=str(tool.get("description", "")),
            parameters=dict(tool.get("parameters") or {}),
        ) for tool in tools)

    def start(self, key, continuous=True, device=-1):
        if not key:
            self.events.status.emit("Enter a Gemini API key in Settings.")
            self.events.ended.emit()
            return
        if self.thread and self.thread.is_alive():
            return
        self.stopping.clear()
        self.finish.clear()
        self._last_error = ""
        self.thread = threading.Thread(
            target=self._thread_main, args=(str(key), int(device)),
            name="AeroPilotOpenSkydiveLive", daemon=True,
        )
        self.thread.start()

    def stop(self, cancel=False):
        (self.stopping if cancel else self.finish).set()
        loop, task = self.loop, self._main_task
        if cancel and loop and loop.is_running() and task:
            loop.call_soon_threadsafe(task.cancel)

    def interrupt(self):
        self._playback.interrupt(allow_current=False)
        loop, backend, agent = self.loop, self._backend, self._live_agent
        session = getattr(backend, "session", None)
        if loop and loop.is_running() and session is not None:
            def cancel_generation():
                if agent is not None:
                    agent.cancel_tools()
                asyncio.create_task(session.cancel())
            loop.call_soon_threadsafe(cancel_generation)

    def context(self, text, respond=False):
        if not respond or not str(text or "").strip():
            return
        loop, backend = self.loop, self._backend
        if loop and loop.is_running() and backend is not None:
            loop.call_soon_threadsafe(
                lambda: asyncio.create_task(backend.send_text(str(text)[:4000]))
            )

    def publish(self, frame, urgent=False):
        if self.share_screen and frame is not None:
            with self.frame_lock:
                self.latest_frame = frame

    def publish_jpeg(self, data):
        # OpenSkydive streams current full frames. A one-off crop must not be
        # substituted into that stream because its coordinates would change.
        return None

    def _thread_main(self, key, selected_device):
        self._credential = str(key)
        loop = asyncio.new_event_loop()
        self.loop = loop
        asyncio.set_event_loop(loop)
        main = loop.create_task(self._run(key, selected_device))
        self._main_task = main
        try:
            loop.run_until_complete(main)
        except asyncio.CancelledError:
            pass
        except Exception as exc:
            self._last_error = _redact_error(exc, self._credential)
            self.events.status.emit("Gemini Live unavailable · " + self._last_error[:200])
        finally:
            remaining = asyncio.all_tasks(loop)
            for task in remaining:
                task.cancel()
            if remaining:
                loop.run_until_complete(asyncio.gather(*remaining, return_exceptions=True))
            loop.close()
            self.loop = None
            self._main_task = None
            self._backend = None
            self._live_agent = None
            self._session = None
            self._decider = None
            self._credential = ""
            self.stopping.set()
            self.events.ended.emit()

    async def _run(self, key, selected_device):
        import sounddevice as sd
        from agent.openskydive_bridge import _Resolver

        device, source_rate = input_config(selected_device)
        backend = self.backend_factory(self.model, api_key=key)
        self._backend = backend
        backend.system_suffix = self.system_instruction
        # OpenSkydive's backend owns realtime session setup, tool schemas,
        # reconnect and multimodal transport. AeroPilot only adapts auth and
        # the host boundary.
        backend.config.response_modalities = ("AUDIO",)
        backend.config.output_audio_transcription = True
        backend.config.input_audio_transcription = True
        resampler = PCMResampler(source_rate, 24_000)
        live_agent = self._build_live_agent(backend, _Resolver)
        decider = self._decider

        def capture(data, frames, timing, status):
            pcm = bytes(data)
            self.events.level.emit(level(pcm))
            try:
                self.audio_chunks.put_nowait(pcm)
            except queue.Full:
                try:
                    self.audio_chunks.get_nowait()
                    self.audio_dropped_chunks += 1
                except queue.Empty:
                    pass
                try:
                    self.audio_chunks.put_nowait(pcm)
                except queue.Full:
                    self.audio_dropped_chunks += 1

        audio_task = None
        try:
            await asyncio.wait_for(live_agent.start(), timeout=20.0)
            audio_task = asyncio.create_task(self._audio_loop(resampler))
            if self.conversation:
                output = sd.RawOutputStream(
                    samplerate=24_000, channels=1, dtype="int16", blocksize=480,
                    callback=self._playback.callback,
                )
            else:
                output = _NullAudioStream()
            with output, sd.RawInputStream(
                    device=device, samplerate=source_rate, channels=1, dtype="int16",
                    blocksize=max(1, round(source_rate * 0.04)), callback=capture):
                self.events.status.emit("Listening · OpenSkydive LiveAgent")
                while not self.stopping.is_set() and not self.finish.is_set():
                    self._check_live_pumps(live_agent)
                    event_task = live_agent.loops[0] if live_agent.loops else None
                    if event_task is not None and event_task.done():
                        break
                    await asyncio.sleep(0.05)
        finally:
            self.stopping.set()
            if audio_task is not None:
                audio_task.cancel()
                await asyncio.gather(audio_task, return_exceptions=True)
            self._playback.interrupt()
            try:
                await live_agent.close()
            finally:
                provider = getattr(decider, "provider", None)
                close = getattr(provider, "close", None)
                if callable(close):
                    await asyncio.to_thread(close)

    def _check_live_pumps(self, live_agent):
        """Surface failed mic/frame pumps instead of leaving the capsule stuck."""
        if self.stopping.is_set() or self.finish.is_set():
            return
        for name, task in zip(("events", "frames", "audio"), live_agent.loops):
            if not task.done():
                continue
            if task.cancelled():
                raise RuntimeError(f"Gemini Live {name} pump was cancelled unexpectedly.")
            error = task.exception()
            if error is not None:
                raise error
            if name != "events":
                raise RuntimeError(f"Gemini Live {name} pump stopped unexpectedly.")

    def _build_live_agent(self, backend, resolver_type=None):
        """Create the original OpenSkydive LiveAgent over AeroPilot host ports."""
        if resolver_type is None:
            from agent.openskydive_bridge import _Resolver as resolver_type
        ring = _FrameRing(self)
        session = _OpenSkydiveSession(self, self.host_agent, ring)
        resolver = resolver_type(self.host_agent, ring) if self.host_agent is not None else _UnavailableResolver(ring)
        self._decider = self.decider_factory() if self.decider_factory else None
        tool_specs = self._tool_specs(self.tools) if self.tools else None
        agent = OpenSkydiveLiveAgent(
            session, backend, resolver, self._decider,
            **({"tools": tool_specs} if tool_specs is not None else {}),
            **({"prompt": self.agent_prompt} if self.agent_prompt else {}),
            transcript_task_fallback=self.transcript_task_fallback,
        )
        session.live = agent
        self._session = session
        self._live_agent = agent
        return agent

    async def _audio_loop(self, resampler):
        # Hybrid VAD: Google still detects speech starts and remains a fallback,
        # while this local hangover flushes completed phrases promptly.
        vad = EnergyVAD(rate=24_000, hangover_ms=600, max_utterance_s=60.0)
        while not self.stopping.is_set() and not self.finish.is_set():
            try:
                pcm = await asyncio.to_thread(self.audio_chunks.get, True, 0.1)
            except queue.Empty:
                continue
            self._deliver_audio_chunk(pcm, resampler, vad)

    def _deliver_audio_chunk(self, pcm, resampler, vad):
        converted = resampler.process(pcm)
        if not converted:
            return
        agent = self._live_agent
        if agent is not None:
            agent.feed_audio(converted)
        for event in vad.feed(converted):
            if event.kind == "end" and agent is not None:
                # The marker is queued after the final PCM chunk, preserving
                # WebSocket ordering even though audio sending has its own task.
                agent.feed_audio_end()
                _log.info("live_audio_stream_end_detected")


class _NullAudioStream:
    """Context-manager placeholder so mute mode never opens output hardware."""

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False
