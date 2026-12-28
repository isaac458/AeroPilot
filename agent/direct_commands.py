"""Recognize a small set of explicit commands that need no vision model."""
from dataclasses import dataclass
import logging
import re
import time

from agent.contracts import Bounds, Decision, Observation
from agent.control import ActionInterrupted, Cancelled, ReplanRequested
from agent.validation import requires_approval, validate

log = logging.getLogger(__name__)

ALIASES = {
    "notepad": "notepad", "notepad.exe": "notepad", "نوت": "notepad",
    "النوت": "notepad",
    "نوتباد": "notepad", "نوت باد": "notepad", "المفكرة": "notepad", "مفكرة": "notepad",
    "calculator": "calculator", "الحاسبة": "calculator", "الآلة الحاسبة": "calculator",
    "paint": "paint", "الرسام": "paint", "browser": "browser", "المتصفح": "browser",
    "chrome": "chrome", "كروم": "chrome", "file explorer": "explorer", "explorer": "explorer",
    "مستكشف الملفات": "explorer", "visual studio code": "vscode", "vs code": "vscode",
    "word": "word", "microsoft word": "word", "ms word": "word", "winword": "word",
    "وورد": "word", "مايكروسوفت وورد": "word",
}
NAMES = "|".join(re.escape(name) for name in sorted(ALIASES, key=len, reverse=True))
OPEN = re.compile(r"^(?:(?:please\s+)?(?:open|launch|start)\s+(?:the\s+)?|"
                  r"(?:افتح|إفتح|شغل|شغّل)\s+)(?P<app>" + NAMES + r")(?=$|[\s,،:!.])(?P<tail>.*)$", re.I)
TYPE = re.compile(r"^\s*[,،]?\s*(?:and\s+(?:type|write|enter)|"
                  r"و\s*(?:اكتب|أكتب|كتب)(?:\s+فيه)?)\s*[:：]?\s+(?P<text>.+)$", re.I)
MORE = re.compile(r"\b(?:then|and\s+(?:then|open|launch|start|save|close|print|press|click|select|send|write|type))\b|"
                  r"(?:ثم|وبعدين|بعدها|واحفظ|واغلق|وأغلق|واطبع|واضغط|وافتح|وأرسل)", re.I)


@dataclass(frozen=True)
class DirectCommand:
    app: str
    text: str | None = None


def parse_direct_command(message):
    """Return None for ambiguous or unsupported requests so the normal planner can handle them."""
    message = message.strip()
    if not message or "\n" in message or "\r" in message:
        return None
    match = OPEN.fullmatch(message)
    if not match:
        return None
    app = ALIASES[match["app"].lower()]
    tail = match["tail"]
    if not tail.strip(" \t.!،,"):
        return DirectCommand(app)
    match = TYPE.fullmatch(tail)
    if not match or app != "notepad":
        return None
    content = match["text"].strip()
    pairs = {'"': '"', "'": "'", "“": "”", "«": "»"}
    quoted = len(content) >= 2 and pairs.get(content[0]) == content[-1]
    if quoted:
        content = content[1:-1]
    elif MORE.search(content) or any(c in content for c in '"“”«»'):
        return None
    if not content or len(content) > 1000 or any(ord(c) < 32 for c in content):
        return None
    return DirectCommand(app, content)


def verified_notepad_result(command, decision, hwnd):
    """Recognize a completed, explicit Notepad typing request after observation."""
    if not (command and command.app == "notepad" and command.text and hwnd
            and decision.kind == "type" and decision.text == command.text):
        return False
    from computer import windows
    from computer.driver import APP_PROCESSES
    from computer.local_test import editor_state
    try:
        if windows.process_name(hwnd) not in APP_PROCESSES["notepad"]:
            return False
        actual, _ = editor_state(hwnd)
        return actual.rstrip("\r\n") == command.text
    except Exception:
        return False


def action(kind, **fields):
    values = dict(kind=kind, message="", plan=[], annotation_style="box", annotations=[], x=0, y=0,
                  x2=0, y2=0, element_id=-1, window_id=-1, text="", key="", app="none", amount=0)
    values.update(fields)
    return Decision(**values)


def run_direct(agent, command):
    """Run explicit actions with normal review and stop controls, without a model request."""
    from pynput import mouse
    from computer import windows
    from computer.driver import APP_PROCESSES, DesktopDriver, launch_app
    from computer.local_test import editor_state

    control, events = agent.control, agent.events
    driver = DesktopDriver(control, agent.settings.mouse_speed)
    target = Observation(0, "New " + command.app, Bounds(0, 0, 1, 1), b"", b"", [])
    actions = [action("open_app", app=command.app, message="Open " + command.app)]
    if command.text is not None:
        actions.append(action("type", text=command.text, message="Type the requested text in Notepad"))
    events.plan.emit([item.message for item in actions])
    current = 0
    try:
        for current, item in enumerate(actions, 1):
            control.checkpoint()
            validate(item, target)
            events.step.emit(current, item.message, "pending", "Direct local command")
            if requires_approval(item, agent.settings.approval_mode, target,
                                 task_approved=getattr(agent, "task_approved", False)):
                events.step.emit(current, item.message, "approval", "Waiting for your review")
                if not agent.approve(item, target):
                    events.step.emit(current, item.message, "cancelled", "Action declined")
                    return "stopped", "The proposed action was declined."
            control.checkpoint()
            control.in_action = True
            try:
                events.phase.emit("Acting")
                events.step.emit(current, item.message, "running", "Direct local command")
                if item.kind == "open_app":
                    prior = {w.hwnd for w in windows.windows()}
                    control.commit_input(lambda: launch_app(command.app))
                    hwnd = driver.wait_for_app(command.app, prior, require_new=command.text is not None)
                    target = Observation(hwnd, "New " + command.app, Bounds(0, 0, 1, 1), b"", b"", [])
                else:
                    if windows.process_name(target.hwnd) not in APP_PROCESSES["notepad"]:
                        raise RuntimeError("The new Notepad window could not be verified.")
                    windows.focus(target.hwnd)
                    existing, (left, top, right, bottom) = editor_state(target.hwnd)
                    if existing.strip() or right <= left or bottom <= top:
                        raise RuntimeError("The new Notepad editor is not blank or visible. No text was entered.")
                    driver.move((left + right) // 2, min(top + 25, bottom - 1))
                    if int(windows.user.GetForegroundWindow() or 0) != target.hwnd:
                        raise RuntimeError("Notepad lost focus. No text was entered.")
                    control.commit_input(lambda: driver.mouse.click(mouse.Button.left))
                    existing, _ = editor_state(target.hwnd)
                    if existing.strip() or int(windows.user.GetForegroundWindow() or 0) != target.hwnd:
                        raise RuntimeError("The Notepad editor changed. No text was entered.")
                    driver.execute(item, target)
                    events.phase.emit("Verifying")
                    actual, _ = editor_state(target.hwnd)
                    if actual.rstrip("\r\n") != command.text:
                        events.step.emit(current, item.message, "failed", "Text could not be verified")
                        return "question", "Text was sent to Notepad, but the result could not be verified. Check the window."
            finally:
                control.in_action = False
                control.reset_input()
            events.step.emit(current, item.message, "completed", "Verified locally")
        if command.text is not None:
            return "complete", "Opened Notepad and typed the requested text. The document is unsaved."
        return "complete", "Opened " + command.app + "."
    except (ActionInterrupted, Cancelled, ReplanRequested):
        if current:
            events.step.emit(current, actions[current - 1].message, "cancelled", "The task was interrupted")
        raise
    except Exception as exc:
        if current:
            events.step.emit(current, actions[current - 1].message, "failed", str(exc))
        raise


def run_direct_open(control, settings, command, approve, state_changed=None):
    """Open one explicitly named app and verify its window without starting a model task.

    This fast path is intentionally limited to a parsed app-open request with
    no follow-up text or actions. Compound requests continue through the normal
    task worker.
    """
    from computer import windows
    from computer.driver import DesktopDriver, launch_app

    if not isinstance(command, DirectCommand) or command.text is not None:
        raise ValueError("Only a single application-open command is supported here.")
    decision = action("open_app", app=command.app, message="Open " + command.app)
    target = Observation(0, "Desktop", Bounds(0, 0, 1, 1), b"", b"", [])
    validate(decision, target)
    if requires_approval(decision, settings.approval_mode, target):
        if not approve(decision, target):
            return "stopped", "The application-open request was not approved."

    control.checkpoint()
    driver = DesktopDriver(control, settings.mouse_speed)
    prior = {window.hwnd for window in windows.windows()}
    started = time.monotonic()
    try:
        control.in_action = True
        if state_changed:
            state_changed("Acting", "Opening " + command.app)
        control.commit_input(lambda: launch_app(command.app))
        hwnd = driver.wait_for_app(command.app, prior, require_new=False)
        if not hwnd or not windows.user.IsWindow(hwnd):
            raise RuntimeError("The application window could not be verified.")
        elapsed_ms = round((time.monotonic() - started) * 1000)
        log.info("direct_open_verified app=%s window_verified=true elapsed_ms=%d",
                 command.app, elapsed_ms)
        return "complete", "Opened " + command.app + " and verified its window."
    finally:
        control.in_action = False
        control.reset_input()
