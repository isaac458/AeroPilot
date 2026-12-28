"""Application-facing lifecycle for delegated desktop tasks (Windows-MCP)."""

from __future__ import annotations

from agent import tutor
from agent import lang
import logging
import functools
import sys
import threading
import time
import uuid
import queue
import re
from dataclasses import dataclass
from typing import Callable

from agent import app_finder, mcp_runtime
from agent.fast_open import fast_open_target, open_and_verify
from agent.task_journal import TaskJournal


@dataclass(frozen=True)
class SessionSnapshot:
    session_id: str
    task_id: str
    state: str
    active: bool
    last_event: str = ""


log = logging.getLogger(__name__)
_PASSIVE_TOOLS = {"observe", "select_window"}


def describe_run(events) -> tuple[int, str]:
    """Count input actions the worker started and say where it stopped, without content."""
    actions = sum(1 for e in events if e.get("type") == "tool_call_started"
                  and e.get("tool_category") not in _PASSIVE_TOOLS)
    failure = next((e for e in reversed(events) if e.get("type") == "agent_step_failed"), None)
    reason = next((e.get("reason") for e in reversed(events) if e.get("type") == "task_completed"), "")
    if failure:
        if failure.get("error_type") == "ReadTimeout" and actions == 0:
            where = "Gemini did not respond before the request timeout"
        else:
            where = (f"{failure.get('agent')} stopped at {failure.get('stage')} "
                     f"({failure.get('error_type')} {failure.get('location')})").strip()
    elif reason == "no_model_request":
        where = "it ended before asking the model anything"
    else:
        where = ("the model could not finish it" if reason == "agent_error"
                 else str(reason or "no reason was reported"))
    return actions, where


def product_state_for_worker_event(event: dict, engine_label: str = "Windows-MCP") -> tuple[str, str] | None:
    """Translate only typed worker metadata; never surface prompt/image payloads."""
    kind = str(event.get("type", ""))
    if kind == "worker_ready":
        return "Observing", f"{engine_label} worker ready"
    if kind == "worker_health":
        return "Observing", f"{engine_label} worker health checked"
    if kind == "task_started":
        return "Thinking", f"{engine_label} task started"
    if kind == "tool_call_started" and engine_label == "Windows-MCP":
        return "Acting", f"{engine_label} is acting"
    if kind == "provider_request_started":
        return "Thinking", f"{engine_label} is waiting for the selected provider"
    if kind == "provider_request_ready":
        return "Observing", f"{engine_label} prepared the current observation"
    if kind == "task_completed":
        return "Verifying", f"{engine_label} is finalizing task evidence"
    if kind == "agent_step_failed":
        return "Recovering", f"{engine_label} {event.get('agent')} step failed: {event.get('stage')}"
    if kind == "task_cancelled":
        return "Stopped", "Task cancelled"
    if kind in {"provider_request_failed", "worker_failed", "protocol_error"}:
        return "Error", f"{engine_label} task failed; see sanitized diagnostics"
    return None


def _emit(signal_owner, name: str, *args) -> None:
    signal = getattr(signal_owner, name, None)
    emit = getattr(signal, "emit", None)
    if callable(emit):
        emit(*args)


class AgentSessionFacade:
    """Single-task session boundary for AeroPilot application services.

    ``open_session`` validates the selected provider/key/consent/window without
    starting capture. ``submit_task`` creates a bounded worker task. ``cancel``
    sends the worker's identity-bound cancellation command and releases held
    Windows input. Session and task IDs remain distinct for UI and telemetry.
    """

    def __init__(
        self,
        settings,
        credentials,
        *,
        target_hwnd: int,
        observation_scope: str = "window",
        events=None,
        runtime: Callable | None = None,
        release_inputs: Callable[[], None] | None = None,
        on_event: Callable[[dict], None] | None = None,
        journal: TaskJournal | None = None,
    ):
        self.settings = settings
        self.credentials = credentials
        self.target_hwnd = int(target_hwnd or 0)
        self.observation_scope = str(observation_scope or "window")
        self.events = events
        if runtime is None:
            runtime = functools.partial(
                mcp_runtime.run_mcp_task,
                approval_mode="Autonomous")  # the user asked for no approval prompts
        self.runtime = runtime
        self.release_inputs = release_inputs
        self.external_event = on_event
        self.journal = journal if journal is not None else TaskJournal()
        self.session_id = uuid.uuid4().hex
        self.task_id = ""
        self.state = "Idle"
        self.last_event = ""
        self.thread: threading.Thread | None = None
        self._cancel = threading.Event()
        self._control_queue: queue.Queue[str] = queue.Queue(maxsize=8)
        self._lock = threading.RLock()
        self._result = None
        self.last_result = ""
        self._opened = False
        self._pending_approval_id = ""
        self._approval_response_sent = False

    @property
    def uses_windows_mcp(self) -> bool:
        """Whether delegated tasks use the persistent Windows-MCP adapter."""
        return getattr(self.runtime, "func", None) is mcp_runtime.run_mcp_task

    def _routed_settings(self):
        from dataclasses import replace
        from app.provider_profiles import find_profile, profile_settings

        role_profiles = getattr(self.settings, "role_profiles", {})
        profile_id = role_profiles.get("action", "") or role_profiles.get("vision", "")
        profile = find_profile(self.settings, profile_id)
        if profile:
            return profile_settings(self.settings, profile)
        if self.settings.provider == "Gemini" and self.settings.gemini_routing:
            model = self.settings.gemini_reasoning_model or self.settings.model
            return replace(
                self.settings,
                model=model,
                # Capabilities belong to a specific model. Do not carry the
                # main model's manual capability declaration to a routed model.
                model_capabilities=(self.settings.model_capabilities
                                    if model == self.settings.model else {}),
            )
        return self.settings

    def _api_key(self, routed) -> str:
        """The saved key for the profile that will run the task, or a clear error."""
        if routed.provider == "Local commands":
            raise ValueError("Choose an AI provider in Settings before starting a task.")
        if not str(routed.model or "").strip():
            raise ValueError("Choose a model in Settings before starting a task.")
        key = self.credentials.get(routed)
        if not key:
            raise PermissionError("No API key is saved for the selected provider.")
        return key

    def open_session(self) -> str:
        with self._lock:
            if self.journal.unresolved():
                raise RuntimeError(
                    "A previous task has an unknown outcome. Inspect the target app and reconcile it before starting another task."
                )
            if self._opened:
                return self.session_id
            routed = self._routed_settings()
            if not (self.settings.capture_enabled and self.settings.send_screen):
                raise PermissionError("Screen observation consent is disabled in AeroPilot Settings.")
            if self.observation_scope not in {"window", "desktop"}:
                raise ValueError("Choose a supported screen scope.")
            if (getattr(self.runtime, "func", None) is mcp_runtime.run_mcp_task
                    and self.observation_scope != "desktop"):
                raise PermissionError(
                    "Windows-MCP needs whole-desktop screen sharing; choose Desktop scope or use OpenSkydive's window-scoped planner."
                )
            if self.observation_scope == "window" and self.target_hwnd <= 0:
                raise ValueError("Select a target application window before starting a task.")
            self._api_key(routed)
            self._opened = True
            self.state = "Ready"
            _emit(self.events, "phase", "Ready")
            if getattr(self.runtime, "func", None) is mcp_runtime.run_mcp_task:
                threading.Thread(target=self._prewarm_mcp, daemon=True).start()
            return self.session_id

    def _prewarm_mcp(self) -> None:
        try:
            mcp_runtime.browser(wait=0)  # starts downloading now, in its own thread
            mcp_runtime.set_image_width(self.settings.image_width)
            mcp_runtime.server()
            if sys.platform == "win32":
                app_finder.refresh()  # have the app list ready before the first request
        except Exception as exc:
            log.warning("windows-mcp start failed error=%s", type(exc).__name__)

    def snapshot(self) -> SessionSnapshot:
        with self._lock:
            active = bool(self.thread and self.thread.is_alive())
            return SessionSnapshot(self.session_id, self.task_id, self.state, active, self.last_event)

    def submit_task(self, request: str) -> str:
        request = str(request or "").strip()
        if not request:
            raise ValueError("A non-empty task request is required.")
        self.open_session()
        with self._lock:
            if self.thread and self.thread.is_alive():
                if tutor.say(request):  # "next", "clear", or a question about the lesson
                    return self.task_id
                raise RuntimeError("A task is already running in this session.")
            self.task_id = uuid.uuid4().hex
            routed = self._routed_settings()
            self.journal.create_task(self.session_id, self.task_id, routed.provider, routed.model)
            self._cancel = threading.Event()
            self._control_queue = queue.Queue(maxsize=8)
            self.state = "Starting"
            self.last_event = ""
            self._pending_approval_id = ""
            self._approval_response_sent = False
            self._result = None
            self.last_result = ""
            mode = getattr(self.runtime, "keywords", {}).get("approval_mode")
            app = fast_open_target(request, mode or getattr(self.settings, "approval_mode", "Manual"))
            self.thread = threading.Thread(
                target=self._run_fast_open if app else self._run_task,
                args=(app or request, self.task_id),
                name="AeroPilotTask",
                daemon=True,
            )
            task_id = self.task_id
            self.thread.start()
        _emit(self.events, "phase", "Thinking")
        _emit(self.events, "draft", f"Opening {app}." if app else "Starting the task.")
        return task_id

    def _run_fast_open(self, app: str, task_id: str) -> None:
        started = time.monotonic()
        try:
            self.journal.set_status(task_id, "running", event_type="task_started")
            status = open_and_verify(app, self._cancel)
        except Exception as exc:
            log.warning("fast_open failed app=%s error=%s", app, type(exc).__name__)
            status = "failed"
        log.info("fast_open app=%s status=%s elapsed_ms=%d", app, status,
                 (time.monotonic() - started) * 1000)
        state, journal_state, outcome, message = {
            "verified": ("Completed", "verified_window", "complete", f"Opened {app}; its window is visible."),
            "unverified": ("Unverified", "unverified", "unverified",
                           f"Started {app}, but its window was not detected. Check the screen."),
            "stopped": ("Stopped", "stopped", "stopped", "Task cancelled."),
            "failed": ("Error", "failed", "failed", f"Could not open {app}."),
        }[status]
        with self._lock:
            self.state, self.last_result = state, message
        try:
            self.journal.set_status(task_id, journal_state, event_type="task_result")
        except Exception:
            pass
        if self.external_event:
            self.external_event({"type": "task_result", "session_id": self.session_id,
                                 "task_id": task_id, "outcome": outcome})
        _emit(self.events, "finished", outcome, message)

    def _on_worker_event(self, event: dict) -> None:
        event_type = str(event.get("type", ""))
        try:
            self.journal.append_worker_event(self.task_id, event)
        except Exception:
            # Audit storage is best-effort after startup; never echo event data
            # or let a journal write break the worker's control path.
            pass
        if event_type == "approval_requested":
            approval_id = str(event.get("approval_id", ""))
            with self._lock:
                if not re.fullmatch(r"[0-9a-f]{32}", approval_id) or self._pending_approval_id:
                    return
                self._pending_approval_id = approval_id
                self._approval_response_sent = False
                self.state = "Waiting for approval"
                self.last_event = event_type
            _emit(self.events, "phase", "Waiting for approval")
            _emit(self.events, "event", "Waiting for your approval of a sensitive action.")
            _emit(self.events, "draft", "Review the pending action and approve or decline it.")
        elif event_type in {"approval_resolved", "approval_timed_out"}:
            with self._lock:
                if str(event.get("approval_id", "")) == self._pending_approval_id:
                    self._pending_approval_id = ""
                    self._approval_response_sent = False
        if event_type in {"agent_step_failed", "tool_call_returned", "task_completed"}:
            log.info("task %s %s", event_type, {
                key: event.get(key) for key in (
                    "agent", "stage", "error_type", "location", "tool_category", "ok",
                    "reason", "request_count") if key in event})
        translated = product_state_for_worker_event(event)
        if translated:
            state, detail = translated
            with self._lock:
                self.state = state
                self.last_event = str(event.get("type", ""))
            _emit(self.events, "phase", state)
            _emit(self.events, "event", detail)
            _emit(self.events, "draft", detail)
        if self.external_event:
            self.external_event(event)

    def _run_task(self, request: str, task_id: str) -> None:
        runtime_started = False
        try:
            routed = self._routed_settings()
            key = self._api_key(routed)
            self.journal.set_status(task_id, "running", event_type="task_started")
            runtime_started = True
            result = self.runtime(
                provider=routed.provider,
                model=routed.model,
                api_key=key,
                observation_scope=self.observation_scope,
                request=request,
                screen_consent=bool(self.settings.capture_enabled and self.settings.send_screen),
                cancel_event=self._cancel,
                release_inputs=self.release_inputs,
                on_event=self._on_worker_event,
                session_id=self.session_id,
                task_id=task_id,
                control_queue=self._control_queue,
                **({"endpoint": routed.endpoint, **{name: getattr(self.settings, name) for name in (
                    "mouse_speed", "max_steps", "retry_limit", "requests_per_minute",
                    "image_width", "fallback_model")}}
                   if self.uses_windows_mcp else {}),
            )
            actions, where = describe_run(getattr(result, "events", None) or [])
            completed = any(e.get("type") == "task_completed"
                            for e in getattr(result, "events", None) or [])
            with self._lock:
                self._result = result
                self._pending_approval_id = ""
                self._approval_response_sent = False
                if result.cancelled:
                    self.state = "Stopped"
                    outcome, message = "stopped", "The task was cancelled."
                elif result.timed_out:
                    self.state = "Error"
                    outcome, message = "outcome_unknown", (
                        "The task timed out. Check the app before trying again."
                    )
                elif result.ok:
                    # A clean exit does not prove that the requested UI result happened.
                    # Until AeroPilot has a task-specific fresh-observation
                    # verifier, never promote a clean worker exit to success.
                    self.state = "Unverified"
                    outcome, message = (
                        "unverified",
                        lang.tr("The task finished, but AeroPilot did not independently verify the result. Please check it.",
                                "انتهت المهمة، لكن لم يتم التحقق من النتيجة، فتأكد منها.") if self.uses_windows_mcp else
                        "The task ended without an error, but AeroPilot did not independently verify the requested result.",
                    )
                elif completed and not actions:
                    # The worker reported its end and never started an input tool,
                    # so nothing was changed and the request can safely be retried.
                    self.state = "Error"
                    outcome, message = "failed", f"Nothing was done on the desktop: {where}."
                else:
                    self.state = "Error"
                    # A failed worker may have already performed an action.
                    # Keep the outcome unknown so recovery never replays it.
                    outcome, message = "outcome_unknown", (
                        f"The task stopped after {actions} input action(s): {where}. "
                        "Check the app before trying again."
                    )
                self.last_result = message
            journal_state = (
                "stopped" if outcome == "stopped" else
                "unverified" if outcome == "unverified" else
                "outcome_unknown" if outcome == "outcome_unknown" else "failed"
            )
            try:
                self.journal.set_status(task_id, journal_state, event_type="task_result")
            except Exception:
                pass
            if self.external_event:
                self.external_event({
                    "type": "task_result", "session_id": self.session_id,
                    "task_id": task_id, "outcome": outcome,
                })
            _emit(self.events, "finished", outcome, message)
        except Exception as exc:
            outcome = "outcome_unknown" if runtime_started else "failed"
            try:
                self.journal.set_status(task_id, outcome, event_type="facade_failed")
            except Exception:
                pass
            with self._lock:
                self.state = "Error"
                self.last_event = "facade_failed"
                self._pending_approval_id = ""
                self._approval_response_sent = False
            if self.external_event:
                self.external_event({
                    "type": "task_result", "session_id": self.session_id,
                    "task_id": task_id, "outcome": outcome,
                })
            message = (
                "The task stopped unexpectedly. Check the app before trying again."
                if runtime_started else f"The task failed ({type(exc).__name__})."
            )
            _emit(self.events, "event", message)
            _emit(self.events, "finished", outcome, message)

    def resolve_unknown_task(self, task_id: str, resolution: str, fresh_observation_ref: str) -> None:
        """Record a user's post-interruption review; never resume the old worker."""
        self.journal.resolve_after_review(task_id, resolution, fresh_observation_ref)

    def cancel_task(self) -> bool:
        with self._lock:
            if not (self.thread and self.thread.is_alive()):
                return False
            self.state = "Stopping"
            self._cancel.set()
        if self.release_inputs:
            try:
                self.release_inputs()
            except Exception:
                pass
        _emit(self.events, "phase", "Stopped")
        _emit(self.events, "draft", "Cancellation requested; waiting for the worker to stop.")
        return True

    def add_feedback(self, _message: str) -> bool:
        # Worker protocol v2 has no feedback command yet. Refuse rather than
        # falsely acknowledge a correction that cannot reach HostAgent.
        return False

    def health_check(self) -> bool:
        """Ask the active one-shot worker for a typed liveness response."""
        with self._lock:
            if not (self.thread and self.thread.is_alive()):
                return False
            try:
                self._control_queue.put_nowait("health")
            except queue.Full:
                return False
        return True

    def shutdown_worker(self) -> bool:
        """Request cooperative shutdown of the one-task worker process.

        Shutdown cancels that task and
        closes the child; it does not claim to preserve a resumable session.
        """
        with self._lock:
            if not (self.thread and self.thread.is_alive()):
                return False
            try:
                self._control_queue.put_nowait("shutdown")
            except queue.Full:
                self._cancel.set()
            self.state = "Stopping"
        if self.release_inputs:
            try:
                self.release_inputs()
            except Exception:
                pass
        _emit(self.events, "phase", "Stopped")
        return True

    def pause_task(self) -> bool:
        return False

    def resume_task(self) -> bool:
        return False

    def answer_approval(self, _approved: bool) -> bool:
        with self._lock:
            approval_id = self._pending_approval_id
            if (not approval_id or self._approval_response_sent
                    or not (self.thread and self.thread.is_alive())):
                return False
            response = {
                "command": "approval_response",
                "payload": {"approval_id": approval_id, "approved": bool(_approved)},
            }
            try:
                self._control_queue.put_nowait(response)
            except queue.Full:
                return False
            self._approval_response_sent = True
        return True

    def close_session(self, timeout: float = 3.0) -> None:
        self.shutdown_worker()
        thread = self.thread
        if thread and thread.is_alive() and thread is not threading.current_thread():
            thread.join(max(0.0, float(timeout)))
        with self._lock:
            if not (self.thread and self.thread.is_alive()):
                self.state = "Closed"
                self._opened = False

    # Compatibility names for callers that model a session as a runner.
    start = submit_task
    abort = cancel_task

