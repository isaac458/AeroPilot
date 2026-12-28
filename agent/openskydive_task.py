"""OpenSkydive Brain adapter for AeroPilot's Windows task host.

OpenSkydive owns planning, command parsing, feedback/replanning, visual
completion checks and input-event execution. AeroPilot supplies the selected
provider profile and secure credential, its Windows capture, and its approval,
consent, Control and application-discovery host adapters.
"""

from __future__ import annotations

import asyncio
import logging
import re
import threading
import time
from dataclasses import replace

from vendor.openskydive.openskydive.act.events import HeldState
from vendor.openskydive.openskydive.brain.loop import Brain, BrainConfig
from vendor.openskydive.openskydive.clock import SessionClock
from vendor.openskydive.openskydive.decide.structured import StructuredDecider
from vendor.openskydive.openskydive.providers import get_provider
from vendor.openskydive.openskydive.safety.gate import SafetyGate
from vendor.openskydive.openskydive.tasks import TaskStore
from vendor.openskydive.openskydive.types import Frame
from vendor.openskydive.openskydive.act.executor import ExecResult

from computer.capture import jpeg_bytes
from computer import windows as win
from agent.task_diagnostics import emit as diagnostic
from agent.openskydive_bridge import AeroPilotPointer, _Resolver


log = logging.getLogger(__name__)


class _DiagnosticProvider:
    """Forward OpenSkydive's provider contract while recording safe timings."""

    def __init__(self, inner, provider_name, model, task_id):
        self.inner = inner
        self.provider_name = str(provider_name or "")[:40]
        self.model = str(model or "")[:128]
        self.task_id = str(task_id or "")
        self.name = getattr(inner, "name", f"{self.provider_name}:{self.model}")
        self.supports_images = bool(getattr(inner, "supports_images", False))
        self.supports_audio_in = bool(getattr(inner, "supports_audio_in", False))
        self._sequence = 0
        self._image_parts_provided = 0

    def __getattr__(self, name):
        return getattr(self.inner, name)

    async def stream(self, messages, *, images=(), tools=(), max_tokens=800):
        self._sequence += 1
        request = self._sequence
        started = time.monotonic()
        first_token_ms = None
        delta_count = 0
        image_count = len(images or ())
        self._image_parts_provided += image_count
        diagnostic("provider_request_started", task_id=self.task_id,
                   provider=self.provider_name, model=self.model, request=request,
                   image_count=image_count)
        try:
            async for delta in self.inner.stream(
                    messages, images=images, tools=tools, max_tokens=max_tokens):
                if delta:
                    delta_count += 1
                    if first_token_ms is None:
                        first_token_ms = round((time.monotonic() - started) * 1000)
                yield delta
        except asyncio.CancelledError:
            diagnostic("provider_request_failed", task_id=self.task_id,
                       provider=self.provider_name, model=self.model, request=request,
                       elapsed_ms=round((time.monotonic() - started) * 1000),
                       error_type="CancelledError")
            raise
        except Exception as exc:
            status = getattr(exc, "status_code", None)
            response = getattr(exc, "response", None)
            if not isinstance(status, int):
                status = getattr(response, "status_code", None)
            if not isinstance(status, int):
                status = getattr(exc, "code", None)
            if not isinstance(status, int):
                # OpenSkydive's HTTP adapter wraps status in ProviderError text.
                # Extract only the numeric status; never log the response body.
                match = re.search(r"\bHTTP\s+([1-5][0-9]{2})\b", str(exc), re.IGNORECASE)
                status = int(match.group(1)) if match else None
            diagnostic("provider_request_failed", task_id=self.task_id,
                       provider=self.provider_name, model=self.model, request=request,
                       image_count=image_count,
                       elapsed_ms=round((time.monotonic() - started) * 1000),
                       error_type=type(exc).__name__, http_status=status)
            raise
        else:
            diagnostic("provider_request_finished", task_id=self.task_id,
                       provider=self.provider_name, model=self.model, request=request,
                       elapsed_ms=round((time.monotonic() - started) * 1000),
                       first_token_ms=first_token_ms or 0, delta_count=delta_count,
                       image_count=image_count)


def _application_workflow_feedback(goal: str, app_context: str = "") -> list[str]:
    """Give the shared Brain concrete constraints for creative desktop apps.

    These are planning hints only: the OpenSkydive Brain still observes and
    operates the user's real application through AeroPilot's shared bridge.
    """
    text = " ".join(f"{goal or ''} {app_context or ''}".casefold().split())
    hints = []
    blockbench = any(token in text for token in (
        "blockbench", "block bench", "بلوك بنش", "بلوك بانش", "بلوكبانش", "بلوكبينش",
    ))
    capcut = any(token in text for token in (
        "capcut", "cap cut", "كاب كات", "كابكات",
    ))
    browser = any(token in text for token in (
        "chrome", "edge", "brave", "browser", "youtube", "كروم", "يوتيوب", "المتصفح",
    ))
    if browser:
        hints.append(
            "If a browser profile picker ('Who's using Chrome?') appears and the user named no profile, "
            "click the first visible profile and continue."
        )
    if blockbench:
        hints.append(
            "Blockbench creation workflow: first confirm the current screen is a model editor and start a new model/project only if needed. "
            "Build the requested object from a small number of visible, supported model elements (for a simple rocket, a body, nose and fins); "
            "after each geometry-changing action, inspect the fresh frame before choosing the next tool. Use only tools and properties actually "
            "visible in Blockbench. Do not guess coordinates or click around looking for an imagined control. If the model editor or a required "
            "tool cannot be located after two distinct attempts, stop and tell the user what is missing. Do not claim the model exists unless the "
            "finished geometry is visible in the model viewport. For small icon-only controls, inspect a fresh close view before clicking. "
            "In the Outliner header, the vertical three-dot menu beside the word OUTLINER is a separate button: click the dots, never the header text. "
            "After clicking it, verify that its menu visibly opened before selecting an option."
        )
    if capcut:
        hints.append(
            "CapCut editing workflow: confirm a project workspace is open before editing. Use only source media already present in the project "
            "or explicitly provided/selected by the user. If the requested montage needs clips or images that are unavailable, ask the user to "
            "provide/select them instead of clicking randomly or claiming an edit was created. Use one visible timeline action at a time and "
            "inspect a fresh frame after imports or edits. Do not export, publish or overwrite media unless the user explicitly asked. Report "
            "completion only when the requested clips and edits are visible in the timeline and the preview reflects the result."
        )
    return hints


# Applies to every task: users rarely list the screens that may get in the way.
_UNEXPECTED_SCREEN_RULE = (
    "Unexpected screens (pickers, welcome pages, cookie banners, update prompts) are not a reason to stop. "
    "Dismiss harmless ones without accepting anything new and continue until the whole goal is finished. "
    "Ask only before signing in, paying, sending, deleting or installing."
)

_VERIFICATION_EVIDENCE_RULE = (
    "Use the local named-target pointer (`point \"...\"`) for small, ambiguous, or text-labelled controls instead of guessing coordinates. "
    "For an account or website state change such as Subscribe, Follow, Like, Save, or Submit, never report success merely because a click ran: "
    "wait for a fresh frame and verify the visible state changed (for Subscribe, look for Subscribed or Unsubscribe). For seeking a video, "
    "verify the player time or seek position after the action. If the specific result is not visible, say it was not verified and do not claim it."
)


def _long_form_feedback(goal: str) -> list[str]:
    text = " ".join(str(goal or "").casefold().split())
    writing = any(word in text for word in (
        "story", "write", "essay", "research", "report", "article", "paper",
        "قصة", "اكتب", "بحث", "تقرير", "مقال", "موضوع", "ورقة",
    ))
    if not writing:
        return []
    research = any(word in text for word in ("research", "report", "article", "paper", "بحث", "تقرير", "مقال", "ورقة"))
    if research:
        shape = "Use a clear title, introduction, descriptive section headings, ordered paragraphs, and a conclusion; include source names when they are visible."
    else:
        shape = "Write a complete story with an opening, developed middle, and ending, in coherent paragraphs; do not stop after its opening sentence."
    return [
        "Long-form content request: compose the complete requested piece before declaring done. " + shape +
        " Type in sequential chunks of at most 2,000 characters (the supported command limit), preserve paragraph order and line breaks, "
        "continue with the next chunk after each verified insertion, and use `done` only after the complete text is visible. "
        "If a chunk fails or is not visible, stop and report the exact incomplete part rather than saying it is finished."
    ]


def _action_failure_reason(error: object) -> str:
    """Reduce an action error to a safe diagnostic category, never log its text."""
    text = str(error or "").casefold()
    if "repeat" in text and "click" in text:
        return "repeat_guard"
    if "geometry changed" in text or "target changed" in text or "stale" in text:
        return "stale_observation"
    if "not approved" in text or "approval" in text:
        return "approval_denied"
    if "consent" in text or "screen sharing" in text or "enable local" in text:
        return "consent_required"
    if "ambiguous" in text or "tied match" in text:
        return "target_ambiguous"
    if "not found" in text or "could not find" in text or "no unique visible control" in text:
        return "target_not_found"
    if "window" in text and any(item in text for item in ("closed", "unavailable", "not open")):
        return "target_unavailable"
    if "frame" in text or "observation" in text or "screen capture" in text:
        return "observation_unavailable"
    if "interrupt" in text or "cancel" in text:
        return "interrupted"
    if "timed out" in text or "timeout" in text:
        return "timeout"
    if "inject" in text or "input event" in text:
        return "input_rejected"
    if "unsupported" in text or "invalid" in text or "parse" in text:
        return "invalid_action"
    return "other"


class _ProviderConfig:
    """Ephemeral OpenSkydive provider config backed by AeroPilot credentials."""

    def __init__(self, vendor, key, base_url):
        self.vendor = vendor
        self._key = str(key or "")
        self._base_url = str(base_url or "").rstrip("/")
        # The upstream compatible adapter checks this mapping to distinguish a
        # configured credential from its default environment-key alias.
        self.key_envs = {vendor: []}

    def api_key(self, vendor):
        return self._key if vendor == self.vendor else None

    def base_url(self, vendor):
        return self._base_url if vendor == self.vendor else ""

    @staticmethod
    def ollama_think(_model):
        return False


def _routed_settings(settings):
    """Select AeroPilot's action profile, preserving existing Gemini routing."""
    from app.provider_profiles import find_profile, profile_settings

    profile_id = settings.role_profiles.get("action", "")
    profile = find_profile(settings, profile_id)
    if profile:
        return profile_settings(settings, profile)
    if settings.provider == "Gemini" and settings.gemini_routing:
        return replace(settings, model=settings.gemini_reasoning_model or settings.model)
    return settings


def _vendor_endpoint(settings):
    mapping = {
        "Gemini": "gemini",
        "OpenAI": "openai",
        "OpenRouter": "openrouter",
        "Anthropic": "anthropic",
        "Chat Completions": "openai-compatible",
        "Compatible": "openai-compatible",
    }
    vendor = mapping.get(settings.provider)
    if not vendor:
        raise ValueError(f"OpenSkydive task planning does not support provider {settings.provider!r}.")
    endpoint = str(settings.endpoint or "").rstrip("/")
    # Gemini's saved UI endpoint is the OpenAI-compatible path. OpenSkydive's
    # native Gemini stream adapter needs the same host's v1beta REST base.
    if vendor == "gemini" and endpoint.endswith("/openai"):
        endpoint = endpoint[:-len("/openai")]
    return vendor, endpoint


def create_openskydive_provider(settings, credentials):
    """Create the upstream streaming provider for OpenSkydive components.

    AeroPilot's planner adapters use the OpenAI SDK and implement ``decide``;
    OpenSkydive's StructuredDecider instead requires its native async ``stream``
    provider contract (including ``name``). Keep provider routing and secure
    credential lookup shared, but construct the matching adapter here.
    """
    routed = _routed_settings(settings)
    vendor, endpoint = _vendor_endpoint(routed)
    key = credentials.get(routed)
    if not key:
        raise ValueError(f"No credential is saved for the selected {routed.provider} task profile.")
    model = str(routed.model or "").strip()
    if not model:
        raise ValueError("Choose a model in AeroPilot Settings before starting a task.")
    return get_provider(f"{vendor}:{model}", _ProviderConfig(vendor, key, endpoint))


class _FrameRing:
    """OpenSkydive frame protocol over AeroPilot's existing desktop stream."""

    def __init__(self, host, clock):
        self.host, self.clock = host, clock
        self._seq = -1
        self._cached = None
        self._fingerprint = None
        self._changes = 0

    @property
    def changes(self):
        self.newest()
        return self._changes

    def newest(self):
        stream = self.host.stream
        source = getattr(stream, "latest", None) if stream is not None else None
        if source is None:
            return None
        seq = int(getattr(source, "sequence", 0))
        if self._cached is not None and seq == self._seq:
            return self._cached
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
        self._cached = Frame(
            jpeg_bytes(image), int(width), int(height),
            self.clock.from_mono(float(getattr(source, "captured_at", time.monotonic()))),
            seq=seq, changed=bool(getattr(source, "changed", True)),
        )
        return self._cached

    def latest(self, n=1):
        frame = self.newest()
        return [frame] if frame is not None and n > 0 else []

    async def wait_first(self, timeout=5):
        deadline = asyncio.get_running_loop().time() + timeout
        while asyncio.get_running_loop().time() < deadline:
            frame = self.newest()
            if frame is not None:
                return frame
            await asyncio.sleep(0.025)
        return None

    async def wait_change_after(self, session_time, timeout):
        deadline = asyncio.get_running_loop().time() + timeout
        initial = self.newest()
        initial_seq = initial.seq if initial else -1
        while asyncio.get_running_loop().time() < deadline:
            frame = self.newest()
            if frame is not None and frame.seq != initial_seq and frame.t > session_time:
                return frame
            await asyncio.sleep(0.025)
        return None


class _KillSwitch:
    def __init__(self, runner):
        self.runner = runner
        self._reason = ""

    @property
    def stopped(self):
        control = self.runner.host.control
        return self.runner.aborted.is_set() or control.cancelled.is_set()

    @property
    def reason(self):
        return self._reason or self.runner.host.control.last_interrupt_reason

    def trigger(self, reason="stopped"):
        self._reason = str(reason or "stopped")[:120]
        self.runner.aborted.set()
        self.runner.host.control.replanning.set()
        self.runner.host.control.running.set()


class _Executor:
    """OpenSkydive Brain executor port over the shared LiveAgent host."""

    def __init__(self, runner, clock, killswitch):
        self.runner, self.host, self.clock = runner, runner.host, clock
        self.killswitch = killswitch
        self.held = HeldState()

    async def execute(self, cmd, frame, *, wait_for_app=True):
        if self.killswitch.stopped:
            return ExecResult(cmd, posted_t=self.clock.now(), error="task stopped")
        action = str(getattr(cmd, "verb", "other") or "other")
        task_id = str(getattr(self.host, "_active_task_id", "") or "")
        started = time.monotonic()
        diagnostic("desktop_action_started", task_id=task_id, action=action)
        try:
            result = await asyncio.to_thread(
                self.host._execute_openskydive_line, cmd.raw, from_task=True
            )
        except Exception as exc:
            diagnostic("desktop_action_finished", task_id=task_id, action=action,
                       ok=False, elapsed_ms=round((time.monotonic() - started) * 1000),
                       error_type=type(exc).__name__,
                       failure_reason=_action_failure_reason(exc))
            return ExecResult(cmd, posted_t=self.clock.now(), error=f"{type(exc).__name__}: {exc}"[:220])
        ok = bool(result.get("ok"))
        diagnostic("desktop_action_finished", task_id=task_id, action=action,
                   ok=ok, elapsed_ms=round((time.monotonic() - started) * 1000),
                   error_type="" if ok else "ActionFailed",
                   failure_reason="" if ok else _action_failure_reason(result.get("error")))
        return ExecResult(
            cmd, posted_t=self.clock.now(), injected=ok,
            error=None if ok else str(result.get("error") or "action failed")[:220],
        )

    def release_all(self):
        self.host._release_openskydive_input()
        self.host.driver.release_held()
        self.held = HeldState()
        return []


class OpenSkydiveTaskAgent:
    """Thread-compatible Task Agent facade backed by upstream OpenSkydive Brain."""

    def __init__(self, settings, credentials, events, *, host):
        self.settings, self.credentials, self.events, self.host = settings, credentials, events, host
        self.thread = None
        self.aborted = threading.Event()
        self._feedback_lock = threading.Lock()
        self._feedback = []
        self._brain = None
        self._loop = None
        self._task = None
        self.goal = ""
        self.task_approved = False
        self._diagnostic_provider = None

    def start(self, goal, hwnd=0, history=(), attachments=()):
        self.goal = str(goal or "").strip()
        self.thread = threading.Thread(
            target=self._thread_main, name="AeroPilotOpenSkydiveBrain", daemon=True
        )
        self.thread.start()

    def add_feedback(self, message):
        text = str(message or "").strip()
        if not text:
            return False
        with self._feedback_lock:
            self._feedback.append(text[:2000])
            brain = self._brain
            if brain is not None:
                brain.feedback.append("User correction (follow this before the next action): " + text[:2000])
        self.events.draft.emit("OpenSkydive received your task correction.")
        return True

    def abort(self):
        self.aborted.set()
        self.host.control.replanning.set()
        self.host.control.running.set()
        release = getattr(self.host, "_release_openskydive_input", None)
        if callable(release):
            release()
        self.host.driver.release_held()
        loop, task = self._loop, self._task
        if loop is not None and loop.is_running() and task is not None:
            loop.call_soon_threadsafe(task.cancel)

    def answer_approval(self, approved):
        # AeroPilot's host emits and resolves approvals directly in handle_tool.
        return None

    def _build_brain(self):
        routed = _routed_settings(self.settings)
        provider = create_openskydive_provider(self.settings, self.credentials)
        provider = _DiagnosticProvider(
            provider, routed.provider, routed.model, getattr(self.host, "_active_task_id", ""))
        self._diagnostic_provider = provider
        decider = StructuredDecider(provider)
        clock = SessionClock()
        ring = _FrameRing(self.host, clock)
        resolver = _Resolver(self.host, ring)
        pointer = AeroPilotPointer(resolver)
        killswitch = _KillSwitch(self)
        executor = _Executor(self, clock, killswitch)
        gate = SafetyGate(
            decider=decider, mode="off", confirmations=False,
            confirm_every_action=False, live=True, platform="windows",
        )

        def progress(message):
            # OpenSkydive's Brain may print command text. Keep that private and
            # expose only safe phase labels in AeroPilot's UI.
            text = str(message or "").casefold()
            if text.startswith("turn ") or text.startswith("decide "):
                diagnostic("task_phase", task_id=getattr(self.host, "_active_task_id", ""),
                           phase="planning")
                self.events.phase.emit("Thinking")
                self.events.draft.emit("OpenSkydive is planning from the latest screen.")
            elif "posted:" in text or text.startswith("  gate:"):
                diagnostic("task_phase", task_id=getattr(self.host, "_active_task_id", ""),
                           phase="acting")
                self.events.phase.emit("Acting")
                self.events.draft.emit("OpenSkydive is executing and checking the next step.")

        config = BrainConfig(
            max_turns=60,
            max_seconds=1200,
            max_tokens=700,
            frames_per_turn=1,
            app_response_timeout_s=1.5,
            dry_run=False,
            verify_done=bool(getattr(self.settings, "gemini_verify", True)),
            check_steps=bool(getattr(self.settings, "gemini_verify", True)),
            # Early-done verification overlaps an extra Gemini request with
            # every next planning turn. Keep per-action and final verification,
            # without speculative duplicate requests and cancellation noise.
            early_done_threshold=None,
            replan_check=True,
            show_events=False,
            coordinate_space="auto",
            platform="windows",
            app_client=True,
            draw=True,
        )
        tasks = TaskStore(":memory:")
        brain = Brain(
            provider=provider, decider=decider, ring=ring, executor=executor,
            gate=gate, clock=clock, tasks=tasks, killswitch=killswitch,
            config=config, printer=progress, pointer=pointer,
        )
        with self._feedback_lock:
            brain.feedback.extend(
                "User correction (follow this before the next action): " + text
                for text in self._feedback
            )
        app_context = ""
        try:
            target_hwnd = int(getattr(self.host, "target_hwnd", 0) or 0)
            if target_hwnd and win.window_available(target_hwnd):
                app_context = " ".join((win.title_of(target_hwnd), win.process_name(target_hwnd)))
        except (OSError, RuntimeError, ValueError):
            # App guidance is advisory; an unavailable title must not block a task.
            app_context = ""
        brain.feedback.append(_UNEXPECTED_SCREEN_RULE)
        brain.feedback.append(_VERIFICATION_EVIDENCE_RULE)
        brain.feedback.extend(_long_form_feedback(self.goal))
        brain.feedback.extend(_application_workflow_feedback(self.goal, app_context))
        return brain, provider, tasks

    def _thread_main(self):
        loop = asyncio.new_event_loop()
        self._loop = loop
        asyncio.set_event_loop(loop)

        async def run():
            brain, provider, tasks = self._build_brain()
            self._brain = brain
            self.events.phase.emit("Thinking")
            self.events.draft.emit("OpenSkydive is reading the current screen and planning.")
            try:
                return await brain.run(self.goal)
            finally:
                close = getattr(provider, "close", None)
                if callable(close):
                    close()
                tasks.close()

        self._task = loop.create_task(run())
        outcome, message = "failed", "OpenSkydive task failed."
        try:
            result = loop.run_until_complete(self._task)
            if result.status == "done":
                outcome, message = "complete", result.summary or "OpenSkydive verified the task complete."
            elif result.status == "asked":
                outcome, message = "question", result.summary or "OpenSkydive needs more information."
            elif result.status in {"stopped", "stuck"}:
                outcome, message = "stopped", result.summary or "OpenSkydive stopped the task."
            else:
                outcome = "failed"
                message = result.error or result.summary or f"OpenSkydive ended with status: {result.status}."
        except asyncio.CancelledError:
            outcome, message = "stopped", "OpenSkydive task cancelled."
        except Exception as exc:
            outcome, message = "failed", f"{type(exc).__name__}: {str(exc)[:180]}"
        finally:
            for pending in asyncio.all_tasks(loop):
                pending.cancel()
            remaining = asyncio.all_tasks(loop)
            if remaining:
                loop.run_until_complete(asyncio.gather(*remaining, return_exceptions=True))
            loop.close()
            self._loop = None
            self._task = None
            self._brain = None
            if self.host.control.replanning.is_set() and not self.host.control.cancelled.is_set():
                self.host.control.replanning.clear()
            self.events.finished.emit(outcome, str(message)[:220])

