"""Open a single known app locally and verify its window, without a model."""
import re
import time

from agent.direct_commands import action, parse_direct_command
from agent.validation import requires_approval

_FILLER_BEFORE = re.compile(r"((?:open|launch|start)\s+(?:the\s+)?|(?:افتح|إفتح|شغل|شغّل)\s+)(?:برنامج|تطبيق)\s+", re.I)
_FILLER_AFTER = re.compile(r"\s+(?:app|application|program)(?:\s+please)?(?=[\s.!]*$)", re.I)
# "browser" is left to the model: launch_app's meaning of it is not checked here.
_APPS = {"notepad", "calculator", "paint", "explorer", "vscode"}


def fast_open_target(request, approval_mode):
    """Return the app name for a pure open request, else None (the model handles it)."""
    text = _FILLER_AFTER.sub("", _FILLER_BEFORE.sub(r"\1", str(request).strip()))
    command = parse_direct_command(text)
    if not command or command.text is not None or command.app not in _APPS:
        return None
    if requires_approval(action("open_app", app=command.app, message="Open " + command.app), approval_mode):
        return None
    return command.app


def open_and_verify(app, cancel_event, timeout=8.0):
    """Return "verified", "unverified" (launched, not seen) or "stopped"."""
    from computer import windows
    from computer.driver import APP_PROCESSES, launch_app

    def matching():
        return {w.hwnd for w in windows.windows() if windows.process_name(w.hwnd) in APP_PROCESSES[app]}

    # explorer.exe also owns the taskbar and desktop, so only a new window counts.
    prior = matching()
    if cancel_event.is_set():
        return "stopped"
    launch_app(app)
    started = time.monotonic()
    while time.monotonic() - started < timeout:
        if cancel_event.wait(0.2):
            return "stopped"
        current = matching()
        if current - prior:
            return "verified"
        # Single-instance apps reuse their window: accept it only once it is in front.
        if (app != "explorer" and time.monotonic() - started > 2
                and int(windows.user.GetForegroundWindow() or 0) in current):
            return "verified"
    return "unverified"
