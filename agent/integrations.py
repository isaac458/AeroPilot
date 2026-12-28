"""Set a program up the first time a task needs it, with no steps for the user."""
import json
import logging
import os
import socket
import subprocess
import sys
import time
from pathlib import Path

import httpx

from agent import blockbench_mcp, office_com

log = logging.getLogger(__name__)
PLUGIN_URL = "https://jasonjgardner.github.io/blockbench-mcp-plugin/mcp.js"


def load():
    try:
        return json.loads(office_com.consent_file().read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def remember(key, value):
    saved = load()
    saved[key] = value
    path = office_com.consent_file()
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(saved), encoding="utf-8")


def find_blockbench():
    for root in ("LOCALAPPDATA", "PROGRAMFILES", "PROGRAMFILES(X86)"):
        base = os.environ.get(root)
        if not base:
            continue
        for sub in ("Programs/Blockbench", "Blockbench"):
            exe = Path(base) / sub / "Blockbench.exe"
            if exe.is_file():
                return exe
    return None


def blockbench_running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq Blockbench.exe"], capture_output=True,
                         text=True, errors="replace", creationflags=0x08000000)
    return "blockbench.exe" in out.stdout.lower()


def download_plugin():
    reply = httpx.get(PLUGIN_URL, timeout=60, follow_redirects=False)
    reply.raise_for_status()
    if not 10_000 < len(reply.content) < 30_000_000:
        raise ValueError("Unexpected plugin file.")
    path = office_com.consent_file().parent / "plugins" / "mcp.js"  # the name is the plugin id
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(reply.content)
    return path


def _script(plugin):
    return ("(async () => { const wait = ms => new Promise(r => setTimeout(r, ms)); "
            "for (let i = 0; i < 200 && typeof Plugin === 'undefined'; i++) await wait(100); "
            "await wait(3000); "
            "if (!Plugins.registered.mcp || !Plugins.registered.mcp.installed) { "
            f"const p = {json.dumps(str(plugin))}; "
            "await new Plugin().loadFromFile({path: p, name: p, content: ''}, false); } "
            "return true; })()")


def install_blockbench(exe, plugin):
    """Open Blockbench with a temporary local debug port and load the plugin through it.

    Blockbench remembers installed plugins only in its own storage, so copying the file
    is not enough. The port exists only until Blockbench is closed again below.
    """
    from websockets.sync.client import connect
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    subprocess.Popen([str(exe), f"--remote-debugging-port={port}"])
    page, deadline = None, time.monotonic() + 60
    while page is None and time.monotonic() < deadline:
        time.sleep(1)
        try:
            pages = httpx.get(f"http://127.0.0.1:{port}/json", trust_env=False, timeout=2).json()
            page = next((p for p in pages if p.get("type") == "page"
                         and "index.html" in p.get("url", "")), None)
        except (httpx.HTTPError, ValueError):
            pass
    if page is None:
        raise TimeoutError("Blockbench did not open.")
    with connect(page["webSocketDebuggerUrl"], max_size=None, proxy=None) as ws:
        def evaluate(number, expression):
            ws.send(json.dumps({"id": number, "method": "Runtime.evaluate", "params": {
                "expression": expression, "awaitPromise": True, "returnByValue": True}}))
            while True:
                reply = json.loads(ws.recv(timeout=180))  # Blockbench asks for network access
                if reply.get("id") == number:
                    return reply
        try:
            reply = evaluate(1, _script(plugin))
            if "exceptionDetails" in reply.get("result", {}):
                raise RuntimeError("Blockbench could not load the plugin.")
            for _ in range(30):  # success means the server really answers
                try:
                    blockbench_mcp.Client(blockbench_mcp.url()).close()
                    return
                except Exception:
                    time.sleep(1)
            raise RuntimeError("The plugin server did not start.")
        finally:
            ws.send(json.dumps({"id": 9, "method": "Runtime.evaluate",
                                "params": {"expression": "window.close()"}}))


def info(message):
    import ctypes
    ctypes.windll.user32.MessageBoxW(0, message, "AeroPilot", 0x40 | 0x10000 | 0x40000)


def server_answers():
    try:
        blockbench_mcp.Client(blockbench_mcp.url()).close()
        return True
    except Exception:
        return False


def ensure_blockbench():
    """Called when a task is about Blockbench: offer the setup the first time only.

    Returns "missing" when Blockbench is not on this PC, else None.
    """
    if sys.platform != "win32":
        return None
    saved = load()
    if saved.get("blockbench") is False:
        return None
    if server_answers():  # already set up: never ask again
        remember("blockbench", True)
        remember("blockbench_installed", True)
        return None
    if saved.get("blockbench_installed"):
        return None
    exe = find_blockbench()
    if exe is None:
        return None if blockbench_running() else "missing"  # it may be a portable copy
    if not saved.get("blockbench") and not office_com.ask("هذه المهمة تحتاج Blockbench. هل أضيف له إضافة التحكم المباشر؟\n"
                          "سيتم تنزيلها وتركيبها تلقائياً. إذا طلب Blockbench الوصول للشبكة وافق."):
        remember("blockbench", False)
        return None
    remember("blockbench", True)  # the question is never repeated, even if setup fails
    while blockbench_running():
        if not office_com.ask("احفظ عملك وأغلق Blockbench ثم اضغط نعم. (لا = لاحقاً)"):
            return None
    try:
        install_blockbench(exe, download_plugin())
    except Exception as exc:  # offered again next time
        log.warning("blockbench_setup failed error=%s detail=%s", type(exc).__name__, str(exc)[:200])
        info("تعذر تركيب إضافة Blockbench.")
        return None
    remember("blockbench_installed", True)
    return None
