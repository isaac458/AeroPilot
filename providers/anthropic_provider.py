"""Claude Messages adapter for structured desktop planning."""
import base64
import json
import httpx

from agent.contracts import Decision
from providers.base import INSTRUCTIONS, context_text, encoded_image, partial_message
from providers.chat_compatible import parse_decision


class AnthropicProvider:
    def __init__(self, settings, key, client=None):
        if not key:
            raise ValueError("Enter an Anthropic API key in Settings.")
        self.model = settings.model
        self.endpoint = settings.endpoint.rstrip("/")
        self.headers = {"x-api-key": key, "anthropic-version": "2023-06-01"}
        self.client = client or httpx.Client(timeout=60)

    @staticmethod
    def image(data):
        return {"type": "image", "source": {"type": "base64", "media_type": "image/jpeg", "data": data}}

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        content = [{"type": "text", "text": context_text(goal, observation, history)}]
        if observation.jpeg:
            content.append(self.image(encoded_image(observation)))
        for item in attachments:
            content.append({"type": "text", "text": "Attachment: " + item.name + "\n" + item.text})
            if item.jpeg:
                content.append(self.image(base64.b64encode(item.jpeg).decode("ascii")))
        body = {"model": self.model, "max_tokens": 16000, "stream": True, "system": INSTRUCTIONS,
                "messages": [{"role": "user", "content": content}],
                "output_config": {"effort": "low", "format": {"type": "json_schema", "schema": Decision.structured_json_schema()}}}
        # Older models reject effort or structured output: drop one at a time on HTTP 400.
        for drop in ("effort", "format", None):
            raw, previous, complete = "", "", False
            with self.client.stream("POST", self.endpoint + "/messages", headers=self.headers, json=body) as response:
                if getattr(response, "status_code", 200) == 400 and drop:
                    body = dict(body, output_config=dict(body["output_config"]))
                    body["output_config"].pop(drop)
                    if drop == "format":
                        body.pop("output_config")
                        body["system"] = INSTRUCTIONS + "\nReturn only JSON matching this schema:\n" + json.dumps(Decision.structured_json_schema())
                    continue
                response.raise_for_status()
                if cancel:
                    cancel.register(response.close)
                for line in response.iter_lines():
                    if cancel and cancel.event.is_set():
                        raise RuntimeError("Provider request cancelled.")
                    if not line.startswith("data: "):
                        continue
                    event = json.loads(line[6:])
                    if event.get("type") == "error":
                        raise RuntimeError("Anthropic could not complete the request.")
                    if event.get("type") == "content_block_delta":
                        raw += event.get("delta", {}).get("text", "")
                        message = partial_message(raw)
                        if on_message and message != previous:
                            on_message(message)
                            previous = message
                    if event.get("type") == "message_delta":
                        complete = event.get("delta", {}).get("stop_reason") == "end_turn"
            break
        if not complete:
            raise RuntimeError("Anthropic returned an incomplete action.")
        return parse_decision(raw)

    def close(self):
        self.client.close()
