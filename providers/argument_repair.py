"""Conservative JSON argument repair adapted from NVIDIA NOCA's argument_repair.py.

Some open-weight and free-tier models emit JSON containers as strings (e.g.
`"steps": "[{...}]"` or `"plan": "[\"a\"]"`) or fill unused fields with
`null` / `"none"`. Repair only safe, non-destructive structural mismatches
before strict Pydantic `Decision` validation runs.
"""
import json
import math

_VALID_STYLES = {"box", "circle", "arrow", "pointer", "label", "line", "underline"}


def _unique_object(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("Duplicate JSON key")
    return obj


def _finite(text):
    number = float(text)
    if not math.isfinite(number):
        raise ValueError("Non-finite number")
    return number


def _parse_json_safe(text):
    try:
        return json.loads(text, object_pairs_hook=_unique_object, parse_float=_finite, parse_constant=_finite)
    except (ValueError, RecursionError):
        return None


def repair_decision_payload(data):
    """Return a defensively repaired copy of a Decision JSON dict and repair tags."""
    if not isinstance(data, dict):
        return data, []
    out = dict(data)
    repaired = []

    # 1. Decode stringified JSON containers for known list fields.
    for list_field in ("plan", "annotations", "steps"):
        val = out.get(list_field)
        if isinstance(val, str):
            stripped = val.strip()
            if stripped.startswith("["):
                parsed = _parse_json_safe(stripped)
                if isinstance(parsed, list):
                    out[list_field] = parsed
                    repaired.append(f"{list_field}:str->list")
            elif not stripped:
                out[list_field] = []
                repaired.append(f"{list_field}:empty->list")
        elif val is None:
            out[list_field] = []
            repaired.append(f"{list_field}:null->list")

    # 2. Decode stringified integers for numeric fields when exact integers.
    for int_field, default in (("x", 0), ("y", 0), ("x2", 0), ("y2", 0), ("amount", 0),
                               ("element_id", -1), ("window_id", -1)):
        val = out.get(int_field)
        if val is None:
            out[int_field] = default
            repaired.append(f"{int_field}:null->{default}")
        elif isinstance(val, float) and math.isfinite(val):
            out[int_field] = round(val)
            repaired.append(f"{int_field}:float->int")
        elif isinstance(val, str):
            try:
                num = float(val.strip())
                if math.isfinite(num):
                    out[int_field] = round(num)
                    repaired.append(f"{int_field}:str->int")
            except ValueError:
                pass

    # 3. Fill harmless defaults for unused fields only.
    kind = str(out.get("kind") or "").strip().lower()
    if kind:
        out["kind"] = kind
    if kind != "highlight" and out.get("annotation_style") not in _VALID_STYLES:
        out["annotation_style"] = "box"
        repaired.append("annotation_style->box")
    if kind not in ("open_app", "close_app") and out.get("app") in (None, ""):
        out["app"] = "none"
        repaired.append("app->none")
    for str_field in ("message", "text"):
        if out.get(str_field) is None:
            out[str_field] = ""
            repaired.append(f"{str_field}:null->empty")
    # If a key action passed an empty string, leave it so validation/ModelRetry reports it.
    if isinstance(out.get("key"), str) and not out["key"].strip():
        out["key"] = None
    return out, repaired
