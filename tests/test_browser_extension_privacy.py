import shutil
import json
import secrets
import subprocess
import unittest
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from pathlib import Path

from computer.browser_bridge import BrowserBridge


class BrowserExtensionPrivacyTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which("node"), "Node.js is required for the DOM extension behavior test")
    def test_dom_snapshot_uses_labels_without_form_values(self):
        project = Path(__file__).resolve().parents[1]
        script = project / "browser_extension" / "privacy.test.cjs"
        result = subprocess.run(
            [shutil.which("node"), str(script)], cwd=project,
            capture_output=True, text=True, timeout=5, check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr or result.stdout)
        self.assertIn("PASS: DOM snapshot omits field values and sensitive credential/payment/OTP controls", result.stdout)

    def test_local_bridge_discards_unrecognized_form_value_fields(self):
        bridge = BrowserBridge(port=0)
        accepted = bridge.update_snapshot({
            "url": "https://example.test/path?synthetic-secret=should-not-store#private-fragment",
            "title": "Synthetic form",
            "source": {"extension_id": "a" * 32, "tab_id": 4, "window_id": 2,
                       "frame_id": 0, "active": True},
            "elements": [{
                "name": "Account name", "type": "Edit", "x": 50, "y": 60,
                "value": "synthetic-private-input-value",
            }],
        })
        self.assertTrue(accepted)
        clean = bridge.current_elements()[0]
        self.assertNotIn("value", clean)
        self.assertEqual(clean["name"], "Account name")
        self.assertEqual(clean["tab_id"], 4)
        self.assertEqual(bridge._snapshot["url"], "https://example.test/path")

    def test_local_bridge_strips_credentials_query_and_fragment_from_url(self):
        bridge = BrowserBridge(port=0)
        accepted = bridge.update_snapshot({
            "url": "https://private-user:private-pass@example.test/path?token=hidden#fragment",
            "elements": [{"name": "Continue", "type": "Button", "x": 5, "y": 6}],
        })
        self.assertTrue(accepted)
        self.assertEqual(bridge._snapshot["url"], "https://example.test/path")

    def test_local_bridge_discards_sensitive_credential_and_payment_controls(self):
        bridge = BrowserBridge(port=0)
        accepted = bridge.update_snapshot({
            "url": "https://example.test/",
            "source": {"extension_id": "a" * 32, "tab_id": 4, "window_id": 2,
                       "frame_id": 0, "active": True},
            "elements": [
                {"name": "Continue", "type": "Button", "x": 20, "y": 30},
                {"name": "One-time code", "type": "Edit", "x": 40, "y": 50},
                {"name": "Credit card number", "type": "Edit", "x": 60, "y": 70},
            ],
        })
        self.assertTrue(accepted)
        self.assertEqual([item["name"] for item in bridge.current_elements()], ["Continue"])

    @unittest.skipUnless(shutil.which("node"), "Node.js is required for the extension identity test")
    def test_background_accepts_only_active_top_frame_messages_from_its_extension(self):
        project = Path(__file__).resolve().parents[1]
        script = project / "browser_extension" / "identity.test.cjs"
        result = subprocess.run(
            [shutil.which("node"), str(script)], cwd=project,
            capture_output=True, text=True, timeout=5, check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr or result.stdout)
        self.assertIn("PASS: extension sender and active top-frame identity", result.stdout)

    @unittest.skipUnless(shutil.which("node"), "Node.js is required for the extension pairing UI behavior test")
    def test_options_page_sends_and_clears_one_time_code(self):
        project = Path(__file__).resolve().parents[1]
        script = project / "browser_extension" / "options.test.cjs"
        result = subprocess.run(
            [shutil.which("node"), str(script)], cwd=project,
            capture_output=True, text=True, timeout=5, check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr or result.stdout)
        self.assertIn("PASS: extension options sends the one-time pairing code and clears it", result.stdout)

    def test_bridge_rejects_missing_inactive_or_subframe_identity(self):
        bridge = BrowserBridge(port=0)
        base = {
            "url": "https://example.test/", "title": "Synthetic",
            "source": {"extension_id": "a" * 32, "tab_id": 1, "window_id": 1,
                       "frame_id": 0, "active": True},
            "elements": [{"name": "Continue", "x": 20, "y": 30}],
        }
        self.assertTrue(bridge.update_snapshot(base))
        for source in (
            {**base["source"], "active": False},
            {**base["source"], "frame_id": 2},
            {**base["source"], "extension_id": "not-an-extension-id"},
        ):
            self.assertFalse(bridge.update_snapshot({**base, "source": source}))
        self.assertFalse(bridge.update_snapshot({**base, "url": "https:///missing-host"}))

    def test_loopback_nonce_is_bound_to_active_tab_and_replay_is_rejected(self):
        bridge = BrowserBridge(port=0)
        self.assertTrue(bridge.start())
        try:
            port = bridge._server.server_address[1]
            origin = "chrome-extension://" + "a" * 32
            code = secrets.token_urlsafe(18)
            self.assertTrue(bridge.begin_pairing(code))
            pair_request = Request(
                f"http://127.0.0.1:{port}/pair",
                data=json.dumps({"code": code}).encode("utf-8"),
                headers={"Origin": origin, "Content-Type": "application/json"}, method="POST",
            )
            with urlopen(pair_request, timeout=2) as response:
                self.assertEqual(response.status, 200)
            self.assertEqual(bridge.paired_extension_id, "a" * 32)
            other_origin = "chrome-extension://" + "b" * 32
            with self.assertRaises(HTTPError) as unpaired:
                urlopen(Request(f"http://127.0.0.1:{port}/challenge?tab_id=4&frame_id=0",
                                headers={"Origin": other_origin}), timeout=2)
            self.assertEqual(unpaired.exception.code, 403)
            challenge_request = Request(
                f"http://127.0.0.1:{port}/challenge?tab_id=4&frame_id=0",
                headers={"Origin": origin}, method="GET",
            )
            with urlopen(challenge_request, timeout=2) as response:
                challenge = json.loads(response.read().decode("utf-8"))
                self.assertEqual(response.headers.get("Access-Control-Allow-Origin"), origin)
            payload = json.dumps({
                "url": "https://example.test/page?secret=omitted",
                "title": "Synthetic",
                "source": {"extension_id": "a" * 32, "tab_id": 4, "window_id": 2,
                           "frame_id": 0, "active": True},
                "elements": [{"name": "Continue", "x": 40, "y": 50}],
            }).encode("utf-8")
            post = Request(
                f"http://127.0.0.1:{port}/dom", data=payload, method="POST",
                headers={"Origin": origin, "Content-Type": "application/json",
                         "X-AeroPilot-Nonce": challenge["nonce"]},
            )
            with urlopen(post, timeout=2) as response:
                self.assertEqual(response.status, 200)
            with self.assertRaises(HTTPError) as replay:
                urlopen(post, timeout=2)
            self.assertEqual(replay.exception.code, 403)
            self.assertEqual(bridge._snapshot["url"], "https://example.test/page")
            self.assertEqual(bridge.current_elements()[0]["tab_id"], 4)
        finally:
            bridge.stop()

    def test_pair_code_is_one_use_and_pins_only_the_confirmed_extension(self):
        bridge = BrowserBridge(port=0)
        code = secrets.token_urlsafe(18)
        self.assertTrue(bridge.begin_pairing(code))
        try:
            self.assertFalse(bridge._complete_pairing("b" * 32, secrets.token_urlsafe(18)))
            self.assertEqual(bridge.paired_extension_id, "")
            self.assertTrue(bridge._complete_pairing("a" * 32, code))
            self.assertFalse(bridge._complete_pairing("b" * 32, code))
            self.assertEqual(bridge.paired_extension_id, "a" * 32)
            self.assertIsNone(bridge.issue_challenge("b" * 32, 4, 0))
            self.assertIsNotNone(bridge.issue_challenge("a" * 32, 4, 0))
        finally:
            bridge.stop()


if __name__ == "__main__":
    unittest.main()
