"""One action lane with independent observation and cancellable planning."""
import copy
import logging
import os
import re
import threading
import time
import httpx
from collections import deque
from PIL import Image
from pydantic import ValidationError

log = logging.getLogger(__name__)
from PySide6.QtCore import QObject, Signal
from agent.click_gate import labels_match, verify_click_target
from agent.control import ActionInterrupted, Cancelled, Control, ReplanRequested
from agent.interruption import InputMonitor
from agent.steering import Steering
from agent.direct_commands import parse_direct_command, run_direct, verified_notepad_result
from agent.request import ProviderRequest, StreamingProviderRequest
from agent.contracts import describe
from app.attachments import Attachment
from agent.validation import validate, requires_approval
from computer.accessibility import element_at_point
from computer.browser_bridge import SHARED_BRIDGE
from computer.capture import difference, observe_image, region_difference, scene_changed, visually_changed, zoom_region_with_grid
from computer.ocr import ocr_elements
from computer.observation_stream import DesktopStream
from computer.driver import DesktopDriver, StaleObservation
from computer.windows import process_id
from computer.windows import WindowUnavailable, WindowFocusUnavailable
from providers.manager import create_provider
from agent.planning import PlanningServices
from agent.recovery import RecoveryPolicy
from providers.retry import ProviderRetryPolicy, provider_error_message, status_code
from computer import windows


class Events(QObject):
    event = Signal(str)
    approval = Signal(str)
    highlight = Signal(int, int, int, int, str, str)
    guidance = Signal(list)
    frame = Signal(object)
    finished = Signal(str, str)
    target = Signal(object)
    target_lost = Signal(object)
    draft = Signal(str)
    plan = Signal(list)
    phase = Signal(str)
    step = Signal(int, str, str, str)


class Agent:
    def __init__(self, settings, credentials, events, planning=None, *, control=None,
                 driver=None, stream=None, input_monitor=None, provider=None):
        self.settings, self.credentials, self.events = settings, credentials, events
        self.planning = planning
        self.control = control or Control()
        # A LiveAgent may hand complex work to this planner. In that case both
        # modes use the same input gate, driver, capture stream and warm client.
        self.shared_driver = driver
        self.shared_stream = stream
        self.shared_input_monitor = input_monitor
        self.shared_provider = provider
        self.steering = Steering(self.control)
        self.thread = None
        self.approval_answer = None
        self.approval_event = threading.Event()
        self.aborted = threading.Event()
        self.task_approved = False
        self.latest_frame = None
        self.last_frame_notice = 0.0

    def observed_frame(self, provider, frame):
        self.latest_frame = frame
        if (self.settings.capture_enabled and self.settings.send_screen
                and self.control.running.is_set() and not self.control.cancelled.is_set()
                and hasattr(provider, "publish")):
            provider.publish(frame)
        now = time.monotonic()
        if now - self.last_frame_notice >= 0.5:
            self.last_frame_notice = now
            self.events.frame.emit(frame)

    def add_feedback(self, message):
        return self.steering.request(text=message)

    def abort(self):
        """Abort this delegated run immediately without killing a Live session."""
        self.aborted.set()
        self.control.replanning.set()
        self.control.running.set()

    def change_target(self, hwnd):
        return self.steering.request(hwnd=hwnd)

    def start(self, goal, hwnd, history, attachments=()):
        self.thread = threading.Thread(target=self.run, args=(goal, hwnd, list(history), tuple(attachments)), daemon=True)
        self.thread.start()

    def answer_approval(self, approved):
        self.approval_answer = approved
        self.control.reset_input()
        self.approval_event.set()

    def request_confirmation(self, details):
        self.control.awaiting = True
        self.approval_answer = None
        self.approval_event.clear()
        self.events.approval.emit(details)
        try:
            while not self.approval_event.wait(0.05):
                self.control.checkpoint()
            self.control.checkpoint()
            return self.approval_answer is True
        finally:
            self.control.awaiting = False
            self.control.reset_input()

    def approve_task(self):
        if self.settings.approval_mode != "Task Approval":
            return True
        approved = self.request_confirmation(
            "Approve this task?\n\nAfter approval, ordinary actions may run until this task ends. "
            "Sensitive actions will still ask separately.")
        self.task_approved = approved
        return approved

    def approve(self, decision, observation):
        details = describe(decision) + "\nWindow: " + observation.title
        if decision.kind == "type":
            details = "Type into the focused field in " + observation.title + "\n\n" + decision.text
        elif decision.kind == "switch_window":
            details = "Switch to window\n" + observation.windows[decision.window_id]["title"]
        elif decision.kind in ("minimize_window", "maximize_window"):
            details = decision.kind.replace("_", " ").title() + "\n" + observation.title
        elif decision.kind in ("click", "double_click", "right_click"):
            if decision.element_id >= 0:
                item = observation.elements[decision.element_id]
                details += "\nControl: " + item["name"] + " (" + item["type"] + ")"
            else:
                x, y = observation.bounds.point(decision.x, decision.y)
                details += f"\nDesktop position: {x}, {y}"
        return self.request_confirmation(details)

    def run(self, goal, hwnd, history, attachments):
        outcome, message = "stopped", "Task stopped."
        step, title = 0, ""
        stream = self.shared_stream
        monitor = self.shared_input_monitor
        provider = self.shared_provider
        owns_provider = provider is None
        owns_stream = False
        owns_monitor = False
        try:
            use_gemini = not self.settings.offline_mode and self.settings.provider == "Gemini" and self.settings.gemini_routing
            run_started = time.monotonic()
            log.info("task_run_started hwnd=%s provider=%s gemini_routing=%s",
                     hwnd, self.settings.provider, bool(self.settings.gemini_routing))
            simple_command = parse_direct_command(goal) if not attachments else None
            direct = simple_command if not use_gemini and (
                not self.settings.role_profiles or self.settings.provider == "Local commands"
                or self.settings.offline_mode) else None
            if direct:
                if not self.approve_task():
                    outcome, message = "stopped", "The task was not approved."
                    return
                if monitor is None:
                    monitor = InputMonitor(self.control)
                    monitor.start()
                    owns_monitor = True
                self.events.event.emit("Direct local command · no model request")
                outcome, message = run_direct(self, direct)
                return
            if self.settings.offline_mode:
                raise ValueError("Offline mode supports local direct commands only.")
            if not self.settings.capture_enabled or not self.settings.send_screen:
                raise ValueError("Enable screen observation and provider sharing in Settings first.")
            if provider is None:
                planning = self.planning or PlanningServices(provider_factory=create_provider)
                provider = planning.create(self.settings, self.credentials, self.events.event.emit)
            elif hasattr(provider, "reset_turn_state"):
                provider.reset_turn_state()
            if hasattr(provider, "on_event"):
                provider.on_event = self.events.event.emit
            driver = self.shared_driver or DesktopDriver(self.control, self.settings.mouse_speed)
            has_shared_stream = stream is not None
            if hwnd:
                if has_shared_stream and not windows.window_available(hwnd):
                    hwnd = 0
                else:
                    try:
                        windows.focus(hwnd)
                    except WindowUnavailable:
                        if not has_shared_stream:
                            raise
                        hwnd = 0
            if not self.approve_task():
                outcome, message = "stopped", "The task was not approved."
                return
            if stream is None:
                stream = DesktopStream(min(1280, int(self.settings.image_width)),
                                       lambda frame: self.observed_frame(provider, frame),
                                       interval_ms=self.settings.observation_interval_ms)
                owns_stream = True
            stream.active = lambda: self.control.running.is_set() and not self.control.cancelled.is_set()
            if hasattr(provider, "on_frame_sent"):
                provider.on_frame_sent = stream.delivered
            if hasattr(provider, "set_sharing_allowed"):
                provider.set_sharing_allowed(lambda: self.settings.capture_enabled and self.settings.send_screen
                    and self.control.running.is_set() and not self.control.cancelled.is_set())
            if owns_stream:
                stream.start(hwnd)
            else:
                # Delegated runs from LiveAgent keep full-desktop vision intact.
                stream.set_target(0)
            if monitor is None:
                monitor = InputMonitor(self.control)
                monitor.start()
                owns_monitor = True
            unverified_action = None
            reused_frame = None
            inspect_attachments = []
            need_ocr = False
            force_image = False
            recovery = RecoveryPolicy(self.settings.retry_limit)
            provider_retry = ProviderRetryPolicy(self.settings.retry_limit)
            requests = deque()
            while step < self.settings.max_steps:
                if self.aborted.is_set():
                    outcome, message = "stopped", "Task stopped."
                    return
                step_open = action_started = False
                observe_ms = gate_ms = exec_ms = verify_ms = 0
                try:
                    for update in self.steering.drain():
                        # The shortcut describes the original request only.
                        # A correction or target change invalidates that evidence.
                        if update.text or update.hwnd is not None:
                            simple_command = None
                        if update.text:
                            goal = (goal + "\nUser update: " + update.text)[-6000:]
                            history.append("User update: " + update.text)
                            reused_frame = None
                            force_image = True
                        if update.hwnd is not None:
                            hwnd = update.hwnd
                            if owns_stream:
                                stream.set_target(hwnd)
                            unverified_action = None
                            reused_frame = None
                            force_image = True
                            self.events.target.emit(hwnd)
                    if self.aborted.is_set():
                        outcome, message = "stopped", "Task stopped."
                        return
                    self.control.checkpoint()
                    if hwnd:
                        if not owns_stream and not windows.window_available(hwnd):
                            hwnd = 0
                            self.events.target.emit(0)
                        else:
                            try:
                                windows.focus(hwnd)
                            except WindowUnavailable:
                                if owns_stream:
                                    raise
                                hwnd = 0
                                self.events.target.emit(0)
                    while requests and time.monotonic() - requests[0] >= 60:
                        requests.popleft()
                    if len(requests) >= self.settings.requests_per_minute:
                        self.events.event.emit("Waiting for the request limit")
                        self.control.sleep(max(0, 60 - (time.monotonic() - requests[0])))
                        requests.popleft()
                    self.events.phase.emit("Observing")
                    obs_started = time.monotonic()
                    used_reused_frame = False
                    if (reused_frame is not None
                            and isinstance(getattr(reused_frame, "image", None), Image.Image)
                            and getattr(reused_frame, "hwnd", hwnd) == (0 if not owns_stream else hwnd)):
                        frame = reused_frame
                        used_reused_frame = True
                    else:
                        frame = stream.snapshot(control=self.control)
                    reused_frame = None
                    if used_reused_frame and need_ocr:
                        current = observe_image(frame.hwnd, frame.bounds, frame.image,
                                                with_elements=True, ocr_fallback=True)
                    else:
                        current = frame.observation()
                        if ((need_ocr or (self.shared_stream is not None and len(current.elements) < 4))
                                and isinstance(getattr(frame, "image", None), Image.Image)
                                and len(current.elements) < 4):
                            extra_ocr = ocr_elements(frame.image, frame.bounds, limit=25)
                            if extra_ocr:
                                merged = list(current.elements)
                                seen = {(round(c["x"] / 12), round(c["y"] / 12)) for c in merged}
                                for o in extra_ocr:
                                    k = (round(o["x"] / 12), round(o["y"] / 12))
                                    if k not in seen:
                                        seen.add(k)
                                        merged.append(o)
                                for idx, item in enumerate(merged):
                                    item["id"] = idx
                                current.elements = merged
                    need_ocr = False
                    observe_ms = round((time.monotonic() - obs_started) * 1000)
                    self.control.checkpoint()
                    turn_attachments = tuple(attachments) + tuple(inspect_attachments)
                    inspect_attachments = []
                    has_dom = any(isinstance(e, dict) and e.get("source") == "dom" for e in current.elements)
                    model_obs = current
                    used_text_first = False
                    if (self.shared_stream is not None and has_dom and not force_image
                            and not turn_attachments and len(current.elements) >= 5
                            and not re.search(r"\b(?:describe|summari[sz]e|where|video|thumbnail|watch|show)\b|(?:اشرح|لخص|وين|فيديو|صورة)", goal, re.I)):
                        model_obs = copy.copy(current)
                        model_obs.jpeg = b""
                        used_text_first = True
                    force_image = False
                    self.events.phase.emit("Thinking")
                    self.events.event.emit(f"Step {step + 1} · Observing window")
                    self.events.event.emit("Screen image shared with the selected provider" if model_obs.jpeg
                                           else "Accessible/DOM controls shared with the selected provider")
                    stream.delivered(frame)
                    requests.append(time.monotonic())
                    plan_started = time.monotonic()

                    use_line_stream = getattr(type(provider), "supports_line_stream", False) is True
                    if use_line_stream:
                        stream_req = StreamingProviderRequest(
                            provider, goal, model_obs, history, turn_attachments,
                            self.events.draft.emit,
                        )
                        completed_subs = []
                        terminal = None
                        inspect_cmd = None
                        stream_failed_exc = None
                        last_sub = None
                        first_action_logged = False
                        try:
                            for kind, payload in stream_req.iter_items(self.control):
                                if kind == "say":
                                    self.events.draft.emit(payload)
                                    continue
                                if kind == "error":
                                    history.append(f"Line parser note: {payload}. Re-observe carefully.")
                                    stream_req.stop()
                                    break
                                cmd = payload
                                try:
                                    validate(cmd, self._resolve_window_obs(cmd, current))
                                except ValueError as exc:
                                    log.info("task_validation_rejected kind=%s error=%s", cmd.kind, str(exc)[:120])
                                    force_image = True
                                    history.append(f"Invalid action ({exc}). Observe again before acting.")
                                    stream_req.stop()
                                    break
                                if cmd.kind == "inspect":
                                    inspect_cmd = cmd
                                    stream_req.stop()
                                    break
                                if cmd.kind in ("done", "answer", "ask"):
                                    if not completed_subs or cmd.kind != "done":
                                        terminal = cmd
                                        stream_req.stop()
                                    break
                                if not first_action_logged:
                                    first_action_logged = True
                                    log.info("task_first_line_action step=%d kind=%s element_id=%d first_action_ms=%d",
                                             step + 1, cmd.kind, cmd.element_id,
                                             round((time.monotonic() - plan_started) * 1000))
                                step += 1
                                title = cmd.message or describe(cmd)
                                self.events.step.emit(step, title[:120], "pending", "Streaming action")
                                step_open = True
                                sig = (cmd.kind, cmd.x, cmd.y, cmd.x2, cmd.y2, cmd.element_id,
                                       cmd.window_id, cmd.text, cmd.key, cmd.app, cmd.amount)
                                if sig == unverified_action:
                                    terminal = ("question", "The previous action showed no clear change. Please review the window before retrying.")
                                    stream_req.stop()
                                    break
                                if recovery.repeated(sig):
                                    terminal = ("question", "The same action was proposed repeatedly. Check the window state and send a correction.")
                                    self.events.step.emit(step, title[:120], "failed", "Repeated action loop detected")
                                    stream_req.stop()
                                    break
                                if cmd.kind == "wait":
                                    self.control.sleep(max(0.05, min(2.0, (cmd.amount or 400) / 1000.0)))
                                    self.events.step.emit(step, title[:120], "completed", "Wait finished")
                                    history.append("Waited briefly.")
                                    continue
                                if requires_approval(cmd, self.settings.approval_mode,
                                                     self._resolve_window_obs(cmd, current),
                                                     task_approved=self.task_approved):
                                    self.events.step.emit(step, title[:120], "approval", "Waiting for your review")
                                    if not self.approve(cmd, current):
                                        outcome, message = "stopped", "The proposed action was declined."
                                        stream_req.stop()
                                        return
                                self.control.checkpoint()
                                gate_t = time.monotonic()
                                gate_ok, gate_msg = self._verify_action_gate(cmd, current, stream, is_first=(not completed_subs))
                                gate_ms += round((time.monotonic() - gate_t) * 1000)
                                if not gate_ok:
                                    need_ocr = True
                                    force_image = True
                                    history.append(gate_msg)
                                    self.events.event.emit(gate_msg[:120])
                                    stream_req.stop()
                                    break
                                exec_t = time.monotonic()
                                self.control.in_action = True
                                stream.set_busy(True)
                                try:
                                    self.events.phase.emit("Acting")
                                    self.events.step.emit(step, title[:120], "running", describe(cmd))
                                    action_started = True
                                    sub_obs = self._resolve_window_obs(cmd, current)
                                    new_hwnd = driver.execute(cmd, sub_obs)
                                    completed_subs.append(cmd)
                                    last_sub = cmd
                                    self.events.step.emit(step, title[:120], "completed", describe(cmd))
                                    step_open = False
                                    self.control.checkpoint()
                                    if cmd.kind == "minimize_window":
                                        self.events.event.emit("Window minimized · verified")
                                        outcome, message = "question", "The window was minimized. Select another window to continue."
                                        stream_req.stop()
                                        return
                                    hwnd = (new_hwnd if cmd.kind == "close_app" else new_hwnd or hwnd)
                                    if owns_stream:
                                        stream.set_target(hwnd)
                                    self.events.target.emit(hwnd)
                                finally:
                                    exec_ms += round((time.monotonic() - exec_t) * 1000)
                                    self.control.in_action = False
                                    self.control.reset_input()
                                    stream.set_busy(False)
                                if cmd.kind in ("open_app", "close_app", "switch_window", "maximize_window"):
                                    stream_req.stop()
                                    break
                                self.control.sleep(0.05)
                        except Exception as exc:
                            stream_failed_exc = exc
                        finally:
                            stream_req.stop()
                            self.events.draft.emit("")
                        if stream_failed_exc is not None:
                            self.control.check_active()
                            delay = provider_retry.next_delay(stream_failed_exc)
                            if delay is not None:
                                status = status_code(stream_failed_exc)
                                label = f"HTTP {status}" if status else type(stream_failed_exc).__name__
                                self.events.event.emit(
                                    f"Provider temporarily unavailable ({label}) · retry "
                                    f"{provider_retry.retries}/{provider_retry.retry_limit} in {delay:.1f}s")
                                history.append("A provider request failed transiently. Reassess the current screen and retry planning.")
                                self.events.phase.emit("Recovering")
                                provider_retry.wait(self.control, delay)
                                continue
                            raise stream_failed_exc
                        recovery.recovered()
                        provider_retry.recovered()
                        if inspect_cmd is not None and isinstance(getattr(frame, "image", None), Image.Image):
                            zoom_jpeg, region_norm = zoom_region_with_grid(
                                frame.image, inspect_cmd.x, inspect_cmd.y,
                                inspect_cmd.x2 or 260, inspect_cmd.y2 or 260,
                            )
                            inspect_attachments = [Attachment(
                                name=f"inspect_{region_norm[0]}_{region_norm[1]}",
                                text=(f"Zoomed region covering full-desktop coords "
                                      f"x={region_norm[0]}..{region_norm[2]}, y={region_norm[1]}..{region_norm[3]}. "
                                      "Read coordinates straight from the zoomed grid."),
                                jpeg=zoom_jpeg,
                            )]
                            history.append(f"Inspected region {region_norm}; zoomed image attached.")
                            force_image = True
                            continue
                        if isinstance(terminal, tuple):
                            outcome, message = terminal
                            return
                        if terminal is not None:
                            if terminal.kind == "ask" and used_text_first:
                                force_image = True
                                history.append("Model requested visual confirmation; re-observing with screen image.")
                                continue
                            if current.captured_at:
                                newest = stream.snapshot(after=time.monotonic(), control=self.control).observation(False)
                                if (newest.bounds != current.bounds or newest.hwnd != current.hwnd
                                        or difference(current.fingerprint, newest.fingerprint) > 0.025):
                                    history.append("The screen changed while planning. Reassess the latest view.")
                                    self.events.event.emit("Screen changed · replanning")
                                    continue
                            if terminal.kind != "ask" and unverified_action is not None:
                                outcome, message = "question", "The last action could not be verified. Review the window before continuing."
                                return
                            self.events.step.emit(step, (terminal.message or "Done")[:120],
                                                 "completed" if terminal.kind != "ask" else "pending", "")
                            outcome = "question" if terminal.kind == "ask" else "complete"
                            message = terminal.message
                            return
                        if not completed_subs:
                            force_image = True
                            continue
                        settle = 0.05 if last_sub and last_sub.kind in ("type", "key") else 0.12
                        self.control.sleep(settle)
                        foreground = int(windows.user.GetForegroundWindow() or 0)
                        if hwnd and foreground and foreground != hwnd:
                            if process_id(foreground) == process_id(hwnd) and windows.title_of(foreground):
                                hwnd = foreground
                                if owns_stream:
                                    stream.set_target(hwnd)
                                self.events.target.emit(hwnd)
                        changed, after_frame, verify_ms = self._settle_and_verify(
                            stream, current, completed_subs, last_sub,
                        )
                        reused_frame = after_frame if (changed and isinstance(getattr(after_frame, "image", None), Image.Image)) else None
                        unverified_action = None
                        if changed:
                            recovery.progress()
                        else:
                            need_ocr = True
                            force_image = True
                        result_label = "view changed" if changed else "no substantial visual change"
                        timings = getattr(provider, "last_timings", None) or {}
                        log.info("task_step_timings step=%d mode=stream batched=%d observe_ms=%d gate_ms=%d first_byte_ms=%s first_action_ms=%s response_ms=%s exec_ms=%d verify_ms=%d reused=%s changed=%s",
                                 step, len(completed_subs), observe_ms, gate_ms,
                                 timings.get("first_byte_ms", "-"), timings.get("first_action_ms", "-"),
                                 timings.get("response_ms", "-"), exec_ms, verify_ms,
                                 reused_frame is not None, changed)
                        if step_open:
                            self.events.step.emit(step, title[:120], "completed", "Action sent · " + result_label)
                        self.events.event.emit("Observed result · " + result_label)
                        executed_summary = " -> ".join(describe(s) for s in completed_subs[-5:])
                        history.append(f"Executed: {executed_summary} | {result_label}.")
                        continue

                    request = ProviderRequest(provider, goal, model_obs, history, turn_attachments,
                                              self.events.draft.emit)
                    try:
                        decision = request.wait(self.control)
                        recovery.recovered()
                        provider_retry.recovered()
                        timings = getattr(provider, "last_timings", None) or {}
                        log.info("task_step_decision step=%d kind=%s element_id=%d batched=%d text_only=%s observe_ms=%d first_byte_ms=%s response_ms=%s",
                                 step + 1, decision.kind, decision.element_id, len(getattr(decision, "steps", ()) or ()),
                                 used_text_first, observe_ms,
                                 timings.get("first_byte_ms", "-"),
                                 timings.get("response_ms", round((time.monotonic() - plan_started) * 1000)))
                    except ValidationError as exc:
                        self.control.check_active()
                        first_err = exc.errors()[0] if exc.errors() else {}
                        loc = ".".join(str(p) for p in first_err.get("loc", ())) or "decision"
                        err_msg = str(first_err.get("msg", "Invalid JSON decision"))[:140]
                        log.info("task_schema_retry loc=%s error=%s", loc, err_msg)
                        if not recovery.retry():
                            raise
                        history.append(
                            f"Previous response failed schema check ({loc}: {err_msg}). "
                            "Fix that field and reply with valid JSON only."
                        )
                        self.events.event.emit("Invalid response format · retrying")
                        continue
                    except Exception as exc:
                        self.control.check_active()
                        delay = provider_retry.next_delay(exc)
                        if delay is not None:
                            status = status_code(exc)
                            label = f"HTTP {status}" if status else type(exc).__name__
                            self.events.event.emit(
                                f"Provider temporarily unavailable ({label}) · retry "
                                f"{provider_retry.retries}/{provider_retry.retry_limit} in {delay:.1f}s")
                            history.append("A provider request failed transiently. Reassess the current screen and retry planning.")
                            self.events.phase.emit("Recovering")
                            provider_retry.wait(self.control, delay)
                            continue
                        raise
                    finally:
                        self.events.draft.emit("")
                    if used_text_first and decision.kind == "ask":
                        force_image = True
                        history.append("Model requested visual confirmation; re-observing with screen image.")
                        continue
                    self.control.checkpoint()
                    if self.aborted.is_set():
                        outcome, message = "stopped", "Task stopped."
                        return
                    if decision.kind in ("answer", "done", "highlight") and current.captured_at:
                        newest = stream.snapshot(after=time.monotonic(), control=self.control).observation(False)
                        if (newest.bounds != current.bounds or newest.hwnd != current.hwnd
                                or difference(current.fingerprint, newest.fingerprint) > 0.025):
                            step += 1
                            history.append("The screen changed while planning. Reassess the latest view.")
                            self.events.event.emit("Screen changed · replanning")
                            continue
                    exec_obs = self._resolve_window_obs(decision, current)
                    try:
                        sub_steps = decision.action_steps() if hasattr(decision, "action_steps") else [decision]
                        if not getattr(decision, "steps", None):
                            validate(decision, exec_obs)
                        elif len(decision.plan) > 8 or any(len(s) > 160 for s in decision.plan):
                            raise ValueError("The proposed plan is too long.")
                        for sub in sub_steps:
                            validate(sub, self._resolve_window_obs(sub, exec_obs))
                    except ValueError as exc:
                        log.info("task_validation_rejected kind=%s error=%s", decision.kind, str(exc)[:120])
                        force_image = True
                        if not recovery.retry():
                            raise
                        history.append(
                            f"Invalid action ({exc}). Choose a valid action, or use switch_window first.")
                        self.events.event.emit("Invalid action · observing again")
                        continue
                    current = exec_obs
                    step += 1
                    if decision.plan:
                        self.events.phase.emit("Planning")
                    self.events.plan.emit(decision.plan)
                    title = decision.message or describe(decision)
                    self.events.step.emit(step, title[:120], "pending", "Proposed action")
                    step_open = True
                    signature = (decision.kind, decision.x, decision.y, decision.x2, decision.y2,
                                 decision.element_id, decision.window_id, decision.text, decision.key,
                                 decision.app, decision.amount,
                                 tuple((s.kind, s.x, s.y, s.element_id, s.text, s.key) for s in getattr(decision, "steps", ()) or ()))
                    if signature == unverified_action:
                        outcome, message = "question", "The previous action showed no clear change. Please review the window before retrying."
                        return
                    if recovery.repeated(signature):
                        outcome, message = "question", "The same action was proposed repeatedly. Check the window state and send a correction."
                        self.events.step.emit(step, title[:120], "failed", "Repeated action loop detected")
                        return
                    self.events.event.emit("Proposed · " + (decision.message or describe(decision)))
                    if decision.kind in ("answer", "done", "ask"):
                        if decision.kind != "ask" and unverified_action is not None:
                            outcome, message = "question", "The last action could not be verified. Review the window before continuing."
                            return
                        self.events.step.emit(step, title[:120], "completed" if decision.kind != "ask" else "pending", "")
                        outcome = "question" if decision.kind == "ask" else "complete"
                        message = decision.message
                        return
                    if decision.kind == "highlight":
                        if decision.annotations:
                            marks = []
                            for mark in decision.annotations:
                                x, y = current.bounds.point(mark.x, mark.y)
                                x2, y2 = current.bounds.point(mark.x2, mark.y2)
                                marks.append((x, y, x2, y2, mark.label, mark.style, mark.color, mark.number))
                            self.events.guidance.emit(marks)
                        else:
                            x, y = current.bounds.point(decision.x, decision.y)
                            x2, y2 = current.bounds.point(decision.x2, decision.y2)
                            self.events.highlight.emit(x, y, x2, y2, decision.message, decision.annotation_style)
                        self.events.step.emit(step, title[:120], "completed", "Guidance displayed")
                        outcome, message = "complete", decision.message
                        return
                    if decision.kind == "inspect":
                        if isinstance(getattr(frame, "image", None), Image.Image):
                            zoom_jpeg, region_norm = zoom_region_with_grid(
                                frame.image, decision.x, decision.y,
                                decision.x2 or 260, decision.y2 or 260,
                            )
                            inspect_attachments = [Attachment(
                                name=f"inspect_{region_norm[0]}_{region_norm[1]}",
                                text=(f"Zoomed region covering full-desktop coords "
                                      f"x={region_norm[0]}..{region_norm[2]}, y={region_norm[1]}..{region_norm[3]}. "
                                      "Read coordinates straight from the zoomed grid."),
                                jpeg=zoom_jpeg,
                            )]
                            history.append(f"Inspected region {region_norm}; zoomed image attached.")
                            force_image = True
                            self.events.step.emit(step, title[:120], "completed", "Zoomed region captured")
                        else:
                            history.append("Inspect requested without image; re-observing with image.")
                            force_image = True
                        continue
                    if decision.kind == "wait":
                        self.control.sleep(1)
                        self.events.step.emit(step, title[:120], "completed", "Wait finished")
                        history.append("Waited one second.")
                        continue
                    for sub in sub_steps:
                        sub_obs = self._resolve_window_obs(sub, current)
                        if requires_approval(sub, self.settings.approval_mode, sub_obs,
                                             task_approved=self.task_approved):
                            self.events.step.emit(step, title[:120], "approval", "Waiting for your review")
                            if not self.approve(sub, sub_obs):
                                outcome, message = "stopped", "The proposed action was declined."
                                return
                    self.control.checkpoint()
                    gate_started = time.monotonic()
                    first_sub = sub_steps[0]
                    gate_ok, gate_msg = self._verify_action_gate(first_sub, current, stream, is_first=True)
                    gate_ms = round((time.monotonic() - gate_started) * 1000)
                    if not gate_ok:
                        need_ocr = True
                        force_image = True
                        history.append(gate_msg)
                        self.events.event.emit(gate_msg[:120])
                        continue
                    def guard(action, observation):
                        newest = stream.snapshot(after=time.monotonic() - 0.35, control=self.control)
                        x, y = self.target_point(action, observation)
                        if (newest.bounds != observation.bounds or
                                region_difference(observation.fingerprint, newest.fingerprint, x, y) > 0.18):
                            raise StaleObservation("The target changed during movement.")
                    driver.guard = guard
                    self.control.in_action = True
                    stream.set_busy(True)
                    exec_started = time.monotonic()
                    last_sub = first_sub
                    completed_subs = []
                    batch_halted = ""
                    try:
                        self.events.phase.emit("Acting")
                        self.events.step.emit(step, title[:120], "running", describe(decision))
                        action_started = True
                        for sub_idx, sub in enumerate(sub_steps):
                            if self.aborted.is_set():
                                outcome, message = "stopped", "Task stopped."
                                return
                            sub_obs = self._resolve_window_obs(sub, current)
                            if sub_idx > 0:
                                self.control.sleep(0.06)
                                self.control.checkpoint()
                                if sub.kind in ("click", "double_click", "right_click") and sub.element_id >= 0:
                                    el = sub_obs.elements[sub.element_id]
                                    live_el = element_at_point(el["x"], el["y"])
                                    batch_gate = verify_click_target(
                                        expected_name=str(el.get("name", "")),
                                        actual_element=live_el,
                                    )
                                    if not batch_gate.ok:
                                        batch_halted = f"Stopped batch before sub-step {sub_idx + 1} ({batch_gate.reason})."
                                        break
                            new_hwnd = driver.execute(sub, sub_obs)
                            completed_subs.append(sub)
                            last_sub = sub
                            self.control.checkpoint()
                            if sub.kind == "minimize_window":
                                self.events.event.emit("Window minimized · verified")
                                outcome, message = "question", "The window was minimized. Select another window to continue."
                                return
                            hwnd = (new_hwnd if sub.kind == "close_app" else new_hwnd or hwnd)
                            if owns_stream:
                                stream.set_target(hwnd)
                            self.events.target.emit(hwnd)
                        settle = 0.06 if last_sub.kind in ("type", "key") else 0.12
                        self.control.sleep(settle)
                    finally:
                        exec_ms = round((time.monotonic() - exec_started) * 1000)
                        self.control.in_action = False
                        self.control.reset_input()
                        stream.set_busy(False)
                    foreground = int(windows.user.GetForegroundWindow() or 0)
                    if hwnd and foreground and foreground != hwnd:
                        if process_id(foreground) == process_id(hwnd) and windows.title_of(foreground):
                            hwnd = foreground
                            if owns_stream:
                                stream.set_target(hwnd)
                            self.events.target.emit(hwnd)
                    verify_started = time.monotonic()
                    after_frame = stream.snapshot(after=time.monotonic(), control=self.control)
                    after = after_frame.observation(False)
                    has_type = any(s.kind == "type" for s in completed_subs)
                    changed = (visually_changed(current.fingerprint, after.fingerprint)
                               or (has_type and scene_changed(current.fingerprint, after.fingerprint))
                               or current.hwnd != after.hwnd)
                    if (not changed and last_sub.kind != "wait"
                            and isinstance(getattr(after_frame, "image", None), Image.Image)):
                        # Wait briefly up to max 0.30s for UI/browser paint to settle rather
                        # than burning a fixed delay on every fast action.
                        deadline = time.monotonic() + 0.24
                        while time.monotonic() < deadline:
                            self.control.sleep(0.08)
                            probe_frame = stream.snapshot(after=time.monotonic() - 0.02, control=self.control)
                            probe = probe_frame.observation(False)
                            if (visually_changed(current.fingerprint, probe.fingerprint)
                                    or (has_type and scene_changed(current.fingerprint, probe.fingerprint))
                                    or current.hwnd != probe.hwnd):
                                after_frame, after = probe_frame, probe
                                changed = True
                                break
                    verify_ms = round((time.monotonic() - verify_started) * 1000)
                    self.events.phase.emit("Verifying")
                    unverified_action = None if (changed or batch_halted) else signature
                    if changed:
                        recovery.progress()
                        if isinstance(getattr(after_frame, "image", None), Image.Image):
                            reused_frame = after_frame
                    else:
                        need_ocr = True
                        force_image = True
                    result = "view changed" if changed else "no substantial visual change"
                    log.info("task_step_timings step=%d batched=%d observe_ms=%d gate_ms=%d exec_ms=%d verify_ms=%d reused=%s changed=%s",
                             step, len(completed_subs), observe_ms, gate_ms, exec_ms, verify_ms,
                             reused_frame is not None, changed)
                    self.events.step.emit(step, title[:120], "completed", "Action sent · " + result)
                    self.events.event.emit("Observed result · " + result)
                    self.control.checkpoint()
                    if len(completed_subs) == 1 and verified_notepad_result(simple_command, completed_subs[0], hwnd):
                        outcome, message = "complete", "Typed the requested text in Notepad. The document is unsaved."
                        return
                    if (changed and not batch_halted
                            and goal.lstrip().startswith("Single step only:")
                            and any(s.kind in ("click", "double_click", "right_click", "type") for s in completed_subs)):
                        outcome, message = "complete", "Completed."
                        return
                    executed_summary = " -> ".join(describe(s) for s in completed_subs[-5:])
                    note = f"; {batch_halted}" if batch_halted else ""
                    history.append(f"Executed: {executed_summary} | {result}{note}.")
                except ReplanRequested:
                    if self.aborted.is_set():
                        if step_open:
                            self.events.step.emit(step, title[:120], "cancelled", "Cancelled")
                        outcome, message = "stopped", "Task stopped."
                        return
                    if step_open:
                        self.events.step.emit(step, title[:120], "cancelled", "Superseded by correction")
                    if action_started:
                        history.append("The previous action may have partially completed. Observe again.")
                    self.events.draft.emit("")
                    self.events.event.emit("Correction received · replanning")
                    unverified_action = None
                except ActionInterrupted:
                    if step_open:
                        self.events.step.emit(step, title[:120], "cancelled", "Paused by user")
                    self.events.draft.emit("")
                    history.append("The user paused the action. Observe again before continuing.")
                except StaleObservation:
                    if not recovery.retry():
                        outcome, message = "question", "The target kept changing. Review the window and send a correction before retrying."
                        return
                    self.events.event.emit(f"Target changed · recovery {recovery.retries}/{recovery.retry_limit}")
                    history.append("The target changed. Observe again before retrying.")
                    self.events.event.emit("Target changed · observing again")
            outcome, message = "stopped", "Step limit reached. Review the result before continuing."
        except Cancelled:
            outcome, message = "stopped", "Task stopped."
        except ActionInterrupted:
            outcome, message = "question", "The local step was interrupted. Check the open window before retrying."
        except ReplanRequested:
            self.steering.drain()
            outcome, message = "question", "The instruction changed. Send the updated request again. Completed steps remain open."
        except WindowUnavailable as exc:
            self.events.target_lost.emit(hwnd)
            outcome, message = "question", str(exc) + " Select an open window or Desktop and send the task again."
        except WindowFocusUnavailable as exc:
            outcome, message = "question", str(exc)
        except Exception as exc:
            if (type(exc).__module__.startswith(("openai", "httpx", "httpcore")) or
                    status_code(exc) is not None or
                    isinstance(exc, (TimeoutError, httpx.TransportError))):
                outcome, message = "error", provider_error_message(exc)
            else:
                outcome, message = "error", f"{type(exc).__name__}: {exc}"
        finally:
            # Task permission never carries over to the next run, including
            # cancellation and every early-return path.
            self.task_approved = False
            if self.aborted.is_set():
                self.steering.drain()
            if monitor and owns_monitor:
                monitor.stop()
            if stream and owns_stream:
                stream.stop()
            if stream:
                measurements = stream.measurements()
                if isinstance(measurements, dict):
                    self.events.event.emit("Observation metrics · " + ", ".join(
                        f"{key}={value:.2f}" if isinstance(value, float) else f"{key}={value}"
                        for key, value in measurements.items()))
            if owns_provider and provider and hasattr(provider, "close"):
                try:
                    provider.close()
                except Exception:
                    pass
            if step and title and outcome in ("error", "stopped"):
                self.events.step.emit(step, title[:120], "failed" if outcome == "error" else "cancelled", message)
            log.info("task_run_finished outcome=%s steps=%d elapsed_ms=%d message=%s",
                     outcome, step, round((time.monotonic() - run_started) * 1000) if "run_started" in locals() else 0,
                     str(message)[:160])
            self.events.phase.emit("Ready" if outcome == "complete" else "Error" if outcome == "error" else "Stopped")
            self.events.finished.emit(outcome, message)

    def _verify_action_gate(self, sub, current, stream, *, is_first=True):
        if sub.kind == "open_app":
            return True, ""
        fresh = stream.snapshot(after=time.monotonic() if is_first else time.monotonic() - 0.1,
                                control=self.control)
        if sub.kind in ("click", "double_click", "right_click", "move", "scroll", "drag"):
            x, y = self.target_point(sub, current)
            expected_name = ""
            actual_el = None
            if sub.kind in ("click", "double_click", "right_click") and sub.element_id >= 0:
                el = current.elements[sub.element_id]
                expected_name = str(el.get("name", ""))
                if el.get("source") == "dom" and expected_name:
                    dom_live = SHARED_BRIDGE.current_elements(bounds=fresh.bounds)
                    dom_hit = any(
                        labels_match(expected_name, item.get("name", ""))
                        and abs(int(item.get("x", 0)) - int(el["x"])) <= 45
                        and abs(int(item.get("y", 0)) - int(el["y"])) <= 45
                        for item in dom_live
                    )
                    if dom_hit:
                        actual_el = {"name": expected_name, "names": [expected_name]}
                if actual_el is None:
                    actual_el = element_at_point(el["x"], el["y"])
                # Chromium UIA ElementFromPoint sometimes stops at the Document/Pane
                # wrapper or site brand label (e.g. "YouTube") instead of the inner
                # search box or card. If pixels did not shift, allow the click.
                if (isinstance(actual_el, dict)
                        and expected_name
                        and (str(actual_el.get("type", "")) in {"Document", "Pane", "Window", "Group"}
                             or str(actual_el.get("name", "")).strip().casefold() in {"youtube", "google", "new tab", "علامة تبويب جديدة"})
                        and region_difference(current.fingerprint, fresh.fingerprint, x, y) <= 0.08):
                    actual_el = {"name": expected_name, "names": [expected_name]}
            gate = verify_click_target(
                before_fingerprint=current.fingerprint if is_first else b"",
                latest_fingerprint=fresh.fingerprint if is_first else b"",
                target_xy=(x, y) if is_first else None,
                expected_name=expected_name,
                actual_element=actual_el,
                region_threshold=0.35 if expected_name else 0.18,
            )
            if not gate.ok:
                log.info("task_gate_rejected reason=%s detail=%s", gate.reason, gate.detail[:120])
                return False, f"Pre-click gate rejected ({gate.reason}): {gate.detail} Re-observe before clicking."
        if is_first and fresh.bounds != current.bounds:
            return False, "The window changed before the action. No action was taken."
        return True, ""

    def _settle_and_verify(self, stream, current, completed_subs, last_sub):
        verify_started = time.monotonic()
        after_frame = stream.snapshot(after=time.monotonic(), control=self.control)
        after = after_frame.observation(False)
        has_type = any(s.kind == "type" for s in completed_subs)
        changed = (visually_changed(current.fingerprint, after.fingerprint)
                   or (has_type and scene_changed(current.fingerprint, after.fingerprint))
                   or current.hwnd != after.hwnd)
        if (not changed and last_sub and last_sub.kind != "wait"
                and isinstance(getattr(after_frame, "image", None), Image.Image)):
            deadline = time.monotonic() + 0.24
            while time.monotonic() < deadline:
                self.control.sleep(0.08)
                probe_frame = stream.snapshot(after=time.monotonic() - 0.02, control=self.control)
                probe = probe_frame.observation(False)
                if (visually_changed(current.fingerprint, probe.fingerprint)
                        or (has_type and scene_changed(current.fingerprint, probe.fingerprint))
                        or current.hwnd != probe.hwnd):
                    after_frame, after = probe_frame, probe
                    changed = True
                    break
        verify_ms = round((time.monotonic() - verify_started) * 1000)
        return changed, after_frame, verify_ms

    @staticmethod
    def _resolve_window_obs(decision, observation):
        if decision.kind in ("minimize_window", "maximize_window") and not observation.hwnd:
            resolved_hwnd = 0
            if 0 <= decision.window_id < len(observation.windows):
                resolved_hwnd = observation.windows[decision.window_id]["hwnd"]
            else:
                fg = int(windows.user.GetForegroundWindow() or 0)
                if (fg and process_id(fg) != os.getpid() and windows.window_available(fg)
                        and windows.title_of(fg)):
                    resolved_hwnd = fg
            if resolved_hwnd:
                updated = copy.copy(observation)
                updated.hwnd = resolved_hwnd
                updated.title = windows.title_of(resolved_hwnd) or observation.title
                return updated
        return observation

    @staticmethod
    def target_point(decision, observation):
        if decision.element_id >= 0:
            item = observation.elements[decision.element_id]
            return (round((item["x"] - observation.bounds.left) * 1000 / observation.bounds.width),
                    round((item["y"] - observation.bounds.top) * 1000 / observation.bounds.height))
        return decision.x, decision.y
