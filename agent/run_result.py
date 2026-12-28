"""What one delegated desktop task returns."""
from dataclasses import dataclass, field


@dataclass
class RunResult:
    ok: bool
    cancelled: bool = False
    timed_out: bool = False
    elapsed_seconds: float = 0.0
    return_code: int | None = None
    events: list[dict] = field(default_factory=list)
