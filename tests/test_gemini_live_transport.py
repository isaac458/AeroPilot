import json
import queue
import threading
import time
import unittest
from contextlib import ExitStack
from types import SimpleNamespace
from urllib.parse import parse_qs, urlsplit
from unittest.mock import Mock, patch

import websocket
from PySide6.QtCore import Qt
from PySide6.QtWidgets import QApplication

from audio.gemini_live import (
    GeminiLiveVoice, LIVE_AGENT_SYSTEM_INSTRUCTION,
    LIVE_AUDIO_QUEUE_CHUNKS, LIVE_RECEIVE_POLL_TIMEOUT_SECONDS, LIVE_SEND_TIMEOUT_SECONDS,
    SessionDisconnected, _receive_event, enqueue_latest_audio,
)
from audio.voice import VoiceEvents


_APP = QApplication.instance() or QApplication([])


class _Stream:
    def __init__(self, **kwargs):
        self.kwargs = kwargs

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False


class _InputStream(_Stream):
    def __init__(self, started, **kwargs):
        super().__init__(**kwargs)
        self.started = started

    def __enter__(self):
        self.started.set()
        return self


class _Socket:
    def __init__(self, frames=()):
        self.frames = queue.Queue()
        for frame in frames:
            self.frames.put(frame)
        self.sent = []
        self.closed = False
        self.timeouts = []

    def settimeout(self, timeout):
        self.timeouts.append(timeout)

    def send(self, value):
        self.sent.append(json.loads(value))

    def recv_data(self, control_frame=True):
        try:
            value = self.frames.get(timeout=0.05)
        except queue.Empty:
            raise websocket.WebSocketTimeoutException()
        if isinstance(value, BaseException):
            raise value
        return websocket.ABNF.OPCODE_TEXT, json.dumps(value).encode()

    def close(self, **_kwargs):
        self.closed = True


class GeminiLiveTransportTests(unittest.TestCase):
    def test_live_audio_queue_drops_oldest_chunk_and_keeps_latest_audio(self):
        chunks = queue.Queue(maxsize=2)
        self.assertEqual(enqueue_latest_audio(chunks, b"one"), 0)
        self.assertEqual(enqueue_latest_audio(chunks, b"two"), 0)
        self.assertEqual(enqueue_latest_audio(chunks, b"three"), 1)
        self.assertEqual([chunks.get_nowait(), chunks.get_nowait()], [b"two", b"three"])
        self.assertEqual(LIVE_AUDIO_QUEUE_CHUNKS, 20)

    def test_websocket_close_reason_is_preserved_for_diagnostics(self):
        class CloseSocket:
            def recv_data(self, control_frame=True):
                return websocket.ABNF.OPCODE_CLOSE, (1007).to_bytes(2, "big") + b"invalid setup payload"

        with self.assertRaisesRegex(SessionDisconnected, "1007.*invalid setup payload"):
            _receive_event(CloseSocket())

    def run_session(self, socket, voice, started, cancelled=None):
        sounddevice = SimpleNamespace(RawInputStream=lambda **kwargs: _InputStream(started, **kwargs),
                                      RawOutputStream=_Stream)
        stack = ExitStack()
        stack.enter_context(patch("audio.gemini_live.input_config", return_value=(2, 16000)))
        if isinstance(socket, (list, tuple)):
            connect = stack.enter_context(patch("audio.gemini_live.websocket.create_connection",
                                                side_effect=socket))
        else:
            connect = stack.enter_context(patch("audio.gemini_live.websocket.create_connection",
                                                return_value=socket))
        playback = stack.enter_context(patch("audio.gemini_live.AudioPlayback"))
        stack.enter_context(patch.dict("sys.modules", {"sounddevice": sounddevice}))
        thread = threading.Thread(target=voice.run, args=("test-secret", 2), daemon=True)
        thread.start()
        return thread, connect, playback, stack

    def test_live_setup_uses_native_query_auth_tool_schema_and_audio_rates(self):
        socket = _Socket([{"setupComplete": {}}])
        events = VoiceEvents()
        voice = GeminiLiveVoice(events, "gemini-live-1", tools=[{
            "name": "act", "description": "one action", "parameters": {"type": "object"}}],
            tool_handler=lambda *_args: {"ok": True})
        started = threading.Event()
        thread, connect, _playback, stack = self.run_session(socket, voice, started)
        self.assertTrue(started.wait(2))
        voice.stop(cancel=True)
        thread.join(2)
        stack.close()
        self.assertFalse(thread.is_alive())
        self.assertTrue(socket.closed)
        auth_url = connect.call_args.args[0]
        self.assertEqual(parse_qs(urlsplit(auth_url).query), {"key": ["test-secret"]})
        self.assertNotIn("header", connect.call_args.kwargs)
        setup = socket.sent[0]["setup"]
        self.assertEqual(setup["model"], "models/gemini-live-1")
        self.assertEqual(setup["generationConfig"]["responseModalities"], ["AUDIO"])
        self.assertEqual(setup["generationConfig"]["temperature"], 0.0)
        self.assertIn("inputAudioTranscription", setup)
        self.assertIn("outputAudioTranscription", setup)
        self.assertEqual(setup["tools"][0]["functionDeclarations"][0]["name"], "act")
        self.assertEqual(setup["tools"][0]["functionDeclarations"][0]["behavior"], "BLOCKING")
        instruction = setup["systemInstruction"]["parts"][0]["text"]
        self.assertIn("call the declared desktop tools", instruction)
        self.assertIn("do_task", instruction)
        self.assertIn("never claim success until the tool result confirms it", instruction.casefold())
        self.assertEqual(instruction, LIVE_AGENT_SYSTEM_INSTRUCTION)

    def test_live_function_call_reaches_handler_and_returns_tool_response(self):
        socket = _Socket([{"setupComplete": {}},
                          {"toolCall": {"functionCalls": [{
                              "id": "call-open", "name": "act",
                              "args": {"action": "open_app", "app": "notepad"}}]}}])
        events = VoiceEvents()
        calls = []
        voice = GeminiLiveVoice(events, "gemini-live-1", tools=[{
            "name": "act", "description": "one desktop action", "parameters": {"type": "object"}}],
            tool_handler=lambda name, args: (calls.append((name, args)) or {
                "ok": True, "window": "Untitled - Notepad"}))
        started = threading.Event()
        thread, _connect, _playback, stack = self.run_session(socket, voice, started)
        try:
            self.assertTrue(started.wait(2))
            deadline = time.monotonic() + 2
            while not any("toolResponse" in message for message in socket.sent) and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertEqual(calls, [("act", {"action": "open_app", "app": "notepad"})])
            responses = [message["toolResponse"]["functionResponses"]
                         for message in socket.sent if "toolResponse" in message]
            self.assertEqual(responses[-1][0]["id"], "call-open")
            self.assertEqual(responses[-1][0]["response"], {
                "ok": True, "window": "Untitled - Notepad"})
        finally:
            voice.stop(cancel=True)
            thread.join(2)
            stack.close()
        self.assertFalse(thread.is_alive())

    def test_live_writes_get_a_bounded_timeout_separate_from_receive_polling(self):
        socket = _Socket([{"setupComplete": {}}])
        events = VoiceEvents()
        voice = GeminiLiveVoice(events, "gemini-live-1")
        voice.context("desktop request", respond=True)
        started = threading.Event()
        thread, _connect, _playback, stack = self.run_session(socket, voice, started)
        try:
            self.assertTrue(started.wait(2))
            deadline = time.monotonic() + 2
            while not any(message.get("realtimeInput", {}).get("text") == "desktop request"
                          for message in socket.sent) and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertTrue(any(message.get("realtimeInput", {}).get("text") == "desktop request"
                                for message in socket.sent))
            self.assertIn(LIVE_SEND_TIMEOUT_SECONDS, socket.timeouts)
            self.assertIn(LIVE_RECEIVE_POLL_TIMEOUT_SECONDS, socket.timeouts)
            self.assertGreater(LIVE_SEND_TIMEOUT_SECONDS, LIVE_RECEIVE_POLL_TIMEOUT_SECONDS)
        finally:
            voice.stop(cancel=True)
            thread.join(2)
            stack.close()
        self.assertFalse(thread.is_alive())

    def test_silent_live_mode_keeps_audio_protocol_mutes_playback_and_surfaces_transcript(self):
        socket = _Socket([{"setupComplete": {}},
                          {"serverContent": {
                              "outputTranscription": {"text": "Done."},
                              "modelTurn": {"parts": [{"inlineData": {
                                  "mimeType": "audio/pcm", "data": "AA=="}}]},
                              "turnComplete": True}}])
        events = VoiceEvents()
        replies = []
        received = threading.Event()
        events.assistant_text.connect(lambda text: (replies.append(text), received.set()),
                                      Qt.ConnectionType.DirectConnection)
        voice = GeminiLiveVoice(events, "gemini-live-1", conversation=False)
        started = threading.Event()
        thread, _connect, playback, stack = self.run_session(socket, voice, started)
        try:
            self.assertTrue(started.wait(2))
            self.assertTrue(received.wait(2))
            setup = socket.sent[0]["setup"]
            self.assertEqual(setup["generationConfig"]["responseModalities"], ["AUDIO"])
            self.assertIn("speechConfig", setup["generationConfig"])
            self.assertIn("outputAudioTranscription", setup)
            self.assertEqual(replies, ["Done."])
            playback.return_value.enqueue.assert_not_called()
        finally:
            voice.stop(cancel=True)
            thread.join(2)
            stack.close()
        self.assertFalse(thread.is_alive())

    def test_server_tool_cancellation_stops_direct_call_without_replying_success(self):
        socket = _Socket([{"setupComplete": {}},
                          {"toolCall": {"functionCalls": [{"id": "call-1", "name": "act", "args": {}}]}},
                          {"toolCallCancellation": {"ids": ["call-1"]}},
                          {"serverContent": {"turnComplete": True}}])
        events = VoiceEvents()
        tool_started = threading.Event()
        tool_cancelled = threading.Event()

        def handle_tool(_name, _args):
            tool_started.set()
            tool_cancelled.wait(1)
            return {"ok": True}

        voice = GeminiLiveVoice(events, "gemini-live-1", tools=[{
            "name": "act", "description": "one action", "parameters": {"type": "object"}}],
            tool_handler=handle_tool,
            tool_cancel_handler=lambda call_id: (self.assertEqual(call_id, "call-1"), tool_cancelled.set()))
        started = threading.Event()
        thread, _connect, _playback, stack = self.run_session(socket, voice, started)
        self.assertTrue(started.wait(2))
        deadline = time.monotonic() + 2
        while not tool_cancelled.is_set() and time.monotonic() < deadline:
            time.sleep(0.01)
        voice.stop(cancel=True)
        thread.join(2)
        stack.close()
        self.assertTrue(tool_started.is_set())
        self.assertTrue(tool_cancelled.is_set())
        self.assertFalse(thread.is_alive())
        self.assertFalse(any("toolResponse" in message for message in socket.sent))

    def test_finished_input_transcription_is_delivered_before_tool_turn_completes(self):
        socket = _Socket([{"setupComplete": {}},
                          {"serverContent": {"inputTranscription": {
                              "text": "open Notepad", "finished": True}}}])
        events = VoiceEvents()
        final = threading.Event()
        received = []
        events.final.connect(lambda text: (received.append(text), final.set()),
                             Qt.ConnectionType.DirectConnection)
        voice = GeminiLiveVoice(events, "gemini-live-1")
        started = threading.Event()
        thread, _connect, _playback, stack = self.run_session(socket, voice, started)
        try:
            self.assertTrue(started.wait(2))
            self.assertTrue(final.wait(1.5))
            self.assertEqual(received, ["open Notepad"])
        finally:
            voice.stop(cancel=True)
            thread.join(2)
            stack.close()
        self.assertFalse(thread.is_alive())

    def test_closed_live_socket_reconnects_without_restarting_microphone_capture(self):
        first = _Socket([{"setupComplete": {}}, websocket.WebSocketConnectionClosedException("dropped")])
        second = _Socket([{"setupComplete": {}}])
        events = VoiceEvents()
        voice = GeminiLiveVoice(events, "gemini-live-1")
        started = threading.Event()
        thread, connect, _playback, stack = self.run_session([first, OSError("temporary"), second], voice, started)
        try:
            self.assertTrue(started.wait(2))
            deadline = time.monotonic() + 2
            while connect.call_count < 3 and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertEqual(connect.call_count, 3)
            self.assertTrue(first.closed)
            self.assertFalse(second.closed)
        finally:
            voice.stop(cancel=True)
            thread.join(2)
            stack.close()
        self.assertFalse(thread.is_alive())

    def test_transport_error_is_retained_and_credentials_are_redacted(self):
        events = VoiceEvents()
        statuses = []
        events.status.connect(statuses.append, Qt.ConnectionType.DirectConnection)
        voice = GeminiLiveVoice(events, "gemini-live-1")
        sounddevice = SimpleNamespace()
        with patch.dict("sys.modules", {"sounddevice": sounddevice}), \
             patch("audio.gemini_live.input_config",
                   side_effect=RuntimeError("device failed for test-secret")), \
             patch("audio.gemini_live.AudioPlayback"):
            voice.run("test-secret", 2)
        self.assertIn("RuntimeError", voice.last_error)
        self.assertIn("device failed", voice.last_error)
        self.assertNotIn("test-secret", voice.last_error)
        self.assertTrue(statuses)
        self.assertNotIn("test-secret", statuses[-1])


if __name__ == "__main__":
    unittest.main()
