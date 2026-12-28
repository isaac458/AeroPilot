"""Many ready actions behind a few tools: the model reads a short list, not 200 declarations.

To add an action, add one line to a table. Nothing here deletes, sends, buys or installs.
"""
from agent import lang
import ctypes
import os
import platform
import re
import shutil
import socket
import sys
import threading
import time

from agent import file_tools, pointer, quick_commands

# Settings pages: action name -> ms-settings address
SETTINGS = dict(pair.split("=") if "=" in pair else (pair, pair) for pair in """
home= display sound notifications powersleep storagesense multitasking clipboard about
nightlight=nightlight volume_mixer=apps-volume sound_devices=sound-devices battery=batterysaver
projection=project remote_desktop=remotedesktop focus=quiethours bluetooth mouse=mousetouchpad
touchpad=devices-touchpad printers usb autoplay typing pen=pen cameras=camera
network=network-status wifi=network-wifi ethernet=network-ethernet vpn=network-vpn
airplane=network-airplanemode hotspot=network-mobilehotspot proxy=network-proxy
dialup=network-dialup background=personalization-background colors=personalization-colors
lockscreen themes fonts start=personalization-start taskbar personalization
apps=appsfeatures default_apps=defaultapps startup_apps=startupapps optional_features=optionalfeatures
offline_maps=maps accounts=yourinfo email_accounts=emailandaccounts signin=signinoptions
family=otherusers sync work_access=workplace date_time=dateandtime language=regionlanguage
region=regionformatting speech gaming=gaming-gamebar game_mode=gaming-gamemode
captures=gaming-gamedvr accessibility=easeofaccess-display text_size=easeofaccess-display
magnifier=easeofaccess-magnifier contrast=easeofaccess-highcontrast narrator=easeofaccess-narrator
captions=easeofaccess-closedcaptioning eye_control=easeofaccess-eyecontrol
keyboard_access=easeofaccess-keyboard mouse_access=easeofaccess-mouse privacy
location=privacy-location camera_privacy=privacy-webcam microphone_privacy=privacy-microphone
activity=privacy-activityhistory background_apps=privacy-backgroundapps
file_access=privacy-broadfilesystemaccess windows_update=windowsupdate
update_history=windowsupdate-history security=windowsdefender backup recovery activation
troubleshoot developers find_my_device=findmydevice search=search-permissions mobile_devices=mobile-devices
graphics=display-advancedgraphics
""".split())
SETTINGS["home"] = ""

# Windows tools: action name -> command
TOOLS_APPS = {
    "task_manager": "taskmgr", "device_manager": "devmgmt.msc", "disk_management": "diskmgmt.msc",
    "services": "services.msc", "event_viewer": "eventvwr.msc", "computer_management": "compmgmt.msc",
    "task_scheduler": "taskschd.msc", "performance_monitor": "perfmon.msc",
    "resource_monitor": "resmon", "system_information": "msinfo32", "directx": "dxdiag",
    "control_panel": "control", "programs_and_features": "appwiz.cpl", "network_adapters": "ncpa.cpl",
    "sound_panel": "mmsys.cpl", "mouse_panel": "main.cpl", "power_options": "powercfg.cpl",
    "date_panel": "timedate.cpl", "system_properties": "sysdm.cpl", "region_panel": "intl.cpl",
    "internet_options": "inetcpl.cpl", "firewall": "firewall.cpl", "screen_keyboard": "osk",
    "magnifier": "magnify", "character_map": "charmap", "snipping_tool": "snippingtool",
    "calculator": "calc", "notepad": "notepad", "paint": "mspaint", "file_explorer": "explorer",
    "disk_cleanup": "cleanmgr", "defragment": "dfrgui", "memory_test": "mdsched",
    "windows_version": "winver", "connect_display": "displayswitch",
}

# Shortcuts: action name -> (keys, where it may run). No Enter or Delete: those can send or remove.
KEYS = {name: (keys, "window") for name, keys in (pair.split("=") for pair in """
copy=ctrl+c cut=ctrl+x paste=ctrl+v undo=ctrl+z redo=ctrl+y select_all=ctrl+a save=ctrl+s
find=ctrl+f print_dialog=ctrl+p new=ctrl+n open_dialog=ctrl+o bold=ctrl+b italic=ctrl+i
underline=ctrl+u zoom_in=ctrl+plus zoom_out=ctrl+minus zoom_reset=ctrl+0 new_tab=ctrl+t
close_tab=ctrl+w reopen_tab=ctrl+shift+t next_tab=ctrl+tab previous_tab=ctrl+shift+tab
refresh=f5 full_screen=f11 back=alt+left forward=alt+right address_bar=ctrl+l history=ctrl+h
downloads_page=ctrl+j bookmark=ctrl+d private_window=ctrl+shift+n page_up=pageup
page_down=pagedown top=ctrl+home bottom=ctrl+end maximize=win+up minimize=win+down
snap_left=win+left snap_right=win+right close_window=alt+f4 other_monitor=win+shift+right
""".split())}
KEYS.update({name: (keys, "any") for name, keys in (pair.split("=") for pair in """
show_desktop=win+d task_view=win+tab switch_window=alt+tab start_menu=win search=win+s
run_box=win+r quick_settings=win+a notification_center=win+n emoji_panel=win+period
clipboard_history=win+v screenshot_area=win+shift+s screenshot_file=win+printscreen
new_desktop=win+ctrl+d next_desktop=win+ctrl+right previous_desktop=win+ctrl+left
close_desktop=win+ctrl+f4 minimize_all=win+m play_pause=playpause next_track=nexttrack
previous_track=prevtrack mute=volumemute cast=win+k project=win+p magnifier_on=win+plus
narrator=win+ctrl+enter voice_typing=win+h widgets=win+w
""".split())})
del KEYS["narrator"]
quick_commands.VK.update({"right": 0x27, "home": 0x24, "end": 0x23, "f11": 0x7A, "printscreen": 0x2C,
                          "plus": 0xBB, "minus": 0xBD, "period": 0xBE})
quick_commands.EXTENDED.update({"right", "home", "end"})

INFO = ("time", "battery", "disk", "memory", "uptime", "computer_name", "ip_address", "windows")


def _tool(name, description, properties, required):
    return {"name": name, "description": description,
            "inputSchema": {"type": "object", "properties": properties, "required": required}}


def _actions(table):
    return {"type": "string", "enum": list(table)}


TOOLS = [
    _tool("open_settings", "Open a page of Windows Settings directly.",
          {"page": _actions(SETTINGS)}, ["page"]),
    _tool("open_windows_tool", "Open a Windows tool or control panel directly.",
          {"tool": _actions(TOOLS_APPS)}, ["tool"]),
    _tool("window_action", "Run a ready keyboard action on the user's window, media or desktop.",
          {"action": _actions([*KEYS, "focus"]),
           "title": {"type": "string", "description": "Part of the target window's title, e.g. "
                     "Chrome. Always give it when the user names a window. Omit for the window "
                     "in front."}}, ["action"]),
    _tool("set_volume", "Set the speaker volume to an exact percentage.",
          {"percent": {"type": "integer"}}, ["percent"]),
    _tool("system_info", "Read one fact about this PC.", {"what": _actions(INFO)}, ["what"]),
    _tool("search_files", "Find files by part of their name on the desktop, in Documents and in "
          "Downloads.", {"text": {"type": "string"}}, ["text"]),
    _tool("set_timer", "Show a reminder box after some minutes. It is lost if AeroPilot closes.",
          {"minutes": {"type": "number"}, "message": {"type": "string"}}, ["minutes"]),
]
TOOLS.append(_tool(
    "close_window", "Close the open window whose title contains the text. The app still asks "
    "before losing unsaved work.", {"title": {"type": "string"}}, ["title"]))
TOOLS.append(_tool(
    "open_app", "Open an installed app by name, or bring it to the front. Fastest way to open one.",
    {"name": {"type": "string"}}, ["name"]))
TOOLS.append(_tool(
    "import_files", "Fill the Windows 'Open' file dialog that is in front with these files and "
    "confirm. First open the app's Import/Open dialog. Do not use File Explorer or drag and drop.",
    {"folder": {"type": "string", "enum": list(file_tools.PLACES)},
     "names": {"type": "array", "items": {"type": "string"},
               "description": "File paths inside that folder, e.g. Media/clip.mp4"}},
    ["folder", "names"]))
TOOLS.append(_tool(
    "power", "Shut down, restart, sleep, lock or sign out of this PC. Only when the user asked.",
    {"action": {"type": "string", "enum": ["shutdown", "restart", "sleep", "lock", "sign_out"]}},
    ["action"]))
TOOLS.append(_tool(
    "modifier_click", "Click while holding keys: Ctrl+click adds one item to a selection, "
    "Shift+click selects a range.",
    {"loc": {"type": "array", "items": {"type": "integer"}},
     "keys": {"type": "array", "items": {"type": "string", "enum": ["ctrl", "shift", "alt"]}},
     "button": {"type": "string", "enum": ["left", "right"]}},
    ["loc", "keys"]))
NAMES = {t["name"] for t in TOOLS}


def _windows():
    if sys.platform != "win32":
        raise OSError("Windows only.")


def open_settings(args):
    page = SETTINGS[args["page"]]
    _windows()
    os.startfile("ms-settings:" + page)
    return f"Opened Settings: {args['page']}"


def open_windows_tool(args):
    command = TOOLS_APPS[args["tool"]]
    _windows()
    os.startfile(command)  # a fixed name from the table, never text from the model
    return f"Opened: {args['tool']}"


def open_app(args, seconds=20):
    from agent import app_finder
    name = str(args["name"])
    found = app_finder.lookup(name)
    if not found:
        raise LookupError(f"No single installed app matches {name!r}. Use the App tool.")
    message = app_finder.open_found(found)
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if app_finder.window_of(found[0]):
            return message
        time.sleep(0.25)
    return message + " No window with that name yet; take a Snapshot, do not launch it again."


def _dialog():
    """(handle, window class, title) of the window in front."""
    _windows()
    user = ctypes.windll.user32
    handle = user.GetForegroundWindow()
    kind, title = ctypes.create_unicode_buffer(64), ctypes.create_unicode_buffer(256)
    user.GetClassNameW(handle, kind, 64)
    user.GetWindowTextW(handle, title, 256)
    return handle, kind.value, title.value


def _type_and_confirm(text):
    from pynput.keyboard import Controller, Key
    keyboard = Controller()
    quick_commands.press("ctrl+a")  # replace whatever the file name box holds
    keyboard.type(text)
    keyboard.tap(Key.enter)


def import_files(args):
    paths = [file_tools._inside(args["folder"], name) for name in args["names"]]
    missing = [p.name for p in paths if not p.is_file() or p.suffix.lower() not in file_tools.OPENABLE]
    if not paths or missing:
        raise FileNotFoundError(f"Not media or document files: {missing}. Call list_folder for exact names.")
    for _ in range(20):  # the dialog may still be opening
        handle, kind, title = _dialog()
        if kind == "#32770":
            break
        time.sleep(0.25)
    # Enter in a Save dialog could overwrite a file, so only an Open or Import dialog is filled.
    if kind != "#32770" or re.search(r"save|export|حفظ|تصدير|enregistrer", title, re.I):
        return "Not done: no Open file dialog is in front. Open the app's Import dialog first."
    _type_and_confirm(" ".join(f'"{p}"' for p in paths))
    for _ in range(20):
        time.sleep(0.25)
        if _dialog()[0] != handle:
            return f"Sent {len(paths)} file(s) and the dialog closed. Check the screen that they appear."
    return "Not done: the dialog is still open. Take a Screenshot."


def focus(handle):
    """Bring a window to the front; True only if it really is in front afterwards."""
    _windows()
    user = ctypes.windll.user32
    if user.IsIconic(handle):
        user.ShowWindow(handle, 9)  # restore; a maximized window is left maximized
    for attempt in (lambda: user.SetForegroundWindow(handle),
                    lambda: user.SwitchToThisWindow(handle, True)):
        attempt()
        time.sleep(0.2)
        if user.GetForegroundWindow() == handle:
            return True
    return False


def show_window(action, handle=None):
    """Minimize or maximize directly: Win+Down only restores a maximized window."""
    _windows()
    user = ctypes.windll.user32
    user.ShowWindow(handle or user.GetForegroundWindow(), 6 if action == "minimize" else 3)


def _matching(title):
    """(matches, every window), front-most first."""
    from agent.app_finder import MARKS
    wanted = MARKS.sub("", str(title)).strip().lower()
    if len(wanted) < 2:
        raise ValueError("Give part of the window title.")
    windows = [(h, t) for h, t in open_windows()
               if "aeropilot" not in t.lower() and t != "Program Manager"]
    return [(h, t) for h, t in windows if wanted in MARKS.sub("", t).lower()], windows


def _titles(windows):
    return "; ".join(t[:60] for _, t in windows[:15])


def window_action(args, window=""):
    action, title = args["action"], str(args.get("title") or "").strip()
    handle = None
    if title:
        if action == "close_window":
            return close_window({"title": title})
        matches, windows = _matching(title)
        if not matches:
            return f"Not done: no window matches. Open windows: {_titles(windows)}"
        handle, window = matches[0]
        if action in ("minimize", "maximize"):
            show_window(action, handle)
            return f"{action}d: {window[:60]}"
        if not focus(handle):
            return f"Not done: Windows did not bring {window[:60]} to the front."
        if action == "focus":
            return f"In front: {window[:60]}"
    elif action == "focus":
        return "Not done: give the title of the window to bring to the front."
    keys, where = KEYS[action]
    if not quick_commands.allowed(where, window):
        return f"Not done: the window in front ({window[:40] or 'unknown'}) is not the user's app."
    if action in ("minimize", "maximize"):
        show_window(action)
        return f"{action}d the window in front."
    quick_commands.press(keys)
    return f"Pressed {keys}."


def power(args):
    action = args["action"]
    keys = {"shutdown": "SHUTDOWN", "restart": "RESTART", "sleep": "SLEEP", "lock": "LOCK",
            "sign_out": "SIGNOUT"}[action]
    quick_commands.press(keys)
    return f"Windows accepted: {action}."


def modifier_click(args):
    return pointer.modifier_click(args)


def set_volume(args):
    percent = max(0, min(100, int(args["percent"])))
    _windows()
    for _ in range(50):  # each press is 2 percent: go to zero, then up
        quick_commands.press("volumedown")
    for _ in range(round(percent / 2)):
        quick_commands.press("volumeup")
    return f"Volume set to about {percent}%."


def system_info(args):
    what = args["what"]
    if what == "time":
        return time.strftime("%A %Y-%m-%d %H:%M")
    if what == "disk":
        total, _, free = shutil.disk_usage(os.path.abspath(os.sep))
        return f"Free {free // 2**30} GB of {total // 2**30} GB."
    if what == "computer_name":
        return socket.gethostname()
    if what == "windows":
        return platform.platform()
    if what == "ip_address":
        return socket.gethostbyname(socket.gethostname())
    _windows()
    kernel = ctypes.windll.kernel32
    if what == "uptime":
        kernel.GetTickCount64.restype = ctypes.c_ulonglong
        minutes = kernel.GetTickCount64() // 60000
        return f"Up {minutes // 60} hours {minutes % 60} minutes."
    if what == "battery":
        state = (ctypes.c_byte * 12)()
        kernel.GetSystemPowerStatus(state)
        percent = state[2] & 0xFF
        return "No battery." if percent > 100 else f"Battery {percent}%, {'on power' if state[0] == 1 else 'on battery'}."

    class Memory(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
            (n, ctypes.c_ulonglong) for n in ("total", "free", "a", "b", "c", "d", "e")]

    memory = Memory(ctypes.sizeof(Memory))
    kernel.GlobalMemoryStatusEx(ctypes.byref(memory))
    return f"Memory {memory.load}% used of {memory.total / 2**30:.1f} GB."


def search_files(args):
    text = str(args["text"]).strip().lower()
    if not text:
        raise ValueError("Give part of a file name.")
    found, deadline = [], time.monotonic() + 8
    for key in file_tools.PLACES:
        for root, folders, files in os.walk(file_tools.place(key)):
            folders[:] = [f for f in folders if not f.startswith(".") and f != "node_modules"]
            found += [os.path.join(root, f) for f in folders + files if text in f.lower()]
            if len(found) >= 30 or time.monotonic() > deadline:
                return "\n".join(found[:30]) or "Nothing found before the time limit."
    return "\n".join(found) or "Nothing found."


def set_timer(args):
    minutes = float(args["minutes"])
    if not 0 < minutes <= 24 * 60:
        raise ValueError("Give between 0 and 1440 minutes.")
    _windows()
    message = str(args.get("message") or lang.tr("Time is up", "انتهى الوقت"))[:200]
    timer = threading.Timer(minutes * 60, lambda: ctypes.windll.user32.MessageBoxW(
        0, message, "AeroPilot", 0x40 | 0x10000 | 0x40000))
    timer.daemon = True
    timer.start()
    return f"Reminder set for {minutes:g} minutes from now."


def open_windows():
    """(handle, title) of every visible window."""
    _windows()
    from ctypes import wintypes
    user, found = ctypes.windll.user32, []

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def visit(handle, _):
        if user.IsWindowVisible(handle):
            title = ctypes.create_unicode_buffer(256)
            user.GetWindowTextW(handle, title, 256)
            if title.value:
                found.append((handle, title.value))
        return True

    user.EnumWindows(visit, 0)
    return found


def post_close(handle):
    ctypes.windll.user32.PostMessageW(handle, 0x0010, 0, 0)  # WM_CLOSE, like the X button


def close_window(args):
    matches, windows = _matching(args["title"])
    if len(matches) != 1:
        return f"Not done: {len(matches)} windows match. Open windows: {_titles(matches or windows)}"
    handle, caption = matches[0]
    post_close(handle)
    for _ in range(8):  # check that it really closed
        if all(h != handle for h, _ in open_windows()):
            return f"Closed: {caption[:60]}"
        time.sleep(0.25)
    return f"Not done: {caption[:60]} is still open; it may be asking to save. Take a Snapshot."


def call(name, args, window=""):
    """An MCP-shaped result."""
    try:
        handler = globals()[name]
        text = handler(args, window) if name == "window_action" else handler(args)
        return {"isError": text.startswith("Not done"), "content": [{"type": "text", "text": text}]}
    except Exception as exc:
        return {"isError": True, "content": [{"type": "text", "text": f"{type(exc).__name__}: {exc}"}]}
