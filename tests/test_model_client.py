import unittest

from agent import model_client as c

TOOLS = [{"name": "Click", "description": "d", "parametersJsonSchema": {"type": "object"}}]
HISTORY = [
    {"role": "user", "parts": [{"text": "go"}]},
    {"role": "model", "parts": [{"functionCall": {"name": "Click", "args": {"loc": [1, 2]}, "id": "a"}},
                                {"functionCall": {"name": "Click", "args": {}, "id": "b"}}]},
    {"role": "user", "parts": [{"functionResponse": {"name": "Click", "response": {"ok": True}}},
                               {"functionResponse": {"name": "Click", "response": {"ok": False}}},
                               {"inlineData": {"mimeType": "image/png", "data": "xx"}}]},
]


class ModelClientTest(unittest.TestCase):
    def test_no_tools_sends_no_tool_list(self):
        for body in (c.anthropic_body, c.chat_body):
            self.assertNotIn("tools", body("m", "s", HISTORY, []))

    def test_anthropic_shape(self):
        body = c.anthropic_body("m", "s", HISTORY, TOOLS)
        results = body["messages"][2]["content"]
        self.assertEqual([r.get("tool_use_id") for r in results], ["a", "b", None])
        self.assertTrue(results[1]["is_error"])
        self.assertEqual(results[2]["type"], "image")

    def test_chat_shape(self):
        messages = c.chat_body("m", "s", HISTORY, TOOLS)["messages"]
        self.assertEqual([m["role"] for m in messages],
                         ["system", "user", "assistant", "tool", "tool", "user"])
        self.assertEqual([m.get("tool_call_id") for m in messages[3:5]], ["a", "b"])

    def test_replies_come_back_in_engine_shape_and_are_resent_unchanged(self):
        blocks = [{"type": "thinking", "thinking": "t", "signature": "z"},
                  {"type": "tool_use", "id": "x", "name": "Click", "input": {}}]
        reply = c.from_anthropic({"content": blocks})
        self.assertEqual(reply["parts"][0]["functionCall"]["id"], "x")
        self.assertEqual(c.anthropic_body("m", "s", [reply], TOOLS)["messages"][0]["content"], blocks)
        reply = c.from_chat({"choices": [{"message": {"role": "assistant", "content": "DONE: ok"}}]})
        self.assertEqual(reply["parts"], [{"text": "DONE: ok"}])
