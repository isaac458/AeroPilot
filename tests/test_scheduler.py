from datetime import datetime

from app import scheduler


def test_a_task_runs_once_a_day_inside_the_grace_period(tmp_path):
    path = tmp_path / "schedule.json"
    scheduler.add("08:00", "open notes", path, now=datetime(2026, 1, 1, 7, 0))
    assert scheduler.claim_due(path, datetime(2026, 1, 1, 7, 59)) is None
    assert scheduler.claim_due(path, datetime(2026, 1, 1, 8, 1))["task"] == "open notes"
    assert scheduler.claim_due(path, datetime(2026, 1, 1, 8, 2)) is None
    assert scheduler.claim_due(path, datetime(2026, 1, 2, 9, 0)) is None
    assert scheduler.claim_due(path, datetime(2026, 1, 3, 8, 0)) is not None


def test_a_time_already_passed_starts_tomorrow(tmp_path):
    path = tmp_path / "schedule.json"
    scheduler.add("08:00", "open notes", path, now=datetime(2026, 1, 1, 8, 5))
    assert scheduler.claim_due(path, datetime(2026, 1, 1, 8, 6)) is None
