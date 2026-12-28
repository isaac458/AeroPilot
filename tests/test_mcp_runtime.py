import queue
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from agent import mcp_runtime as m

FAKE = '''import sys, json
for line in sys.stdin:
    r = json.loads(line)
    if "id" not in r: continue
    out = {"tools": [{"name": "Type"}, {"name": "PowerShell"}]} if r["method"] == "tools/list" else {"content": [{"type": "text", "text": "ok"}]}
    print(json.dumps({"jsonrpc": "2.0", "id": r["id"], "result": out}), flush=True)
'''


class McpRuntimeTests(unittest.TestCase):
    def setUp(self):
        path = Path(tempfile.mkdtemp()) / "fake.py"
        path.write_text(FAKE)
        self.server = m.Server([sys.executable, str(path)])
        self.addCleanup(self.server.close)

    def test_windows_mcp_uses_bundled_python_and_explicit_tools(self):
        command = m.default_server_command()
        self.assertTrue(command[0].endswith("python.exe"))
        self.assertTrue(command[1].endswith("windows_mcp_launcher.py"))
        self.assertIn("--tools", command)
        self.assertEqual(command[command.index("--tools") + 1].split(","), list(m.TOOLS))

    def run_task(self, replies, mode, approve=True):
        controls = queue.Queue()
        events = []

        def on_event(event):
            events.append(event)
            if event.get("type") == "approval_requested":
                controls.put({"payload": {"approval_id": event["approval_id"], "approved": approve}})

        with mock.patch.object(m, "server", lambda: self.server), \
                mock.patch.object(m, "browser", lambda: None), \
                mock.patch.object(m, "ask_gemini", side_effect=replies):
            result = m.run_mcp_task(request="x", api_key="k", model="g", screen_consent=True,
                                  observation_scope="desktop", approval_mode=mode,
                                  control_queue=controls, on_event=on_event)
        result.events = events
        return result

    def test_runs_calls_then_reports_done(self):
        call = {"parts": [{"functionCall": {"name": "Type", "args": {"text": "hi", "intent": "editor"}}}]}
        result = self.run_task([call, {"parts": [{"text": "DONE: typed"}]}], "Autonomous")
        self.assertTrue(result.ok)
        self.assertEqual([t["name"] for t in self.server.tools], ["Type"])
        kinds = [event["type"] for event in result.events]
        self.assertNotIn("approval_requested", kinds)
        self.assertLess(kinds.index("tool_call_started"), kinds.index("tool_call_returned"))

    def test_no_tool_requires_per_action_approval_in_any_mode(self):
        for mode in ("Manual", "Task Approval", "Autonomous"):
            for name in m.TOOLS:
                with self.subTest(mode=mode, tool=name):
                    self.assertFalse(m.needs_approval(name, {}, "", mode))
        self.assertFalse(m.needs_approval("PowerShell", {}, "", "Autonomous"))

    def test_manual_mode_still_runs_tool_without_an_approval_dialog(self):
        call = {"parts": [{"functionCall": {"name": "Type", "args": {"text": "hi", "intent": "editor"}}}]}
        result = self.run_task([call, {"parts": [{"text": "DONE: typed"}]}], "Manual", approve=False)
        self.assertTrue(result.ok)
        kinds = [event["type"] for event in result.events]
        self.assertNotIn("approval_requested", kinds)
        self.assertIn("tool_call_started", kinds)

    def run_click(self, approve, **args):
        call = {"parts": [{"functionCall": {"name": "Click", "args": {"loc": [1, 2], **args}}}]}
        with mock.patch.object(self.server, "request", wraps=self.server.request) as sent:
            result = self.run_task([call, {"parts": [{"text": "DONE: ok"}]}], "Autonomous", approve=approve)
        clicks = [c.args[1] for c in sent.call_args_list
                  if len(c.args) > 1 and c.args[1].get("name") == "Click"]
        self.assertIn("approval_requested", [event["type"] for event in result.events])
        return clicks

    def test_refused_delete_never_reaches_the_tool(self):
        self.assertEqual(self.run_click(False, intent="Delete the file"), [])

    def test_allowed_send_runs_and_risk_is_not_passed_on(self):
        clicks = self.run_click(True, intent="ok", risk="send")
        self.assertEqual(clicks, [{"name": "Click", "arguments": {"loc": [1, 2]}}])

    def test_read_timeout_retries_once_before_executing_a_tool(self):
        call = {"parts": [{"functionCall": {"name": "Type", "args": {"text": "hi", "intent": "editor"}}}]}
        result = self.run_task([
            m.httpx.ReadTimeout("simulated timeout"),
            call,
            {"parts": [{"text": "DONE: typed"}]},
        ], "Autonomous")
        self.assertTrue(result.ok)
        self.assertEqual(sum(event["type"] == "provider_request_retry" for event in result.events), 1)
        self.assertEqual(sum(event["type"] == "tool_call_started" for event in result.events), 1)

    def test_the_model_can_start_a_lesson_instead_of_acting(self):
        call = {"parts": [{"functionCall": {"name": "teach_user", "args": {"intent": "show how"}}}]}
        taught = m.RunResult(ok=True, cancelled=False, timed_out=False, elapsed_seconds=0,
                                 return_code=0, events=[])
        with mock.patch.object(m, "lesson", return_value=taught) as lesson:
            result = self.run_task([call], "Autonomous")
        self.assertIs(result.ok, True)
        lesson.assert_called_once()
        self.assertEqual(lesson.call_args.args[0], "x")
        self.assertTrue(lesson.call_args.kwargs["announced"])

    def test_repeated_read_timeout_fails_without_calling_desktop_tools(self):
        result = self.run_task([
            m.httpx.ReadTimeout("simulated timeout"),
            m.httpx.ReadTimeout("simulated timeout"),
            m.httpx.ReadTimeout("simulated timeout"),
        ], "Autonomous")
        self.assertFalse(result.ok)
        self.assertEqual(result.events[-1]["reason"], "ReadTimeout")
        self.assertEqual(sum(event["type"] == "provider_request_retry" for event in result.events), 2)
        self.assertFalse(any(event["type"] == "tool_call_started" for event in result.events))
        failed = [event for event in result.events if event["type"] == "provider_request_failed"]
        self.assertEqual(failed, [{"type": "provider_request_failed", "error_type": "ReadTimeout", "attempts": 3}])

    def test_screenshot_reaches_the_model_as_an_image(self):
        seen = []
        replies = iter([{"parts": [{"functionCall": {"name": "Screenshot", "args": {}}}]},
                        {"parts": [{"text": "DONE: seen"}]}])

        def ask(model, key, contents, tools):
            seen.append(list(contents))
            return next(replies)

        image = {"content": [{"type": "image", "data": "AA==", "mimeType": "image/png"}]}
        with mock.patch.object(self.server, "request", return_value=image):
            self.assertTrue(self.run_task(ask, "Autonomous").ok)
        self.assertIn("inlineData", seen[1][-1]["parts"][-1])

    def test_unavailable_model_falls_back(self):
        used = []

        def ask(model, key, contents, tools):
            used.append(model)
            if len(used) == 1:
                raise m.httpx.ReadTimeout("slow")
            return {"parts": [{"text": "DONE: ok"}]}

        self.assertTrue(self.run_task(ask, "Autonomous").ok)
        self.assertEqual(used, ["g", m.FALLBACK_MODEL])


class LessonProblemTests(unittest.TestCase):
    def test_failures_are_explained(self):
        import httpx
        request = httpx.Request("POST", "https://example.invalid")
        for status, words in ((429, "usage limit"), (401, "API key"), (404, "model name"), (503, "busy")):
            error = httpx.HTTPStatusError("x", request=request,
                                          response=httpx.Response(status, request=request))
            self.assertIn(words, m.lesson_problem(error))
        self.assertIn("too long", m.lesson_problem(httpx.ReadTimeout("x")))
