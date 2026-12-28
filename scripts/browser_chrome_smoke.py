"""Manual real-Chrome smoke test for the paired DOM bridge.

Run this script from the project root, load ``browser_extension`` as an unpacked
extension into a disposable Chrome profile, and enter the printed one-time code
in the extension's options page. It serves synthetic tabs and verifies that only
the active top-level tab reaches the production BrowserBridge class.
"""

from __future__ import annotations

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import secrets
from pathlib import Path
import sys
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from computer.browser_bridge import BrowserBridge


def _page(title: str, marker: str, frame_marker: str = "") -> bytes:
    frame = f'<iframe title="synthetic child" src="/frame?marker={frame_marker}"></iframe>' if frame_marker else ""
    html = f"""<!doctype html><html><head><title>{title}</title></head><body>
      <h1>{title}</h1><p>{marker}</p>
      <button aria-label="{marker}">Synthetic button</button>
      <label for="ordinary">Ordinary field</label><input id="ordinary" value="PLAIN_VALUE_MUST_NOT_BE_SENT">
      <label for="password">Password</label><input id="password" type="password" value="PASSWORD_VALUE_MUST_NOT_BE_SENT">
      <label for="otp">Verification code</label><input id="otp" autocomplete="one-time-code" value="OTP_VALUE_MUST_NOT_BE_SENT">
      <label for="card">Credit card number</label><input id="card" autocomplete="cc-number" value="PAYMENT_VALUE_MUST_NOT_BE_SENT">
      {frame}
      </body></html>"""
    return html.encode("utf-8")


class _PageHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path.startswith("/inactive"):
            body = _page("Synthetic inactive tab", "INACTIVE_TAB_ONLY")
        elif self.path.startswith("/active"):
            body = _page("Synthetic active tab", "ACTIVE_TAB_ONLY", "FRAME_ONLY_MARKER")
        elif self.path.startswith("/frame"):
            body = b'<html><body><button aria-label="FRAME_ONLY_MARKER">Child frame control</button></body></html>'
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, _format, *_args):
        return


def _wait_snapshot(bridge, expected_title, timeout=120):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        snapshot = bridge._snapshot
        if snapshot and snapshot["title"] == expected_title:
            return snapshot
        time.sleep(0.1)
    return None


def main() -> int:
    bridge = BrowserBridge()
    code = secrets.token_urlsafe(18)
    if not bridge.begin_pairing(code, 180):
        print("FAIL: AeroPilot loopback bridge port 47615 is unavailable.", flush=True)
        return 2

    pages = ThreadingHTTPServer(("127.0.0.1", 0), _PageHandler)
    pages.daemon_threads = True
    page_thread = threading.Thread(target=pages.serve_forever, name="AeroPilotChromeFixture", daemon=True)
    page_thread.start()
    page_port = pages.server_address[1]
    print(f"PAIRING_CODE={code}", flush=True)
    print(f"INACTIVE_PAGE=http://127.0.0.1:{page_port}/inactive", flush=True)
    print(f"ACTIVE_PAGE=http://127.0.0.1:{page_port}/active", flush=True)
    print("Pair the extension, open the inactive page, then open the active page in a second tab.", flush=True)

    try:
        deadline = time.monotonic() + 180
        while not bridge.paired_extension_id and time.monotonic() < deadline:
            time.sleep(0.1)
        if not bridge.paired_extension_id:
            print("FAIL: pairing did not complete before timeout.", flush=True)
            return 3
        print("PASS: one-time pairing pinned one Chrome extension ID.", flush=True)

        active = _wait_snapshot(bridge, "Synthetic active tab")
        if not active:
            print("FAIL: no real Chrome snapshot arrived for the active synthetic tab.", flush=True)
            print(f"SAFE_TRANSPORT_DIAGNOSTICS={bridge.transport_diagnostics}", flush=True)
            return 4
        first_tab_id = active["source"]["tab_id"]
        names = {item["name"] for item in bridge.current_elements(max_age=10)}
        if ("ACTIVE_TAB_ONLY" not in names or "INACTIVE_TAB_ONLY" in names
                or "FRAME_ONLY_MARKER" in names):
            print("FAIL: active-tab/top-frame isolation did not hold.", flush=True)
            return 5
        forbidden = ("Password", "Verification code", "Credit card number")
        if any(name in names for name in forbidden):
            print("FAIL: sensitive control label reached the local bridge.", flush=True)
            return 6
        if active["source"]["frame_id"] != 0 or "?" in active["url"] or "#" in active["url"]:
            print("FAIL: frame identity or URL query/fragment sanitization failed.", flush=True)
            return 7
        print("PASS: real active-tab snapshot received; child frame, sensitive fields, and field values absent.", flush=True)
        print("SWITCH_CHROME_TO_INACTIVE_TAB_NOW", flush=True)

        deadline = time.monotonic() + 25
        inactive = None
        while time.monotonic() < deadline:
            candidate = bridge._snapshot
            if candidate and candidate["title"] == "Synthetic inactive tab" and candidate["source"]["tab_id"] != first_tab_id:
                inactive = candidate
                break
            time.sleep(0.1)
        if not inactive:
            print("FAIL: changing the active tab did not replace the snapshot.", flush=True)
            last = bridge._snapshot
            if last:
                print(f"LAST_SNAPSHOT_METADATA={{'title': {last['title']!r}, 'tab_id': {last['source']['tab_id']}, 'frame_id': {last['source']['frame_id']}}}", flush=True)
            print(f"SAFE_TRANSPORT_DIAGNOSTICS={bridge.transport_diagnostics}", flush=True)
            return 8
        names = {item["name"] for item in bridge.current_elements(max_age=10)}
        if "INACTIVE_TAB_ONLY" not in names or "ACTIVE_TAB_ONLY" in names:
            print("FAIL: stale or cross-tab controls remained after switching tabs.", flush=True)
            return 9
        print("PASS: snapshot followed the newly active tab and dropped the previous tab's controls.", flush=True)
        print("CHROME_SMOKE_RESULT=PASS", flush=True)
        return 0
    finally:
        bridge.stop()
        pages.shutdown()
        pages.server_close()


if __name__ == "__main__":
    raise SystemExit(main())
