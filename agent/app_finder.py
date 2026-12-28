"""Find an installed app by the name a person says, and open it without a model round.

Sources: Start menu and desktop shortcuts, the registry's App Paths, and Get-StartApps
(which also lists Store apps). Only what Windows already lists can be started.
"""
import json
import os
import re
import subprocess
import sys
import threading
import time
from pathlib import Path

from agent import quick_commands

# What people say -> the name Windows knows. Add one line per app or spelling.
ALIASES = {
    "capcut": "كاب كات|كابكات|كب كت|cap cut", "photoshop": "فوتوشوب|الفوتوشوب",
    "premiere": "بريمير|البريمير", "after effects": "افتر افكت|افتر افكتس",
    "blender": "بلندر", "blockbench": "بلوك بنش|بلوكبنش|بلوك بانش|بلوكبانش|بلوك باتش|بلوك باش", "telegram": "تيليجرام|تلجرام|تليجرام",
    "discord": "ديسكورد", "spotify": "سبوتيفاي", "steam": "ستيم", "obs studio": "اوبس|obs",
    "word": "وورد|الوورد", "excel": "اكسل|الاكسل", "powerpoint": "باوربوينت|بوربوينت",
    "sticky notes": "notes|الملاحظات|ملاحظات|الملاحظات اللاصقه",
}
VERBS = ("افتاح|افتخ|افتح|افتحلي|افتحي|تفتح|تفتحلي|فتح|فتحلي|شغل|شغلي|شغللي|تشغل|تشغلي|"
         "open|launch|start|run|ouvre|ouvrir|lance")
BEFORE = ("لو سمحت|من فضلك|ممكن|يلا|هلا|يا ريت|ياريت|بدي|بدي اياك|اريد|عايز|ابغي|حاب|"
          "please|can you|could you|i want to|i want you to")
FILLER = "لي|برنامج|تطبيق|البرنامج|التطبيق|لعبه|اللعبه|تبع|the|app|application|program"
AFTER = "app|application|program|please|بسرعه|هلا|لو سمحت|من فضلك"
SKIP = re.compile(r"uninstall|الغاء التثبيت|ازاله|readme|help|manual|website|license|release notes")
REFRESH_SECONDS = 300

_lock = threading.Lock()
_index, _built, _building = {}, 0.0, None


# Invisible direction marks that Chrome and Blockbench put around their window titles.
MARKS = re.compile("[\u200b-\u200f\u202a-\u202e\u2066-\u2069\ufeff]")


def clean(name):
    return quick_commands.normalize(re.sub(r"[_\-®™]+", " ", MARKS.sub("", name)))


def _words(group):
    return sorted((quick_commands.normalize(w) for w in group.split("|")), key=len, reverse=True)


def spoken_name(request):
    """The app name in an 'open X' request, or None if it is not one."""
    text = clean(request)

    def strip_start(value, group):
        for word in _words(group):
            if value.startswith(word + " "):
                return value[len(word) + 1:], True
        return value, False

    changed = True
    while changed:
        text, changed = strip_start(text, BEFORE)
    text, is_open = strip_start(text, VERBS)
    if not is_open:
        return None
    changed = True
    while changed:
        text, changed = strip_start(text, FILLER)
        for word in _words(AFTER):
            if text.endswith(" " + word):
                text, changed = text[:-len(word) - 1], True
    return text or None


def find(name, index):
    """(title, target) for one clear match, else None."""
    name = clean(name)
    for real, spoken in ALIASES.items():
        if name in _words(spoken):
            name = real
            break
    if not name:
        return None
    for wanted in (name, name.removeprefix("ال")):
        if wanted in index:
            return index[wanted]
        joined = wanted.replace(" ", "")
        same = [k for k in index if k.replace(" ", "") == joined]
        if same:
            return index[same[0]]
    # Every said word is a whole word of the name: "premiere" -> "adobe premiere pro 2025".
    said = set(name.split())
    hits = [k for k in index if said <= set(k.split())]
    # Several versions of one app are one choice: take the newest.
    families = {re.sub(r"\b(?:19|20)\d\d\b|\s+", "", k) for k in hits}
    return index[max(hits)] if len(families) == 1 else None


def _add(index, title, target):
    key = clean(title)
    if key and target and not SKIP.search(key):
        index.setdefault(key, (title, target))


def _shortcuts(index):
    env = os.environ
    roots = [Path(env[v]) / "Microsoft/Windows/Start Menu/Programs"
             for v in ("APPDATA", "PROGRAMDATA") if env.get(v)]
    roots += [Path(env[v]) / "Desktop" for v in ("USERPROFILE", "PUBLIC", "OneDrive") if env.get(v)]
    for root in roots:
        for pattern in ("*.lnk", "*.url", "*.appref-ms"):
            for path in root.rglob(pattern):
                _add(index, path.stem, str(path))


def _app_paths(index):
    import winreg
    key_name = r"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"
    for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
        try:
            with winreg.OpenKey(hive, key_name) as key:
                for i in range(winreg.QueryInfoKey(key)[0]):
                    exe = winreg.EnumKey(key, i)
                    try:
                        path = os.path.expandvars(winreg.QueryValue(key, exe)).strip('"')
                    except OSError:
                        continue
                    if os.path.isfile(path):
                        _add(index, Path(exe).stem, path)
        except OSError:
            continue


def _start_apps(index):
    script = ("[Console]::OutputEncoding=[Text.Encoding]::UTF8; "
              "Get-StartApps | ConvertTo-Json -Compress")
    out = subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", script],
                         capture_output=True, encoding="utf-8", timeout=20,
                         creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0)).stdout
    apps = json.loads(out or "[]")
    for app in apps if isinstance(apps, list) else [apps]:
        _add(index, app["Name"], "shell:AppsFolder\\" + app["AppID"])


def _scan(sources):
    global _index, _built
    found = {}
    for source in sources:
        try:
            source(found)
        except Exception:  # one unreadable source must not hide the others
            continue
        _index = {**_index, **found}
    _index, _built = found, time.monotonic()


def refresh():
    """Rebuild in the background; the fast sources are published first."""
    global _building
    with _lock:
        if _building is None or not _building.is_alive():
            _building = threading.Thread(target=_scan, daemon=True,
                                         args=((_shortcuts, _app_paths, _start_apps),))
            _building.start()
        return _building


def lookup(name, wait=4.0):
    if sys.platform != "win32":
        return None
    if _built and time.monotonic() - _built < REFRESH_SECONDS:
        found = find(name, _index)
        # A list built moments ago is not scanned again: an unknown name must not add a delay.
        if found or time.monotonic() - _built < 30:
            return found
    refresh().join(wait)  # first use, stale, or an app installed just now
    return find(name, _index)


def window_of(title):
    """The handle of the app's own window, if it is already open."""
    from agent import system_tools
    wanted = clean(title)
    for handle, caption in system_tools.open_windows():
        caption = clean(caption)
        # clean() turns "Document - Word" into "document word".
        if caption == wanted or caption.endswith(" " + wanted) and "aeropilot" not in caption:
            return handle
    return None


def open_found(found):
    """Bring the app forward if it is running, otherwise start it."""
    title, target = found
    handle = window_of(title)
    if handle:
        from agent import system_tools
        if not system_tools.focus(handle):
            return f"{title} is open, but Windows did not bring it to the front."
        return f"{title} was already open; brought to the front."
    os.startfile(target)  # from Windows' own app list, never a path from the model
    return f"Started {title}."
