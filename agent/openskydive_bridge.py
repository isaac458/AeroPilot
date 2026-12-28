"""Adapter for the unmodified OpenSkydive 0.1.4 live tool engine.

OpenSkydive owns the Live tool contract, command parser, target-reference
resolution and repeated-click guard. AeroPilot remains the Windows execution
host: every resulting command is translated into the existing validated
LiveAgent/Control/DesktopDriver path.
"""

from __future__ import annotations

import asyncio
import time
from dataclasses import dataclass, field
from typing import Any

from vendor.openskydive.openskydive.commands import Command, Rejected, parse_line
from vendor.openskydive.openskydive import draw as skydive_draw
from vendor.openskydive.openskydive.live.resolve import Found
from computer.target_resolver import match_candidates


def _norm(pixel: int, size: int) -> int:
    return max(0, min(1000, round(int(pixel) * 1000 / max(1, int(size) - 1))))


@dataclass
class LocalPointResult:
    """Small implementation of OpenSkydive's pointer result shape.

    Importing the optional remote Dexter pointer module also imports msgpack;
    AeroPilot's local UIA/OCR pointer does not need that dependency.
    """

    status: str
    detail: str = ""
    steps: int = 0
    step_ms: list[float] = field(default_factory=list)
    inference_ms: list[float] = field(default_factory=list)
    lines: list[str] = field(default_factory=list)
    setup_ms: float = 0.0
    first_press_ms: float | None = None

    def summary(self):
        text = f"pointer {self.status}"
        if self.detail:
            text += f" ({self.detail})"
        return text


class _Resolver:
    """Use AeroPilot's bilingual, fresh UIA/OCR resolver behind OpenSkydive."""

    def __init__(self, owner, ring):
        self.owner, self.ring = owner, ring
        self.stats = {"ax": 0, "ax_choice": 0, "grounder": 0, "miss": 0}

    async def find(self, target: str, *, wait_s: float = 1.5):
        started = time.perf_counter()
        result = await asyncio.to_thread(self.owner._find, str(target or ""), "auto")
        controls = result.get("controls", []) if isinstance(result, dict) else []
        frame = self.ring.newest()
        if not result.get("ok") or not result.get("found") or not controls or frame is None:
            self.stats["miss"] += 1
            return None
        # A wrong click is worse than a miss: refuse weak or tied matches.
        status, item, score = match_candidates(str(target or ""), [
            {**control, "name": control.get("label", ""), "type": control.get("role", "")}
            for control in controls
        ])
        if status != "matched":
            self.stats["miss"] += 1
            return None
        self.stats["ax"] += 1
        return Found(
            x=round(int(item.get("x", 0)) * max(0, frame.width - 1) / 1000),
            y=round(int(item.get("y", 0)) * max(0, frame.height - 1) / 1000),
            label=str(item.get("label") or target)[:120], via="aeropilot-uia-ocr",
            ms=(time.perf_counter() - started) * 1000, score=min(1.0, score / 100),
            role=str(item.get("role") or ""), target=str(target or ""),
        )


class AeroPilotPointer:
    """OpenSkydive pointer lane grounded by AeroPilot's local UIA/OCR resolver.

    The returned click is sent back through OpenSkydive's normal dispatcher,
    so its safety gate, AeroPilot approval, stale-frame check and Windows
    executor still own the actual input event.
    """

    name = "AeroPilot UIA/OCR"

    def __init__(self, resolver):
        self.resolver = resolver

    async def point(self, instruction, *, frames, dispatch, should_stop=lambda: False,
                    stop_after_press=False):
        started = time.perf_counter()
        if should_stop():
            return LocalPointResult("stopped", "cancelled before target search")
        found = await self.resolver.find(str(instruction or ""))
        elapsed_ms = (time.perf_counter() - started) * 1000
        if found is None:
            return LocalPointResult(
                "impossible", "No unique visible control matched the requested target.",
                setup_ms=elapsed_ms,
            )
        if should_stop():
            return LocalPointResult("stopped", "cancelled before click", setup_ms=elapsed_ms)
        line = f"click {int(found.x)} {int(found.y)}"
        accepted = await dispatch(line)
        status = "done" if accepted else "error"
        detail = "matched a visible control" if accepted else "the grounded click was rejected or unverified"
        return LocalPointResult(
            status, detail, steps=1 if accepted else 0,
            step_ms=[elapsed_ms], setup_ms=elapsed_ms,
            first_press_ms=elapsed_ms if accepted else None, lines=[line],
        )


def command_to_action(command: Command, width: int, height: int) -> dict[str, Any]:
    """Translate a parsed OpenSkydive command to AeroPilot's existing tool contract."""
    a = command.args
    verb = command.verb
    point = lambda x, y: (_norm(x, width), _norm(y, height))
    if verb in {"click", "double", "move", "scroll"}:
        x, y = point(a.get("x", 0), a.get("y", 0))
        if verb == "click":
            count = int(a.get("count", 1))
            button = str(a.get("button", "left"))
            if count > 2:
                raise ValueError("AeroPilot supports single and double clicks, not triple-click.")
            action = "right_click" if button == "right" else ("double_click" if count == 2 else "click")
            return {"action": action, "x": x, "y": y}
        if verb == "double":
            return {"action": "double_click", "x": x, "y": y}
        if verb == "move":
            return {"action": "move", "x": x, "y": y}
        dy = int(a.get("dy", 0))
        dx = int(a.get("dx", 0))
        delta = dy if dy else dx
        if delta == 0:
            raise ValueError("Scroll needs a nonzero horizontal or vertical delta.")
        return {"action": "scroll", "x": x, "y": y, "amount": max(-10, min(10, delta))}
    if verb == "drag":
        x, y = point(a["x1"], a["y1"])
        x2, y2 = point(a["x2"], a["y2"])
        return {"action": "drag", "x": x, "y": y, "x2": x2, "y2": y2}
    if verb == "type":
        return {"action": "type", "text": str(a.get("text", ""))}
    if verb == "press":
        keys = a.get("keys", [])
        windows_aliases = {
            "CMD": "WIN", "COMMAND": "WIN", "META": "WIN", "SUPER": "WIN",
            "OPTION": "ALT", "OPT": "ALT", "CONTROL": "CTRL", "CTL": "CTRL",
            "RETURN": "ENTER", "ESCAPE": "ESC",
        }
        normalized = [windows_aliases.get(str(key).upper(), str(key).upper()) for key in keys]
        return {"action": "key", "key": "+".join(normalized)}
    if verb == "open":
        return {"action": "open_app", "app_name": str(a.get("text", ""))}
    if verb == "close":
        return {"action": "close_app", "app_name": str(a.get("text", ""))}
    if verb == "wait":
        return {"action": "wait", "seconds": max(0.0, int(a.get("ms", 0)) / 1000)}
    if verb == "say":
        return {"action": "say", "text": str(a.get("text", ""))}
    if verb in {"hold", "release", "copy", "inspect", "focus", "el_focus", "el_press", "el_type"}:
        raise ValueError(f"OpenSkydive command '{verb}' is not supported by AeroPilot's current shared driver.")
    return {"action": "annotation", "command": command}


def command_to_draw(command: Command, width: int, height: int) -> dict[str, Any]:
    """Map OpenSkydive drawing grammar into AeroPilot's click-through overlay."""
    a = command.args
    verb = command.verb
    if verb not in skydive_draw.ALL_DRAW_VERBS:
        raise ValueError(f"OpenSkydive drawing '{verb}' is not a draw command.")
    if verb == "clear":
        return {"clear": True}
    if verb == "erase":
        raise ValueError("AeroPilot can clear all annotations, but cannot erase a named or partial mark yet.")
    keep = bool(a.get("keep", False))
    if verb in {"answer", "card"}:
        return {"answer": str(a.get("text", ""))[:4000], "keep": keep}

    def pt(x, y):
        return _norm(x, width), _norm(y, height)

    if verb in {"circle", "ellipse"}:
        cx, cy = int(a.get("x", 0)), int(a.get("y", 0))
        rx = int(a.get("r", 24)) if verb == "circle" else max(1, int(a.get("w", 48)) // 2)
        ry = rx if verb == "circle" else max(1, int(a.get("h", 48)) // 2)
        x, y = pt(cx - rx, cy - ry)
        x2, y2 = pt(cx + rx, cy + ry)
        style, label, number = "circle", str(a.get("label", "")), int(a.get("n", 1))
    elif verb in {"box", "highlight"}:
        x, y = pt(a.get("x", 0), a.get("y", 0))
        x2, y2 = pt(int(a.get("x", 0)) + int(a.get("w", 48)),
                    int(a.get("y", 0)) + int(a.get("h", 32)))
        style, label, number = "box", str(a.get("label", "")), int(a.get("n", 1))
    elif verb in {"arrow", "line"}:
        x, y = pt(a.get("x1", 0), a.get("y1", 0))
        x2, y2 = pt(a.get("x2", 0), a.get("y2", 0))
        style, label, number = ("arrow" if verb == "arrow" else "line"), str(a.get("label", "")), 1
    elif verb == "step":
        cx, cy = int(a.get("x", 0)), int(a.get("y", 0))
        x, y = pt(cx - 16, cy - 16)
        x2, y2 = pt(cx + 16, cy + 16)
        style, label, number = "circle", str(a.get("label", "")), int(a.get("n", 1))
    elif verb in {"label", "text"}:
        x, y = pt(a.get("x", 0), a.get("y", 0))
        x2, y2 = pt(int(a.get("x", 0)) + 160, int(a.get("y", 0)) + 40)
        style, label, number = "label", str(a.get("text", "")), 1
    elif verb in {"stroke", "pen", "marker"}:
        if verb == "stroke":
            points = [(int(x), int(y)) for x, y in a.get("pts", [])]
        else:
            px, py = int(a.get("x", 0)), int(a.get("y", 0))
            points = [(px, py)]
            for dx, dy in a.get("moves", []):
                px, py = px + int(dx), py + int(dy)
                points.append((px, py))
        if len(points) < 2:
            raise ValueError(f"OpenSkydive drawing '{verb}' needs at least two points.")
        # The native AeroPilot overlay accepts six marks per request. Preserve
        # the path's endpoints and spread intermediate samples across it.
        last = len(points) - 1
        indexes = sorted({round(index * last / min(last, 6)) for index in range(min(last, 6) + 1)})
        items = []
        for left, right in zip(indexes, indexes[1:]):
            x, y = pt(*points[left])
            x2, y2 = pt(*points[right])
            items.append({"style": "line", "color": _draw_color(a.get("color")),
                          "number": 1, "label": "", "x": x, "y": y, "x2": x2, "y2": y2})
        return {"items": items, "keep": keep}
    else:
        raise ValueError(f"OpenSkydive drawing '{verb}' is not supported by AeroPilot's current overlay.")

    return {"items": [{"style": style, "color": _draw_color(a.get("color")),
                       "number": number, "label": label[:120], "x": x, "y": y,
                       "x2": x2, "y2": y2}], "keep": keep}


def _draw_color(value):
    color = str(value or "accent").casefold()
    color = {"indigo": "violet", "purple": "violet", "gray": "accent", "white": "accent",
             "black": "accent", "pink": "red", "brown": "amber", "orange": "amber",
             "yellow": "amber", "mint": "green", "teal": "blue", "cyan": "blue"}.get(color, color)
    return color if color in {"accent", "blue", "green", "amber", "violet", "red"} else "accent"


def parse_command(line: str, width: int, height: int):
    """Call the vendored upstream parser without modifying its grammar."""
    parsed = parse_line(line, width=width, height=height)
    if isinstance(parsed, Rejected):
        raise ValueError(parsed.reason)
    if parsed is None:
        raise ValueError("The line is not an OpenSkydive command.")
    return parsed

