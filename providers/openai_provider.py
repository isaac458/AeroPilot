"""Responses API adapter using vision and structured outputs."""
import base64
from threading import Event, Timer, local
from openai import OpenAI
from agent.contracts import Decision
from providers.base import INSTRUCTIONS, context_text, encoded_image, partial_message
from providers.request_telemetry import ProviderRequestTelemetry

JSON_MODE_ONLY_MODELS = {"google/gemma-4-31b-it:free"}


class OpenAIProvider:
    vision_request_deadline_seconds = 60.0

    def __init__(self, settings, key):
        if not key:
            raise ValueError("Enter an API key in Settings or set the documented environment variable.")
        self.model = settings.model
        self._request_context = local()
        from httpx import Client
        http_client = Client(timeout=35.0, event_hooks={
            "request": [self._observe_serialized_request],
            "response": [self._observe_http_response],
        })
        self.client = OpenAI(api_key=key, base_url=settings.endpoint, timeout=35.0, max_retries=0,
                             http_client=http_client)

    def _observe_serialized_request(self, request):
        telemetry = getattr(self._request_context, "current", None)
        if telemetry is None or not request.url.path.rstrip("/").endswith("/responses"):
            return
        try:
            telemetry.serialized_request(request.content)
        except Exception:
            # Telemetry is best effort and must not disrupt sending the request.
            pass

    def _observe_http_response(self, response):
        telemetry = getattr(self._request_context, "current", None)
        if telemetry is None or not response.request.url.path.rstrip("/").endswith("/responses"):
            return
        try:
            telemetry.observe_http_response(response)
        except Exception:
            # Telemetry is best effort and must not disrupt receiving the response.
            pass

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        telemetry = ProviderRequestTelemetry(self.model, secret_values=(self.client.api_key,))
        self._request_context.current = telemetry
        content = [
            {"type": "input_text", "text": context_text(goal, observation, history)},
        ]
        if observation.jpeg:
            content.append({"type": "input_image", "image_url": "data:image/jpeg;base64," + encoded_image(observation)})
        for item in attachments:
            content.append({"type": "input_text", "text": "Attachment: " + item.name + "\n" + item.text})
            if item.jpeg:
                content.append({"type": "input_image", "image_url": "data:image/jpeg;base64," + base64.b64encode(item.jpeg).decode("ascii")})
        timeout_event = Event()
        stream_ref = []

        def close_on_deadline():
            timeout_event.set()
            if stream_ref:
                try:
                    stream_ref[0].close()
                except Exception:
                    pass

        timer = None
        try:
            request = {
                "model": self.model,
                "store": False,
                "input": [
                    {"role": "system", "content": INSTRUCTIONS},
                    {"role": "user", "content": content},
                ],
            }
            lowered_model = self.model.casefold().split("/")[-1]
            if not lowered_model.startswith(("o1", "o3", "o4", "gpt-5", "gpt-6", "claude")):
                request["temperature"] = 0.0
            if lowered_model.startswith("gpt-6"):
                request["reasoning"] = {"effort": "low"}
            if self.model in JSON_MODE_ONLY_MODELS:
                # Gemma 4 supports JSON-object output, but not strict JSON Schema
                # enforcement. Keep the application's full Pydantic validation locally.
                request["text"] = {"format": {"type": "json_object"}}
            else:
                request["text_format"] = Decision
            with self.client.responses.stream(**request) as stream:
                stream_ref.append(stream)
                if telemetry.has_images:
                    timer = Timer(self.vision_request_deadline_seconds, close_on_deadline)
                    timer.daemon = True
                    timer.start()
                if cancel:
                    cancel.register(stream.close)
                raw, previous = "", ""
                for event in stream:
                    if cancel and cancel.event.is_set():
                        raise RuntimeError("Provider request cancelled.")
                    if timeout_event.is_set():
                        raise TimeoutError("Vision provider request exceeded its deadline.")
                    telemetry.response_event(event)
                    if event.type == "response.output_text.delta":
                        raw += event.delta
                        message = partial_message(raw)
                        if on_message and message != previous:
                            on_message(message)
                            previous = message
                    elif event.type in ("error", "response.failed", "response.incomplete"):
                        raise RuntimeError("The provider response did not complete.")
                if cancel and cancel.event.is_set():
                    raise RuntimeError("Provider request cancelled.")
                if timeout_event.is_set():
                    raise TimeoutError("Vision provider request exceeded its deadline.")
                response = stream.get_final_response()
                telemetry.observe_response(response)
                if getattr(response, "status", "completed") != "completed":
                    raise RuntimeError("The provider response did not complete.")
                parsed = getattr(response, "output_parsed", None)
                if parsed is None and self.model in JSON_MODE_ONLY_MODELS:
                    try:
                        parsed = Decision.model_validate_json(response.output_text)
                    except Exception as exc:
                        raise RuntimeError("The provider returned JSON that does not match the AeroPilot decision contract.") from exc
                if parsed is None:
                    raise RuntimeError("The provider did not return a usable action.")
            telemetry.finish("completed", response=response, http_status=200, stream_complete=True)
            return parsed
        except Exception as exc:
            timed_out = timeout_event.is_set() or isinstance(exc, TimeoutError)
            cancelled = bool(cancel and cancel.event.is_set())
            status = "timeout" if timed_out else "cancelled" if cancelled else "error"
            reason = ("absolute_vision_deadline" if timed_out else
                      "user_cancelled" if cancelled else None)
            telemetry.finish(status, reason=reason, exception=exc,
                             http_status=getattr(exc, "status_code", None), stream_complete=False)
            if timeout_event.is_set() and not isinstance(exc, TimeoutError):
                raise TimeoutError("Vision provider request exceeded its deadline.") from None
            raise
        finally:
            if timer:
                timer.cancel()
            self._request_context.current = None

    def close(self):
        self.client.close()

