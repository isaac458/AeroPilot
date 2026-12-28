import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch, MagicMock
from agent.contracts import Bounds, Decision, Observation
from agent.validation import validate, requires_approval
from app.settings import Settings, SessionCredentials
from computer.capture import clipped, difference, fingerprint
from computer.local_test import decision
from PIL import Image


class BoundsTests(unittest.TestCase):
    def test_normalized_coordinates_with_negative_origin(self):
        b = Bounds(-1920, 20, 1920, 1080)
        self.assertEqual(b.point(0, 0), (-1920, 20))
        self.assertEqual(b.point(1000, 1000), (-1, 1099))
        with self.assertRaises(ValueError):
            b.point(1001, 0)

    def test_clipping(self):
        self.assertEqual(clipped(Bounds(-10, 10, 30, 20),
                                 {"left": 0, "top": 0, "width": 100, "height": 100}),
                         Bounds(0, 10, 20, 20))

    def test_change_detection(self):
        a = fingerprint(Image.new("RGB", (100, 100), "white"))
        b = fingerprint(Image.new("RGB", (100, 100), "black"))
        self.assertEqual(difference(a, a), 0)
        self.assertGreater(difference(a, b), 0.9)


class ValidationTests(unittest.TestCase):
    def setUp(self):
        self.obs = Observation(1, "Test", Bounds(0, 0, 100, 100), b"", b"", [])

    def test_reject_invalid_actions(self):
        for d in (decision("click", x=1001), decision("click", element_id=0),
                  decision("key", key="UNSUPPORTED"), decision("type", text=""),
                  decision("scroll", amount=0), decision("open_app"),
                  decision("highlight", x=4, y=4, x2=3, y2=5)):
            with self.subTest(d=d.kind), self.assertRaises(ValueError):
                validate(d, self.obs)

    def test_approval(self):
        for kind in ("click", "double_click", "right_click", "drag", "scroll", "type", "key", "open_app"):
            self.assertTrue(requires_approval(decision(kind, key="ENTER") if kind == "key" else decision(kind)))
        for kind in ("answer", "done", "ask", "highlight", "move", "wait"):
            self.assertFalse(requires_approval(decision(kind)))
        self.assertFalse(requires_approval(decision("key", key="TAB"), "Allow navigation"))
        self.assertFalse(requires_approval(decision("open_app", app="notepad"), "Allow navigation"))
        self.assertTrue(requires_approval(decision("key", key="ENTER"), "Allow navigation"))
        self.assertTrue(requires_approval(decision("click"), "Allow navigation"))

    def test_window_actions_require_a_target(self):
        with self.assertRaises(ValueError):
            validate(decision("switch_window", window_id=0), self.obs)
        with self.assertRaises(ValueError):
            validate(decision("maximize_window"), Observation(0, "Desktop", Bounds(0, 0, 10, 10), b"", b"", []))


class SettingsTests(unittest.TestCase):
    def test_roundtrip_and_corrupt_file(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "settings.json"
            settings = Settings(model="example", max_steps=7, live_speech_output=True)
            settings.save(path)
            self.assertEqual(Settings.load(path), settings)
            path.write_text("{broken", encoding="utf-8")
            self.assertEqual(Settings.load(path), Settings())

    def test_credentials_are_session_only_and_scoped(self):
        creds = SessionCredentials()
        a = Settings(provider="Compatible", endpoint="https://example.test/v1")
        b = Settings(provider="Compatible", endpoint="https://other.test/v1")
        creds.set(a, "test-key")
        with patch.dict("os.environ", {"AEROPILOT_API_KEY": ""}):
            self.assertEqual(creds.get(a), "test-key")
            self.assertEqual(creds.get(b), "")
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "settings.json"
            a.save(path)
            self.assertNotIn("test-key", path.read_text(encoding="utf-8"))


class SignalStub:
    def __init__(self):
        self.calls = []

    def emit(self, *args):
        self.calls.append(args)


class LoopTests(unittest.TestCase):
    def test_observe_act_verify_then_finish(self):
        from agent.orchestrator import Agent
        events = MagicMock()
        for name in ("event", "approval", "highlight", "finished", "target", "draft", "plan"):
            setattr(events, name, SignalStub())
        settings = Settings(capture_enabled=True, send_screen=True, gemini_routing=False,
                           approval_mode="Autonomous")
        agent = Agent(settings, SessionCredentials(), events)
        agent.control.sleep = lambda seconds: None
        obs = Observation(0, "Desktop", Bounds(0, 0, 100, 100), b"", bytes(128 * 96), [])
        provider = MagicMock()
        provider.decide.side_effect = [decision("move", x=10, y=10, message="Move"),
                                       decision("done", message="Verified")]
        driver = MagicMock()
        driver.execute.return_value = 0
        stream = MagicMock()
        stream.snapshot.return_value.observation.return_value = obs
        stream.snapshot.return_value.bounds = obs.bounds
        stream.snapshot.return_value.fingerprint = obs.fingerprint
        with patch("agent.orchestrator.create_provider", return_value=provider), \
             patch("agent.orchestrator.DesktopDriver", return_value=driver), \
             patch("agent.orchestrator.DesktopStream", return_value=stream), \
             patch("agent.orchestrator.InputMonitor"), \
             patch("agent.orchestrator.visually_changed", return_value=True), \
             patch("agent.orchestrator.windows.user.GetForegroundWindow", return_value=0):
            agent.run("test", 0, [], [])
        self.assertEqual(driver.execute.call_count, 1, events.finished.calls)
        self.assertEqual(events.finished.calls[-1], ("complete", "Verified"))
        self.assertTrue(any("view changed" in str(x) for x in events.event.calls))

    def test_missing_consent_does_not_call_provider(self):
        from agent.orchestrator import Agent
        events = MagicMock()
        events.finished = SignalStub()
        # Keep this test focused on screen-sharing consent; Task Approval
        # otherwise waits for a UI answer that this unit test does not provide.
        agent = Agent(Settings(approval_mode="Autonomous", capture_enabled=False,
                               send_screen=False), SessionCredentials(), events)
        with patch("agent.orchestrator.create_provider") as provider:
            agent.run("test", 0, [], [])
        provider.assert_not_called()
        self.assertEqual(events.finished.calls[-1][0], "error")


class ControlTests(unittest.TestCase):
    def test_stop_and_pause_interrupt_action(self):
        from agent.control import ActionInterrupted, Cancelled, Control
        control = Control()
        control.in_action = True
        control.pause()
        with self.assertRaises(ActionInterrupted):
            control.checkpoint()
        control.resume()
        control.checkpoint()
        control.stop()
        with self.assertRaises(Cancelled):
            control.checkpoint()


if __name__ == "__main__":
    unittest.main()

