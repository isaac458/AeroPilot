"""Gemini Live audio transport for transcription and conversation."""
import base64
import json
import logging
import queue
import re
import threading
import time
from urllib.parse import urlencode
from concurrent.futures import ThreadPoolExecutor
import websocket

log = logging.getLogger(__name__)

from audio.devices import input_config, PCMResampler
from audio.realtime import AudioPlayback
from audio.voice import level


LIVE_AGENT_SYSTEM_INSTRUCTION = (
    "You are AeroPilot, a fast voice interface for a Windows desktop agent. "
    "Act immediately: call the declared desktop tools instead of only talking when the user asks you to perform a computer task. "
    "SILENT EXECUTION FIRST: NEVER speak a promise, confirmation, or 'Done' ('حاضر', 'سأقوم', 'جاري', 'تم', 'I will', 'Clicking', 'Done') without emitting the tool call first. Call the tool first, wait for its result, and only then speak briefly about what actually occurred. "
    "1) For fast non-visual actions — open_app (any built-in or installed app via app_name), close_app, switch_window, key (VOLUME_UP/DOWN/MUTE, WIN+I, ALT+TAB, ENTER, ESC), or wait — call act. "
    "2) For a quick single visible button/link/tab/field click or typing on the current screen (e.g. 'click Skip', 'Don't Save', 'type hello in search'), call click_target or type_target with the target label — NEVER guess or pass pixel coordinates. "
    "3) For writing a full research report, essay, or multi-section document in Word/WPS, call create_document with ALL complete sections (headings + detailed body text) instead of typing word-by-word! For tables, budgets, schedules, or Excel tasks, call create_spreadsheet with headers, rows, and Excel formulas (e.g. '=SUM(B2:B5)'). "
    "4) Guides teach: call draw only when the user asks where something is, how to do it, or to be shown. Mark ONE control for the current step with a 1-4 word label in the user's language (target = exact visible name when available), say the step aloud, and clear it before marking the next. Use answer only for explanations that need sentences. When asked to DO something, do it and draw nothing. Clear drawings when the guide ends. Never treat drawn overlays as app buttons. "
    "5) For multi-step workflows, YouTube/browser searches, visual thumbnails, seeking to a video timestamp, or complex desktop tasks, call do_task with the user's complete goal verbatim. When unexpected harmless prompts appear (e.g. Chrome profile picker, cookies, Skip Ad, Got it), pick the default/first option automatically and keep going. do_task runs asynchronously in the background and returns {status: 'accepted', task_id} immediately: give a brief confirmation and wait for completion updates without repeating the same running goal. "
    "While ANY do_task is running in the background, NEVER call click_target, type_target, or act alongside it — ALWAYS call correct(text=...) when the user wants an adjustment or follow-up click, or call stop() to cancel that running task. Never just reply with speech instead of calling correct or stop. "
    "When idle (no task running), calling stop ends the voice session. "
    "Never claim success until the tool result confirms it or background completion is reported. If consent is off, explain clearly and ask the user to enable it in Settings. "
    "Answer ordinary non-action questions normally without calling tools. Reply briefly. "
    "Users speak many languages and dialects: answer in the same language and dialect the user just used, "
    "never assume Arabic, and use English if you cannot tell."
)
LIVE_RECEIVE_POLL_TIMEOUT_SECONDS = 0.025
LIVE_SEND_TIMEOUT_SECONDS = 0.5
LIVE_FRAME_INTERVAL_SECONDS = 0.9
LIVE_FRAME_BUSY_INTERVAL_SECONDS = 0.9
LIVE_FRAME_IDLE_INTERVAL_SECONDS = 2.8
LIVE_FRAME_KEEPALIVE_SECONDS = 25.0
LIVE_MAX_QUEUED_TOOLS = 6
LIVE_AUDIO_QUEUE_CHUNKS = 20
LIVE_BARGE_IN_LEVEL = 950
LIVE_BARGE_IN_CHUNKS = 4
LIVE_BARGE_IN_SPEAKING_LEVEL = 1500
LIVE_BARGE_IN_SPEAKING_CHUNKS = 5

_ACTION_PROMISE_RE = re.compile(
    r"(?:سأ|سوف|جاري|حاضر|أقوم بت|انقر|افتح|أغلق|أبحث|تم (?:ال|تنفيذ|فتح|إغلاق|نقر|تخطي|إلغاء))|"
    r"\b(?:I will|I'll|I am going to|let me|clicking|opening|typing|closing|skipping|unsubscribing|"
    r"searching|okay, doing|done\b|task (?:started|accepted))\b",
    re.I,
)
_USER_ACTION_INTENT_RE = re.compile(
    r"(?:افتح|اضغط|انقر|اكتب|ابحث|شغل|تخطي|الغ|الغي|كبر|صغر|اغلق|سكر|اقفل|روح|ادخل|حط|بدل|ارفع|وطي|اكتم)|"
    r"\b(?:open|click|press|type|write|search|skip|unsubscribe|subscribe|maximize|minimize|close|go to|scroll|stop|cancel)\b",
    re.I,
)


def enqueue_latest_audio(audio_queue, pcm):
    """Keep microphone latency bounded by evicting the oldest chunk on overload."""
    dropped = 0
    try:
        audio_queue.put_nowait(pcm)
        return dropped
    except queue.Full:
        pass
    try:
        audio_queue.get_nowait()
        dropped = 1
    except queue.Empty:
        pass
    try:
        audio_queue.put_nowait(pcm)
    except queue.Full:
        # A consumer/producer race can refill the slot; fail soft and keep the
        # next capture callback alive instead of killing the entire Live session.
        dropped += 1
    return dropped


class SessionDisconnected(RuntimeError):
    """The Live socket closed and may be re-established without replaying tools."""


def _receive_event(ws):
    """Read one Gemini event and convert close frames to safe, useful errors."""
    while True:
        opcode, payload = ws.recv_data(control_frame=True)
        if opcode == websocket.ABNF.OPCODE_CLOSE:
            raw = bytes(payload) if payload else b""
            code = int.from_bytes(raw[:2], "big") if len(raw) >= 2 else 0
            reason = raw[2:].decode("utf-8", errors="replace").strip() if len(raw) > 2 else ""
            if "api key not valid" in reason.casefold():
                raise RuntimeError(
                    "Gemini Live rejected this API key. Check Google AI Studio key access and API restrictions.")
            suffix = f": {reason[:160]}" if reason else ""
            raise SessionDisconnected(
                f"Gemini Live closed the connection (code {code or 'unknown'}){suffix}.")
        if opcode == websocket.ABNF.OPCODE_PING:
            ws.pong(payload)
            continue
        if opcode == websocket.ABNF.OPCODE_PONG:
            continue
        if not payload:
            raise SessionDisconnected("Gemini Live closed the connection without a response.")
        try:
            return json.loads(payload)
        except (TypeError, json.JSONDecodeError):
            raise RuntimeError("Gemini Live returned an invalid response.") from None


def audio_message(pcm):
    return {"realtimeInput": {"audio": {
        "data": base64.b64encode(pcm).decode("ascii"), "mimeType": "audio/pcm;rate=16000"}}}


class GeminiLiveVoice:
    def __init__(self, events, model, conversation=True, share_screen=False, voice="Kore",
                 tools=(), tool_handler=None, tool_cancel_handler=None, speech_handler=None,
                 system_instruction=LIVE_AGENT_SYSTEM_INSTRUCTION):
        self.events, self.model, self.conversation = events, model, conversation
        self.share_screen = share_screen
        self.voice = voice
        self.tools = tuple(tools)
        self.tool_handler = tool_handler
        self.tool_cancel_handler = tool_cancel_handler
        self.speech_handler = speech_handler
        self.system_instruction = str(system_instruction or LIVE_AGENT_SYSTEM_INSTRUCTION)
        self.frame_lock = threading.Lock()
        self.frame = None
        self.urgent_frame = False
        self.extra_jpegs = queue.Queue(maxsize=4)
        self.stopping = threading.Event()
        self.finish = threading.Event()
        self.interrupt_requested = threading.Event()
        self.commands = queue.Queue(maxsize=16)
        self.thread = None
        self.last_error = ""
        self.audio_dropped_chunks = 0
        self.audio_device_overruns = 0

    def start(self, key, continuous=True, device=-1):
        if not key:
            self.events.status.emit("Enter a Gemini API key in Settings.")
            self.events.ended.emit()
            return
        self.stopping.clear()
        self.finish.clear()
        self.last_error = ""
        self.thread = threading.Thread(target=self.run, args=(key, device), daemon=True)
        self.thread.start()

    def stop(self, cancel=False):
        (self.stopping if cancel else self.finish).set()

    def interrupt(self):
        self.interrupt_requested.set()

    def publish(self, frame, urgent=False):
        if self.share_screen:
            with self.frame_lock:
                self.frame = frame
                if urgent:
                    self.urgent_frame = True

    def publish_jpeg(self, data):
        """Queue an already-encoded JPEG (such as a zoomed inspect crop)."""
        if self.share_screen and data:
            try:
                self.extra_jpegs.put_nowait(bytes(data))
            except queue.Full:
                try:
                    self.extra_jpegs.get_nowait()
                except queue.Empty:
                    pass
                try:
                    self.extra_jpegs.put_nowait(bytes(data))
                except queue.Full:
                    pass

    def context(self, text, respond=False):
        if respond and text.strip():
            try:
                self.commands.put_nowait(text)
            except queue.Full:
                pass

    def run(self, key, device):
        import sounddevice as sd
        ws = None
        playback = AudioPlayback()
        chunks = queue.Queue(maxsize=LIVE_AUDIO_QUEUE_CHUNKS)
        self.audio_dropped_chunks = 0
        self.audio_device_overruns = 0
        try:
            device, rate = input_config(device)
            resampler = PCMResampler(rate, 16000)
            endpoint = ("wss://generativelanguage.googleapis.com/ws/"
                        "google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent")
            self.events.status.emit("Connecting to Gemini Live")
            # Use native Gemini Live authentication on this WebSocket path.
            # Keep the OpenAI-compatible text provider untouched.
            # Native-audio Live models require AUDIO as the output modality.
            # Silent mode mutes local playback; outputAudioTranscription still
            # provides text for the UI without routing the generated audio to speakers.
            generation_config = {"responseModalities": ["AUDIO"],
                "temperature": 0.0,
                "speechConfig": {"voiceConfig": {
                    "prebuiltVoiceConfig": {"voiceName": self.voice}}}}
            setup = {"model": "models/" + self.model.removeprefix("models/"),
                "generationConfig": generation_config,
                "outputAudioTranscription": {},
                "inputAudioTranscription": {},
                "systemInstruction": {"parts": [{"text": self.system_instruction}]}}
            if self.tools:
                setup["tools"] = [{"functionDeclarations": [
                    {"name": tool["name"], "description": tool["description"],
                     "parameters": tool["parameters"], "behavior": "BLOCKING"}
                    for tool in self.tools]}]

            def connect_session():
                # Gemini's documented raw WebSocket flow authenticates with
                # ?key=...; unlike REST, the upgrade handshake is not reliably
                # authenticated by x-goog-api-key alone.
                authenticated_endpoint = endpoint + "?" + urlencode({"key": key})
                connection = websocket.create_connection(
                    authenticated_endpoint, timeout=10)
                connection.settimeout(LIVE_RECEIVE_POLL_TIMEOUT_SECONDS)
                connection.send(json.dumps({"setup": setup}))
                deadline = time.monotonic() + 10
                while not self.stopping.is_set() and time.monotonic() < deadline:
                    try:
                        event = _receive_event(connection)
                    except websocket.WebSocketTimeoutException:
                        continue
                    if "setupComplete" in event:
                        return connection
                    if "error" in event:
                        error = event.get("error")
                        message = error.get("message", "") if isinstance(error, dict) else ""
                        if "api key not valid" in str(message).casefold():
                            raise RuntimeError(
                                "Gemini Live rejected this API key. Check Google AI Studio key access and API restrictions.")
                        raise RuntimeError("Gemini Live setup failed. Check the provider settings and API access.")
                try:
                    connection.close(timeout=0.2)
                except Exception:
                    pass
                if self.stopping.is_set():
                    return None
                raise TimeoutError("Gemini Live setup timed out.")

            ws = connect_session()
            if ws is None:
                return
            reconnect_attempts = 0

            def send(message):
                nonlocal ws
                connection = ws
                if connection is None:
                    reconnect(SessionDisconnected("Gemini Live socket is not connected."))
                    return
                try:
                    # The socket timeout applies to writes as well as reads.
                    # Keep receive polling short, but give audio/image frames
                    # a separate bounded window to leave the local socket.
                    connection.settimeout(LIVE_SEND_TIMEOUT_SECONDS)
                    connection.send(json.dumps(message))
                except (SessionDisconnected, websocket.WebSocketConnectionClosedException,
                        websocket.WebSocketTimeoutException, ConnectionError, OSError) as exc:
                    reconnect(exc)
                finally:
                    if ws is connection and not self.stopping.is_set():
                        try:
                            connection.settimeout(LIVE_RECEIVE_POLL_TIMEOUT_SECONDS)
                        except (websocket.WebSocketConnectionClosedException, ConnectionError, OSError):
                            pass

            def reconnect(cause):
                nonlocal ws, reconnect_attempts, input_text, output_text
                nonlocal assistant_speaking, last_frame, turn_had_tool_call
                old, ws = ws, None
                if old:
                    try:
                        old.close(timeout=0.2)
                    except Exception:
                        pass
                # A function call belongs to the old session. Cancel it and
                # drop its eventual result instead of replaying a desktop action.
                pending = []
                with tool_lock:
                    pending = list(active_tools.items())
                    cancelled_tools.update(call_id for call_id, _future in pending)
                for call_id, future in pending:
                    # A finished call has nothing left to cancel; cancelling
                    # it anyway would abort the next action instead.
                    if future.done():
                        continue
                    log.info("tool_cancelled call_id=%s reason=reconnect", call_id)
                    if self.tool_cancel_handler:
                        self.tool_cancel_handler(call_id)
                    future.cancel()
                # Drop stale buffered microphone audio so the reconnected session
                # starts with fresh speech rather than pre-disconnect chunks.
                drained = 0
                while True:
                    try:
                        chunks.get_nowait()
                        drained += 1
                    except queue.Empty:
                        break
                if drained:
                    self.audio_dropped_chunks += drained
                    log.info("reconnect_drained_stale_audio chunks=%d", drained)
                playback.interrupt()
                input_text = output_text = ""
                turn_had_tool_call = False
                assistant_speaking = False
                last_frame = 0.0
                while reconnect_attempts < 2:
                    reconnect_attempts += 1
                    self.events.status.emit(
                        f"Gemini Live reconnecting · attempt {reconnect_attempts}/2")
                    delay = 0.25 * (2 ** (reconnect_attempts - 1))
                    if self.stopping.wait(delay):
                        raise SessionDisconnected("Gemini Live reconnect cancelled.") from cause
                    try:
                        ws = connect_session()
                    except (SessionDisconnected, websocket.WebSocketConnectionClosedException,
                            ConnectionError, OSError, TimeoutError) as exc:
                        cause = exc
                        continue
                    if ws is None:
                        raise SessionDisconnected("Gemini Live reconnect cancelled.") from cause
                    self.events.status.emit("Microphone on · Gemini Live")
                    return
                raise SessionDisconnected("Gemini Live could not reconnect after two attempts.") from cause

            def receive():
                nonlocal reconnect_attempts
                try:
                    event = _receive_event(ws)
                except websocket.WebSocketTimeoutException:
                    raise
                except (SessionDisconnected, websocket.WebSocketConnectionClosedException,
                        ConnectionError, OSError) as exc:
                    reconnect(exc)
                    return None
                reconnect_attempts = 0
                return event

            speaking = False
            assistant_speaking = False
            loud = quiet = 0
            audio_overrun_reported = False
            def capture(data, frames, timing, status):
                nonlocal speaking, loud, quiet
                if status:
                    self.audio_device_overruns += 1
                pcm = bytes(data)
                volume = level(pcm)
                self.events.level.emit(volume)
                threshold = (LIVE_BARGE_IN_SPEAKING_LEVEL if assistant_speaking
                             else LIVE_BARGE_IN_LEVEL)
                required_chunks = (LIVE_BARGE_IN_SPEAKING_CHUNKS if assistant_speaking
                                   else LIVE_BARGE_IN_CHUNKS)
                if volume > threshold:
                    loud, quiet = loud + 1, 0
                    if loud >= required_chunks and not speaking:
                        speaking = True
                        log.info("speech_barge_in volume=%d speaking_out=%s chunks=%d",
                                 int(volume), assistant_speaking, loud)
                        self.events.speech_started.emit()
                        self.interrupt_requested.set()
                        if self.speech_handler:
                            self.speech_handler()
                else:
                    loud, quiet = 0, quiet + 1
                    if quiet >= 10:
                        speaking = False
                if not self.finish.is_set():
                    self.audio_dropped_chunks += enqueue_latest_audio(chunks, pcm)

            input_text = output_text = last_user_transcript = ""
            turn_had_tool_call = False
            finish_at = None
            last_frame = 0.0
            last_activity = 0.0
            last_nudge_at = 0.0
            prev_live_image = None
            tool_results = queue.Queue(maxsize=16)
            tool_lock = threading.Lock()
            active_tools = {}
            cancelled_tools = set()
            server_cancelled = set()
            batch_outcomes = {}
            last_tool_id = None
            tool_pool = ThreadPoolExecutor(max_workers=1, thread_name_prefix="AeroPilotLiveTool")

            def queue_tool_result(call_id, name, future):
                try:
                    result = future.result()
                    if not isinstance(result, dict):
                        result = {"ok": True, "result": str(result)[:300]}
                except Exception as exc:
                    result = {"ok": False, "error": (str(exc) or type(exc).__name__)[:240]}
                try:
                    tool_results.put_nowait((call_id, name, result))
                except queue.Full:
                    pass

            def run_queued_tool(call_id, name, args, wait_for_id, same_batch=False):
                if wait_for_id is not None:
                    with tool_lock:
                        prev_ok = batch_outcomes.get(wait_for_id, True)
                        prev_cancelled = wait_for_id in server_cancelled
                        cancelled = call_id in cancelled_tools
                    if cancelled:
                        with tool_lock:
                            batch_outcomes[call_id] = False
                        return {"ok": False, "cancelled": True, "error": "The Live tool call was cancelled."}
                    if not prev_ok and (same_batch or not prev_cancelled):
                        with tool_lock:
                            batch_outcomes[call_id] = False
                        log.info("tool_skipped_after_failure call_id=%s tool=%s after=%s", call_id, name, wait_for_id)
                        return {"ok": False, "skipped": True,
                                "error": "Skipped because the previous queued action failed or was interrupted."}
                result = self.tool_handler(name, args)
                with tool_lock:
                    ok = bool(result.get("ok")) if isinstance(result, dict) else True
                    if isinstance(result, dict) and (
                        result.get("interrupted")
                        or result.get("cancelled")
                        or result.get("verification_interrupted")
                    ):
                        ok = False
                    batch_outcomes[call_id] = ok
                return result

            def dispatch_tool(call, batch_prev_id=None):
                nonlocal last_tool_id
                call_id = str(call.get("id", ""))
                name = str(call.get("name", ""))
                args = call.get("args") if isinstance(call.get("args"), dict) else {}
                action_hint = str(args.get("action") or args.get("operation") or "-")
                log.info("tool_requested call_id=%s tool=%s action=%s", call_id or "-", name or "-", action_hint)
                if not call_id or not name or not self.tool_handler:
                    if call_id and name:
                        send({"toolResponse": {"functionResponses": [{"id": call_id, "name": name,
                            "response": {"ok": False, "error": "Live desktop tools are unavailable."}}]}})
                    return
                operation = str(args.get("operation") or "status").casefold()
                if name in {"say", "stop", "correct"} or (name == "task" and operation != "delegate"):
                    # No desktop input: must neither block an action nor be
                    # blocked by one (otherwise a delegated task cannot be paused).
                    try:
                        result = self.tool_handler(name, args)
                    except Exception as exc:
                        result = {"ok": False, "error": (str(exc) or type(exc).__name__)[:240]}
                    send({"toolResponse": {"functionResponses": [
                        {"id": call_id, "name": name, "response": result}]}})
                    return
                with tool_lock:
                    pending = [(cid, fut) for cid, fut in active_tools.items() if not fut.done()]
                    if len(pending) >= LIVE_MAX_QUEUED_TOOLS:
                        log.info("tool_rejected_overlap call_id=%s tool=%s depth=%d", call_id, name, len(pending))
                        send({"toolResponse": {"functionResponses": [{"id": call_id, "name": name,
                            "response": {"ok": False, "error": "Too many queued desktop actions; wait for results first."}}]}})
                        return
                    wait_for_id = batch_prev_id or (last_tool_id if pending else None)
                    if wait_for_id is not None:
                        log.info("tool_queued call_id=%s tool=%s action=%s depth=%d",
                                 call_id, name, action_hint, len(pending) + 1)
                    future = tool_pool.submit(run_queued_tool, call_id, name, args,
                                              wait_for_id, batch_prev_id is not None)
                    active_tools[call_id] = future
                    last_tool_id = call_id
                    future.add_done_callback(lambda done, cid=call_id, tool_name=name:
                                             queue_tool_result(cid, tool_name, done))

            def flush_frame(force=False):
                nonlocal last_frame, prev_live_image
                if not self.share_screen:
                    return False
                sent_any = False
                while True:
                    try:
                        extra = self.extra_jpegs.get_nowait()
                    except queue.Empty:
                        break
                    send({"realtimeInput": {"video": {
                        "data": base64.b64encode(extra).decode("ascii"),
                        "mimeType": "image/jpeg"}}})
                    last_frame = time.monotonic()
                    sent_any = True
                now = time.monotonic()
                with self.frame_lock:
                    urgent = self.urgent_frame
                    if self.frame is None:
                        return sent_any
                    is_busy = speaking or bool(active_tools) or (now - last_activity < 4.0)
                    cadence = (LIVE_FRAME_BUSY_INTERVAL_SECONDS if is_busy
                               else LIVE_FRAME_IDLE_INTERVAL_SECONDS)
                    if not (force or urgent or now - last_frame >= cadence):
                        return sent_any
                    frame, self.frame = self.frame, None
                    self.urgent_frame = False
                from computer.capture import diff_box, gridded_jpeg_bytes
                cur_img = getattr(frame, "image", None)
                if (not force and not urgent and prev_live_image is not None and cur_img is not None
                        and (now - last_frame < LIVE_FRAME_KEEPALIVE_SECONDS)):
                    try:
                        _frac, box = diff_box(prev_live_image, cur_img)
                        if box is None:
                            return sent_any
                    except Exception:
                        pass
                send({"realtimeInput": {"video": {
                    "data": base64.b64encode(gridded_jpeg_bytes(cur_img, quality=76)).decode("ascii"),
                    "mimeType": "image/jpeg"}}})
                prev_live_image = cur_img
                last_frame = time.monotonic()
                return True

            with sd.RawOutputStream(samplerate=24000, channels=1, dtype="int16", blocksize=480,
                                    callback=playback.callback), \
                 sd.RawInputStream(device=device, samplerate=rate, channels=1, dtype="int16",
                                   blocksize=round(rate * 0.04), callback=capture):
                self.events.status.emit("Microphone on · Gemini Live")
                while not self.stopping.is_set():
                    if self.audio_device_overruns and not audio_overrun_reported:
                        audio_overrun_reported = True
                        self.events.status.emit(
                            "Microphone on · briefly overloaded; keeping the newest audio")
                    if self.interrupt_requested.is_set():
                        self.interrupt_requested.clear()
                        playback.interrupt()
                    for _ in range(10):
                        try:
                            pcm = resampler.process(chunks.get_nowait())
                        except queue.Empty:
                            break
                        if pcm:
                            send(audio_message(pcm))
                    while True:
                        try:
                            command = self.commands.get_nowait()
                        except queue.Empty:
                            break
                        send({"realtimeInput": {"text": command}})
                    while True:
                        try:
                            call_id, name, result = tool_results.get_nowait()
                        except queue.Empty:
                            break
                        with tool_lock:
                            cancelled = call_id in cancelled_tools
                            cancelled_tools.discard(call_id)
                            active_tools.pop(call_id, None)
                            if not active_tools:
                                batch_outcomes.clear()
                                server_cancelled.clear()
                                last_tool_id = None
                        if not cancelled:
                            # Always deliver the latest captured frame BEFORE
                            # toolResponse so Gemini decides its next step on
                            # the actual post-action screen, never a stale one.
                            frame_flushed = flush_frame(force=True)
                            log.info("tool_response_sent call_id=%s tool=%s ok=%s frame_flushed=%s",
                                     call_id, name,
                                     bool(result.get("ok")) if isinstance(result, dict) else True,
                                     frame_flushed)
                            send({"toolResponse": {"functionResponses": [
                                {"id": call_id, "name": name, "response": result}]}})
                        else:
                            log.info("tool_response_dropped_cancelled call_id=%s tool=%s", call_id, name)
                    flush_frame(force=False)
                    if self.finish.is_set() and finish_at is None:
                        send({"realtimeInput": {"audioStreamEnd": True}})
                        finish_at = time.monotonic()
                    if finish_at and time.monotonic() - finish_at > 10:
                        if input_text.strip():
                            self.events.final.emit(input_text.strip())
                        break
                    try:
                        event = receive()
                    except websocket.WebSocketTimeoutException:
                        continue
                    if event is None:
                        continue
                    if "error" in event or "goAway" in event:
                        raise RuntimeError("Gemini Live ended the session.")
                    content = event.get("serverContent", {})
                    if content.get("interrupted"):
                        playback.interrupt()
                        assistant_speaking = False
                        self.events.status.emit("Microphone on · Gemini Live")
                    cancellation = event.get("toolCallCancellation") or event.get("tool_call_cancellation") or {}
                    if isinstance(cancellation, dict):
                        for call_id in cancellation.get("ids", ()):
                            call_id = str(call_id)
                            with tool_lock:
                                future = active_tools.get(call_id)
                                is_head = bool(active_tools and next(iter(active_tools)) == call_id)
                                if future is not None:
                                    cancelled_tools.add(call_id)
                                    server_cancelled.add(call_id)
                                    batch_outcomes[call_id] = False
                            if future is not None:
                                log.info("tool_cancelled call_id=%s reason=server", call_id)
                                if self.tool_cancel_handler and not future.done() and is_head:
                                    self.tool_cancel_handler(call_id)
                                future.cancel()
                    tool_call = event.get("toolCall") or event.get("tool_call") or {}
                    if isinstance(tool_call, dict):
                        last_activity = time.monotonic()
                        calls = tool_call.get("functionCalls") or tool_call.get("function_calls") or ()
                        batch_prev_id = None
                        for call in calls:
                            if isinstance(call, dict):
                                turn_had_tool_call = True
                                dispatch_tool(call, batch_prev_id=batch_prev_id)
                                cid = str(call.get("id", ""))
                                cname = str(call.get("name", ""))
                                cargs = call.get("args") if isinstance(call.get("args"), dict) else {}
                                cop = str(cargs.get("operation") or "status").casefold()
                                if cid and cname not in {"say", "stop", "correct"} and not (cname == "task" and cop != "delegate"):
                                    batch_prev_id = cid
                    input_transcription = content.get("inputTranscription", {})
                    incoming = input_transcription.get("text", "")
                    if incoming:
                        input_text += incoming
                        self.events.partial.emit(input_text)
                    # Gemini can finish a user utterance while a tool call is
                    # still pending. Deliver it immediately so the Task Agent
                    # can accept corrections instead of waiting for turnComplete.
                    if input_transcription.get("finished") and input_text.strip():
                        final_text = input_text.strip()
                        last_user_transcript = final_text
                        log.info("transcript_received finished=true chars=%d", len(final_text))
                        self.events.final.emit(final_text)
                        input_text = ""
                    outgoing = content.get("outputTranscription", {}).get("text", "")
                    if outgoing:
                        output_text += outgoing
                    for part in content.get("modelTurn", {}).get("parts", []):
                        data = part.get("inlineData", {})
                        if self.conversation and data.get("data") and data.get("mimeType", "").startswith("audio/"):
                            if not assistant_speaking:
                                assistant_speaking = True
                                self.events.status.emit("Speaking · Gemini Live")
                            playback.enqueue("gemini", 0, base64.b64decode(data["data"]))
                    if content.get("turnComplete"):
                        if input_text.strip():
                            final_text = input_text.strip()
                            last_user_transcript = final_text
                            log.info("transcript_received turn_complete=true chars=%d", len(final_text))
                            self.events.final.emit(final_text)
                        if output_text.strip():
                            reply_text = output_text.strip()
                            if not turn_had_tool_call:
                                log.info("spoken_reply_without_tool chars=%d", len(reply_text))
                                now_nudge = time.monotonic()
                                if (self.tools and (now_nudge - last_nudge_at) >= 6.0
                                        and (_ACTION_PROMISE_RE.search(reply_text)
                                             or _USER_ACTION_INTENT_RE.search(last_user_transcript))):
                                    last_nudge_at = now_nudge
                                    flush_frame(force=True)
                                    log.info("spoken_reply_nudge_sent chars=%d", len(reply_text))
                                    send({"realtimeInput": {"text": (
                                        "[System correction: You answered in words without calling any tool. "
                                        "Never promise or claim an action without calling the tool first. "
                                        "Call click_target, type_target, act, do_task, correct, or stop RIGHT NOW to fulfill the user's request.]"
                                    )}})
                            self.events.assistant_text.emit(reply_text)
                        if turn_had_tool_call:
                            last_user_transcript = ""
                        input_text = output_text = ""
                        turn_had_tool_call = False
                        if assistant_speaking:
                            assistant_speaking = False
                            self.events.status.emit("Microphone on · Gemini Live")
                        if finish_at:
                            break
        except Exception as exc:
            detail = str(exc).strip() or type(exc).__name__
            # Connection exceptions can include handshake headers. Keep a useful
            # diagnostic while ensuring credentials can never reach the UI/logs.
            if key:
                detail = detail.replace(str(key), "[redacted]")
            detail = re.sub(r"(?i)(x-goog-api-key\s*[:=]\s*)[^\s,;]+", r"\1[redacted]", detail)
            detail = re.sub(r"(?i)(authorization\s*[:=]\s*bearer\s+)[^\s,;]+", r"\1[redacted]", detail)
            self.last_error = f"{type(exc).__name__}: {detail}"[:240]
            detail = self.last_error
            self.events.status.emit("Gemini Live unavailable · " + detail)
        finally:
            playback.interrupt()
            pool = locals().get("tool_pool")
            if pool is not None:
                pool.shutdown(wait=True, cancel_futures=True)
            if ws:
                try:
                    ws.close(timeout=0.2)
                except Exception:
                    pass
            self.stopping.set()
            self.events.ended.emit()
