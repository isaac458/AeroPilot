"""Paired localhost-only DOM bridge for Chromium extension grounding."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hmac
import json
import logging
import re
import secrets
import threading
import time
from urllib.parse import parse_qs, urlsplit, urlunsplit

log = logging.getLogger(__name__)

DEFAULT_BRIDGE_PORT = 47615
MAX_PAYLOAD_BYTES = 65536
STALE_DOM_SECONDS = 3.0
PAIRING_SECONDS = 180.0
NONCE_SECONDS = 8.0
_EXTENSION_ID = re.compile(r"^[a-p]{32}$")
_SENSITIVE_LABEL = re.compile(
    r"(?:password|passcode|one[ -]?time|verification|otp|auth(?:entication)?|"
    r"api[ -]?key|access[ -]?token|secret|credit|debit|card[ -]?(?:number|no)|"
    r"cvv|cvc|iban|bank[ -]?(?:account|routing)|security[ -]?code|e[ -]?mail)",
    re.IGNORECASE,
)


def _clean_url(value):
    """Keep the page origin/path only; queries and fragments often hold secrets."""
    try:
        parts = urlsplit(str(value or ""))
        if parts.scheme not in {"http", "https"} or not parts.netloc or not parts.hostname:
            return None
        host = parts.hostname
        if ":" in host and not host.startswith("["):
            host = f"[{host}]"
        if parts.port is not None:
            host = f"{host}:{parts.port}"
        return urlunsplit((parts.scheme.casefold(), host, parts.path, "", ""))[:300]
    except (TypeError, ValueError):
        return None


class BrowserBridge:
    """Thread-safe local DOM store with one-use extension pairing and nonce gates."""

    def __init__(self, port=DEFAULT_BRIDGE_PORT):
        self.port = int(port)
        self._lock = threading.RLock()
        self._server = None
        self._thread = None
        self._snapshot = None
        self._pending_code = ""
        self._pairing_deadline = 0.0
        self._paired_extension_id = ""
        self._pairing_generation = 0
        self._nonces = {}

    @property
    def running(self):
        return self._server is not None

    @property
    def paired_extension_id(self):
        with self._lock:
            return self._paired_extension_id

    @property
    def pairing_generation(self):
        with self._lock:
            return self._pairing_generation

    def begin_pairing(self, code, ttl=PAIRING_SECONDS):
        code = str(code or "")
        if not re.fullmatch(r"[A-Za-z0-9_-]{20,64}", code):
            return False
        if not self.start():
            return False
        with self._lock:
            self._pending_code = code
            self._pairing_deadline = time.monotonic() + max(1.0, min(float(ttl), PAIRING_SECONDS))
        return True

    def cancel_pairing(self):
        with self._lock:
            self._pending_code = ""
            self._pairing_deadline = 0.0

    def set_paired_extension_id(self, extension_id):
        value = str(extension_id or "")
        if value and not _EXTENSION_ID.fullmatch(value):
            return False
        with self._lock:
            self._paired_extension_id = value
            self._nonces.clear()
            self._snapshot = None
        return True

    def _complete_pairing(self, extension_id, code):
        extension_id = str(extension_id or "")
        with self._lock:
            valid = (
                bool(_EXTENSION_ID.fullmatch(extension_id))
                and bool(self._pending_code)
                and time.monotonic() <= self._pairing_deadline
                and hmac.compare_digest(str(code or ""), self._pending_code)
            )
            if not valid:
                return False
            self._paired_extension_id = extension_id
            self._pending_code = ""
            self._pairing_deadline = 0.0
            self._pairing_generation += 1
            self._nonces.clear()
            self._snapshot = None
            return True

    def issue_challenge(self, extension_id, tab_id, frame_id):
        extension_id = str(extension_id or "")
        try:
            tab_id, frame_id = int(tab_id), int(frame_id)
        except (TypeError, ValueError):
            return None
        with self._lock:
            if (extension_id != self._paired_extension_id or not _EXTENSION_ID.fullmatch(extension_id)
                    or tab_id < 0 or frame_id != 0):
                return None
            nonce = secrets.token_urlsafe(36)
            self._nonces[nonce] = (extension_id, tab_id, frame_id, time.monotonic() + NONCE_SECONDS)
            return nonce

    def consume_challenge(self, nonce, extension_id, tab_id, frame_id):
        try:
            tab_id, frame_id = int(tab_id), int(frame_id)
        except (TypeError, ValueError):
            return False
        with self._lock:
            record = self._nonces.pop(str(nonce or ""), None)
            return bool(record and record[:3] == (str(extension_id or ""), tab_id, frame_id)
                        and time.monotonic() <= record[3]
                        and str(extension_id or "") == self._paired_extension_id and frame_id == 0)

    def update_snapshot(self, payload):
        """Store a privacy-filtered DOM snapshot; HTTP callers must authenticate first."""
        if not isinstance(payload, dict):
            return False
        safe_url = _clean_url(payload.get("url", ""))
        if safe_url is None:
            return False
        source = payload.get("source")
        source_info = None
        if source is not None:
            if not isinstance(source, dict):
                return False
            extension_id = str(source.get("extension_id", ""))
            try:
                tab_id = int(source["tab_id"])
                window_id = int(source["window_id"])
                frame_id = int(source["frame_id"])
            except (KeyError, TypeError, ValueError):
                return False
            if (not _EXTENSION_ID.fullmatch(extension_id) or tab_id < 0 or window_id < 0
                    or frame_id != 0 or source.get("active") is not True):
                return False
            source_info = {"extension_id": extension_id, "tab_id": tab_id,
                           "window_id": window_id, "frame_id": frame_id, "active": True}

        raw_elements = payload.get("elements")
        if not isinstance(raw_elements, list):
            return False
        cleaned = []
        for item in raw_elements[:120]:
            if not isinstance(item, dict):
                continue
            name = str(item.get("name", "")).strip()[:100]
            kind = str(item.get("type", "Button"))[:40]
            if not name or _SENSITIVE_LABEL.search(name) or _SENSITIVE_LABEL.search(kind):
                continue
            try:
                x = int(item["x"])
                y = int(item["y"])
            except (KeyError, TypeError, ValueError):
                continue
            rect = item.get("rect")
            if isinstance(rect, (list, tuple)) and len(rect) == 4:
                try:
                    rect_tuple = tuple(int(v) for v in rect)
                except (TypeError, ValueError):
                    rect_tuple = (x - 10, y - 10, x + 10, y + 10)
            else:
                rect_tuple = (x - 10, y - 10, x + 10, y + 10)
            clean = {
                "id": len(cleaned), "name": name, "type": kind,
                "x": x, "y": y, "rect": rect_tuple,
                "enabled": bool(item.get("enabled", True)),
                "focused": bool(item.get("focused", False)), "source": "dom",
            }
            if source_info:
                clean.update({key: source_info[key] for key in ("tab_id", "window_id", "frame_id")})
            cleaned.append(clean)
        with self._lock:
            self._snapshot = {
                "captured_at": time.monotonic(), "url": safe_url,
                "title": str(payload.get("title", ""))[:160],
                "source": source_info, "elements": cleaned,
            }
        return True

    def current_elements(self, bounds=None, limit=80, max_age=STALE_DOM_SECONDS):
        with self._lock:
            snap = self._snapshot
        if not snap or (time.monotonic() - snap["captured_at"]) > max_age:
            return []
        result = []
        for item in snap["elements"]:
            if bounds is not None and bounds.width > 1 and bounds.height > 1:
                if not (bounds.left <= item["x"] < bounds.left + bounds.width
                        and bounds.top <= item["y"] < bounds.top + bounds.height):
                    continue
            result.append(dict(item))
            if len(result) >= limit:
                break
        return result

    @staticmethod
    def _origin_extension_id(origin):
        prefix = "chrome-extension://"
        if not str(origin or "").startswith(prefix):
            return ""
        value = str(origin)[len(prefix):].rstrip("/")
        return value if _EXTENSION_ID.fullmatch(value) else ""

    def start(self):
        with self._lock:
            if self._server is not None:
                return True
            bridge = self

            class Handler(BaseHTTPRequestHandler):
                def log_message(self, format, *args):
                    return

                def _reply(self, status, value=None, origin=""):
                    raw = json.dumps(value or {}, separators=(",", ":")).encode("utf-8")
                    self.send_response(status)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Cache-Control", "no-store")
                    if origin:
                        self.send_header("Access-Control-Allow-Origin", origin)
                        self.send_header("Vary", "Origin")
                    self.send_header("Content-Length", str(len(raw)))
                    self.end_headers()
                    if raw:
                        self.wfile.write(raw)

                def _read_json(self):
                    try:
                        length = int(self.headers.get("Content-Length", "0"))
                    except ValueError:
                        return None
                    if length <= 0 or length > MAX_PAYLOAD_BYTES:
                        return None
                    try:
                        value = json.loads(self.rfile.read(length).decode("utf-8"))
                    except (UnicodeDecodeError, ValueError):
                        return None
                    return value if isinstance(value, dict) else None

                def do_OPTIONS(self):
                    origin = self.headers.get("Origin", "")
                    ext_id = bridge._origin_extension_id(origin)
                    path = urlsplit(self.path).path
                    paired = ext_id and ext_id == bridge.paired_extension_id
                    allowed = bool(ext_id and (paired if path == "/challenge" else True)
                                    and path in {"/pair", "/challenge", "/dom"})
                    if not allowed:
                        self._reply(403)
                        return
                    self.send_response(204)
                    self.send_header("Access-Control-Allow-Origin", origin)
                    self.send_header("Access-Control-Allow-Methods", "POST, GET, OPTIONS")
                    self.send_header("Access-Control-Allow-Headers", "Content-Type, X-AeroPilot-Nonce")
                    self.send_header("Access-Control-Max-Age", "30")
                    self.send_header("Vary", "Origin")
                    if self.headers.get("Access-Control-Request-Private-Network", "").casefold() == "true":
                        self.send_header("Access-Control-Allow-Private-Network", "true")
                    self.end_headers()

                def do_POST(self):
                    path = urlsplit(self.path).path
                    origin = self.headers.get("Origin", "")
                    ext_id = bridge._origin_extension_id(origin)
                    payload = self._read_json()
                    if payload is None:
                        self._reply(400)
                        return
                    if path == "/pair":
                        ok = bool(ext_id and bridge._complete_pairing(ext_id, payload.get("code", "")))
                        self._reply(200 if ok else 403, {"ok": ok}, origin if ok else "")
                        return
                    if path == "/challenge":
                        if not ext_id or ext_id != bridge.paired_extension_id:
                            self._reply(403)
                            return
                        nonce = bridge.issue_challenge(ext_id, payload.get("tab_id"), payload.get("frame_id"))
                        self._reply(200 if nonce else 403, {"nonce": nonce} if nonce else {}, origin if nonce else "")
                        return
                    if path != "/dom" or not ext_id or ext_id != bridge.paired_extension_id:
                        self._reply(403)
                        return
                    source = payload.get("source")
                    if not isinstance(source, dict) or source.get("extension_id") != ext_id:
                        self._reply(403)
                        return
                    nonce = self.headers.get("X-AeroPilot-Nonce", "")
                    if not bridge.consume_challenge(nonce, ext_id, source.get("tab_id"), source.get("frame_id")):
                        self._reply(403)
                        return
                    if not bridge.update_snapshot(payload):
                        self._reply(422)
                        return
                    self._reply(200, {"ok": True}, origin)

                def do_GET(self):
                    parts = urlsplit(self.path)
                    if parts.path != "/challenge":
                        self._reply(404)
                        return
                    origin = self.headers.get("Origin", "")
                    ext_id = bridge._origin_extension_id(origin)
                    if not ext_id or ext_id != bridge.paired_extension_id:
                        self._reply(403)
                        return
                    values = parse_qs(parts.query)
                    nonce = bridge.issue_challenge(ext_id,
                        values.get("tab_id", [""])[0], values.get("frame_id", [""])[0])
                    self._reply(200 if nonce else 403, {"nonce": nonce} if nonce else {}, origin if nonce else "")

            try:
                server = ThreadingHTTPServer(("127.0.0.1", self.port), Handler)
                server.daemon_threads = True
            except OSError as exc:
                log.info("browser_bridge_unavailable port=%d reason=%s", self.port, type(exc).__name__)
                return False
            self._server = server
            self.port = int(server.server_address[1])
            self._thread = threading.Thread(target=server.serve_forever, name="AeroPilotDomBridge", daemon=True)
            self._thread.start()
            return True

    def stop(self):
        with self._lock:
            server, self._server = self._server, None
            self._snapshot = None
            self._nonces.clear()
            self._pending_code = ""
            self._pairing_deadline = 0.0
        if server is not None:
            try:
                server.shutdown()
                server.server_close()
            except Exception:
                pass


SHARED_BRIDGE = BrowserBridge()
