"""Route desktop work to Gemini models using one shared HTTP client."""
import re
import time
from pydantic import BaseModel, ConfigDict

from providers.base import context_text, encoded_image
from providers.gemini_provider import GeminiProvider
from providers.fallback import transient
from providers.retry import explicitly_free_model


class Verification(BaseModel):
    model_config = ConfigDict(extra="forbid")
    completed: bool
    reason: str


class GeminiRouter:
    supports_line_stream = True

    def __init__(self, settings, key, notify):
        self.settings = settings
        self.provider = GeminiProvider(settings, key)
        self.notify = notify
        self.steps = 0
        self.plan = ()
        self.last_timings = {}

    def reset_turn_state(self):
        self.steps = 0
        self.plan = ()
        self.last_timings = {}

    @staticmethod
    def visual_request(goal):
        return bool(re.search(r"\b(?:describe|summari[sz]e|what is visible|guide me|where is)\b|"
                              r"(?:اشرح|لخص|لخّص|وين|شو ظاهر|ماذا يظهر|ارشدني)", goal, re.I))

    @staticmethod
    def complex_request(goal):
        return len(goal.split()) >= 24 or bool(re.search(
            r"\b(?:compare|investigate|multi.step)\b|(?:قارن|حلل|حلّل)", goal, re.I))

    def timed(self, role, model, operation):
        started = time.monotonic()
        self.notify(f"Gemini · {role} · {model}")
        try:
            return operation()
        finally:
            self.notify(f"Gemini · {role} · {time.monotonic() - started:.2f}s")

    def verify(self, goal, observation, cancel=None):
        model = self.settings.gemini_verify_model
        content = [{"type": "text", "text": (
            "Check whether the visible window demonstrates completion of the user's goal. "
            "Return completed=false when evidence is insufficient. Goal and context: "
            + context_text(goal, observation, []))}]
        if observation.jpeg:
            content.append({"type": "image_url", "image_url": {"url": "data:image/jpeg;base64," + encoded_image(observation)}})
        schema = {"type": "json_schema", "json_schema": {
            "name": "Verification", "strict": True, "schema": Verification.model_json_schema()}}
        options = {"temperature": 0.0}
        if model == "gemini-3.1-flash-lite":
            options["reasoning_effort"] = "minimal"
        if cancel and cancel.event.is_set():
            raise RuntimeError("Provider request cancelled.")
        raw, finished = "", False
        with self.provider.client.chat.completions.create(
            model=model, stream=True, messages=[{"role": "user", "content": content}],
            response_format=schema, **options) as stream:
            if cancel:
                cancel.register(stream.close)
            for chunk in stream:
                if cancel and cancel.event.is_set():
                    raise RuntimeError("Provider request cancelled.")
                for choice in chunk.choices:
                    raw += choice.delta.content or ""
                    if choice.finish_reason:
                        if choice.finish_reason != "stop":
                            raise RuntimeError("Gemini did not complete verification.")
                        finished = True
        if not finished:
            raise RuntimeError("Gemini returned incomplete verification.")
        return Verification.model_validate_json(raw)

    def decide_for(self, model, goal, observation, history, attachments, on_message, cancel):
        def request():
            return self.provider.decide_for(model, goal, observation, history, attachments, on_message, cancel)

        try:
            return request()
        except Exception as exc:
            fallback = self.settings.fallback_model.strip()
            if (cancel and cancel.event.is_set()) or not transient(exc):
                raise
            if fallback and fallback != model and explicitly_free_model(fallback):
                self.notify("Gemini · switching to configured fallback · " + fallback)
                if on_message:
                    on_message("")
                return self.provider.decide_for(fallback, goal, observation, history, attachments, on_message, cancel)
            if model != self.settings.model:
                self.notify("Gemini · falling back to fast model · " + self.settings.model)
                return self.provider.decide_for(self.settings.model, goal, observation, history, attachments, on_message, cancel)
            raise

    def verify_with_retry(self, goal, observation, cancel):
        return self.verify(goal, observation, cancel)

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        self.steps += 1
        if self.visual_request(goal):
            role, model = "vision", self.settings.gemini_vision_model
        elif self.steps == 1 and self.complex_request(goal):
            role, model = "reasoning", self.settings.gemini_reasoning_model
        else:
            role, model = "action", self.settings.model
        context = list(history)
        if self.plan:
            context.append("Current task plan: " + " | ".join(self.plan))
        decision = self.timed(role, model, lambda: self.decide_for(
            model, goal, observation, context, attachments, on_message, cancel))
        timings = getattr(self.provider, "last_timings", None)
        if isinstance(timings, dict) and timings:
            self.last_timings = dict(timings)
        if decision.plan:
            self.plan = tuple(decision.plan[:6])
        has_actions = any(re.match(r"^(?:click|double_click|right_click|move|scroll|drag|type|key|open_app|switch_window):", h)
                          for h in history)
        if decision.kind == "done" and self.settings.gemini_verify and has_actions:
            check = self.timed("verification", self.settings.gemini_verify_model,
                               lambda: self.verify_with_retry(goal, observation, cancel))
            if not check.completed:
                updated = list(history) + ["Completion was not verified: " + check.reason]
                model = self.settings.gemini_reasoning_model
                revised = self.timed("reasoning", model, lambda: self.decide_for(
                    model, goal, observation, updated, attachments, on_message, cancel))
                if revised.kind == "done":
                    return decision.model_copy(update={"kind": "ask", "message": check.reason})
                return revised
        return decision

    def decide_stream(self, goal, observation, history, attachments=(), *, on_line=None, on_message=None, cancel=None):
        self.steps += 1
        last_hist = str(history[-1]).casefold() if history else ""
        needs_recovery = any(tok in last_hist for tok in (
            "rejected", "no substantial visual change", "invalid action", "line parser", "user update:",
        ))
        if self.visual_request(goal):
            role, model = "vision", self.settings.gemini_vision_model
        elif needs_recovery and self.settings.gemini_reasoning_model and self.settings.gemini_reasoning_model != self.settings.model:
            role, model = "reasoning", self.settings.gemini_reasoning_model
        elif self.steps == 1 and self.complex_request(goal):
            role, model = "reasoning", self.settings.gemini_reasoning_model
        else:
            role, model = "action", self.settings.model
        context = list(history)
        if self.plan:
            context.append("Current task plan: " + " | ".join(self.plan))
        try:
            events = self.timed(role, model, lambda: self.provider.decide_stream_for(
                model, goal, observation, context, attachments,
                on_line=on_line, on_message=on_message, cancel=cancel,
            ))
        except Exception as exc:
            fallback = self.settings.fallback_model.strip()
            if (cancel and cancel.event.is_set()) or not transient(exc):
                raise
            if fallback and fallback != model and explicitly_free_model(fallback):
                self.notify("Gemini · switching to configured fallback · " + fallback)
                events = self.provider.decide_stream_for(
                    fallback, goal, observation, context, attachments,
                    on_line=on_line, on_message=on_message, cancel=cancel,
                )
            elif model != self.settings.model:
                self.notify("Gemini · falling back to fast model · " + self.settings.model)
                events = self.provider.decide_stream_for(
                    self.settings.model, goal, observation, context, attachments,
                    on_line=on_line, on_message=on_message, cancel=cancel,
                )
            else:
                raise
        timings = getattr(self.provider, "last_timings", None)
        if isinstance(timings, dict) and timings:
            self.last_timings = dict(timings)
        return events

    def close(self):
        self.provider.close()
