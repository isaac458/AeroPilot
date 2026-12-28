import asyncio
import unittest
from unittest.mock import Mock, patch

from agent.live_agent import LiveAgent, TASK_LIVE_SYSTEM_INSTRUCTION, TASK_LIVE_TOOLS
from app.settings import Settings
from PySide6.QtWidgets import QApplication
from audio.openskydive_live import OpenSkydiveVoice, _OpenSkydiveSession, _UnavailableResolver
from audio.voice import VoiceEvents
from vendor.openskydive.openskydive.live.agent import LiveAgent as OpenSkydiveLiveAgent
from vendor.openskydive.openskydive.live.base import LiveEvent
from vendor.openskydive.openskydive.audio.vad import EnergyVAD

from ui.desktop_window import DesktopWindow


class _Facade:
    def __init__(self, active=False):
        self.active = active
        self.submitted = []
        self.cancelled = 0

    def snapshot(self):
        return type("Snapshot", (), {"active": self.active, "state": "Ready"})()

    def submit_task(self, request):
        self.submitted.append(request)
        self.active = True
        return "task-test"

    def cancel_task(self):
        self.cancelled += 1
        self.active = False
        return True


class TaskLiveRouteTests(unittest.TestCase):
    def test_normal_bootstrap_uses_desktop_window(self):
        from app.bootstrap import default_window_type
        self.assertIs(default_window_type(), DesktopWindow)

    def make_agent(self, facade=None):
        return LiveAgent(
            Settings(provider="Gemini", gemini_routing=False),
            Mock(),
            execution_mode="delegate",
            task_facade=facade or _Facade(),
        )

    def test_primary_voice_tools_expose_no_legacy_desktop_actions(self):
        names = {tool["name"] for tool in TASK_LIVE_TOOLS}
        self.assertEqual(names, {"task", "say"})
        self.assertNotIn("act", names)
        self.assertNotIn("find", names)
        self.assertNotIn("draw", names)

    def test_live_agent_sends_only_task_tools_and_prompt_to_gemini(self):
        class Backend:
            def __init__(self):
                self.connected_with = None

            async def connect(self, prompt, tools):
                self.connected_with = (prompt, tools)

            async def close(self):
                return None

            async def events(self):
                if False:
                    yield None

        backend = Backend()
        voice = OpenSkydiveVoice(
            VoiceEvents(), "gemini-live-test", tools=TASK_LIVE_TOOLS,
            agent_prompt=TASK_LIVE_SYSTEM_INSTRUCTION,
        )
        live_agent = voice._build_live_agent(backend, _UnavailableResolver)
        async def run_session():
            await live_agent.start()
            self.assertIsNotNone(backend.connected_with)
            prompt, tools = backend.connected_with
            self.assertEqual(prompt, TASK_LIVE_SYSTEM_INSTRUCTION)
            self.assertEqual({tool.name for tool in tools}, {"task", "say"})
            await live_agent.close()
        asyncio.run(run_session())

    def test_completed_voice_transcript_falls_back_to_delegated_task_once(self):
        class Clock:
            @staticmethod
            def now():
                return 1.0

        class Session:
            clock = Clock()

            def __init__(self):
                self.fallbacks = []
                self.emitted = []

            async def emit(self, event, **payload):
                self.emitted.append((event, payload))

            async def start_from_transcript(self, text):
                self.fallbacks.append(text)

        session = Session()
        live = OpenSkydiveLiveAgent(
            session, Mock(), Mock(), None, transcript_task_fallback=True,
        )

        async def run_turn():
            await live._on_event(LiveEvent("activity", active=True))
            await live._on_event(LiveEvent("transcript_in", text="open Notepad", final=False))
            await live._on_event(LiveEvent("turn_complete"))
            await live._on_event(LiveEvent("turn_complete"))

        asyncio.run(run_turn())
        self.assertEqual(session.fallbacks, ["open Notepad"])
        finals = [payload["text"] for event, payload in session.emitted
                  if event == "live.transcript" and payload.get("final")]
        self.assertEqual(finals, ["open Notepad"])

    def test_delegated_app_open_reports_verified_worker_result(self):
        class Host:
            _last_task_result = {"task_id": "test-task", "outcome": "complete",
                                 "message": "Opened notepad and verified its window."}

            def _active_task_runner(self):
                return None, "", ""

            @staticmethod
            def handle_tool(_name, _args):
                return {
                    "ok": True, "task_id": "test-task",
                }

        voice = type("Voice", (), {
            "clock": Mock(),
            "finish": type("Event", (), {"is_set": staticmethod(lambda: False)})(),
            "stopping": type("Event", (), {"is_set": staticmethod(lambda: False)})(),
        })()
        session = _OpenSkydiveSession(voice, Host(), None)
        class Backend:
            async def send_text(self, _text):
                return None

        live = OpenSkydiveLiveAgent(session, Backend(), Mock(), None)

        async def delegate():
            result = await live.tool_task(op="delegate", text="open Notepad")
            await session.job
            return result

        result = asyncio.run(delegate())

        self.assertTrue(result["ok"])
        self.assertEqual(result["state"], "running")
        task = session.tasks.get(result["task_id"])
        self.assertEqual(task.state, "complete")
        self.assertIn("verified its window", task.notes[-1])

    def test_voice_stop_control_is_not_misrouted_as_a_desktop_task(self):
        class Voice:
            clock = type("Clock", (), {"now": staticmethod(lambda: 1.0)})()
            stopping = type("Event", (), {"is_set": staticmethod(lambda: False)})()
            finish = type("Event", (), {"is_set": staticmethod(lambda: False)})()

        session = _OpenSkydiveSession(Voice(), None, Mock())
        result = asyncio.run(session.start_from_transcript("stop"))
        self.assertEqual(result, {"ok": True, "status": "voice_control"})
        self.assertEqual(session.tasks.list(), [])

    def test_local_vad_queues_audio_stream_end_after_completed_utterance(self):
        class Live:
            def __init__(self):
                self.events = []

            def feed_audio(self, pcm):
                self.events.append(("audio", pcm))

            def feed_audio_end(self):
                self.events.append(("end", b""))

        class Resampler:
            @staticmethod
            def process(pcm):
                return pcm

        live_voice = OpenSkydiveVoice(VoiceEvents(), "gemini-live-test")
        live = Live()
        live_voice._live_agent = live
        vad = EnergyVAD(rate=24_000, hangover_ms=600)
        speech = (12_000).to_bytes(2, "little", signed=True) * 960
        silence = b"\x00\x00" * 960

        for _ in range(4):
            live_voice._deliver_audio_chunk(speech, Resampler(), vad)
        for _ in range(16):
            live_voice._deliver_audio_chunk(silence, Resampler(), vad)

        kinds = [kind for kind, _ in live.events]
        end_index = kinds.index("end")
        self.assertEqual(kinds.count("end"), 1)
        self.assertGreater(end_index, 0)
        self.assertEqual(kinds[end_index - 1], "audio")

    def test_audio_pump_sends_queued_pcm_before_stream_end(self):
        class Clock:
            @staticmethod
            def now():
                return 1.0

        class Session:
            clock = Clock()

            async def emit(self, *_args, **_kwargs):
                return None

        class Backend:
            def __init__(self):
                self.events = []

            async def send_audio(self, pcm, rate):
                self.events.append(("audio", pcm, rate))

            async def end_audio_turn(self):
                self.events.append(("end", b"", 0))

        backend = Backend()
        live = OpenSkydiveLiveAgent(Session(), backend, Mock(), None)
        live.feed_audio(b"\x01\x00" * 480)
        live.feed_audio_end()
        live.audio_q.put_nowait(None)
        asyncio.run(live._audio())

        self.assertEqual([event[0] for event in backend.events], ["audio", "end"])

    def test_audio_pump_failure_is_reported_to_live_session_host(self):
        voice = OpenSkydiveVoice(VoiceEvents(), "gemini-live-test")

        async def run():
            async def pending():
                await asyncio.sleep(1)

            async def failed():
                raise OSError("mock transport failure")

            event_task = asyncio.create_task(pending())
            frame_task = asyncio.create_task(pending())
            audio_task = asyncio.create_task(failed())
            await asyncio.gather(audio_task, return_exceptions=True)
            try:
                with self.assertRaisesRegex(OSError, "mock transport failure"):
                    voice._check_live_pumps(type("Live", (), {
                        "loops": [event_task, frame_task, audio_task],
                    })())
            finally:
                event_task.cancel()
                frame_task.cancel()
                await asyncio.gather(event_task, frame_task, return_exceptions=True)

        asyncio.run(run())

    def test_primary_voice_session_does_not_stream_screen_to_gemini_live(self):
        settings = Settings(
            provider="Gemini", gemini_routing=False, send_audio=True,
            capture_enabled=True, send_screen=True,
        )
        credentials = Mock()
        credentials.get.return_value = "credential-present"
        facade = _Facade()
        agent = LiveAgent(settings, credentials, execution_mode="delegate", task_facade=facade)
        try:
            from unittest.mock import patch
            with patch("agent.live_agent.InputMonitor"), \
                 patch("agent.live_agent.OpenSkydiveVoice") as voice_type, \
                 patch("agent.live_agent.warm_endpoint"), \
                 patch("agent.live_agent.SHARED_BRIDGE.stop"):
                agent.start()
                kwargs = voice_type.call_args.kwargs
                self.assertFalse(kwargs["share_screen"])
                self.assertEqual({tool["name"] for tool in kwargs["tools"]}, {"task", "say"})
                self.assertIsNone(kwargs["decider_factory"])
                voice_type.return_value.start.assert_called_once_with(
                    "credential-present", continuous=True, device=settings.audio_device)
        finally:
            agent.stop()

    def test_desktop_request_is_submitted_to_task_facade(self):
        facade = _Facade()
        agent = self.make_agent(facade)
        try:
            result = agent.handle_tool("task", {
                "op": "delegate", "text": "Open the selected window and type a test line."
            })
            self.assertTrue(result["ok"])
            self.assertEqual(result["task_id"], "task-test")
            self.assertEqual(facade.submitted, [
                "Open the selected window and type a test line."
            ])
        finally:
            agent.close()

    def test_openskydive_live_delegates_complex_task_to_optional_windows_mcp_helper(self):
        facade = _Facade()
        agent = LiveAgent(
            Settings(provider="Gemini", gemini_routing=False), Mock(),
            execution_mode="openskydive", task_facade=facade,
        )
        try:
            self.assertIsNotNone(agent.driver)
            self.assertEqual(agent.execution_mode, "openskydive")
            result = agent.handle_tool("task", {
                "op": "delegate", "text": "Open the editor, create a project and verify its title."
            })
            self.assertTrue(result["ok"])
            self.assertEqual(facade.submitted, [
                "Open the editor, create a project and verify its title."
            ])
        finally:
            agent.close()

    def test_direct_openskydive_action_is_not_disabled_by_helper_attachment(self):
        facade = _Facade()
        agent = LiveAgent(
            Settings(provider="Gemini", gemini_routing=False), Mock(),
            execution_mode="openskydive", task_facade=facade,
        )
        try:
            with patch.object(agent, "_act", return_value={"ok": True, "source": "openskydive"}) as act:
                result = agent.handle_tool("act", {"lines": ["click @\"Save\""]})
            self.assertTrue(result["ok"])
            self.assertEqual(result["source"], "openskydive")
            act.assert_called_once()
        finally:
            agent.close()

    def test_simple_app_open_is_delegated_to_windows_mcp(self):
        facade = _Facade()
        agent = self.make_agent(facade)
        try:
            result = agent.handle_tool("task", {
                "op": "delegate", "text": "افتح النوت",
            })
            self.assertTrue(result["ok"])
            self.assertEqual(result["task_id"], "task-test")
            self.assertEqual(facade.submitted, ["افتح النوت"])
        finally:
            agent.close()

    def test_compound_app_request_uses_windows_mcp(self):
        facade = _Facade()
        agent = self.make_agent(facade)
        try:
            with patch("agent.direct_commands.run_direct_open") as direct:
                result = agent.handle_tool("task", {
                    "op": "delegate", "text": "Open Notepad and type a short note.",
                })
            self.assertTrue(result["ok"])
            self.assertEqual(result["task_id"], "task-test")
            self.assertEqual(facade.submitted, ["Open Notepad and type a short note."])
            direct.assert_not_called()
        finally:
            agent.close()

    def test_direct_action_is_rejected_without_calling_any_desktop_driver(self):
        facade = _Facade()
        agent = self.make_agent(facade)
        try:
            result = agent.handle_tool("act", {"lines": ["click @\"anything\""]})
            self.assertFalse(result["ok"])
            self.assertIn("Windows-MCP task worker", result["error"])
            self.assertEqual(facade.submitted, [])
            self.assertIsNone(agent.driver)
        finally:
            agent.close()

    def test_voice_stop_cancels_the_delegated_task_only(self):
        facade = _Facade(active=True)
        agent = self.make_agent(facade)
        try:
            result = agent.handle_tool("stop", {})
            self.assertTrue(result["ok"])
            self.assertEqual(facade.cancelled, 1)
            self.assertTrue(agent.active is False)
        finally:
            agent.close()

    def test_task_status_does_not_claim_completion(self):
        facade = _Facade(active=True)
        agent = self.make_agent(facade)
        try:
            result = agent.handle_tool("task", {"op": "status"})
            self.assertEqual(result, {"ok": True, "state": "Ready", "active": True})
        finally:
            agent.close()

    def test_window_scope_keeps_openskydive_live_without_windows_mcp_helper(self):
        app = QApplication.instance() or QApplication([])
        settings = Settings(
            provider="Gemini", voice_engine="Gemini Live", send_audio=True,
            send_screen=True, capture_enabled=True, observation_scope="window",
        )
        credentials = Mock()
        credentials.get.return_value = "credential-present"
        window = DesktopWindow(settings, credentials, app)
        runtime = Mock()
        runtime.target_hwnd = 0
        try:
            from unittest.mock import patch
            with patch("ui.desktop_window.LiveAgent", return_value=runtime) as live_type, \
                 patch.object(window, "_set_state"), \
                 patch("ui.desktop_window.AgentSessionFacade") as facade_type:
                window.start_or_resume()
            facade_type.assert_not_called()
            self.assertEqual(live_type.call_args.kwargs["execution_mode"], "openskydive")
            runtime.start.assert_called_once_with()
            self.assertIs(window.live, runtime)
        finally:
            window.close()

    def test_desktop_consent_attaches_windows_mcp_as_delegate_only(self):
        app = QApplication.instance() or QApplication([])
        settings = Settings(
            provider="Gemini", voice_engine="Gemini Live", send_audio=True,
            send_screen=True, capture_enabled=True, observation_scope="desktop",
        )
        credentials = Mock()
        credentials.get.return_value = "credential-present"
        window = DesktopWindow(settings, credentials, app)
        runtime = Mock()
        runtime.target_hwnd = 0
        facade = Mock()
        facade.journal = Mock()
        try:
            from unittest.mock import patch
            with patch("ui.desktop_window.LiveAgent", return_value=runtime) as live_type, \
                 patch("ui.desktop_window.AgentSessionFacade", return_value=facade) as facade_type, \
                 patch.object(window, "_review_unknown_tasks", return_value=True), \
                 patch.object(window, "_set_state"):
                window.start_or_resume()
            self.assertEqual(live_type.call_args.kwargs["execution_mode"], "openskydive")
            facade_type.assert_called_once()
            facade.open_session.assert_called_once_with()
            self.assertIs(runtime.task_facade, facade)
            self.assertIs(window.live, runtime)
        finally:
            window.close()


if __name__ == "__main__":
    unittest.main()
