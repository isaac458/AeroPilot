"""Cursor movement at the speed chosen in Settings, and clicks with Ctrl or Shift held.

Windows-MCP moves at a fixed speed, so the cursor is glided to the target here first.
"""
import math
import sys
import time

MODIFIERS = {"ctrl": 0x11, "shift": 0x10, "alt": 0x12}
BUTTONS = {"left": (0x0002, 0x0004), "right": (0x0008, 0x0010)}  # down, up
EXTRA_TOOLS = ("Click", "Move", "modifier_click")


def seconds_for(distance, speed):
    """100 is instant; 1 takes up to a second and a half."""
    speed = max(1, min(100, int(speed)))
    return (100 - speed) / 99 * min(1.5, 0.4 + distance / 2000)


def point(value):
    """[x, y] from a list or from text like "[10, 20]"; None if it is neither."""
    if isinstance(value, str):
        value = value.strip("[]() ").split(",")
    try:
        x, y = value
        return int(x), int(y)
    except (TypeError, ValueError):
        return None


def _user32():
    if sys.platform != "win32":
        raise OSError("Windows only.")
    import ctypes
    return ctypes.windll.user32


def position():
    import ctypes
    from ctypes import wintypes
    spot = wintypes.POINT()
    _user32().GetCursorPos(ctypes.byref(spot))
    return spot.x, spot.y


def move_to(x, y):
    _user32().SetCursorPos(x, y)


def glide(target, speed, cancel=None):
    start = position()
    duration = seconds_for(math.dist(start, target), speed)
    steps = int(duration / 0.01)
    for i in range(1, steps):
        if cancel is not None and cancel.is_set():
            return
        t = i / steps
        ease = t * t * (3 - 2 * t)  # slow start and stop
        move_to(*(round(a + (b - a) * ease) for a, b in zip(start, target)))
        time.sleep(0.01)
    move_to(*target)


def prepare(name, args, speed, cancel, tools):
    """Before a pointer call: move there visibly, and give a drag its duration."""
    if name not in EXTRA_TOOLS:
        return
    drag = name == "Move" and str(args.get("drag", "")).lower() == "true"
    target = point(args.get("from_loc") if drag else args.get("loc"))
    if target:
        glide(target, speed, cancel)
    if drag and args.get("duration") is None and any(
            t["name"] == "Move" and "duration" in t.get("inputSchema", {}).get("properties", {})
            for t in tools):
        end = point(args.get("loc"))
        if end:
            distance = math.dist(target or position(), end)
            args["duration"] = round(max(0.1, seconds_for(distance, speed)), 2)


def modifier_click(args):
    target = point(args.get("loc"))
    keys = [MODIFIERS[k] for k in args.get("keys") or []]
    down, up = BUTTONS[args.get("button") or "left"]
    if not target or not keys:
        raise ValueError("Give loc [x, y] and at least one of ctrl, shift, alt.")
    user = _user32()
    move_to(*target)
    try:
        for key in keys:
            user.keybd_event(key, 0, 0, 0)
        time.sleep(0.05)
        user.mouse_event(down, 0, 0, 0, 0)
        user.mouse_event(up, 0, 0, 0, 0)
        time.sleep(0.05)
    finally:  # a modifier left held would break the user's keyboard
        for key in reversed(keys):
            user.keybd_event(key, 0, 2, 0)
    return f"Clicked at {list(target)} holding {'+'.join(args['keys'])}."
