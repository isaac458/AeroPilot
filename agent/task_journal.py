"""Product-level task lifecycle journal for desktop tasks.

This SQLite store is an audit/recovery index, not a planner. It intentionally
does not persist task prompts, screenshots, audio, credentials, or provider
request bodies. Unknown outcomes are never automatically replayed.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
import re
import sqlite3
import threading
import time
from typing import Any


WORKER_VERSION = "aeropilot-task-protocol-2"
DEFAULT_UPSTREAM_REF = "windows-mcp"
_TERMINAL = frozenset({"stopped", "failed", "outcome_unknown", "unverified", "verified_manual", "verified_window"})
_ACTIVE = frozenset({"submitted", "running", "waiting_for_approval"})
_RESOLUTIONS = frozenset({"failed", "verified_manual"})
_SAFE_EVENT_TYPES = frozenset({
    "worker_accepted", "worker_ready", "worker_health", "task_submitted", "task_started",
    "agent_state", "approval_requested", "approval_resolved", "approval_timed_out",
    "provider_request_started", "provider_request_ready", "provider_request_completed",
    "provider_request_failed", "provider_http_error", "task_completed",
    "task_cancelled", "worker_failed", "protocol_error", "worker_timeout",
    "facade_failed", "process_interrupted", "task_result",
    "agent_step_failed", "tool_call_started", "tool_call_returned", "tool_call_failed", "tool_call_interrupted",
})
_SAFE_METADATA_FIELDS = frozenset({
    "agent", "status", "stage", "http_status", "outcome", "ok", "cancelled",
    "timed_out", "control_sequence", "sequence", "step_sequence", "tool_category",
    "latency_ms", "duration_ms", "elapsed_ms", "request_count", "image_parts",
    "actual_screenshot_parts", "screen_scope", "provider", "model", "request_id",
    "error_type", "screenshot_persistence", "location", "reason",
})
_OPAQUE_REF = re.compile(r"[A-Za-z0-9_.:-]{1,160}\Z")


def _utc_now() -> float:
    return time.time()


def _default_path() -> Path:
    app_data = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    return Path(app_data) / "AeroPilot" / "tasks.sqlite3"


def _safe_metadata(event: dict[str, Any]) -> str:
    safe: dict[str, Any] = {}
    for key in _SAFE_METADATA_FIELDS:
        value = event.get(key)
        if key in {"ok", "cancelled", "timed_out"}:
            if isinstance(value, bool):
                safe[key] = value
        elif key in {"http_status", "control_sequence", "sequence", "step_sequence",
                     "latency_ms", "duration_ms", "elapsed_ms", "request_count",
                     "image_parts", "actual_screenshot_parts"}:
            if isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 86_400_000:
                safe[key] = value
        elif key == "tool_category":
            if isinstance(value, str) and value in {
                "observe", "select_window", "pointer_input", "keyboard_input", "text_input", "launch", "other"
            }:
                safe[key] = value
        elif key in {"location", "reason"}:
            if isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9._:<>-]{1,160}", value):
                safe[key] = value
        elif key == "screen_scope":
            if value in {"window", "desktop", "selected-window-only"}:
                safe[key] = value
        elif key == "provider":
            if value in {"Gemini", "OpenRouter", "OpenAI", "Custom"}:
                safe[key] = value
        elif key in {"model", "request_id", "error_type"}:
            if (isinstance(value, str) and len(value) <= 128
                    and re.fullmatch(r"[A-Za-z0-9._:/-]{1,128}", value)):
                safe[key] = value
        elif key == "screenshot_persistence":
            if isinstance(value, bool):
                safe[key] = value
        elif isinstance(value, str) and len(value) <= 64:
            if key == "agent" and value not in {"HostAgent", "AppAgent", "BackupAgent", "EvaluationAgent"}:
                continue
            if key == "outcome" and value not in {
                    "failed", "stopped", "unverified", "outcome_unknown", "verified_manual", "verified_window"}:
                continue
            safe[key] = value
    return json.dumps(safe, sort_keys=True, separators=(",", ":"))


class TaskJournal:
    """Small, thread-safe SQLite record of task IDs, state and safe events."""

    def __init__(self, path: str | Path | None = None, *, upstream_ref: str = DEFAULT_UPSTREAM_REF):
        self.path = Path(path) if path is not None and str(path) != ":memory:" else path
        if self.path is None:
            self.path = _default_path()
        if isinstance(self.path, Path):
            self.path.parent.mkdir(parents=True, exist_ok=True)
        self.upstream_ref = str(upstream_ref or DEFAULT_UPSTREAM_REF)[:80]
        self._lock = threading.RLock()
        self._db = sqlite3.connect(str(self.path), timeout=5.0, check_same_thread=False)
        self._db.row_factory = sqlite3.Row
        self._db.execute("PRAGMA foreign_keys=ON")
        self._db.execute("PRAGMA busy_timeout=5000")
        if str(self.path) != ":memory:":
            self._db.execute("PRAGMA journal_mode=WAL")
        self._db.executescript("""
            CREATE TABLE IF NOT EXISTS tasks (
                task_id TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at REAL NOT NULL,
                updated_at REAL NOT NULL,
                provider TEXT NOT NULL,
                model TEXT NOT NULL,
                worker_version TEXT NOT NULL,
                upstream_ref TEXT NOT NULL,
                evidence_ref TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS task_events (
                event_id INTEGER PRIMARY KEY AUTOINCREMENT,
                task_id TEXT NOT NULL REFERENCES tasks(task_id) ON DELETE CASCADE,
                event_type TEXT NOT NULL,
                recorded_at REAL NOT NULL,
                metadata_json TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX IF NOT EXISTS ix_task_events_task_id
                ON task_events(task_id, event_id);
        """)
        self._db.commit()

    def close(self) -> None:
        with self._lock:
            self._db.close()

    def create_task(self, session_id: str, task_id: str, provider: str, model: str) -> None:
        if not re.fullmatch(r"[0-9a-f]{32}", str(session_id or "")) or not re.fullmatch(
                r"[0-9a-f]{32}", str(task_id or "")):
            raise ValueError("Session and task references must be opaque 32-character identifiers.")
        now = _utc_now()
        with self._lock, self._db:
            self._db.execute(
                "INSERT INTO tasks(task_id,session_id,status,created_at,updated_at,provider,model,worker_version,upstream_ref) "
                "VALUES(?,?,?,?,?,?,?,?,?)",
                (task_id, session_id, "submitted", now, now, str(provider)[:48], str(model)[:120],
                 WORKER_VERSION, self.upstream_ref),
            )
            self._append_event_locked(task_id, "task_submitted", {"status": "submitted"})

    def set_status(self, task_id: str, status: str, *, evidence_ref: str = "", event_type: str | None = None) -> None:
        if status not in _ACTIVE | _TERMINAL:
            raise ValueError("Unsupported task journal state.")
        if evidence_ref and not _OPAQUE_REF.fullmatch(evidence_ref):
            raise ValueError("Evidence references must be opaque identifiers, not file paths or content.")
        with self._lock, self._db:
            cursor = self._db.execute(
                "UPDATE tasks SET status=?,updated_at=?,evidence_ref=? WHERE task_id=?",
                (status, _utc_now(), evidence_ref, task_id),
            )
            if cursor.rowcount != 1:
                raise KeyError("Unknown task journal reference.")
            self._append_event_locked(task_id, event_type or status, {"outcome": status})

    def append_worker_event(self, task_id: str, event: dict[str, Any]) -> None:
        if not isinstance(event, dict):
            return
        event_type = event.get("type")
        if event_type not in _SAFE_EVENT_TYPES:
            return
        safe_status = "waiting_for_approval" if event_type == "approval_requested" else None
        with self._lock, self._db:
            if safe_status:
                self._db.execute("UPDATE tasks SET status=?,updated_at=? WHERE task_id=?",
                                 (safe_status, _utc_now(), task_id))
            elif event_type in {"approval_resolved", "approval_timed_out"}:
                self._db.execute("UPDATE tasks SET status='running',updated_at=? WHERE task_id=?",
                                 (_utc_now(), task_id))
            self._append_event_locked(task_id, event_type, event)

    def _append_event_locked(self, task_id: str, event_type: str, metadata: dict[str, Any]) -> None:
        if event_type not in _SAFE_EVENT_TYPES and event_type not in _ACTIVE and event_type not in _TERMINAL:
            event_type = "task_result"
        self._db.execute(
            "INSERT INTO task_events(task_id,event_type,recorded_at,metadata_json) VALUES(?,?,?,?)",
            (task_id, event_type, _utc_now(), _safe_metadata(metadata)),
        )

    def recover_unfinished(self) -> list[dict[str, Any]]:
        """Mark tasks left active by a prior process as unknown; never replay them."""
        now = _utc_now()
        with self._lock, self._db:
            rows = self._db.execute(
                "SELECT task_id,session_id,status,provider,model,created_at,updated_at,worker_version,upstream_ref "
                "FROM tasks WHERE status IN ('submitted','running','waiting_for_approval')"
            ).fetchall()
            for row in rows:
                self._db.execute("UPDATE tasks SET status='outcome_unknown',updated_at=? WHERE task_id=?",
                                 (now, row["task_id"]))
                self._append_event_locked(row["task_id"], "process_interrupted", {"outcome": "outcome_unknown"})
            return [dict(row) | {"status": "outcome_unknown"} for row in rows]

    def unresolved(self) -> list[dict[str, Any]]:
        with self._lock:
            rows = self._db.execute(
                "SELECT task_id,session_id,status,provider,model,created_at,updated_at,worker_version,upstream_ref "
                "FROM tasks WHERE status IN ('outcome_unknown','needs_user') ORDER BY created_at"
            ).fetchall()
            return [dict(row) for row in rows]

    def resolve_after_review(self, task_id: str, resolution: str, evidence_ref: str) -> None:
        """Record a human's fresh review; there is intentionally no resume option."""
        if resolution not in _RESOLUTIONS:
            raise ValueError("Unknown outcomes can only be resolved as failed or manually verified after review.")
        if not _OPAQUE_REF.fullmatch(str(evidence_ref or "")):
            raise ValueError("A fresh, opaque observation reference is required before resolving an unknown outcome.")
        with self._lock, self._db:
            row = self._db.execute("SELECT status FROM tasks WHERE task_id=?", (task_id,)).fetchone()
            if row is None or row["status"] not in {"outcome_unknown", "needs_user"}:
                raise ValueError("The task does not need unknown-outcome reconciliation.")
            self._db.execute("UPDATE tasks SET status=?,updated_at=?,evidence_ref=? WHERE task_id=?",
                             (resolution, _utc_now(), evidence_ref, task_id))
            self._append_event_locked(task_id, "task_result", {"outcome": resolution})

    def get_task(self, task_id: str) -> dict[str, Any] | None:
        with self._lock:
            row = self._db.execute(
                "SELECT task_id,session_id,status,created_at,updated_at,provider,model,worker_version,upstream_ref,evidence_ref "
                "FROM tasks WHERE task_id=?", (task_id,),
            ).fetchone()
            return dict(row) if row else None

    def events(self, task_id: str) -> list[dict[str, Any]]:
        with self._lock:
            rows = self._db.execute(
                "SELECT event_type,recorded_at,metadata_json FROM task_events WHERE task_id=? ORDER BY event_id",
                (task_id,),
            ).fetchall()
            return [{"type": row["event_type"], "recorded_at": row["recorded_at"],
                     "metadata": json.loads(row["metadata_json"])} for row in rows]
