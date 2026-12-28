"""Optional OpenAI Realtime image events and function-call planning.

Images are discrete events. This is not a video transport.
"""
from concurrent.futures import Future, TimeoutError as FutureTimeout
import json
import queue
import threading
import time
from urllib.parse import quote
import uuid
import websocket
from agent.contracts import Decision
from computer.capture import jpeg_bytes
from providers.base import INSTRUCTIONS, context_text
from providers.realtime_wire import image_part, text_part


class VisionSession:
    """One socket owner, one pending decision, and a latest-frame mailbox."""
    def __init__(self, key, model, on_event=None):
        self.key, self.model, self.on_event = key, model, on_event
        self.commands = queue.Queue(maxsize=1)
        self.lock = threading.Lock()
        self.latest = None
        self.sharing_allowed = lambda: True
        self.on_frame_sent = None
        self.closed = threading.Event()
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def publish(self, frame):
        with self.lock:
            if not self.closed.is_set():
                self.latest = frame

    def submit(self, observation, context, attachments):
        result = Future()
        if self.closed.is_set():
            result.set_exception(RuntimeError("Realtime vision session is closed."))
        else:
            try:
                self.commands.put_nowait((observation, context, attachments, result))
            except queue.Full:
                result.set_exception(RuntimeError("A realtime request is already waiting."))
        return result

    def close(self):
        self.closed.set()

    def run(self):
        ws = None
        pending = None
        scene_id = context_id = None
        sent_at = 0.0
        acknowledged = 0
        last_notice = 0.0
        scene_ids = set()
        try:
            url = "wss://api.openai.com/v1/realtime?model=" + quote(self.model, safe="")
            ws = websocket.create_connection(url, header=["Authorization: Bearer " + self.key], timeout=10)
            ws.settimeout(0.05)

            def send(event):
                ws.send(json.dumps(event))

            def item(content):
                identifier = uuid.uuid4().hex
                send({"type": "conversation.item.create", "item": {
                    "id": identifier, "type": "message", "role": "user", "content": content}})
                return identifier

            def remove(identifier):
                if identifier:
                    send({"type": "conversation.item.delete", "item_id": identifier})

            send({"type": "session.update", "session": {
                "type": "realtime", "instructions": INSTRUCTIONS,
                "output_modalities": ["text"], "audio": {"input": {"turn_detection": None}},
                "tools": [{"type": "function", "name": "propose_action",
                           "description": "Propose one desktop action for local review.",
                           "parameters": Decision.model_json_schema()}],
                "tool_choice": "required"}})
            ready = False
            ready_deadline = time.monotonic() + 10
            while not self.closed.is_set():
                if not ready and time.monotonic() > ready_deadline:
                    raise TimeoutError("Realtime vision session did not initialize.")
                if ready and pending is None:
                    try:
                        observation, context, attachments, pending = self.commands.get_nowait()
                    except queue.Empty:
                        pass
                    else:
                        content = [text_part(context), image_part(observation.jpeg)]
                        for attachment in attachments:
                            content.append(text_part("Attachment: " + attachment.name + "\n" + attachment.text))
                            if attachment.jpeg:
                                content.append(image_part(attachment.jpeg))
                        new_context = item(content)
                        if scene_id:
                            remove(scene_id)
                        if context_id:
                            remove(context_id)
                        context_id, scene_id = new_context, None
                        sent_at = getattr(observation, "captured_at", time.monotonic())
                        send({"type": "response.create", "response": {
                            "output_modalities": ["text"], "tool_choice": "required"}})
                if ready and self.sharing_allowed() and time.monotonic() - sent_at >= 1.0:
                    with self.lock:
                        frame, self.latest = self.latest, None
                    if frame and frame.captured_at > sent_at:
                        new_scene = item([text_part("Updated desktop observation."), image_part(jpeg_bytes(frame.image))])
                        if self.on_frame_sent:
                            self.on_frame_sent(frame)
                        scene_ids.add(new_scene)
                        remove(scene_id)
                        scene_ids.discard(scene_id)
                        scene_id, sent_at = new_scene, frame.captured_at
                try:
                    raw = ws.recv()
                except websocket.WebSocketTimeoutException:
                    continue
                if not raw:
                    raise RuntimeError("Realtime vision connection closed.")
                event = json.loads(raw)
                kind = event.get("type")
                if kind == "session.updated":
                    ready = True
                elif kind in ("conversation.item.added", "conversation.item.created", "conversation.item.done"):
                    identifier = event.get("item", {}).get("id")
                    if identifier in scene_ids:
                        scene_ids.discard(identifier)
                        acknowledged += 1
                        now = time.monotonic()
                        if self.on_event and (acknowledged == 1 or now - last_notice >= 5):
                            self.on_event(f"Realtime desktop frames acknowledged · {acknowledged}")
                            last_notice = now
                elif kind == "response.done" and pending is not None:
                    response = event.get("response", {})
                    if response.get("status") != "completed":
                        raise RuntimeError("Realtime planning did not complete.")
                    calls = [x for x in response.get("output", [])
                             if x.get("type") == "function_call" and x.get("name") == "propose_action"]
                    if len(calls) != 1:
                        raise RuntimeError("Realtime planning did not return one action.")
                    decision = Decision.model_validate_json(calls[0]["arguments"])
                    for output in response.get("output", []):
                        remove(output.get("id"))
                    pending.set_result(decision)
                    pending = None
                elif kind == "error":
                    raise RuntimeError("Realtime vision error: " + event.get("error", {}).get("message", "request rejected"))
        except Exception as exc:
            if pending and not pending.done():
                pending.set_exception(exc)
            self.failure = exc
        finally:
            self.closed.set()
            if ws:
                try:
                    ws.close(timeout=0.2)
                except Exception:
                    pass
            while True:
                try:
                    *_, result = self.commands.get_nowait()
                except queue.Empty:
                    break
                if not result.done():
                    result.set_exception(RuntimeError("Realtime vision session ended."))


class RealtimeVisionProvider:
    def __init__(self, settings, key):
        if not key:
            raise ValueError("An OpenAI key is required for Realtime images.")
        self.key, self.model = key, settings.realtime_model
        self.lock = threading.Lock()
        self.session = None
        self.last_cancel = None
        self.on_event = None
        self.sharing_allowed = lambda: True
        self.on_frame_sent = None

    def set_sharing_allowed(self, predicate):
        self.sharing_allowed = predicate

    def publish(self, frame):
        with self.lock:
            session = self.session
        if session:
            session.publish(frame)

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        for attempt in range(2):
            with self.lock:
                if (not self.session or self.session.closed.is_set() or
                        (self.last_cancel and self.last_cancel.event.is_set())):
                    self.session = VisionSession(self.key, self.model, self.on_event)
                    self.session.sharing_allowed = self.sharing_allowed
                self.session.on_frame_sent = self.on_frame_sent
                session = self.session
                self.last_cancel = cancel
            if cancel:
                cancel.register(session.close)
            future = session.submit(observation, context_text(goal, observation, history), attachments)
            try:
                while True:
                    if cancel and cancel.event.is_set():
                        session.close()
                        raise RuntimeError("Realtime planning cancelled.")
                    try:
                        decision = future.result(timeout=0.05)
                        break
                    except FutureTimeout:
                        if future.done():
                            raise
                        if session.closed.is_set():
                            raise ConnectionError("Realtime vision session ended.")
                break
            except (OSError, websocket.WebSocketException, TimeoutError) as exc:
                if attempt or (cancel and cancel.event.is_set()):
                    raise
                session.close()
                with self.lock:
                    if self.session is session:
                        self.session = None
                if self.on_event:
                    self.on_event("Realtime connection interrupted · reconnecting")
            except RuntimeError as exc:
                if (attempt or (cancel and cancel.event.is_set()) or
                        str(exc) not in ("Realtime vision connection closed.", "Realtime vision session ended.")):
                    raise
                session.close()
                with self.lock:
                    if self.session is session:
                        self.session = None
                if self.on_event:
                    self.on_event("Realtime connection interrupted · reconnecting")
        if on_message:
            on_message(decision.message)
        return decision

    def close(self):
        with self.lock:
            if self.session:
                self.session.close()
                self.session = None
