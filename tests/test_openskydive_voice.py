import asyncio
import json
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import Mock
from urllib.parse import parse_qs, urlsplit

from audio.openskydive_live import (
    AeroPilotGeminiLiveBackend, OpenSkydiveVoice, _GoogleQueryKeySession,
    _OpenSkydiveSession, _UnavailableResolver, _redact_error,
)
from vendor.openskydive.openskydive.live.agent import LiveAgent as OpenSkydiveLiveAgent
from vendor.openskydive.openskydive.live.base import LiveEvent


class OpenSkydiveVoiceTests(unittest.TestCase):
    def make_events(self):
        return SimpleNamespace(
            status=SimpleNamespace(emit=Mock()), partial=SimpleNamespace(emit=Mock()),
            final=SimpleNamespace(emit=Mock()), ended=SimpleNamespace(emit=Mock()),
            assistant_text=SimpleNamespace(emit=Mock()), level=SimpleNamespace(emit=Mock()),
            speech_started=SimpleNamespace(emit=Mock()),
        )

    def test_tool_specs_use_upstream_type_and_keep_declared_schema(self):
        tools = [{"name": "act", "description": "run commands", "parameters": {
            "type": "object", "properties": {"lines": {"type": "array"}}, "required": ["lines"]
        }}]
        specs = OpenSkydiveVoice._tool_specs(tools)
        self.assertEqual(len(specs), 1)
        self.assertEqual(specs[0].name, "act")
        self.assertEqual(specs[0].parameters, tools[0]["parameters"])
        self.assertEqual(specs[0].parameters["required"], ["lines"])

    def test_default_live_backend_is_upstream_backend_with_google_auth_adapter(self):
        voice = OpenSkydiveVoice(self.make_events(), "gemini-live-1")
        self.assertIs(voice.backend_factory, AeroPilotGeminiLiveBackend)

    def test_gemini_websocket_handshake_uses_google_documented_query_key(self):
        calls = []

        class Socket:
            async def send(self, raw):
                calls.append(("send", json.loads(raw)))

            async def recv(self):
                return json.dumps({"setupComplete": {}})

        class Context:
            async def __aenter__(self):
                return Socket()

            async def __aexit__(self, *_args):
                return False

        def fake_connect(url, **kwargs):
            calls.append(("connect", url, kwargs))
            return Context()

        async def run():
            from unittest.mock import patch
            with patch("audio.openskydive_live.connect", side_effect=fake_connect):
                session = _GoogleQueryKeySession(model="gemini-live-1", api_key="test-secret")
                await session.connect()
                await session.close()

        asyncio.run(run())
        _, url, options = calls[0]
        self.assertEqual(parse_qs(urlsplit(url).query)["key"], ["test-secret"])
        self.assertNotIn("additional_headers", options)
        self.assertIn(("send", {"setup": unittest.mock.ANY}), calls)

    def test_live_connection_error_redacts_raw_and_url_encoded_credential(self):
        key = "sample-secret+value"
        message = _redact_error(RuntimeError(f"failed at ?key=sample-secret%2Bvalue and {key}"), key)
        self.assertNotIn(key, message)
        self.assertNotIn("sample-secret%2Bvalue", message)
        self.assertIn("[redacted]", message)

    def test_publish_never_retains_screen_without_explicit_share_consent(self):
        voice = OpenSkydiveVoice(self.make_events(), "model", share_screen=False)
        frame = object()
        voice.publish(frame)
        self.assertIsNone(voice.latest_frame)

    def test_publish_retains_only_latest_consented_frame(self):
        voice = OpenSkydiveVoice(self.make_events(), "model", share_screen=True)
        first, second = object(), object()
        voice.publish(first)
        voice.publish(second)
        self.assertIs(voice.latest_frame, second)

    def test_original_live_agent_connects_with_its_own_prompt_and_exact_tool_contract(self):
        voice = OpenSkydiveVoice(self.make_events(), "model", host_agent=Mock())

        class Backend:
            model = "model"
            name = "test-backend"
            max_fps = 1.0
            prefers_crops = False
            idle_s = 0

            def __init__(self):
                self.setup = None

            async def connect(self, system, tools):
                self.setup = (system, tools)

            async def close(self):
                return None

            async def send_text(self, _text):
                return None

            async def events(self):
                await asyncio.Event().wait()
                yield

        backend = Backend()

        async def run():
            live = voice._build_live_agent(backend, lambda _owner, ring: _UnavailableResolver(ring))
            await live.start()
            try:
                self.assertIsInstance(live, OpenSkydiveLiveAgent)
                self.assertIn("You are OpenSkydive", backend.setup[0])
                self.assertEqual({tool.name for tool in backend.setup[1]},
                                 {"act", "find", "check", "say", "draw", "task"})
                self.assertEqual(backend.setup[1][0].name, "act")
            finally:
                await live.close()

        asyncio.run(run())

    def test_original_live_agent_routes_tool_call_to_shared_host_and_returns_result(self):
        voice_events = self.make_events()
        host = Mock()
        host._execute_openskydive_line.return_value = {"ok": True, "status": "acted"}
        voice = OpenSkydiveVoice(voice_events, "model", host_agent=host)

        class Backend:
            def __init__(self):
                self.responses = []

            async def send_tool_result(self, call_id, name, result):
                self.responses.append((call_id, name, result))

            async def close(self):
                return None

            async def send_text(self, _text):
                return None

        backend = Backend()
        async def run():
            live = voice._build_live_agent(backend, lambda _owner, ring: _UnavailableResolver(ring))
            await live._on_event(LiveEvent("tool_call", call_id="call-1", name="act",
                                           args={"lines": ['type "مرحبا"']}))
            await asyncio.sleep(0.05)
            self.assertEqual(len(live.tasks), 0)
            await live.close()
        asyncio.run(run())
        host._execute_openskydive_line.assert_called_once_with('type "مرحبا"')
        self.assertEqual(backend.responses[0][0:2], ("call-1", "act"))
        self.assertTrue(backend.responses[0][2]["ok"])

    def test_original_live_agent_audio_is_muted_when_existing_setting_requests_silent_mode(self):
        events = self.make_events()
        voice = OpenSkydiveVoice(events, "model", conversation=False)
        voice._playback.enqueue = Mock()
        session = _OpenSkydiveSession(voice, None, voice._build_live_agent(
            SimpleNamespace(), _UnavailableResolver).s.ring)
        asyncio.run(session.emit_media(3, b"\x01\x00"))
        voice._playback.enqueue.assert_not_called()

    def test_open_skydive_transcript_and_activity_events_reach_aeropilot_voice_controls(self):
        events = self.make_events()
        handler = Mock()
        voice = OpenSkydiveVoice(events, "model", speech_handler=handler)
        session = _OpenSkydiveSession(voice, None, SimpleNamespace(newest=lambda: None))
        async def run():
            await session.emit("live.transcript", role="user", text="اكتب مرحبا", final=True)
            await session.emit("live.activity", who="user", active=True)
        asyncio.run(run())
        events.final.emit.assert_called_once_with("اكتب مرحبا")
        events.speech_started.emit.assert_called_once_with()
        handler.assert_called_once_with()

    def test_delegated_task_reports_recorded_failure_instead_of_false_completion(self):
        voice = OpenSkydiveVoice(self.make_events(), "model")
        host = SimpleNamespace(
            _last_task_result={"task_id": "task-7", "outcome": "failed", "message": "Provider timed out."},
            _lock=threading.RLock(), _active_task_id="", task_runner=None,
        )
        session = _OpenSkydiveSession(voice, host, SimpleNamespace(newest=lambda: None))
        item = SimpleNamespace(id=1, state="running", notes=[])
        session._delegated[1] = "task-7"

        asyncio.run(session._wait_for_task(item))

        self.assertEqual(item.state, "failed")
        self.assertEqual(item.notes, ["Provider timed out."])

    def test_delegated_task_only_reports_complete_after_host_verifies_completion(self):
        voice = OpenSkydiveVoice(self.make_events(), "model")
        host = SimpleNamespace(
            _last_task_result={"task_id": "task-8", "outcome": "complete", "message": "Verified."},
            _lock=threading.RLock(), _active_task_id="", task_runner=None,
        )
        session = _OpenSkydiveSession(voice, host, SimpleNamespace(newest=lambda: None))
        item = SimpleNamespace(id=2, state="running", notes=[])
        session._delegated[2] = "task-8"

        asyncio.run(session._wait_for_task(item))

        self.assertEqual(item.state, "complete")
        self.assertEqual(item.notes, ["Verified."])


if __name__ == "__main__":
    unittest.main()
