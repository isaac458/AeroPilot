"""Per-model compatibility profiles adapted from NVIDIA NOCA's model_compat.py."""
from dataclasses import dataclass


@dataclass(frozen=True)
class ModelCompatProfile:
    family: str
    repair_json_arguments: bool = True
    omit_strict_schema: bool = False
    compact_controls_limit: int = 85
    history_max_items: int = 6
    history_max_chars: int = 900
    ignore_providers: tuple[str, ...] = ()
    text_only_known: bool = False
    coordinate_scale: int = 1000


def model_compat_for(model, endpoint=""):
    """Return a conservative compatibility profile for a model/endpoint pair."""
    name = str(model or "").casefold()
    ep = str(endpoint or "").casefold()
    is_openrouter = "openrouter.ai" in ep
    is_groq = "api.groq.com" in ep
    ignore = ("azure",) if is_openrouter else ()

    if "gpt-oss" in name:
        return ModelCompatProfile(
            family="gpt-oss",
            repair_json_arguments=True,
            omit_strict_schema=True,
            compact_controls_limit=48 if is_groq else 72,
            history_max_items=5 if is_groq else 6,
            history_max_chars=650 if is_groq else 900,
            ignore_providers=ignore,
            text_only_known=True,
        )
    if "deepseek" in name:
        return ModelCompatProfile(
            family="deepseek",
            repair_json_arguments=True,
            omit_strict_schema=True,
            text_only_known="v4-pro" in name,
            compact_controls_limit=60,
            history_max_items=5,
            history_max_chars=800,
            ignore_providers=ignore,
        )
    if "gemma" in name or "nemotron" in name:
        return ModelCompatProfile(
            family="open-vlm",
            repair_json_arguments=True,
            omit_strict_schema=True,
            compact_controls_limit=60,
            history_max_items=5,
            history_max_chars=800,
            ignore_providers=ignore,
        )
    if "gemini" in name:
        return ModelCompatProfile(
            family="gemini",
            repair_json_arguments=True,
            omit_strict_schema=False,
            compact_controls_limit=85,
            history_max_items=7,
            history_max_chars=1100,
            ignore_providers=ignore,
        )
    return ModelCompatProfile(
        family="generic",
        repair_json_arguments=True,
        omit_strict_schema=is_openrouter or is_groq,
        compact_controls_limit=55 if is_groq else 75,
        history_max_items=5 if is_groq else 6,
        history_max_chars=700 if is_groq else 950,
        ignore_providers=ignore,
    )
