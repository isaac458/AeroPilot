"""Pre-click verification gate to prevent silent clicks on stale or shifted targets."""
from dataclasses import dataclass
import re

from computer.capture import region_difference

_BIDI_MARKS = re.compile(r"[\u200e\u200f\u202a-\u202e\u2066-\u2069]")
_ARABIC_MARKS = re.compile(r"[\u0640\u064b-\u065f\u0670]")


def normalize_label(text):
    cleaned = _BIDI_MARKS.sub("", str(text or "")).strip()
    cleaned = _ARABIC_MARKS.sub("", cleaned).casefold()
    return (cleaned.replace("أ", "ا").replace("إ", "ا").replace("آ", "ا")
            .replace("ى", "ي").replace("ة", "ه"))


def labels_match(expected, actual):
    exp = normalize_label(expected)
    act = normalize_label(actual)
    if not exp or not act:
        return False
    return exp == act or exp in act or act in exp


@dataclass(frozen=True)
class GateResult:
    ok: bool
    reason: str = ""
    detail: str = ""


def verify_click_target(
    *,
    expected_snapshot_id=None,
    current_snapshot_id=None,
    before_fingerprint=b"",
    latest_fingerprint=b"",
    target_xy=None,
    expected_name="",
    actual_element=None,
    region_threshold=0.14,
):
    """Validate that the click target has not changed before dispatching input.

    Returns GateResult(ok=False, reason=...) when any check fails so the caller
    can refuse the click and take a fresh observation instead of clicking wrong
    silently.
    """
    if expected_snapshot_id is not None and current_snapshot_id is not None:
        if expected_snapshot_id != current_snapshot_id:
            return GateResult(
                False,
                "snapshot_mismatch",
                f"Expected snapshot {expected_snapshot_id}, got {current_snapshot_id}.",
            )
    if (
        target_xy is not None
        and len(before_fingerprint) == 128 * 96
        and len(latest_fingerprint) == 128 * 96
    ):
        diff = region_difference(before_fingerprint, latest_fingerprint, target_xy[0], target_xy[1])
        if diff > region_threshold:
            return GateResult(
                False,
                "region_changed",
                f"Target region changed ({diff:.3f} > {region_threshold:.3f}).",
            )
    if expected_name:
        if actual_element is None:
            return GateResult(
                False,
                "element_missing",
                f"Could not verify control {expected_name!r} at the target point.",
            )
        candidates = []
        primary = str(actual_element.get("name", ""))
        if primary:
            candidates.append(primary)
        for extra in actual_element.get("names", ()) or ():
            text = str(extra or "")
            if text and text not in candidates:
                candidates.append(text)
        if not candidates or not any(labels_match(expected_name, name) for name in candidates):
            actual_name = primary or (candidates[0] if candidates else "")
            return GateResult(
                False,
                "element_mismatch",
                f"Expected {expected_name!r} but found {actual_name!r} under the target point.",
            )
    return GateResult(True, "ok", "")
