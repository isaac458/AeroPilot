"""Bounded history & context compaction adapted from NVIDIA NOCA's compaction.py.

Keeps recent step outcomes intact while summarizing older history lines so
free-tier and rate-limited endpoints (like Groq TPM limits) stay fast and
avoid unnecessary HTTP 429 errors.
"""


def compact_history(history, *, max_items=6, max_chars=900):
    """Return a bounded list of history lines preserving the newest events."""
    items = [str(h or "").strip() for h in (history or ()) if str(h or "").strip()]
    if not items:
        return []
    limit = max(1, int(max_items))
    char_budget = max(120, int(max_chars))
    kept = items[-limit:]
    dropped_count = len(items) - len(kept)

    result = []
    if dropped_count > 0:
        # Preserve any User update from the older prefix so corrections are never lost.
        older_updates = [line for line in items[:-limit] if "user update:" in line.casefold()]
        note = f"[Earlier {dropped_count} step(s) compacted"
        if older_updates:
            note += f"; latest older correction: {older_updates[-1][:110]}"
        note += "]"
        result.append(note)

    used = sum(len(s) for s in result)
    tail = []
    for entry in reversed(kept):
        clipped = entry[:220] + ("…" if len(entry) > 220 else "")
        if tail and used + len(clipped) > char_budget:
            break
        tail.append(clipped)
        used += len(clipped)
    result.extend(reversed(tail))
    return result
