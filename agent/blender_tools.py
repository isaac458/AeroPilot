"""Blender through AeroPilot's own small link (blender_addon.py). Only the tools listed here."""
import json
import logging
import os
import re
import urllib.request
from pathlib import Path

from agent import office_com

log = logging.getLogger(__name__)
PORT = 9877
ADDON = Path(__file__).with_name("blender_addon.py")
RELEVANT = re.compile(r"blender|بلندر|بلاندر", re.IGNORECASE)
MESSAGE = ("هل تسمح لـ AeroPilot بالتحكم المباشر في Blender؟\n"
           "سيتمكن من إضافة العناصر وتعديلها وحذفها في المشهد المفتوح.\n\n"
           "Allow AeroPilot to control Blender directly?\n"
           "It can add, change and delete objects in the open scene.")

TEXT = {"type": "string"}
XYZ = {"type": "array", "items": {"type": "number"}, "description": "[x, y, z], z is up"}
COLOR = {"type": "string", "description": "#RRGGBB"}
PLACE = {"location": XYZ, "rotation": {**XYZ, "description": "degrees [x, y, z]"}, "scale": XYZ}


def _tool(name, description, properties, required):
    return {"name": name, "description": description,
            "inputSchema": {"type": "object", "properties": properties, "required": required}}


TOOLS = [
    _tool("blender_scene", "List the objects in the open Blender scene.", {}, []),
    _tool("blender_add", "Add a shape to the Blender scene. Shapes are 2 units wide before scale.",
          {"shape": {"type": "string", "enum": ["cube", "sphere", "cylinder", "cone", "torus", "plane"]},
           "name": TEXT, "color": COLOR, **PLACE}, ["shape"]),
    _tool("blender_edit", "Move, rotate, scale, recolor or rename a Blender object.",
          {"name": TEXT, "new_name": TEXT, "color": COLOR, **PLACE}, ["name"]),
    _tool("blender_delete", "Delete one Blender object by name.", {"name": TEXT}, ["name"]),
    _tool("blender_animate", "Set a keyframe: give the frame and the values the object has there.",
          {"name": TEXT, "frame": {"type": "integer"}, **PLACE}, ["name", "frame"]),
]
NAMES = {t["name"] for t in TOOLS}
CATEGORY = {name: "pointer_input" for name in NAMES} | {"blender_scene": "observe"}


def user_folders():
    """Blender's per-version settings folders, plus installed versions not opened yet."""
    base = Path(os.environ.get("APPDATA") or Path.home()) / "Blender Foundation" / "Blender"
    versions = {p.name for p in base.glob("*") if re.fullmatch(r"\d+\.\d+", p.name)}
    for root in ("PROGRAMFILES", "PROGRAMFILES(X86)"):
        if os.environ.get(root):
            for found in (Path(os.environ[root]) / "Blender Foundation").glob("Blender *"):
                versions.add(found.name.split()[-1])
    return [base / v for v in sorted(versions) if re.fullmatch(r"\d+\.\d+", v)]


def install():
    """Copy the link into Blender's startup folder. It then loads by itself, with no prompts.

    Returns False when no Blender was found.
    """
    source = ADDON.read_bytes()
    folders = user_folders()
    for folder in folders:
        target = folder / "scripts" / "startup" / "aeropilot_blender.py"
        try:
            if not target.is_file() or target.read_bytes() != source:
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(source)
        except OSError as exc:
            log.warning("blender_install failed error=%s", type(exc).__name__)
    return bool(folders)


def send(name, args):
    token = (office_com.consent_file().parent / "blender_token").read_text(encoding="utf-8").strip()
    request = urllib.request.Request(
        f"http://127.0.0.1:{PORT}/", data=json.dumps({"name": name, "arguments": args}).encode(),
        headers={"content-type": "application/json", "x-aeropilot-token": token})
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))  # never through a proxy
    with opener.open(request, timeout=30) as response:
        return json.loads(response.read())


def _result(text, error=False):
    out = {"content": [{"type": "text", "text": text}]}
    return out | {"isError": True} if error else out


def call(name, args):
    """An MCP-shaped result; every failure is reported to the model, not raised."""
    if name not in NAMES:
        return _result("That Blender tool is not allowed.", True)
    if not office_com.allowed("blender", MESSAGE):
        return _result("The user refused direct control; use the screen tools instead.", True)
    try:
        reply = send(name, args)
    except OSError:  # no token yet, or nothing listening
        return _result("Blender is not connected. Open Blender; if it was already open, "
                       "tell the user to close it and open it again.", True)
    except ValueError:
        return _result("Blender sent an unreadable answer.", True)
    return _result(json.dumps(reply.get("result"), ensure_ascii=False), not reply.get("ok"))
