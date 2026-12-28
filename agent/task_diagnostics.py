"""Small, content-free diagnostic events for desktop task investigations.

This channel records timing and stage metadata only. It never accepts task
prompts, provider messages, screenshots, microphone data, tool arguments, or
credentials.
"""

from __future__ import annotations

import json
import logging
import re


_LOG = logging.getLogger("aeropilot.diagnostics")
_EVENTS = {
    "task_started", "task_phase", "task_finished",
    "provider_request_started", "provider_request_finished", "provider_request_failed",
    "desktop_action_started", "desktop_action_finished",
}
_STRINGS = {
    "task_id": re.compile(r"task-[0-9]{1,12}\Z"),
    "provider": re.compile(r"[A-Za-z][A-Za-z0-9 _-]{0,39}\Z"),
    "model": re.compile(r"[A-Za-z0-9._:/-]{1,128}\Z"),
    "phase": re.compile(r"planning|acting|verifying|finished|waiting|recovering\Z"),
    "outcome": re.compile(r"complete|failed|question|stopped|cancelled\Z"),
    # OpenSkydive command verbs are short, lowercase identifiers (for example
    # click, double, press, inspect, point_at). Keep the identifier only; never
    # accept command text or arguments here.
    "action": re.compile(r"[a-z_]{1,32}\Z"),
    "error_type": re.compile(r"[A-Za-z][A-Za-z0-9_.]{0,79}\Z"),
    "scope": re.compile(r"desktop|window\Z"),
    "failure_reason": re.compile(
        r"target_not_found|target_ambiguous|target_unavailable|stale_observation|"
        r"consent_required|approval_denied|repeat_guard|interrupted|timeout|"
        r"input_rejected|invalid_action|observation_unavailable|other\Z"
    ),
}
_INTEGERS = {
    "request": (1, 10000),
    "image_count": (0, 32),
    "delta_count": (0, 100000),
    "elapsed_ms": (0, 86_400_000),
    "first_token_ms": (0, 86_400_000),
    "http_status": (100, 599),
    "request_count": (0, 10000),
    "image_parts_provided": (0, 100000),
    "frames_captured": (0, 10000000),
    "frames_delivered": (0, 10000000),
    "frames_dropped": (0, 10000000),
    "frame_age_ms": (0, 86_400_000),
    "capture_fps_milli": (0, 1000000),
    "delivery_fps_milli": (0, 1000000),
}


def emit(event: str, **values) -> None:
    """Write one strict allow-listed JSON event, dropping all unknown values."""
    if event not in _EVENTS:
        return
    safe = {"event": event}
    for key, pattern in _STRINGS.items():
        value = values.get(key)
        if isinstance(value, str) and pattern.fullmatch(value):
            safe[key] = value
    for key, (minimum, maximum) in _INTEGERS.items():
        value = values.get(key)
        if isinstance(value, int) and not isinstance(value, bool) and minimum <= value <= maximum:
            safe[key] = value
    ok = values.get("ok")
    if isinstance(ok, bool):
        safe["ok"] = ok
    _LOG.info("%s", json.dumps(safe, sort_keys=True, separators=(",", ":")))
