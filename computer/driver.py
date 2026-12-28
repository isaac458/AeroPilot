"""Windows desktop interaction for the supported action types."""
import os
import logging
from pathlib import Path
import subprocess
import time
import math
import re
import webbrowser
import threading
import shutil
try:
    import winreg
except ImportError:  # pragma: no cover - desktop runtime is Windows-only
    winreg = None
from pynput import mouse, keyboard
from agent.contracts import Observation
from agent.validation import is_global_hotkey, normalize_key
from computer import windows
from computer.accessibility import activate_control
from computer.text_input import send_unicode_text, text_input_events
from agent.control import ActionInterrupted

log = logging.getLogger(__name__)


class StaleObservation(Exception):
    pass


def _has_protocol(scheme):
    if winreg is None:
        return False
    try:
        with winreg.OpenKey(winreg.HKEY_CLASSES_ROOT, scheme):
            return True
    except OSError:
        return False


def _first_existing_exe(candidates, fallback_name=None):
    for candidate in candidates:
        if candidate and candidate.is_file():
            return candidate
    if fallback_name:
        located = shutil.which(fallback_name)
        if located:
            return Path(located)
    return None


def launch_app(name):
    alias = str(name).strip().casefold()
    if alias in {"word", "microsoft word", "ms word", "winword", "winword.exe"}:
        name = "word"
    windir = Path(os.environ.get("WINDIR", r"C:\Windows"))
    system = windir / "System32"
    if name == "notepad":
        executable = _first_existing_exe([system / "notepad.exe"], "notepad.exe")
        if executable is None:
            raise FileNotFoundError("Notepad (notepad.exe) was not found on this computer.")
        subprocess.Popen([str(executable)])
        return
    if name == "calculator":
        executable = _first_existing_exe([system / "calc.exe"], "calc.exe")
        if executable is None:
            raise FileNotFoundError("Calculator (calc.exe) was not found on this computer.")
        subprocess.Popen([str(executable)])
        return
    if name == "explorer":
        executable = _first_existing_exe([windir / "explorer.exe", system / "explorer.exe"], "explorer.exe")
        if executable is None:
            raise FileNotFoundError("File Explorer (explorer.exe) was not found on this computer.")
        subprocess.Popen([str(executable)])
        return
    if name == "paint":
        local_apps = Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft/WindowsApps/mspaint.exe"
        executable = _first_existing_exe([system / "mspaint.exe", local_apps], "mspaint.exe")
        if executable is not None:
            subprocess.Popen([str(executable)])
            return
        startfile = getattr(os, "startfile", None)
        if _has_protocol("ms-paint") and startfile is not None:
            startfile("ms-paint:")
            return
        raise FileNotFoundError("Microsoft Paint (mspaint.exe) was not found on this computer.")
    if name == "settings":
        startfile = getattr(os, "startfile", None)
        if _has_protocol("ms-settings") and startfile is not None:
            startfile("ms-settings:")
            return
        raise FileNotFoundError("Windows Settings (ms-settings:) is unavailable on this computer.")
    if name == "browser":
        if not webbrowser.open("about:blank", new=1):
            raise RuntimeError("The default browser could not be opened.")
        return
    if name == "chrome":
        roots = [Path(os.environ.get(var, "")) / "Google/Chrome/Application/chrome.exe"
                 for var in ("ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA")]
        executable = next((p for p in roots if p.is_file()), None)
        if executable is None:
            raise RuntimeError("Chrome was not found in its usual installation locations.")
        subprocess.Popen([str(executable)])
        return
    if name == "vscode":
        roots = [Path(os.environ.get("LOCALAPPDATA", "")) / "Programs/Microsoft VS Code/Code.exe",
                 Path(os.environ.get("ProgramFiles", "")) / "Microsoft VS Code/Code.exe"]
        executable = next((p for p in roots if p.is_file()), None)
        if executable is None:
            raise RuntimeError("Visual Studio Code was not found in its usual installation locations.")
        subprocess.Popen([str(executable)])
        return
    if name == "word":
        executable = find_word_executable()
        if executable is None:
            raise FileNotFoundError("Microsoft Word (WINWORD.EXE) was not found on this computer.")
        try:
            subprocess.Popen([str(executable)], cwd=str(executable.parent))
        except OSError as exc:
            raise RuntimeError(f"Microsoft Word is installed at {executable}, but Windows could not launch it: {exc}") from exc
        return
    if name in {"chatgpt", "chat gpt"}:
        launch_start_app("ChatGPT", "ChatGPT Classic")
        return
    if name in EXTRA_BUILTIN_APPS or name in APP_NAME_ALIASES:
        launch_installed_app(name)
        return
    raise ValueError("Unknown application.")


APP_NAME_ALIASES = {
    "cmd": "cmd", "command prompt": "cmd", "كوماند": "cmd", "سطر الأوامر": "cmd",
    "الاوامر": "cmd", "الأوامر": "cmd", "موجه الأوامر": "cmd",
    "powershell": "powershell", "باورشيل": "powershell", "باور شيل": "powershell",
    "terminal": "terminal", "windows terminal": "terminal", "طرفية": "terminal",
    "task manager": "task_manager", "task_manager": "task_manager", "taskmgr": "task_manager",
    "مدير المهام": "task_manager",
    "control panel": "control_panel", "control_panel": "control_panel", "لوحة التحكم": "control_panel",
    "clock": "clock", "الساعة": "clock", "ساعة": "clock",
    "store": "store", "microsoft store": "store", "المتجر": "store",
    "snipping tool": "snipping_tool", "snipping_tool": "snipping_tool", "أداة القص": "snipping_tool",
    "excel": "excel", "microsoft excel": "excel", "اكسيل": "excel", "إكسل": "excel", "اكسل": "excel",
    "powerpoint": "powerpoint", "بوربوينت": "powerpoint", "باوربوينت": "powerpoint",
    "outlook": "outlook", "اوتلوك": "outlook", "أوتلوك": "outlook",
    "word": "word", "microsoft word": "word", "وورد": "word", "الوورد": "word",
    "notepad": "notepad", "نوت": "notepad", "نوتباد": "notepad", "المفكرة": "notepad",
    "calculator": "calculator", "حاسبة": "calculator", "الحاسبة": "calculator",
    "paint": "paint", "الرسام": "paint",
    "chrome": "chrome", "كروم": "chrome", "google chrome": "chrome",
    "browser": "browser", "متصفح": "browser", "المتصفح": "browser",
    "explorer": "explorer", "file explorer": "explorer", "ملفات": "explorer",
    "الملفات": "explorer", "مستكشف الملفات": "explorer",
    "vscode": "vscode", "vs code": "vscode", "visual studio code": "vscode",
    "chatgpt": "chatgpt", "chat gpt": "chatgpt", "chatgpt desktop": "chatgpt",
    "settings": "settings", "اعدادات": "settings", "إعدادات": "settings", "الإعدادات": "settings",
    "بلوك بانش": "blockbench", "بلوكبنش": "blockbench", "blockbench": "blockbench",
}
EXTRA_BUILTIN_APPS = {
    "cmd": ("exe", ["cmd.exe"]),
    "powershell": ("exe", ["powershell.exe"]),
    "terminal": ("exe", ["wt.exe", "powershell.exe"]),
    "task_manager": ("exe", ["taskmgr.exe"]),
    "control_panel": ("exe", ["control.exe"]),
    "snipping_tool": ("exe", ["SnippingTool.exe"]),
    "clock": ("proto", ["ms-clock"]),
    "store": ("proto", ["ms-windows-store"]),
}


def _find_app_path_registry(exe_name):
    if winreg is None:
        return None
    subkey = rf"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe_name}"
    for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
        for view in (getattr(winreg, "KEY_WOW64_64KEY", 0), getattr(winreg, "KEY_WOW64_32KEY", 0)):
            try:
                with winreg.OpenKey(hive, subkey, 0, winreg.KEY_READ | view) as key:
                    value, _ = winreg.QueryValueEx(key, None)
                    if value:
                        path = Path(value.strip().strip('"'))
                        if path.is_file():
                            return path
            except OSError:
                continue
    return None


def _find_start_menu_shortcut(query):
    roots = [Path(os.environ.get("ProgramData", "")) / "Microsoft/Windows/Start Menu/Programs",
             Path(os.environ.get("APPDATA", "")) / "Microsoft/Windows/Start Menu/Programs"]
    needle = query.casefold().strip()
    if not needle:
        return None
    exact, prefix, partial = [], [], []
    for root in roots:
        if not root.is_dir():
            continue
        for link in root.glob("**/*.lnk"):
            stem = link.stem.casefold()
            if "uninstall" in stem or "إزالة" in stem or "help" in stem or "readme" in stem:
                continue
            if stem == needle:
                exact.append(link)
            elif stem.startswith(needle):
                prefix.append(link)
            elif needle in stem:
                partial.append(link)
    candidates = exact or prefix or partial
    return candidates[0] if candidates else None


def _find_start_app_id(*display_names):
    """Resolve a packaged Windows app by its Start Apps display name.

    Microsoft Store apps do not always have an executable App Paths entry or
    a .lnk in the user Start Menu. Get-StartApps returns their AUMID, which can
    be activated through the standard AppsFolder shell namespace.
    """
    powershell = shutil.which("powershell.exe") or shutil.which("powershell")
    if not powershell:
        return None
    for display_name in display_names:
        # Display names are fixed internal constants, never task/model input.
        escaped = str(display_name).replace("'", "''")
        script = (
            f"Get-StartApps | Where-Object {{ $_.Name -eq '{escaped}' }} "
            "| Select-Object -First 1 -ExpandProperty AppID"
        )
        try:
            result = subprocess.run(
                [powershell, "-NoProfile", "-NonInteractive", "-Command", script],
                capture_output=True, text=True, encoding="utf-8", errors="replace",
                timeout=5, check=False,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except (OSError, subprocess.SubprocessError):
            continue
        app_id = str(getattr(result, "stdout", "") or "").strip()
        if re.fullmatch(r"[A-Za-z0-9_.-]+![A-Za-z0-9_.-]+", app_id):
            return app_id
    return None


def launch_start_app(*display_names):
    """Launch an installed Store app and fail clearly if it is not registered."""
    app_id = _find_start_app_id(*display_names)
    if not app_id:
        names = " or ".join(display_names)
        raise FileNotFoundError(f"Windows could not find the installed app {names!r} in Start Apps.")
    explorer = Path(os.environ.get("WINDIR", r"C:\Windows")) / "explorer.exe"
    try:
        subprocess.Popen([str(explorer), rf"shell:AppsFolder\{app_id}"])
    except OSError as exc:
        raise RuntimeError(f"Windows found {display_names[0]}, but could not activate its app entry.") from exc


def launch_installed_app(query):
    """Safely launch a built-in, registered, or Start-Menu-installed Windows app."""
    raw = str(query or "").strip()
    if not raw:
        raise ValueError("Provide an application name to open.")
    canonical = APP_NAME_ALIASES.get(raw.casefold(), raw.casefold())
    if canonical == "chatgpt":
        launch_start_app("ChatGPT", "ChatGPT Classic")
        return canonical
    if canonical in {"notepad", "calculator", "paint", "browser", "chrome", "explorer", "vscode", "word", "settings"}:
        launch_app(canonical)
        return canonical
    if canonical in EXTRA_BUILTIN_APPS:
        kind, targets = EXTRA_BUILTIN_APPS[canonical]
        if kind == "proto":
            startfile = getattr(os, "startfile", None)
            for scheme in targets:
                if _has_protocol(scheme) and startfile is not None:
                    startfile(scheme + ":")
                    return canonical
            raise FileNotFoundError(f"Protocol for {canonical} is unavailable on this computer.")
        for candidate in targets:
            located = shutil.which(candidate)
            if located:
                kwargs = {}
                if canonical in {"cmd", "powershell"}:
                    kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_CONSOLE", 0)
                try:
                    subprocess.Popen([located], **kwargs)
                except OSError as exc:
                    if getattr(exc, "winerror", None) == 740:
                        raise PermissionError(
                            f"'{raw}' requires Windows administrator approval (UAC). "
                            "Open it manually or run AeroPilot as administrator."
                        ) from exc
                    raise
                return canonical
        raise FileNotFoundError(f"{canonical} was not found on this computer.")
    exe_candidate = canonical if canonical.endswith(".exe") else canonical + ".exe"
    reg_path = _find_app_path_registry(exe_candidate)
    if reg_path is not None:
        try:
            subprocess.Popen([str(reg_path)], cwd=str(reg_path.parent))
        except OSError as exc:
            if getattr(exc, "winerror", None) == 740:
                raise PermissionError(
                    f"'{raw}' requires Windows administrator approval (UAC). "
                    "Open it manually or run AeroPilot as administrator."
                ) from exc
            raise
        return canonical
    located = shutil.which(exe_candidate)
    if located:
        try:
            subprocess.Popen([located])
        except OSError as exc:
            if getattr(exc, "winerror", None) == 740:
                raise PermissionError(
                    f"'{raw}' requires Windows administrator approval (UAC). "
                    "Open it manually or run AeroPilot as administrator."
                ) from exc
            raise
        return canonical
    shortcut = _find_start_menu_shortcut(canonical) or _find_start_menu_shortcut(raw)
    startfile = getattr(os, "startfile", None)
    if shortcut is not None and startfile is not None:
        startfile(str(shortcut))
        return canonical
    raise FileNotFoundError(f"Application '{raw}' was not found on this computer.")


def find_word_executable():
    """Find WINWORD.EXE from registration, Click-to-Run, standard roots or shortcuts."""
    candidates = []
    if winreg is not None:
        app_path = r"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WINWORD.EXE"
        for hive in (winreg.HKEY_CURRENT_USER, winreg.HKEY_LOCAL_MACHINE):
            for view in (getattr(winreg, "KEY_WOW64_64KEY", 0), getattr(winreg, "KEY_WOW64_32KEY", 0)):
                try:
                    with winreg.OpenKey(hive, app_path, 0, winreg.KEY_READ | view) as key:
                        value, _ = winreg.QueryValueEx(key, None)
                        if value:
                            candidates.append(Path(value.strip().strip('"')))
                except OSError:
                    pass
        click_path = r"SOFTWARE\Microsoft\Office\ClickToRun\Configuration"
        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, click_path, 0,
                                winreg.KEY_READ | getattr(winreg, "KEY_WOW64_64KEY", 0)) as key:
                for value_name in ("InstallationPath", "ClientFolder"):
                    try:
                        value, _ = winreg.QueryValueEx(key, value_name)
                        if value:
                            root = Path(value)
                            candidates.extend(root.glob("root/Office*/WINWORD.EXE"))
                            candidates.extend(root.glob("Office*/WINWORD.EXE"))
                    except OSError:
                        pass
        except OSError:
            pass
    for variable in ("ProgramW6432", "ProgramFiles", "ProgramFiles(x86)"):
        base = os.environ.get(variable)
        if base:
            for root in (Path(base) / "Microsoft Office", Path(base) / "Microsoft Office" / "root"):
                candidates.extend(root.glob("Office*/WINWORD.EXE"))
    located = shutil.which("WINWORD.EXE") or shutil.which("winword")
    if located:
        candidates.append(Path(located))
    candidates.extend(_word_shortcut_targets())
    seen = set()
    for candidate in candidates:
        try:
            path = candidate.expanduser().resolve()
        except (OSError, RuntimeError):
            continue
        folded = str(path).casefold()
        if folded not in seen:
            seen.add(folded)
            if path.is_file() and path.name.casefold() == "winword.exe":
                return path
    return None


def _word_shortcut_targets():
    """Resolve Office Start Menu shortcuts when optional pywin32 is installed."""
    roots = [Path(os.environ.get("ProgramData", "")) / "Microsoft/Windows/Start Menu/Programs",
             Path(os.environ.get("APPDATA", "")) / "Microsoft/Windows/Start Menu/Programs"]
    links = []
    for root in roots:
        if root.is_dir():
            links.extend(root.glob("**/*Word*.lnk"))
            links.extend(root.glob("**/*Office*.lnk"))
    if not links:
        return []
    try:
        import win32com.client
        shell = win32com.client.Dispatch("WScript.Shell")
        targets = []
        for link in links:
            try:
                target = shell.CreateShortcut(str(link)).TargetPath
                if target:
                    targets.append(Path(target))
            except Exception:
                continue
        return targets
    except Exception:
        return []


APP_TITLES = {"notepad": ("notepad", "المفكرة"), "calculator": ("calculator", "الآلة الحاسبة"),
              "paint": ("paint", "الرسام"), "browser": ("chrome", "edge", "firefox", "browser"),
              "chrome": ("chrome",), "explorer": ("file explorer", "downloads", "this pc", "مستكشف الملفات"),
              "vscode": ("visual studio code",), "word": ("word", "microsoft word"),
              "settings": ("settings", "الإعدادات", "إعدادات"),
              "chatgpt": ("chatgpt", "chat gpt", "chatgpt classic"),
              "cmd": ("command prompt", "cmd.exe", "موجه الأوامر"),
              "powershell": ("powershell",), "terminal": ("terminal", "powershell"),
              "task_manager": ("task manager", "مدير المهام"),
              "control_panel": ("control panel", "لوحة التحكم"),
              "excel": ("excel",), "powerpoint": ("powerpoint",),
              "clock": ("clock", "الساعة"), "blockbench": ("blockbench",)}
APP_PROCESSES = {"notepad": {"notepad.exe"}, "calculator": {"calculatorapp.exe", "calc.exe"},
                 "paint": {"mspaint.exe", "paintapp.exe", "paintstudio.view.exe"},
                 "browser": {"chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe"},
                 "chrome": {"chrome.exe"},
                 "explorer": {"explorer.exe"}, "vscode": {"code.exe"}, "word": {"winword.exe"},
                 "settings": {"systemsettings.exe"},
                 "chatgpt": {"chatgpt.exe", "chatgptclassic.exe"},
                 "cmd": {"cmd.exe"}, "powershell": {"powershell.exe", "pwsh.exe"},
                 "terminal": {"windowsterminal.exe", "powershell.exe"},
                 "task_manager": {"taskmgr.exe"}, "control_panel": {"control.exe"},
                 "excel": {"excel.exe"}, "powerpoint": {"powerpnt.exe"},
                 "clock": {"time.exe"}, "blockbench": {"blockbench.exe"}}


class DesktopDriver:
    def __init__(self, control, speed=50):
        self.control = control
        self.speed = speed
        self.guard = None
        self.mouse = mouse.Controller()
        self.keyboard = keyboard.Controller()
        self._input_lock = threading.RLock()
        self._held_keys = set()
        self._held_buttons = set()

    def release_held(self):
        """Release only inputs this driver deliberately held across calls."""
        with self._input_lock:
            for key in tuple(self._held_keys):
                try:
                    self.keyboard.release(key)
                except Exception:
                    pass
            self._held_keys.clear()
            for button in tuple(self._held_buttons):
                try:
                    self.mouse.release(button)
                except Exception:
                    pass
            self._held_buttons.clear()

    def move(self, x, y):
        sx, sy = self.mouse.position
        dx, dy = x - sx, y - sy
        if dx == 0 and dy == 0:
            self.check_cursor((sx, sy))
            return
        expected = (sx, sy)
        distance = math.hypot(dx, dy)
        speed_factor = max(0.25, (105 - max(1, min(100, self.speed))) / 55.0)
        base_duration = min(0.42, max(0.06, 0.055 + 0.00028 * distance))
        duration = min(0.55, max(0.04, base_duration * speed_factor))
        steps = max(3, min(60, int(duration / 0.010)))
        start = time.monotonic()
        for i in range(1, steps + 1):
            self.control.checkpoint()
            self.check_cursor(expected)
            t = i / steps
            # Minimum-jerk quintic easing for smooth start/stop deceleration.
            progress = t * t * t * (t * (t * 6.0 - 15.0) + 10.0)
            expected = (round(sx + dx * progress), round(sy + dy * progress))
            def move_pointer():
                self.control.expect_move(expected)
                self.mouse.position = expected
            self.control.commit_input(move_pointer)
            remaining = (start + duration * t) - time.monotonic()
            if remaining > 0:
                time.sleep(remaining)
        if expected != (x, y):
            self.control.checkpoint()
            self.check_cursor(expected)
            expected = (x, y)
            self.control.commit_input(lambda: (self.control.expect_move(expected),
                                              setattr(self.mouse, "position", expected)))
        self.check_cursor(expected)

    def check_cursor(self, expected):
        current = self.mouse.position
        if abs(current[0] - expected[0]) > 8 or abs(current[1] - expected[1]) > 8:
            log.info("cursor_takeover expected=%s actual=%s", expected, current)
            self.control.takeover("cursor_moved")
            raise ActionInterrupted()

    def key(self, name):
        K = keyboard.Key
        name = normalize_key(name)
        mapping = {"ENTER": K.enter, "TAB": K.tab, "SPACE": K.space, "ESC": K.esc,
                   "BACKSPACE": K.backspace, "DELETE": K.delete, "INSERT": K.insert,
                   "UP": K.up, "DOWN": K.down, "LEFT": K.left, "RIGHT": K.right,
                   "HOME": K.home, "END": K.end, "PAGEUP": K.page_up, "PAGEDOWN": K.page_down,
                   "PRTSC": K.print_screen, "LSHIFT": K.shift_l, "RSHIFT": K.shift_r, "WIN": K.cmd}
        for n in range(1, 13):
            fk = getattr(K, f"f{n}", None)
            if fk is not None:
                mapping[f"F{n}"] = fk
        punctuation_vk = {"PLUS": 0xBB, "EQUAL": 0xBB, "MINUS": 0xBD,
                          "COMMA": 0xBC, "PERIOD": 0xBE, "SLASH": 0xBF,
                          "VOLUME_MUTE": 0xAD, "VOLUME_DOWN": 0xAE, "VOLUME_UP": 0xAF,
                          "NEXT_TRACK": 0xB0, "PREV_TRACK": 0xB1, "PLAY_PAUSE": 0xB3}
        if name in mapping:
            self.keyboard.tap(mapping[name])
            return
        if name in punctuation_vk:
            self.keyboard.tap(keyboard.KeyCode.from_vk(punctuation_vk[name]))
            return
        parts = name.split("+")
        modifier_map = {"CTRL": K.ctrl, "ALT": K.alt, "SHIFT": K.shift, "WIN": K.cmd}
        modifiers = []
        for modifier in parts[:-1]:
            if modifier not in modifier_map:
                raise ValueError(f"Unsupported keyboard modifier {modifier!r}.")
            modifiers.append(modifier_map[modifier])
        target_name = parts[-1]
        target = mapping.get(target_name)
        if target is None and target_name in punctuation_vk:
            target = keyboard.KeyCode.from_vk(punctuation_vk[target_name])
        elif target is None and len(target_name) == 1 and target_name.isascii() and target_name.isalnum():
            # pynput treats printable strings as text input on Windows. With a
            # modifier held, that can insert the letter instead of triggering
            # the shortcut (for example Ctrl+A inserts "a"). Use the actual
            # virtual-key code for ASCII shortcut keys.
            target = keyboard.KeyCode.from_vk(ord(target_name.upper()))
        elif target is None:
            target = target_name.lower()
        with self._input_lock:
            try:
                for modifier in modifiers:
                    self.keyboard.press(modifier)
                    self._held_keys.add(modifier)
                self.keyboard.tap(target)
            finally:
                for modifier in reversed(modifiers):
                    try:
                        self.keyboard.release(modifier)
                    finally:
                        self._held_keys.discard(modifier)

    def wait_for_app(self, name, prior, require_new=False):
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            self.control.sleep(0.25)
            current = windows.windows()
            matches = [w for w in current if windows.process_name(w.hwnd) in APP_PROCESSES[name]
                       or any(t in w.title.lower() for t in APP_TITLES[name])]
            if require_new:
                matches = [w for w in matches if w.hwnd not in prior]
            foreground = int(windows.user.GetForegroundWindow() or 0)
            new = [w for w in matches if w.hwnd not in prior]
            if new:
                return next((w.hwnd for w in new if w.hwnd == foreground), new[0].hwnd)
            if matches and not require_new and time.monotonic() > deadline - 5:
                active = next((w for w in matches if w.hwnd == foreground), None)
                if active:
                    return active.hwnd
        raise RuntimeError("The application opened or is loading, but its window could not be identified. Select it manually.")

    @staticmethod
    def _matches_app(window, name):
        process = windows.process_name(window.hwnd)
        if process in APP_PROCESSES.get(name, set()):
            return True
        title = (window.title or "").casefold().strip()
        if name == "word":
            return title == "word" or title.endswith(" - word") or "microsoft word" in title
        if name == "notepad":
            return title == "notepad" or title.endswith(" - notepad")
        if name == "settings":
            # Only match the exact Settings window title/process so Clock or
            # Calculator (which also run inside ApplicationFrameHost.exe) are
            # never confused with Settings.
            return title == "settings" or title == "الإعدادات" or title == "إعدادات"
        return any(candidate in title for candidate in APP_TITLES.get(name, ()))

    def close_app(self, name, preferred_hwnd=0):
        """Request a normal application-window close without dismissing save prompts."""
        raw = str(name or "").strip()
        canonical = APP_NAME_ALIASES.get(raw.casefold(), raw.casefold())
        all_windows = windows.windows()
        if canonical in APP_PROCESSES:
            candidates = [window for window in all_windows if self._matches_app(window, canonical)]
        else:
            needle = raw.casefold()
            if len(needle) < 2:
                raise ValueError(f"The requested application ({name!r}) is too short to match safely.")
            candidates = [
                window for window in all_windows
                if needle in (window.title or "").casefold()
                or needle == Path(windows.process_name(window.hwnd)).stem.casefold()
                or (len(needle) >= 4 and needle in windows.process_name(window.hwnd))
            ]
        if not candidates:
            raise RuntimeError(f"No visible {raw} window was found to close.")
        foreground = int(windows.user.GetForegroundWindow() or 0)
        target = next((window for window in candidates if window.hwnd == preferred_hwnd), None)
        target = target or next((window for window in candidates if window.hwnd == foreground), None)
        target = target or candidates[0]
        self.control.checkpoint()
        windows.focus(target.hwnd)
        self.control.checkpoint()
        windows.request_close(target.hwnd)
        # Give the app a short opportunity to process WM_CLOSE. Unsaved changes
        # and confirmation dialogs are deliberately left for the user.
        self.control.sleep(0.25)
        return 0 if not windows.user.IsWindow(target.hwnd) else target.hwnd

    def execute(self, d, observation: Observation):
        self.control.checkpoint()
        if d.kind == "switch_window":
            target = observation.windows[d.window_id]
            if windows.title_of(target["hwnd"])[:100] != target["title"]:
                raise StaleObservation("The proposed window changed.")
            windows.focus(target["hwnd"])
            return target["hwnd"]
        if d.kind in ("minimize_window", "maximize_window"):
            target_hwnd = (observation.windows[d.window_id]["hwnd"]
                           if 0 <= d.window_id < len(observation.windows) else observation.hwnd)
            if d.kind == "maximize_window" and windows.user.IsIconic(target_hwnd):
                windows.user.ShowWindow(target_hwnd, 9)
            windows.user.ShowWindow(target_hwnd, 6 if d.kind == "minimize_window" else 3)
            if d.kind == "maximize_window":
                windows.focus(target_hwnd)
            check = windows.user.IsIconic if d.kind == "minimize_window" else windows.user.IsZoomed
            if not check(target_hwnd):
                raise RuntimeError("The window state did not change as requested.")
            return target_hwnd
        if d.kind == "open_app":
            prior = {w.hwnd for w in windows.windows()}
            launch_app(d.app)
            return self.wait_for_app(d.app, prior)
        if d.kind == "close_app":
            return self.close_app(d.app, observation.hwnd)
        hwnd = observation.hwnd
        if hwnd and not (d.kind == "key" and is_global_hotkey(d.key or "")):
            windows.focus(hwnd)
        self.control.checkpoint()
        if d.kind in ("click", "double_click", "right_click"):
            if d.kind == "click" and d.element_id >= 0:
                element = observation.elements[d.element_id]
                control_hwnd = element.get("hwnd") or hwnd
                # UIA Invoke() works reliably for buttons/menus/links, whereas
                # TreeItem/ListItem/TabItem in Explorer and WinUI often ignore
                # Invoke() without selecting or opening. Use a real click there.
                if control_hwnd and element.get("type") not in ("TreeItem", "ListItem", "TabItem", "DataItem", "Edit", "ComboBox"):
                    self.control.check_active()
                    if self.guard:
                        self.guard(d, observation)
                    if activate_control(control_hwnd, element, self.control):
                        return hwnd
            if d.element_id >= 0:
                element = observation.elements[d.element_id]
                point = (element["x"], element["y"])
            else:
                point = observation.bounds.point(d.x, d.y)
            self.move(*point)
            self.control.checkpoint()
            if self.guard:
                self.guard(d, observation)
            button = mouse.Button.right if d.kind == "right_click" else mouse.Button.left
            self.control.commit_input(lambda: self.mouse.click(button, 2 if d.kind == "double_click" else 1))
        elif d.kind == "move":
            self.move(*observation.bounds.point(d.x, d.y))
        elif d.kind == "scroll":
            self.move(*observation.bounds.point(d.x, d.y))
            self.control.checkpoint()
            self.control.commit_input(lambda: self.mouse.scroll(0, d.amount))
        elif d.kind == "drag":
            self.move(*observation.bounds.point(d.x, d.y))
            def press_drag_button():
                with self._input_lock:
                    self.mouse.press(mouse.Button.left)
                    self._held_buttons.add(mouse.Button.left)
            self.control.commit_input(press_drag_button)
            try:
                self.move(*observation.bounds.point(d.x2, d.y2))
            finally:
                with self._input_lock:
                    try:
                        self.mouse.release(mouse.Button.left)
                    finally:
                        self._held_buttons.discard(mouse.Button.left)
        elif d.kind == "type":
            if 0 <= d.element_id < len(observation.elements):
                element = observation.elements[d.element_id]
                if (element.get("type") in ("Edit", "Document", "ComboBox")
                        and not element.get("focused")):
                    self.move(element["x"], element["y"])
                    self.control.checkpoint()
                    self.control.commit_input(lambda: self.mouse.click(mouse.Button.left, 1))
                    self.control.sleep(0.05)
            expected = self.mouse.position
            for event, value in text_input_events(d.text):
                self.control.checkpoint()
                self.check_cursor(expected)
                if hwnd and int(windows.user.GetForegroundWindow() or 0) != hwnd:
                    raise StaleObservation("The target window lost focus during typing.")
                if event == "key":
                    self.control.commit_input(lambda: self.key(value))
                else:
                    self.control.commit_input(lambda: send_unicode_text(value))
        elif d.kind == "key":
            self.control.checkpoint()
            self.control.commit_input(lambda: self.key(d.key.upper()))
        return hwnd

