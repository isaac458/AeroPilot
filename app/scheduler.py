"""Daily scheduled tasks, stored for the current user."""
import json
from datetime import datetime, timedelta
from pathlib import Path
import uuid

from app.settings import SETTINGS_PATH

PATH = Path(SETTINGS_PATH).parent / "schedule.json"
GRACE = timedelta(minutes=10)  # a busy app may start a task this much later


def load(path=PATH):
    try:
        items = json.loads(Path(path).read_text(encoding="utf-8"))
        return [i for i in items if {"id", "time", "task"} <= set(i)]
    except (OSError, ValueError, TypeError):
        return []


def save(items, path=PATH):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(items, ensure_ascii=False), encoding="utf-8")
    temporary.replace(path)


def add(time, task, path=PATH, now=None):
    now = now or datetime.now()
    item = {"id": uuid.uuid4().hex, "time": time, "task": task.strip(), "last_run": ""}
    if now.strftime("%H:%M") >= time:  # already passed: first run is tomorrow
        item["last_run"] = now.date().isoformat()
    save(load(path) + [item], path)


def remove(item_id, path=PATH):
    save([i for i in load(path) if i["id"] != item_id], path)


def claim_due(path=PATH, now=None):
    """Return one task that is due and mark it as run today, or None."""
    now = now or datetime.now()
    today = now.date().isoformat()
    items = load(path)
    for item in items:
        try:
            hour, minute = map(int, item["time"].split(":"))
            planned = now.replace(hour=hour, minute=minute, second=0, microsecond=0)
        except ValueError:
            continue
        if item.get("last_run") != today and timedelta(0) <= now - planned <= GRACE:
            item["last_run"] = today
            save(items, path)
            return item
    return None
