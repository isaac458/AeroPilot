"""Route task decisions through named provider profiles."""
import re
from app.provider_profiles import find_profile, profile_settings
from providers.gemini_router import GeminiRouter
from providers.manager import create_provider


class ProfileRouter:
    def __init__(self, settings, credentials, notify, factory=create_provider):
        self.settings, self.credentials, self.notify = settings, credentials, notify
        self.factory, self.providers = factory, {}
        self.steps, self.plan = 0, ()
        self.last_timings = {}

    def reset_turn_state(self):
        self.steps = 0
        self.plan = ()
        self.last_timings = {}

    def provider_for(self, role):
        profile_id = self.settings.role_profiles.get(role, "")
        profile = find_profile(self.settings, profile_id)
        if profile:
            config = profile_settings(self.settings, profile)
            name = profile["name"]
        else:
            config = self.settings
            name = "Main provider"
            if config.provider == "Gemini" and config.gemini_routing:
                from dataclasses import replace
                models = {"vision": config.gemini_vision_model, "reasoning": config.gemini_reasoning_model,
                          "verification": config.gemini_verify_model}
                config = replace(config, model=models.get(role, config.model))
        identity = (profile["id"] if profile else "", config.provider, config.endpoint, config.model)
        if identity not in self.providers:
            self.providers[identity] = self.factory(config, self.credentials)
        self.notify("Provider · " + role + " · " + name + " · " + config.model)
        return self.providers[identity]

    def decide(self, goal, observation, history, attachments=(), on_message=None, cancel=None):
        self.steps += 1
        role = ("vision" if GeminiRouter.visual_request(goal) else
                "reasoning" if self.steps == 1 and GeminiRouter.complex_request(goal) else "action")
        context = list(history)
        if self.plan:
            context.append("Current task plan: " + " | ".join(self.plan))
        provider = self.provider_for(role)
        result = provider.decide(goal, observation, context, attachments, on_message, cancel)
        timings = getattr(provider, "last_timings", None)
        if isinstance(timings, dict) and timings:
            self.last_timings = dict(timings)
        if result.plan:
            self.plan = tuple(result.plan[:6])
        acted = any(re.match(r"^(?:click|double_click|right_click|move|scroll|drag|type|key|open_app|switch_window|Executed:)", h)
                    for h in history)
        if result.kind in ("done", "answer") and acted and self.settings.gemini_verify:
            check_goal = ("Verify completion of this task using the current visible evidence. "
                          "Return done only if completed, otherwise ask with a short explanation. "
                          "Do not perform actions. Original task: " + goal)
            verify_provider = self.provider_for("verification")
            check = verify_provider.decide(check_goal, observation, history, (), None, cancel)
            if check.kind != "done":
                reason_provider = self.provider_for("reasoning")
                retry = reason_provider.decide(
                    goal, observation, history + ["Completion was not verified: " + check.message],
                    attachments, on_message, cancel)
                timings = getattr(reason_provider, "last_timings", None)
                if isinstance(timings, dict) and timings:
                    self.last_timings = dict(timings)
                if retry.kind in ("done", "answer"):
                    return result.model_copy(update={"kind": "ask", "message": check.message})
                return retry
        return result

    def close(self):
        for provider in self.providers.values():
            if hasattr(provider, "close"):
                provider.close()
