"""Check action fields before passing them to the desktop driver."""
import re
from agent.contracts import Decision, Observation

MODIFIERS = ("CTRL", "ALT", "SHIFT", "WIN")
NAMED_KEYS = {
    "ENTER", "TAB", "SPACE", "ESC", "BACKSPACE", "DELETE", "INSERT",
    "UP", "DOWN", "LEFT", "RIGHT", "HOME", "END", "PAGEUP", "PAGEDOWN",
    "PRTSC", "LSHIFT", "RSHIFT", "WIN",
    "VOLUME_UP", "VOLUME_DOWN", "VOLUME_MUTE", "PLAY_PAUSE", "NEXT_TRACK", "PREV_TRACK",
    "PLUS", "MINUS", "EQUAL", "COMMA", "PERIOD", "SLASH",
    *(f"F{n}" for n in range(1, 13)),
}
GLOBAL_HOTKEYS = {
    "WIN", "ALT+TAB", "CTRL+SHIFT+ESC",
    "VOLUME_UP", "VOLUME_DOWN", "VOLUME_MUTE", "PLAY_PAUSE", "NEXT_TRACK", "PREV_TRACK",
}
BLOCKED_KEYS = {"CTRL+ALT+DELETE", "CTRL+ALT+DEL", "WIN+L"}
KEYS = {
    "ENTER", "TAB", "SHIFT+TAB", "SHIFT+ENTER", "SPACE", "ESC", "BACKSPACE", "DELETE", "INSERT",
    "SHIFT+DELETE", "SHIFT+LEFT", "SHIFT+RIGHT", "SHIFT+UP", "SHIFT+DOWN", "SHIFT+HOME", "SHIFT+END",
    "CTRL+A", "CTRL+B", "CTRL+C", "CTRL+D", "CTRL+E", "CTRL+F", "CTRL+G", "CTRL+H", "CTRL+I",
    "CTRL+J", "CTRL+K", "CTRL+L", "CTRL+M", "CTRL+N", "CTRL+O", "CTRL+P", "CTRL+Q", "CTRL+R",
    "CTRL+S", "CTRL+T", "CTRL+U", "CTRL+V", "CTRL+W", "CTRL+X", "CTRL+Y", "CTRL+Z",
    "CTRL+0", "CTRL+PLUS", "CTRL+MINUS", "CTRL+EQUAL",
    "CTRL+TAB", "CTRL+SHIFT+TAB", "CTRL+SHIFT+T", "CTRL+SHIFT+N", "CTRL+SHIFT+W",
    "CTRL+SHIFT+R", "CTRL+SHIFT+S", "CTRL+SHIFT+I", "CTRL+SHIFT+ESC",
    "CTRL+SHIFT+LEFT", "CTRL+SHIFT+RIGHT",
    "CTRL+F4", "CTRL+SPACE", "CTRL+ALT+1", "CTRL+ALT+2", "CTRL+RSHIFT", "CTRL+LSHIFT",
    "CTRL+HOME", "CTRL+END", "CTRL+ENTER",
    *(f"CTRL+{n}" for n in range(1, 10)),
    "ALT+LEFT", "ALT+RIGHT", "ALT+TAB", "ALT+F4", "ALT+ENTER", "ALT+SPACE",
    "ALT+N", "ALT+D", "ALT+S", "ALT+Y",
    "WIN", "WIN+I", "WIN+E", "WIN+D", "WIN+S", "WIN+R", "WIN+X", "WIN+V",
    "WIN+TAB", "WIN+UP", "WIN+DOWN", "WIN+LEFT", "WIN+RIGHT",
    *(f"WIN+{n}" for n in range(1, 10)),
    "UP", "DOWN", "LEFT", "RIGHT", "HOME", "END", "PAGEUP", "PAGEDOWN", "PRTSC",
    "VOLUME_UP", "VOLUME_DOWN", "VOLUME_MUTE", "PLAY_PAUSE", "NEXT_TRACK", "PREV_TRACK",
    *(f"F{n}" for n in range(1, 13)),
}
POINT_ACTIONS = {"click", "double_click", "right_click", "move", "scroll", "drag", "highlight"}


def normalize_key(raw):
    if not isinstance(raw, str):
        return ""
    aliases = {"CONTROL": "CTRL", "ESCAPE": "ESC", "RETURN": "ENTER", "DEL": "DELETE",
               "PGUP": "PAGEUP", "PGDN": "PAGEDOWN", "PRINT_SCREEN": "PRTSC",
               "PRINTSCREEN": "PRTSC", "META": "WIN", "SUPER": "WIN", "WINDOWS": "WIN",
               "VOL_UP": "VOLUME_UP", "VOLUP": "VOLUME_UP", "MUTE": "VOLUME_MUTE",
               "VOL_DOWN": "VOLUME_DOWN", "VOLDOWN": "VOLUME_DOWN"}
    parts = [aliases.get(part.strip().upper(), part.strip().upper())
             for part in raw.split("+") if part.strip()]
    return "+".join(parts)


def is_global_hotkey(raw):
    key = normalize_key(raw)
    return key in GLOBAL_HOTKEYS or key.startswith("WIN+")


def is_supported_key(raw):
    key = normalize_key(raw)
    # Compare as sets so reordered or extra modifiers cannot slip past.
    pressed = set(key.split("+"))
    if not key or any(set(blocked.split("+")) <= pressed for blocked in BLOCKED_KEYS):
        return False
    if key in KEYS:
        return True
    parts = key.split("+")
    modifiers, base = parts[:-1], parts[-1]
    if len(modifiers) != len(set(modifiers)):
        return False
    if any(mod not in MODIFIERS for mod in modifiers):
        return False
    if base in NAMED_KEYS:
        return True
    return len(base) == 1 and base.isascii() and base.isalnum()


def validate(decision: Decision, observation: Observation):
    if len(decision.plan) > 8 or any(len(step) > 160 for step in decision.plan):
        raise ValueError("The proposed plan is too long.")
    if decision.kind == "inspect":
        observation.bounds.point(decision.x, decision.y)
    if decision.kind in POINT_ACTIONS:
        observation.bounds.point(decision.x, decision.y)
        if decision.kind in {"drag", "highlight"}:
            observation.bounds.point(decision.x2, decision.y2)
        if decision.element_id < -1 or decision.element_id >= len(observation.elements):
            raise ValueError("The proposed control is not in the current observation.")
    if decision.kind == "key":
        key = normalize_key(decision.key)
        if not is_supported_key(key):
            # Keep the value in the error so a rejected model action can be
            # diagnosed without guessing. Limit and escape it for safe UI output.
            shown = repr(key[:40])
            raise ValueError(f"Unsupported keyboard action {shown}.")
    if decision.kind == "type" and (not decision.text or len(decision.text) > 20000):
        raise ValueError("Text input must contain 1 to 20000 characters.")
    if decision.kind in {"open_app", "close_app"} and decision.app == "none":
        raise ValueError("No application was selected.")
    if decision.kind == "switch_window" and not 0 <= decision.window_id < len(observation.windows):
        raise ValueError("The proposed window is not in the current observation.")
    if decision.kind in ("minimize_window", "maximize_window") and not observation.hwnd and not (
            0 <= decision.window_id < len(observation.windows)):
        raise ValueError("Select a window first.")
    if decision.kind == "scroll" and not 1 <= abs(decision.amount) <= 10:
        raise ValueError("Scroll amount must be between 1 and 10 notches.")
    if decision.kind == "highlight":
        if len(decision.annotations) > 8:
            raise ValueError("At most eight annotations can be displayed.")
        for mark in decision.annotations:
            observation.bounds.point(mark.x, mark.y)
            observation.bounds.point(mark.x2, mark.y2)
            if not 1 <= mark.number <= 99 or len(mark.label) > 100:
                raise ValueError("Annotation labels and numbers must be brief.")
            if (mark.x, mark.y) == (mark.x2, mark.y2):
                raise ValueError("An annotation has no size.")
            if mark.style in ("box", "circle", "label") and (mark.x2 <= mark.x or mark.y2 <= mark.y):
                raise ValueError("The annotation rectangle is empty.")
        if decision.annotations:
            return
        if decision.annotation_style in ("box", "circle", "label") and (
                decision.x2 <= decision.x or decision.y2 <= decision.y):
            raise ValueError("The highlight rectangle is empty.")
        if decision.x == decision.x2 and decision.y == decision.y2:
            raise ValueError("The annotation has no size.")


REVIEW_LABEL = re.compile(
    r"\b(send|message|email|submit|publish|post|delete|remove|erase|pay|purchase|buy|transfer|overwrite|replace|"
    r"share|install|uninstall|format|reset|shutdown|restart|save|apply|unsubscribe)\b|"
    r"إرسال|ارسال|أرسل|ارسل|رسالة|بريد|حذف|احذف|نشر|انشر|شراء|ادفع|دفع|تحويل|مشاركة|تثبيت|استبدال|حفظ|تهيئة|إعادة تشغيل",
    re.I,
)


def is_sensitive_action(decision, observation=None):
    """Conservatively identify actions with external or destructive effects."""
    text = decision.message or ""
    if observation:
        text += " " + (observation.title or "")
    if decision.kind == "open_app":
        app = (decision.app or "").lower()
        # Apps outside the built-in list arrive as app="none" with the name in message.
        launcher = r"\.(?:msi|exe|bat|cmd|ps1)$|installer|setup"
        return bool(re.search(launcher, app) or
                    re.search(launcher, (decision.message or "").strip(), re.I) or
                    REVIEW_LABEL.search(text + " " + app))
    if decision.kind == "close_app":
        # WM_CLOSE preserves the app's own unsaved-changes prompt; the normal
        # approval mode still decides whether the close request needs approval.
        return False
    if decision.kind == "key":
        normalized_key = normalize_key(decision.key or "")
        if normalized_key in {"CTRL+S", "CTRL+SHIFT+S", "ALT+S", "CTRL+P", "SHIFT+DELETE", "DELETE", "BACKSPACE"}:
            return True
    if decision.kind == "type":
        # Plain prose is not a side effect. Shell commands and explicit
        # destructive instructions are, even when the target is not a button.
        shell = bool(observation and re.search(r"terminal|powershell|command prompt|cmd\.exe|registry editor",
                                                observation.title, re.I))
        text += " " + (decision.text or "") if shell else ""
    elif decision.kind in {"click", "double_click", "right_click"}:
        if observation and 0 <= decision.element_id < len(observation.elements):
            text += " " + observation.elements[decision.element_id].get("name", "")
    elif decision.kind not in {"drag", "type"}:
        return False
    return bool(REVIEW_LABEL.search(text))


def requires_approval(decision, mode="Manual", observation=None, task_approved=False):
    """Return whether this action needs a user decision under the new policy."""
    if mode == "Allow navigation":
        return not (decision.kind in ("open_app", "scroll") or
                    decision.kind == "key" and decision.key.upper() in {
                        "TAB", "ESC", "UP", "DOWN", "LEFT", "RIGHT", "HOME", "END", "PAGEUP", "PAGEDOWN"})
    if mode == "Review sensitive actions":
        if decision.kind in ("open_app", "close_app", "scroll", "switch_window", "minimize_window", "maximize_window"):
            return False
        if decision.kind == "type":
            return any(ord(c) < 32 for c in decision.text) or bool(REVIEW_LABEL.search(decision.message))
        if decision.kind == "key":
            return decision.key.upper() not in {"TAB", "ESC", "UP", "DOWN", "LEFT", "RIGHT", "HOME", "END",
                                                "PAGEUP", "PAGEDOWN", "ALT+LEFT", "ALT+RIGHT", "CTRL+L", "CTRL+T"}
        if decision.kind in ("click", "double_click", "right_click", "drag"):
            if not observation or not 0 <= decision.element_id < len(observation.elements):
                return True
            label = observation.elements[decision.element_id].get("name", "")
            return not label or bool(REVIEW_LABEL.search(label + " " + decision.message))
        return False
    mode = {"Review actions": "Manual"}.get(mode, mode)
    if mode == "Autonomous":
        return False
    if is_sensitive_action(decision, observation):
        return True
    if mode == "Manual":
        return decision.kind in {"open_app", "close_app", "click", "double_click", "right_click", "drag",
                                 "scroll", "type", "key", "switch_window", "minimize_window", "maximize_window"}
    if mode == "Task Approval":
        return not task_approved and decision.kind in {
            "open_app", "close_app", "click", "double_click", "right_click", "drag", "scroll", "type", "key",
            "switch_window", "minimize_window", "maximize_window"}
    return False

