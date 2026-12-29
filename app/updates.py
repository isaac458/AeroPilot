"""Anonymous GitHub release checks and Semantic Version comparison."""
from dataclasses import dataclass
import json
from pathlib import Path
import re
import time
from urllib.parse import quote
from urllib.request import Request, urlopen

from app.version import RELEASE_REPOSITORY, VERSION

_SEMVER = re.compile(
    r"v?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?"
    r"(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\Z")
_REPOSITORY = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\Z")
DAY = 24 * 60 * 60


def version_key(value):
    match = _SEMVER.fullmatch(str(value))
    if not match:
        raise ValueError("Invalid semantic version")
    major, minor, patch, prerelease, _ = match.groups()
    identifiers = []
    if prerelease:
        for part in prerelease.split("."):
            if part.isascii() and part.isdigit():
                if len(part) > 1 and part.startswith("0"):
                    raise ValueError("Invalid numeric prerelease identifier")
                identifiers.append((0, int(part)))
            else:
                identifiers.append((1, part))
    return int(major), int(minor), int(patch), int(not prerelease), tuple(identifiers)


@dataclass(frozen=True)
class Release:
    version: str
    url: str
    installer: str = ""
    digest: str = ""


def find_update(repository=RELEASE_REPOSITORY, current=VERSION, opener=urlopen):
    """Return a newer published release, or None. Network errors propagate to the caller."""
    if not _REPOSITORY.fullmatch(repository):
        return None
    current_key = version_key(current)
    best_key, best = current_key, None
    page = 1
    while True:
        url = f"https://api.github.com/repos/{repository}/releases?per_page=100&page={page}"
        request = Request(url, headers={"Accept": "application/vnd.github+json", "User-Agent": "AeroPilot"})
        with opener(request, timeout=6) as response:
            releases = json.load(response)
        if not isinstance(releases, list):
            raise ValueError("Unexpected release response")
        for item in releases:
            if not isinstance(item, dict) or item.get("draft"):
                continue
            tag = item.get("tag_name", "")
            try:
                key = version_key(tag)
            except ValueError:
                continue
            if key > best_key:
                best_key = key
                asset = next((a for a in item.get("assets") or []
                              if a.get("name") == "AeroPilot-Setup.exe"), {})
                best = Release(tag.removeprefix("v"),
                               f"https://github.com/{repository}/releases/tag/{quote(tag, safe='')}",
                               asset.get("browser_download_url") or "", asset.get("digest") or "")
        if len(releases) < 100:
            return best
        page += 1


def claim_daily_check(path, now=None):
    """Persist an attempt before contacting GitHub. Skip when state cannot be saved."""
    now = time.time() if now is None else now
    path = Path(path)
    try:
        try:
            previous = float(json.loads(path.read_text(encoding="utf-8"))["attempt"])
        except (OSError, ValueError, TypeError, KeyError):
            previous = 0
        if 0 <= now - previous < DAY:
            return False
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(".tmp")
        temporary.write_text(json.dumps({"attempt": now}), encoding="utf-8")
        temporary.replace(path)
        return True
    except OSError:
        return False
