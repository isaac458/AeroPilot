"""Gemini vision planning through Google's OpenAI-compatible Chat API."""
from agent import lang
import base64
import time
from openai import APIStatusError, OpenAI

from agent.contracts import Decision
from agent.line_dsl import iter_stream_lines, parse_command_line
from providers.base import (
    INSTRUCTIONS, LINE_INSTRUCTIONS, compact_context_text, context_text,
    default_reasoning_options, encoded_image, partial_message,
)


class ChatCompletionsProvider:
    supports_line_stream = True

    def __init__(self, settings, key, client=None):
        if not key:
            raise ValueError("Enter a provider API key in Settings.")
        self.model = settings.model
        self.client = client or OpenAI(api_key=key, base_url=settings.endpoint, timeout=14.0, max_retries=0)
        self.last_timings = {}

    @staticmethod
    def _request_timeout(model):
        """Fail fast on stalled first-byte responses instead of hanging 26s."""
        lowered = str(model or "").casefold()
        if "flash-lite" in lowered or "flash_lite" in lowered:
            return 9.0
        return 14.0

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        return self.decide_for(self.model, goal, observation, history, attachments, on_message, cancel)

    @staticmethod
    def _build_content(prompt_text, observation, attachments):
        content = [{"type": "text", "text": prompt_text}]
        if observation.jpeg:
            content.append({"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + encoded_image(observation)}})
        for item in attachments:
            content.append({"type": "text", "text": "Attachment: " + item.name + "\n" + item.text})
            if item.jpeg:
                url = "data:image/jpeg;base64," + base64.b64encode(item.jpeg).decode("ascii")
                content.append({"type": "image_url", "image_url": {"url": url}})
        return content

    @staticmethod
    def _options(model):
        options = {"temperature": 0.0}
        options.update(default_reasoning_options(model))
        return options

    def _stream_with_fallback(self, *, model, messages, options, extra_kwargs):
        req_timeout = self._request_timeout(model)
        try:
            return self.client.chat.completions.create(
                model=model, stream=True, messages=messages, timeout=req_timeout, **options, **extra_kwargs,
            ), options
        except TypeError:
            # Support minimal test doubles whose .create() does not accept timeout.
            try:
                return self.client.chat.completions.create(
                    model=model, stream=True, messages=messages, **options, **extra_kwargs,
                ), options
            except APIStatusError as exc:
                if getattr(exc, "status_code", None) == 400 and "reasoning_effort" in options:
                    trimmed = {k: v for k, v in options.items() if k != "reasoning_effort"}
                    return self.client.chat.completions.create(
                        model=model, stream=True, messages=messages, **trimmed, **extra_kwargs,
                    ), trimmed
                raise
        except APIStatusError as exc:
            if getattr(exc, "status_code", None) == 400 and "reasoning_effort" in options:
                trimmed = {k: v for k, v in options.items() if k != "reasoning_effort"}
                return self.client.chat.completions.create(
                    model=model, stream=True, messages=messages, timeout=req_timeout, **trimmed, **extra_kwargs,
                ), trimmed
            raise

    def decide_for(self, model, goal, observation, history, attachments=(), on_message=None, cancel=None):
        started = time.monotonic()
        first_byte_at = None
        content = self._build_content(context_text(goal, observation, history), observation, attachments)
        schema = {"type": "json_schema", "json_schema": {
            "name": "Decision", "strict": True, "schema": Decision.structured_json_schema()}}
        raw, previous, finished = "", "", False
        writing_notified = False
        options = self._options(model)
        messages = [{"role": "system", "content": INSTRUCTIONS}, {"role": "user", "content": content}]
        stream_ctx, _ = self._stream_with_fallback(
            model=model, messages=messages, options=options, extra_kwargs={"response_format": schema},
        )
        with stream_ctx as stream:
            if cancel:
                cancel.register(stream.close)
            for chunk in stream:
                if cancel and cancel.event.is_set():
                    raise RuntimeError("Provider request cancelled.")
                for choice in chunk.choices:
                    if choice.finish_reason:
                        if choice.finish_reason != "stop":
                            raise RuntimeError("Gemini did not complete the action.")
                        finished = True
                    delta_text = choice.delta.content or ""
                    if delta_text and first_byte_at is None:
                        first_byte_at = time.monotonic()
                    raw += delta_text
                    message = partial_message(raw)
                    if on_message and message and message != previous:
                        on_message(message)
                        previous = message
                    elif (on_message and not writing_notified and len(raw) > 140
                          and ('"kind":"type"' in raw.replace(" ", ""))):
                        writing_notified = True
                        on_message(lang.tr("Writing the text...", "يكتب النص..."))
        if not finished:
            raise RuntimeError("Gemini returned an incomplete response.")
        now = time.monotonic()
        self.last_timings = {
            "model": model,
            "first_byte_ms": round(((first_byte_at or now) - started) * 1000),
            "response_ms": round((now - started) * 1000),
            "with_image": bool(observation.jpeg),
        }
        return Decision.model_validate_json(raw)

    def decide_stream_for(
        self, model, goal, observation, history, attachments=(), *, on_line=None, on_message=None, cancel=None,
    ):
        """Stream compact OpenSkydive/NanoSkydive command lines, emitting each on newline."""
        started = time.monotonic()
        first_byte_at = None
        first_line_at = None
        content = self._build_content(compact_context_text(goal, observation, history), observation, attachments)
        options = self._options(model)
        options["max_tokens"] = 450
        messages = [{"role": "system", "content": LINE_INSTRUCTIONS}, {"role": "user", "content": content}]
        raw_chunks = []
        parsed_events = []
        finished = False

        def chunk_iter():
            nonlocal first_byte_at, finished
            stream_ctx, _ = self._stream_with_fallback(
                model=model, messages=messages, options=options, extra_kwargs={},
            )
            with stream_ctx as stream:
                if cancel:
                    cancel.register(stream.close)
                for chunk in stream:
                    if cancel and cancel.event.is_set():
                        raise RuntimeError("Provider request cancelled.")
                    for choice in chunk.choices:
                        if choice.finish_reason:
                            if choice.finish_reason == "stop":
                                finished = True
                        delta_text = choice.delta.content or ""
                        if delta_text:
                            if first_byte_at is None:
                                first_byte_at = time.monotonic()
                            raw_chunks.append(delta_text)
                            yield delta_text

        for line in iter_stream_lines(chunk_iter()):
            if cancel and cancel.event.is_set():
                raise RuntimeError("Provider request cancelled.")
            if first_line_at is None:
                first_line_at = time.monotonic()
            parsed = parse_command_line(line)
            if parsed is None:
                continue
            parsed_events.append(parsed)
            kind, payload = parsed
            if kind == "say" and on_message:
                on_message(payload)
            elif kind == "decision" and payload.kind == "type" and on_message:
                on_message(lang.tr("Writing the text...", "يكتب النص..."))
            if on_line:
                on_line(parsed)
        now = time.monotonic()
        self.last_timings = {
            "model": model,
            "first_byte_ms": round(((first_byte_at or now) - started) * 1000),
            "first_action_ms": round(((first_line_at or now) - started) * 1000),
            "response_ms": round((now - started) * 1000),
            "with_image": bool(observation.jpeg),
            "mode": "stream_lines",
        }
        if not parsed_events and not (cancel and cancel.event.is_set()):
            raise RuntimeError("Provider returned no executable command lines.")
        return parsed_events

    def close(self):
        self.client.close()


class GeminiProvider(ChatCompletionsProvider):
    pass
