import json
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pytest

from agent import blockbench_mcp, mcp_runtime, office_com

SEEN = []


class Fake(BaseHTTPRequestHandler):
    def do_POST(self):
        message = json.loads(self.rfile.read(int(self.headers["content-length"])))
        SEEN.append((message.get("method"), self.headers.get("mcp-session-id")))
        if "id" not in message:
            self.send_response(202)
            self.end_headers()
            return
        result = {}
        if message["method"] == "tools/list":
            props = {"name": {"type": "string"}, "data": {"type": "string"}}
            result = {"tools": [{"name": n, "description": "d",
                                 "inputSchema": {"type": "object", "properties": props}}
                                for n in ("place_cube", "create_texture", "risky_eval")]}
        elif message["method"] == "tools/call":
            result = {"content": [{"type": "text", "text": "placed"}]}
        self.send_response(200)
        self.send_header("content-type", "text/event-stream")
        self.send_header("mcp-session-id", "s1")
        self.end_headers()
        reply = json.dumps({"jsonrpc": "2.0", "id": message["id"], "result": result})
        self.wfile.write(f"event: message\ndata: {reply}\n\n".encode())

    def log_message(self, *args):
        pass


@pytest.fixture
def client(monkeypatch):
    server = ThreadingHTTPServer(("127.0.0.1", 0), Fake)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    monkeypatch.setenv("AEROPILOT_BLOCKBENCH_URL", f"http://127.0.0.1:{server.server_port}/bb-mcp")
    client = blockbench_mcp.connect("سوي مجسم صاروخ", "")
    yield client
    client.close()
    server.shutdown()
    server.server_close()


def test_only_safe_tools_and_arguments(client):
    tools = {t["name"]: t for t in client.tools}
    assert set(tools) == {"place_cube", "create_texture"}
    assert "data" not in tools["create_texture"]["inputSchema"]["properties"]
    assert SEEN[-1] == ("tools/list", "s1")


def test_approval_gates_every_call(client, monkeypatch):
    monkeypatch.setattr(office_com, "allowed", lambda *_: False)
    assert blockbench_mcp.call(client, "place_cube", {})["isError"]
    monkeypatch.setattr(office_com, "allowed", lambda *_: True)
    assert blockbench_mcp.call(client, "place_cube", {})["content"][0]["text"] == "placed"
    assert blockbench_mcp.call(client, "risky_eval", {})["isError"]
    assert blockbench_mcp.call(client, "create_texture", {"data": "C:/x.png"})["isError"]


def test_unrelated_task_and_remote_address(monkeypatch):
    assert blockbench_mcp.connect("افتح يوتيوب", "chrome.exe: x") is None
    monkeypatch.setenv("AEROPILOT_BLOCKBENCH_URL", "http://example.com/bb-mcp")
    assert blockbench_mcp.connect("open blockbench", "") is None


def test_refs_and_verdict():
    args = {"target": "[ref=e47]", "text": "[ref=e1]", "fields": [{"ref": "ref=f4e46"}]}
    assert mcp_runtime.clean_refs(args) == {"target": "e47", "text": "[ref=e1]",
                                            "fields": [{"ref": "f4e46"}]}
    assert mcp_runtime.verdict("تم.\n\nDONE: فتح") is True
    assert mcp_runtime.verdict("FAILED: no") is False
    assert mcp_runtime.verdict("تم كتابة القصة") is None
