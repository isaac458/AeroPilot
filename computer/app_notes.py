"""Per-application operating hints and persistent user notes (never stores secrets)."""
import json
import os
from pathlib import Path
import re

MAX_NOTE_CHARS = 500
_SECRET_TERMS = ("password", "passcode", "api key", "api_key", "secret", "token", "كلمة السر", "كلمة المرور")
_LONG_SECRET_TOKEN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9\-_./+=]{19,}$")

BUILTIN_APP_NOTES = (
    (
        ("youtube", "يوتيوب"),
        "YouTube: K/Space toggles play, M mutes, F toggles fullscreen, RIGHT/LEFT seeks 5s, L/J seeks 10s. "
        "To jump to a specific timestamp/minute, click along the player progress bar proportional to target_sec/total_sec. "
        "Click Skip/التخطي when visible; maximize narrow windows so side videos and buttons fit.",
    ),
    (
        ("chrome", "msedge", "brave", "firefox", "google chrome", "edge", "browser", "المتصفح"),
        "Browser: If a profile picker ('Who's using Chrome?') appears and the user didn't specify a profile, click the first visible profile immediately. "
        "Press CTRL+L to focus address bar, CTRL+T for a new tab, ALT+LEFT/RIGHT for history. "
        "Batch [click/CTRL+L, type URL/query, press ENTER] in one turn. Maximize window if page is cropped.",
    ),
    (
        ("winword", "wps", "word", "وورد"),
        "Word/WPS: Use CTRL+N for a blank doc, CTRL+RSHIFT for Arabic RTL, CTRL+S to save. "
        "Prefer keyboard shortcuts or ALT + arrow keys over clicking cascading File menus.",
    ),
    (
        ("explorer", "مستكشف الملفات", "file explorer"),
        "File Explorer: Use ALT+UP/LEFT/RIGHT to navigate folders; double_click or single_click List/Tree items; F2 renames.",
    ),
    (
        ("excel", "calc", "إكسل", "اكسل"),
        "Spreadsheet/Calc: Select target cell or use arrow keys, type directly, press ENTER/TAB to commit.",
    ),
    (
        ("cmd", "powershell", "windowsterminal", "terminal", "موجه الأوامر"),
        "Terminal: Focus window, type command text, and press ENTER. Wait after long commands.",
    ),
    (
        ("blockbench", "بلوك بانش"),
        "Blockbench: Maximize window if toolbars are crowded; use inspect X Y W H before clicking small icons.",
    ),
)


def default_notes_path():
    root = Path(os.environ.get("LOCALAPPDATA", Path.home()))
    return root / "AeroPilot" / "app-notes.json"


def _clean_app(app):
    cleaned = " ".join(str(app or "").split())
    return cleaned if 0 < len(cleaned) <= 120 else ""


def clean_note_text(text):
    note = " ".join(str(text or "").split())
    if not note or len(note) > MAX_NOTE_CHARS:
        return ""
    lowered = note.casefold()
    if any(term in lowered for term in _SECRET_TERMS):
        return ""
    for word in note.split():
        core = word.strip(".,;:!?\"'()[]{}")
        if (_LONG_SECRET_TOKEN.match(core)
                and any(c.isalpha() for c in core)
                and any(c.isdigit() for c in core)):
            return ""
    return note


def load_custom_notes(path=None):
    file_path = Path(path) if path else default_notes_path()
    try:
        data = json.loads(file_path.read_text(encoding="utf-8"))
        if not isinstance(data, dict) or data.get("version") != 1:
            return []
        notes = data.get("notes")
        return [n for n in notes if isinstance(n, dict) and n.get("app") and n.get("text")] if isinstance(notes, list) else []
    except (OSError, ValueError):
        return []


def save_custom_note(app, text, path=None):
    name = _clean_app(app)
    cleaned = clean_note_text(text)
    if not name:
        raise ValueError("Application name must be 1-120 characters.")
    if not cleaned:
        raise ValueError("Note must be 1-500 characters and must not contain passwords, tokens, or API keys.")
    file_path = Path(path) if path else default_notes_path()
    file_path.parent.mkdir(parents=True, exist_ok=True)
    notes = [n for n in load_custom_notes(file_path) if str(n.get("app", "")).casefold() != name.casefold()]
    notes.append({"app": name, "text": cleaned})
    notes.sort(key=lambda item: str(item.get("app", "")).casefold())
    tmp = file_path.with_suffix(".tmp")
    tmp.write_text(json.dumps({"version": 1, "notes": notes}, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(file_path)
    return cleaned


def note_for_context(window_title="", process_name="", goal="", path=None):
    """Return a concise single-line operational hint relevant ONLY to the active app."""
    haystack = f"{window_title} {process_name}".casefold()
    goal_low = str(goal or "").casefold()
    custom = load_custom_notes(path)
    hints = []
    for item in custom:
        app_key = str(item.get("app", "")).casefold()
        if app_key and (app_key in haystack or (not window_title and app_key in goal_low)):
            hints.append(str(item["text"]))
            break
    matched_browser = False
    for keywords, text in BUILTIN_APP_NOTES:
        if any(k in haystack for k in keywords):
            if "Browser:" in text:
                if matched_browser:
                    continue
                matched_browser = True
            if text not in hints:
                hints.append(text)
            if "YouTube:" in text:
                matched_browser = True
        elif not haystack.strip() and any(k in goal_low for k in keywords):
            hints.append(text)
            break
    return " | ".join(hints[:2])
