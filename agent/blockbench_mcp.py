"""Blockbench through jasonjgardner/blockbench-mcp-plugin (MCP over HTTP, this PC only).

Only the modelling tools listed here are offered: never risky_eval, UI clicking,
import or export. The user is asked once before AeroPilot controls Blockbench.
"""
import json
import logging
import math
import os
import re
from urllib.parse import urlsplit

import httpx

from agent import office_com

log = logging.getLogger(__name__)

ALLOWED = {
    "get_project_info": "observe", "list_outline": "observe", "list_textures": "observe",
    "capture_screenshot": "observe", "create_project": "launch",
    "add_group": "pointer_input", "place_cube": "pointer_input", "modify_cube": "pointer_input",
    "duplicate_element": "pointer_input", "rename_element": "pointer_input",
    "remove_element": "pointer_input", "create_cylinder": "pointer_input",
    "create_sphere": "pointer_input", "create_texture": "pointer_input",
    "apply_texture": "pointer_input", "paint_fill_tool": "pointer_input",
    "create_animation": "pointer_input", "manage_keyframes": "pointer_input",
}
ALLOWED.update({"place_mesh": "pointer_input", "add_cone": "pointer_input", "add_fins": "pointer_input"})
_N = {"type": "number"}
SHAPES = [
    {"name": "add_cone", "description": "A pointed cone (rocket nose, roof). base_y is its bottom.",
     "inputSchema": {"type": "object", "properties": {"name": {"type": "string"}, "base_y": _N,
                     "diameter": _N, "height": _N}, "required": ["base_y", "diameter", "height"]}},
    {"name": "add_fins", "description": "Triangular fins evenly around a vertical body. base_y is their "
     "bottom, body_radius where they start, span how far they stick out.",
     "inputSchema": {"type": "object", "properties": {"base_y": _N, "body_radius": _N, "span": _N,
                     "height": _N, "count": {"type": "integer"}},
                     "required": ["base_y", "body_radius", "span", "height"]}},
]


def shape_call(name, args):
    """Turn add_cone / add_fins into the plugin's place_mesh, so the geometry is computed, not guessed."""
    y, height = float(args["base_y"]), float(args["height"])
    if name == "add_cone":
        radius, sides = float(args["diameter"]) / 2, 16
        points = [[round(radius * math.cos(2 * math.pi * i / sides), 3), 0,
                   round(radius * math.sin(2 * math.pi * i / sides), 3)] for i in range(sides)]
        points.append([0, height, 0])
        faces = [[i, sides, (i + 1) % sides] for i in range(sides)]
        faces += [[0, i, i + 1] for i in range(1, sides - 1)]
        meshes = [{"name": str(args.get("name") or "Cone"), "position": [0, y, 0],
                   "scale": [1, 1, 1], "vertices": points, "faces": faces}]
    else:
        inner, span = float(args["body_radius"]), float(args["span"])
        count = min(max(int(args.get("count") or 4), 2), 8)
        outline = [(inner, 0), (inner + span, 0), (inner, height)]
        points = [[x, up, z] for z in (0.5, -0.5) for x, up in outline]
        faces = [[0, 1, 2], [3, 5, 4], [0, 3, 4, 1], [0, 2, 5, 3], [1, 4, 5, 2]]
        meshes = [{"name": f"Fin{k + 1}", "position": [0, y, 0], "rotation": [0, 360 * k / count, 0],
                   "scale": [1, 1, 1], "vertices": points, "faces": faces} for k in range(count)]
    return "place_mesh", {"elements": meshes}


BLOCKED_ARGS = {"create_texture": ("data",)}  # can load a file or a web address
RELEVANT = re.compile(r"blockbench|block bench|بلو?ك ?ب[اي]?ن[شس]|مجسم|موديل|\.bbmodel", re.IGNORECASE)
MESSAGE = ("هل تسمح لـ AeroPilot بالتحكم المباشر في Blockbench؟\n"
           "سيتمكن من إنشاء العناصر وتعديلها وحذفها في المشروع المفتوح.\n\n"
           "Allow AeroPilot to control Blockbench directly?\n"
           "It can add, change and delete parts of the open model.")


def url():
    address = os.environ.get("AEROPILOT_BLOCKBENCH_URL") or "http://localhost:3000/bb-mcp"
    # The plugin has no password, so never talk to another computer.
    if urlsplit(address).hostname not in ("localhost", "127.0.0.1", "::1"):
        raise ValueError("Blockbench must be on this computer.")
    return address


def _slim(schema, depth=0):
    """Drop nested descriptions: the schemas are sent with every model request."""
    if isinstance(schema, list):
        return [_slim(v, depth + 1) for v in schema]
    if not isinstance(schema, dict):
        return schema
    out = {}
    for key, value in schema.items():
        if key in ("$schema", "markdownDescription") or (key == "description" and depth > 2
                                                         and isinstance(value, str)):
            continue
        if key == "properties":  # these keys are argument names, not schema words
            out[key] = {name: _slim(v, depth + 2) for name, v in value.items()}
        else:
            out[key] = _slim(value, depth + 1)
    return out


class Client:
    def __init__(self, address, timeout=30):
        self.address, self.next_id = address, 0
        self.http = httpx.Client(trust_env=False, timeout=httpx.Timeout(timeout, connect=1.0))
        self.headers = {"Accept": "application/json, text/event-stream"}
        try:
            self.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                        "clientInfo": {"name": "AeroPilot", "version": "1"}})
            self.http.post(address, headers=self.headers,
                           json={"jsonrpc": "2.0", "method": "notifications/initialized"})
            self.refresh()
        except Exception:
            self.close()
            raise

    def refresh(self):
        """The plugin lists modelling tools only once a project is open, so ask again."""
        found = self.request("tools/list", {})["tools"]
        self.tools = []
        for tool in found:
            if tool["name"] not in ALLOWED:
                continue
            schema = _slim(tool.get("inputSchema") or {"type": "object"})
            for name in BLOCKED_ARGS.get(tool["name"], ()):
                schema.get("properties", {}).pop(name, None)
            self.tools.append({"name": tool["name"], "inputSchema": schema,
                               "description": tool.get("description", "")[:300]})
        if any(tool["name"] == "place_mesh" for tool in self.tools):  # needs a mesh format
            self.tools += SHAPES

    def request(self, method, params):
        self.next_id += 1
        body = {"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params}
        with self.http.stream("POST", self.address, headers=self.headers, json=body) as response:
            response.raise_for_status()
            session = response.headers.get("mcp-session-id")
            if session:
                self.headers["mcp-session-id"] = session
            if "text/event-stream" in response.headers.get("content-type", ""):
                replies = (json.loads(line[5:]) for line in response.iter_lines()
                           if line.startswith("data:") and line[5:].strip())
            else:
                replies = iter([json.loads(response.read())])
            for reply in replies:
                if reply.get("id") == self.next_id and "method" not in reply:
                    if "error" in reply:
                        raise RuntimeError(str(reply["error"].get("message", "rejected"))[:300])
                    return reply["result"]
        raise RuntimeError("Blockbench did not answer.")

    def close(self):
        self.http.close()


def connect(request, window):
    """A client when the task is about Blockbench and its server is running, else None."""
    if not (window.lower().startswith("blockbench") or RELEVANT.search(request)):
        return None
    try:
        return Client(url())
    except Exception as exc:  # not running or no plugin
        log.warning("blockbench_connect failed error=%s detail=%s", type(exc).__name__, str(exc)[:200])
        return None


def call(client, name, args):
    """An MCP result; every failure is reported to the model, not raised."""
    try:
        if name not in ALLOWED:
            raise PermissionError("That Blockbench tool is not allowed.")
        if any(key in args for key in BLOCKED_ARGS.get(name, ())):
            raise PermissionError("Loading images from a file or address is not allowed.")
        if not office_com.allowed("blockbench", MESSAGE):
            raise PermissionError("The user refused direct control; use the screen tools instead.")
        if name in ("add_cone", "add_fins"):
            name, args = shape_call(name, args)
        return client.request("tools/call", {"name": name, "arguments": args})
    except Exception as exc:
        return {"isError": True, "content": [{"type": "text", "text": f"{type(exc).__name__}: {exc}"}]}
