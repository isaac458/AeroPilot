"""Chat Completions adapter for explicitly configured compatible endpoints."""
import base64
import json
import re
import time

import httpx

from agent.contracts import Decision
from providers.argument_repair import repair_decision_payload
from providers.base import INSTRUCTIONS, context_text, default_reasoning_options, encoded_image, partial_message
from providers.model_compat import model_compat_for


def parse_decision(raw):
    # Local reasoning models often put their thinking before the JSON.
    raw = re.sub(r"^.*</think>", "", raw, flags=re.DOTALL).strip()
    fenced = re.fullmatch(r"```(?:json)?\s*(.*?)\s*```", raw, re.DOTALL | re.IGNORECASE)
    candidate = fenced.group(1) if fenced else raw
    try:
        return Decision.model_validate_json(candidate)
    except Exception:
        first_brace = candidate.find("{")
        last_brace = candidate.rfind("}")
        snippet = candidate[first_brace:last_brace + 1] if (first_brace != -1 and last_brace > first_brace) else candidate
        try:
            payload = json.loads(snippet)
        except ValueError:
            return Decision.model_validate_json(snippet)
        repaired, _tags = repair_decision_payload(payload)
        return Decision.model_validate(repaired)


class CompatibleChatProvider:
    def __init__(self, settings, key="", client=None):
        self.settings = settings
        self.key = key
        local = any(h in str(settings.endpoint) for h in ("://localhost", "://127.0.0.1"))
        self.client = client or httpx.Client(timeout=180.0 if local else 25.0)
        self.last_timings = {}

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        return self.decide_for(self.settings.model, goal, observation, history, attachments, on_message, cancel)

    def decide_for(self, model, goal, observation, history, attachments=(), on_message=None, cancel=None):
        started = time.monotonic()
        first_byte_at = None
        caps = self.settings.model_capabilities
        if caps.get("text_input") is False or caps.get("text_output") is False:
            raise ValueError("Agent planning requires text input and output.")
        if cancel and cancel.event.is_set():
            raise RuntimeError("Provider request cancelled.")
        endpoint = self.settings.endpoint.rstrip("/")
        compat = model_compat_for(model, endpoint)
        allow_image = (caps.get("image_input") is not False) and (not compat.text_only_known or caps.get("image_input") is True)
        content = [{"type": "text", "text": context_text(
            goal, observation, history,
            controls_limit=compat.compact_controls_limit,
            history_max_items=compat.history_max_items,
            history_max_chars=compat.history_max_chars,
        )}]
        if observation.jpeg and allow_image:
            content.append({"type": "image_url", "image_url": {
                "url": "data:image/jpeg;base64," + encoded_image(observation)}})
        for item in attachments:
            content.append({"type": "text", "text": "Attachment: " + item.name + "\n" + item.text})
            if item.jpeg:
                if not allow_image:
                    raise ValueError("This model is configured without image input.")
                content.append({"type": "image_url", "image_url": {
                    "url": "data:image/jpeg;base64," + base64.b64encode(item.jpeg).decode("ascii")}})
        instructions = INSTRUCTIONS + "\nReturn only JSON matching this schema:\n" + json.dumps(Decision.structured_json_schema())
        streaming = caps.get("streaming") is True
        payload = {"model": model, "stream": streaming, "temperature": 0.0, "messages": [
            {"role": "system", "content": instructions}, {"role": "user", "content": content}]}
        reasoning_opts = default_reasoning_options(model)
        payload.update(reasoning_opts)
        if "api.deepseek.com" in endpoint:
            payload["thinking"] = {"type": "disabled"}  # on by default, too slow for desktop steps
        if compat.ignore_providers:
            # Azure rescales images on OpenRouter, shifting pixel/grid coordinates.
            payload["provider"] = {"ignore": list(compat.ignore_providers)}
        if caps.get("structured_output") is not False:
            payload["response_format"] = {"type": "json_object"}
        headers = {"Authorization": "Bearer " + self.key} if self.key else {}
        url = endpoint + "/chat/completions"
        text_only = [part for part in content if part["type"] == "text"]
        can_drop_image = bool(observation.jpeg) and len(text_only) < len(content) and not any(a.jpeg for a in attachments)
        no_image = [payload["messages"][0], {"role": "user", "content": text_only + [
            {"type": "text", "text": "No screenshot is available; rely on the Controls list, never guess coordinates."}]}]
        if not streaming:
            response = self.client.post(url, json=payload, headers=headers)
            if response.status_code in (400, 422):
                retry_payload = dict(payload)
                retry_payload.pop("response_format", None)
                retry_payload.pop("reasoning_effort", None)
                retry_payload.pop("provider", None)
                retry_payload.pop("temperature", None)
                retry_payload.pop("thinking", None)
                response = self.client.post(url, json=retry_payload, headers=headers)
                if response.status_code in (400, 422) and can_drop_image:
                    response = self.client.post(url, json=dict(retry_payload, messages=no_image), headers=headers)
            response.raise_for_status()
            if cancel and cancel.event.is_set():
                raise RuntimeError("Provider request cancelled.")
            self.last_timings = {
                "model": model,
                "first_byte_ms": round((time.monotonic() - started) * 1000),
                "response_ms": round((time.monotonic() - started) * 1000),
                "with_image": bool(observation.jpeg),
            }
            return parse_decision(response.json()["choices"][0]["message"]["content"])
        raw, previous, finished = "", "", False

        def _consume_stream(req_payload):
            nonlocal raw, previous, finished, first_byte_at
            raw, previous, finished = "", "", False
            with self.client.stream("POST", url, json=req_payload, headers=headers) as response:
                if response.status_code in (400, 422):
                    return response.status_code
                response.raise_for_status()
                if cancel:
                    cancel.register(response.close)
                for line in response.iter_lines():
                    if cancel and cancel.event.is_set():
                        raise RuntimeError("Provider request cancelled.")
                    if not line.startswith("data:"):
                        continue
                    data = line[5:].strip()
                    if data == "[DONE]":
                        break
                    for choice in json.loads(data).get("choices", []):
                        reason = choice.get("finish_reason")
                        if reason and reason != "stop":
                            raise RuntimeError("Provider did not complete the action.")
                        finished = finished or reason == "stop"
                        delta = (choice.get("delta") or {}).get("content") or ""
                        if delta and first_byte_at is None:
                            first_byte_at = time.monotonic()
                        raw += delta
                        message = partial_message(raw)
                        if on_message and message != previous:
                            on_message(message)
                            previous = message
                return response.status_code

        status = _consume_stream(payload)
        if status in (400, 422):
            retry_payload = dict(payload)
            retry_payload.pop("response_format", None)
            retry_payload.pop("reasoning_effort", None)
            retry_payload.pop("provider", None)
            retry_payload.pop("temperature", None)
            retry_payload.pop("thinking", None)
            retry_status = _consume_stream(retry_payload)
            if retry_status in (400, 422) and can_drop_image:
                retry_status = _consume_stream(dict(retry_payload, messages=no_image))
            if retry_status in (400, 422):
                raise RuntimeError(f"Provider rejected the request (HTTP {retry_status}).")
        if not finished:
            raise RuntimeError("Provider returned an incomplete response.")
        now = time.monotonic()
        self.last_timings = {
            "model": model,
            "first_byte_ms": round(((first_byte_at or now) - started) * 1000),
            "response_ms": round((now - started) * 1000),
            "with_image": bool(observation.jpeg),
        }
        return parse_decision(raw)

    def close(self):
        self.client.close()
