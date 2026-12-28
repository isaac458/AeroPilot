"""Compact line-command parser & streaming line splitter (OpenSkydive + NanoSkydive).

Enables vision models to emit ultra-short line commands that execute as soon
as each newline arrives, instead of blocking until a large JSON schema completes.
"""
import json
import re

from agent.contracts import Decision
from agent.validation import normalize_key

_ALIASES = {
    "doubleclick": "double_click", "double_click": "double_click", "double": "double_click",
    "rightclick": "right_click", "right_click": "right_click", "right": "right_click",
    "left_click": "click", "tap": "click", "click": "click", "press_el": "click",
    "hover": "move", "mouse_move": "move", "move": "move",
    "hotkey": "key", "press": "key", "keypress": "key", "key": "key",
    "write": "type", "type": "type",
    "open": "open_app", "open_app": "open_app",
    "close": "close_app", "close_app": "close_app",
    "switch": "switch_window", "switch_window": "switch_window",
    "maximize": "maximize_window", "maximize_window": "maximize_window",
    "minimize": "minimize_window", "minimize_window": "minimize_window",
    "zoom": "inspect", "inspect": "inspect",
    "sleep": "wait", "wait": "wait",
    "finish": "done", "done": "done", "ok": "done",
    "fail": "ask", "ask": "ask",
    "answer": "answer", "say": "say",
    "drag": "drag", "scroll": "scroll",
}

_APP_MAP = {
    "notepad": "notepad", "notepad.exe": "notepad", "المفكرة": "notepad",
    "calculator": "calculator", "calc": "calculator", "الحاسبة": "calculator",
    "paint": "paint", "الرسام": "paint",
    "browser": "browser", "المتصفح": "browser",
    "chrome": "chrome", "google chrome": "chrome", "كروم": "chrome",
    "explorer": "explorer", "file explorer": "explorer", "مستكشف الملفات": "explorer",
    "vscode": "vscode", "vs code": "vscode", "visual studio code": "vscode",
    "word": "word", "microsoft word": "word", "winword": "word", "وورد": "word",
    "settings": "settings", "الاعدادات": "settings", "الإعدادات": "settings",
}


def _blank_decision(kind, **overrides):
    data = {
        "kind": kind,
        "message": overrides.pop("message", ""),
        "plan": overrides.pop("plan", []),
        "annotation_style": "box",
        "annotations": [],
        "x": 0, "y": 0, "x2": 0, "y2": 0,
        "element_id": -1, "window_id": -1,
        "text": "", "key": None, "app": "none", "amount": 0, "steps": [],
    }
    data.update(overrides)
    return Decision(**data)


def _unquote(text):
    text = text.strip()
    if text[:1] in "“«":
        text = text.replace("“", '"').replace("”", '"').replace("«", '"').replace("»", '"')
    if text and text[0] == '"' and '"' in text[1:]:
        end = text.rindex('"')
        try:
            return json.loads(text[:end + 1])
        except ValueError:
            return text[1:end]
    return None


def _resolve_app(raw):
    cleaned = _unquote(raw) if raw.strip().startswith(('"', "“", "«")) else raw.strip()
    if not cleaned:
        return None
    return _APP_MAP.get(cleaned.casefold())


def parse_command_line(line):
    """Parse one DSL line into ('decision', Decision) | ('say', text) | ('error', reason) | None."""
    s = re.sub(r"^\s*(?:[-*>]+|\d+[.)])\s+", "", str(line or "")).strip().strip("`").strip()
    if not s or s.startswith("```"):
        return None
    m = re.match(r"([A-Za-z_]+)\b\s*[(:]?\s*(.*)$", s)
    if not m:
        return None
    verb = _ALIASES.get(m.group(1).lower())
    if verb is None:
        return None
    rest = m.group(2).strip().rstrip(")")
    if verb == "say":
        msg = _unquote(rest) or rest.strip("\"' ")
        return ("say", msg[:160]) if msg else None
    if verb in ("done", "ask", "answer"):
        msg = _unquote(rest)
        if msg is None:
            msg = rest.strip(".! ") or ("Completed." if verb == "done" else "")
        if not msg and verb in ("ask", "answer"):
            return None
        return ("decision", _blank_decision(verb, message=msg[:300] or "Completed."))
    if verb == "wait":
        nums = re.findall(r"\d+", rest)
        return ("decision", _blank_decision("wait", amount=int(nums[0]) if nums else 500, message="Waiting"))
    if verb == "key":
        raw_key = (_unquote(rest) or rest).strip().strip('"\' ')
        norm = normalize_key(raw_key)
        if not norm:
            return ("error", f"Unsupported key: {rest!r}")
        return ("decision", _blank_decision("key", key=norm, message=f"Press {norm}"))
    if verb in ("open_app", "close_app"):
        app = _resolve_app(rest)
        if not app:
            return ("error", f"Unknown or non-listed app for {verb}: {rest!r}")
        return ("decision", _blank_decision(verb, app=app, message=f"{verb}: {app}"))
    if verb in ("switch_window", "maximize_window", "minimize_window"):
        wid_match = re.search(r"#?(-?\d+)", rest)
        wid = int(wid_match.group(1)) if wid_match else -1
        return ("decision", _blank_decision(verb, window_id=wid, message=f"{verb} #{wid}"))
    if verb == "type":
        el_match = re.match(r"^#(\d+)\s+(.+)$", rest)
        el_id = -1
        text_part = rest
        if el_match:
            el_id = int(el_match.group(1))
            text_part = el_match.group(2)
        text = _unquote(text_part)
        if not text:
            return ("error", f"Type command requires quoted text: {s!r}")
        return ("decision", _blank_decision("type", element_id=el_id, text=text, message="Typing text"))
    if verb == "inspect":
        nums = [int(round(float(n))) for n in re.findall(r"-?\d+(?:\.\d+)?", rest)]
        if len(nums) < 2:
            return ("error", f"Inspect needs x y [w h]: {s!r}")
        cx, cy = max(0, min(1000, nums[0])), max(0, min(1000, nums[1]))
        w = max(120, min(600, nums[2])) if len(nums) >= 3 else 260
        h = max(120, min(600, nums[3])) if len(nums) >= 4 else w
        return ("decision", _blank_decision("inspect", x=cx, y=cy, x2=w, y2=h, message=f"Inspect {cx},{cy}"))
    if verb == "drag":
        nums = [int(round(float(n))) for n in re.findall(r"-?\d+(?:\.\d+)?", rest)]
        if len(nums) < 4:
            return ("error", f"Drag needs x1 y1 x2 y2: {s!r}")
        x1, y1, x2, y2 = (max(0, min(1000, v)) for v in nums[:4])
        return ("decision", _blank_decision("drag", x=x1, y=y1, x2=x2, y2=y2, message=f"Drag {x1},{y1}->{x2},{y2}"))
    if verb == "scroll":
        el_match = re.match(r"^#(\d+)\s+(-?\d+)", rest)
        if el_match:
            return ("decision", _blank_decision("scroll", element_id=int(el_match.group(1)),
                                                amount=max(-10, min(10, int(el_match.group(2)))), message="Scrolling"))
        nums = [int(round(float(n))) for n in re.findall(r"-?\d+(?:\.\d+)?", rest)]
        if len(nums) >= 3:
            x, y = max(0, min(1000, nums[0])), max(0, min(1000, nums[1]))
            amt = max(-10, min(10, nums[2]))
            if amt == 0:
                amt = -3
            return ("decision", _blank_decision("scroll", x=x, y=y, amount=amt, message="Scrolling"))
        return ("error", f"Scroll needs x y amount or #id amount: {s!r}")
    if verb in ("click", "double_click", "right_click", "move"):
        el_match = re.match(r"^#(\d+)\b(.*)$", rest)
        if el_match:
            el_id = int(el_match.group(1))
            tail = el_match.group(2).lower()
            actual_kind = verb
            if verb == "click":
                if "double" in tail or "x2" in tail:
                    actual_kind = "double_click"
                elif "right" in tail:
                    actual_kind = "right_click"
            return ("decision", _blank_decision(actual_kind, element_id=el_id, message=f"{actual_kind} #{el_id}"))
        nums = [int(round(float(n))) for n in re.findall(r"-?\d+(?:\.\d+)?", rest)]
        if len(nums) >= 2:
            x, y = max(0, min(1000, nums[0])), max(0, min(1000, nums[1]))
            actual_kind = verb
            lower = rest.lower()
            if verb == "click":
                if "double" in lower or "x2" in lower:
                    actual_kind = "double_click"
                elif "right" in lower:
                    actual_kind = "right_click"
            return ("decision", _blank_decision(actual_kind, x=x, y=y, message=f"{actual_kind} {x},{y}"))
        return ("error", f"{verb} needs #id or x y: {s!r}")
    return None


def iter_stream_lines(chunks):
    """Yield each complete line as chunks stream in (NanoSkydive speed-up)."""
    buf = ""
    for chunk in chunks:
        if not chunk:
            continue
        buf += chunk
        while "\n" in buf:
            line, buf = buf.split("\n", 1)
            stripped = line.strip()
            if stripped:
                yield stripped
    if buf.strip():
        yield buf.strip()


def compact_elements_text(observation, limit=85):
    """Format observed controls using OpenSkydive's compact `#N Role "Name" @x,y` syntax."""
    bounds = getattr(observation, "bounds", None)
    w = max(1, getattr(bounds, "width", 1))
    h = max(1, getattr(bounds, "height", 1))
    left = getattr(bounds, "left", 0)
    top = getattr(bounds, "top", 0)
    lines = []
    for e in getattr(observation, "elements", ())[:limit]:
        eid = e.get("id", 0)
        role = str(e.get("type", "Item"))[:24]
        name = str(e.get("name", "")).replace("\n", " ").strip()[:55]
        cx = max(0, min(1000, round((e["x"] - left) * 1000 / w)))
        cy = max(0, min(1000, round((e["y"] - top) * 1000 / h)))
        tag = f" [{e['source']}]" if e.get("source") else ""
        val = f" ={json.dumps(str(e['value'])[:32], ensure_ascii=False)}" if e.get("value") and e.get("value") != name else ""
        foc = " *focused" if e.get("focused") else ""
        lines.append(f"#{eid} {role} {json.dumps(name, ensure_ascii=False)}{val}{foc}{tag} @{cx},{cy}")
    return lines
