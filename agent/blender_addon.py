"""AeroPilot link, run inside Blender from scripts/startup. A few fixed modelling commands,
this PC only, and only for a caller that knows the token. It never runs code it receives."""
import json
import math
import os
import queue
import secrets
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import bpy

PORT = 9877
JOBS = queue.Queue()
SHAPES = {"cube": "primitive_cube_add", "sphere": "primitive_uv_sphere_add",
          "cylinder": "primitive_cylinder_add", "cone": "primitive_cone_add",
          "torus": "primitive_torus_add", "plane": "primitive_plane_add"}


def token_file():
    return Path(os.environ.get("APPDATA") or Path.home()) / "AeroPilot" / "blender_token"


def token():
    path = token_file()
    try:
        saved = path.read_text(encoding="utf-8").strip()
    except OSError:
        saved = ""
    if not saved:
        path.parent.mkdir(parents=True, exist_ok=True)
        saved = secrets.token_hex(24)
        path.write_text(saved, encoding="utf-8")
    return saved


def _three(value):
    if len(value) != 3 or not all(math.isfinite(float(v)) for v in value):
        raise ValueError("Give three numbers.")
    return [float(v) for v in value]


def _find(name):
    found = bpy.data.objects.get(str(name))
    if found is None:
        raise ValueError(f"There is no object called {name}.")
    return found


def _paint(obj, color):
    text = str(color).lstrip("#")
    if len(text) != 6:
        raise ValueError("Color must be #RRGGBB.")
    # Blender wants linear colour, the hex code is sRGB
    rgb = [int(text[i:i + 2], 16) / 255 for i in (0, 2, 4)]
    rgb = [c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4 for c in rgb] + [1.0]
    material = bpy.data.materials.new(f"{obj.name} color")
    material.diffuse_color = rgb
    material.use_nodes = True
    shader = material.node_tree.nodes.get("Principled BSDF")
    if shader:
        shader.inputs["Base Color"].default_value = rgb
    obj.data.materials.clear()
    obj.data.materials.append(material)


def _place(obj, args):
    if "location" in args:
        obj.location = _three(args["location"])
    if "rotation" in args:
        obj.rotation_euler = [math.radians(v) for v in _three(args["rotation"])]
    if "scale" in args:
        obj.scale = _three(args["scale"])


def run(name, args):
    """Carry out one command; called on Blender's main thread only."""
    if name == "blender_scene":
        return [{"name": o.name, "type": o.type, "location": [round(v, 3) for v in o.location],
                 "size": [round(v, 3) for v in o.dimensions]} for o in bpy.context.scene.objects][:200]
    if name == "blender_add":
        add = getattr(bpy.ops.mesh, SHAPES[args["shape"]])
        add(location=_three(args.get("location", [0, 0, 0])))
        obj = bpy.context.active_object
        if args.get("name"):
            obj.name = str(args["name"])[:60]
        _place(obj, args)
        if args.get("color"):
            _paint(obj, args["color"])
        return f"Added {obj.name}."
    if name not in ("blender_edit", "blender_delete", "blender_animate"):
        raise ValueError("Unknown command.")
    obj = _find(args["name"])
    if name == "blender_delete":
        bpy.data.objects.remove(obj, do_unlink=True)
        return f"Deleted {args['name']}."
    _place(obj, args)
    if name == "blender_edit":
        if args.get("color"):
            _paint(obj, args["color"])
        if args.get("new_name"):
            obj.name = str(args["new_name"])[:60]
    else:
        frame = int(args["frame"])
        for key, path in (("location", "location"), ("rotation", "rotation_euler"), ("scale", "scale")):
            if key in args:
                obj.keyframe_insert(data_path=path, frame=frame)
        bpy.context.scene.frame_end = max(bpy.context.scene.frame_end, frame)
    return f"Updated {obj.name}."


def pump():
    while not JOBS.empty():
        name, args, box, done = JOBS.get()
        try:
            box.update(ok=True, result=run(name, args))
            if name != "blender_scene":
                bpy.ops.ed.undo_push(message="AeroPilot")  # Ctrl+Z works
        except Exception as exc:
            box.setdefault("ok", False)
            box.setdefault("result", f"{type(exc).__name__}: {exc}")
        done.set()
    return 0.1


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        given = self.headers.get("x-aeropilot-token", "")
        if not secrets.compare_digest(given.encode(), token().encode()):
            self.send_error(403)
            return
        try:
            message = json.loads(self.rfile.read(min(int(self.headers["content-length"]), 100_000)))
            name, args = message["name"], message.get("arguments") or {}
        except (ValueError, KeyError, TypeError):
            self.send_error(400)
            return
        box, done = {}, threading.Event()
        if name != "ping":
            JOBS.put((name, args, box, done))
            if not done.wait(25):
                box = {"ok": False, "result": "Blender did not answer. It may or may not have done it."}
        body = json.dumps(box or {"ok": True, "result": "pong"}).encode()
        self.send_response(200)
        self.send_header("content-type", "application/json")
        self.send_header("content-length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


class Server(ThreadingHTTPServer):
    allow_reuse_address = False  # on Windows reuse would let two Blenders share the port


_SERVER = None


def register():
    global _SERVER
    if _SERVER or bpy.app.background:
        return
    try:
        _SERVER = Server(("127.0.0.1", PORT), Handler)
    except OSError:
        return  # another Blender window already has it
    token()
    threading.Thread(target=_SERVER.serve_forever, daemon=True).start()
    bpy.app.timers.register(pump, persistent=True)


def unregister():
    global _SERVER
    if _SERVER:
        _SERVER.shutdown()
        _SERVER.server_close()
        _SERVER = None
