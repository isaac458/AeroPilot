import http.client
import json
import os
import unittest

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from PySide6.QtWidgets import QApplication

from computer.browser_bridge import BrowserBridge
from ui.browser_pairing import BrowserPairingDialog


class BrowserPairingDialogTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def test_dialog_emits_one_time_code_and_accepts_only_bridge_pair_completion(self):
        bridge = BrowserBridge(port=0)
        dialog = BrowserPairingDialog(bridge=bridge)
        try:
            code = dialog.code.text()
            self.assertGreaterEqual(len(code), 20)
            self.assertTrue(bridge._complete_pairing("a" * 32, code))
            dialog._poll_pairing()
            self.assertEqual(dialog.paired_extension_id, "a" * 32)
        finally:
            dialog.reject()
            bridge.stop()


class BrowserBridgeCorsTests(unittest.TestCase):
    def test_challenge_preflight_accepts_query_and_private_network_header_only_for_paired_extension(self):
        bridge = BrowserBridge(port=0)
        code = "test_pairing_code_for_preflight_123"
        extension_id = "a" * 32
        origin = f"chrome-extension://{extension_id}"
        self.assertTrue(bridge.begin_pairing(code))
        port = bridge._server.server_address[1]
        try:
            self.assertTrue(bridge._complete_pairing(extension_id, code))
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            connection.request("OPTIONS", "/challenge?tab_id=8&frame_id=0", headers={
                "Origin": origin,
                "Access-Control-Request-Method": "GET",
                "Access-Control-Request-Private-Network": "true",
            })
            response = connection.getresponse()
            self.assertEqual(response.status, 204)
            self.assertEqual(response.getheader("Access-Control-Allow-Origin"), origin)
            self.assertEqual(response.getheader("Access-Control-Allow-Private-Network"), "true")
            connection.close()

            unpaired_origin = f"chrome-extension://{'b' * 32}"
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            connection.request("OPTIONS", "/challenge?tab_id=8&frame_id=0", headers={
                "Origin": unpaired_origin,
                "Access-Control-Request-Method": "GET",
            })
            response = connection.getresponse()
            self.assertEqual(response.status, 403)
            connection.close()
        finally:
            bridge.stop()

    def test_json_challenge_requires_paired_extension_origin_and_binds_tab_frame(self):
        bridge = BrowserBridge(port=0)
        code = "test_pairing_code_for_post_challenge_123"
        extension_id = "c" * 32
        origin = f"chrome-extension://{extension_id}"
        self.assertTrue(bridge.begin_pairing(code))
        self.assertTrue(bridge._complete_pairing(extension_id, code))
        port = bridge._server.server_address[1]
        try:
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            connection.request("POST", "/challenge", body=json.dumps({"tab_id": 8, "frame_id": 0}),
                               headers={"Origin": origin, "Content-Type": "application/json"})
            response = connection.getresponse()
            payload = json.loads(response.read())
            self.assertEqual(response.status, 200)
            self.assertIsInstance(payload.get("nonce"), str)
            self.assertTrue(bridge.consume_challenge(payload["nonce"], extension_id, 8, 0))
            self.assertFalse(bridge.consume_challenge(payload["nonce"], extension_id, 8, 0))
            connection.close()

            unpaired_origin = f"chrome-extension://{'d' * 32}"
            connection = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
            connection.request("POST", "/challenge", body=json.dumps({"tab_id": 8, "frame_id": 0}),
                               headers={"Origin": unpaired_origin, "Content-Type": "application/json"})
            response = connection.getresponse()
            self.assertEqual(response.status, 403)
            connection.close()
        finally:
            bridge.stop()


if __name__ == "__main__":
    unittest.main()
