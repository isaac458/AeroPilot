"""Frequent commands run at once, without a model round.

A command matches only when the WHOLE request is that command; anything longer or
unclear returns None and goes to the model as before. Set AEROPILOT_QUICK=0 to turn off.
To add wording or a language, add a phrase to PHRASES, APPS or SITES.
"""
import os
import re
import subprocess
import sys
from urllib.parse import quote_plus

# name: (keys, where it may run, phrases separated by |)
# where: "any" = anywhere, "window" = a real app window, "browser" = a web browser
PHRASES = {
    "desktop": ("win+d", "any", "اظهر سطح المكتب|ورجيني سطح المكتب|روح على سطح المكتب|صغر كل شي|صغر كل النوافذ|show desktop|show the desktop|go to desktop|minimize all|minimize all windows|affiche le bureau|bureau"),
    "minimize": ("win+down", "window", "صغر النافذه|صغر الشاشه|نزل النافذه|minimize|minimize window|minimize this window|réduis la fenêtre|minimiser"),
    "maximize": ("win+up", "window", "كبر النافذه|كبر الشاشه|ملء الشاشه|maximize|maximize window|maximize this window|agrandis la fenêtre|maximiser"),
    "close_window": ("alt+f4", "window", "سكر|اغلق|اقفل|سكر النافذه|اغلق النافذه|اقفل النافذه|سكرها|اغلقها|close window|close the window|close this window|close this|ferme la fenêtre"),
    "close_tab": ("ctrl+w", "browser", "سكر التبويب|اغلق التبويب|اقفل التبويب|سكر التاب|close tab|close the tab|close this tab|ferme l'onglet"),
    "new_tab": ("ctrl+t", "browser", "تبويب جديد|افتح تبويب جديد|تاب جديد|افتح تاب جديد|new tab|open new tab|open a new tab|nouvel onglet"),
    "reopen_tab": ("ctrl+shift+t", "browser", "رجع التبويب|رجع التاب المسكر|reopen tab|reopen closed tab|restore tab"),
    "back": ("alt+left", "browser", "ارجع|رجوع|ارجع ورا|للخلف|go back|back|retour"),
    "refresh": ("f5", "browser", "حدث الصفحه|اعمل تحديث|ريفرش|refresh|refresh the page|reload|reload page|actualise la page"),
    "scroll_down": ("pagedown", "window", "انزل|انزل تحت|نزل الصفحه|مرر للاسفل|scroll down|page down|descends|défile vers le bas"),
    "scroll_up": ("pageup", "window", "اطلع|اطلع فوق|طلع الصفحه|مرر للاعلي|scroll up|page up|monte|défile vers le haut"),
    "copy": ("ctrl+c", "window", "انسخ|نسخ|copy|copy this|copie|copier"),
    "paste": ("ctrl+v", "window", "الصق|لصق|paste|paste it|colle|coller"),
    "cut": ("ctrl+x", "window", "قص|cut|coupe|couper"),
    "undo": ("ctrl+z", "window", "تراجع|undo|annule|annuler"),
    "redo": ("ctrl+y", "window", "اعد التراجع|redo|rétablir"),
    "select_all": ("ctrl+a", "window", "حدد الكل|ظلل الكل|select all|tout sélectionner|sélectionne tout"),
    "save": ("ctrl+s", "window", "احفظ|حفظ|احفظ الملف|save|save it|save the file|enregistre|sauvegarde"),
    "find": ("ctrl+f", "window", "دور بالصفحه|بحث بالصفحه|find in page"),
    "switch": ("alt+tab", "any", "بدل النافذه|النافذه السابقه|switch window|change de fenêtre"),
    "volume_up": ("volumeup", "any", "علي الصوت|ارفع الصوت|زيد الصوت|volume up|turn up the volume|louder|monte le son"),
    "volume_down": ("volumedown", "any", "وطي الصوت|اخفض الصوت|قصر الصوت|نقص الصوت|volume down|turn down the volume|quieter|baisse le son"),
    "mute": ("volumemute", "any", "اكتم الصوت|كتم الصوت|سكت الصوت|mute|unmute|mute the sound|coupe le son"),
    "play_pause": ("playpause", "any", "وقف الفيديو|وقف الاغنيه|كمل الفيديو|شغل الفيديو|pause|play|resume|pause the video|mets en pause|lecture"),
    "next_track": ("nexttrack", "any", "الاغنيه التاليه|اللي بعدها|next song|next track|chanson suivante"),
    "previous_track": ("prevtrack", "any", "الاغنيه السابقه|اللي قبلها|previous song|previous track|chanson précédente"),
    "screenshot": ("win+shift+s", "any", "صور الشاشه|خذ سكرين شوت|لقطه شاشه|screenshot|take a screenshot|capture d'écran"),
    "shutdown": ("SHUTDOWN", "any", "طفي الجهاز|اطفي الجهاز|طفي الكمبيوتر|اطفي الكمبيوتر|طفي اللابتوب|ايقاف التشغيل|shut down|shutdown|shut down the computer|turn off the computer|éteins l'ordinateur"),
    "restart": ("RESTART", "any", "ريستارت|اعمل ريستارت|اعد تشغيل الجهاز|اعاده تشغيل الجهاز|اعد تشغيل الكمبيوتر|restart|restart the computer|reboot|redémarre l'ordinateur"),
    "sleep": ("SLEEP", "any", "وضع السكون|نوم الجهاز|sleep the computer|put the computer to sleep|mets l'ordinateur en veille"),
    "lock": ("LOCK", "any", "اقفل الجهاز|قفل الشاشه|اقفل الشاشه|lock the computer|lock screen|verrouille l'ordinateur"),
}
APPS = {
    "notepad.exe": "نوت|النوت|المفكره|نوت باد|النوت باد|notepad|the notepad|bloc-notes|le bloc-notes",
    "calc.exe": "الحاسبه|الاله الحاسبه|calculator|the calculator|calculatrice|la calculatrice",
    "mspaint.exe": "الرسام|paint",
    "explorer.exe": "الملفات|مستكشف الملفات|file explorer|explorer|files|l'explorateur",
    "ms-settings:": "الاعدادات|الضبط|settings|the settings|les paramètres|paramètres",
    "taskmgr.exe": "مدير المهام|task manager|gestionnaire des tâches",
}
SITES = {
    "https://www.google.com": "كروم|المتصفح|جوجل|قوقل|غوغل|chrome|the browser|browser|google|le navigateur",
    "https://www.youtube.com": "يوتيوب|اليوتيوب|youtube",
    "https://mail.google.com": "الجيميل|جيميل|الايميل|البريد|gmail|my email",
    "https://web.whatsapp.com": "واتساب|الواتساب|الواتس|whatsapp",
    "https://www.facebook.com": "فيسبوك|الفيس|الفيسبوك|facebook",
    "https://www.instagram.com": "انستغرام|الانستا|instagram",
    "https://x.com": "تويتر|twitter",
    "https://github.com": "جيتهاب|قيت هاب|github",
    "https://chatgpt.com": "شات جي بي تي|chatgpt",
    "https://translate.google.com": "الترجمه|مترجم جوجل|google translate",
    "https://maps.google.com": "الخرائط|خرائط جوجل|google maps|maps",
}
OPEN = ("فتح لي|فتحلي|افتح|افتح لي|افتحلي|شغل|شغل لي|شغللي|فوت على|ادخل على|روح على|open|launch|start|"
        "go to|ouvre|lance|ouvrir")
SEARCH_URL = {"youtube": "https://www.youtube.com/results?search_query=",
              "google": "https://www.google.com/search?q="}
YT, GG = r"(?P<site>(?:ال)?يوتيوب|youtube)", r"(?P<site>جوجل|قوقل|غوغل|google)"
FIND_AR, IN_AR = r"(?:[اأإ]بحث(?: لي)?|دور(?: لي)?)", r"(?:في|على|علي|ب)"
SEARCHES = []
for where in (YT, GG):
    SEARCHES += [rf"{FIND_AR} {IN_AR} ?{where} (?:عن|على|علي) (?P<q>.+)",
                 rf"{FIND_AR} (?:عن|على|علي) (?P<q>.+) {IN_AR} ?{where}",
                 rf"(?:search|look up)(?: on)? {where} for (?P<q>.+)",
                 rf"search (?:for )?(?P<q>.+) on {where}",
                 rf"cherche (?P<q>.+) sur {where}"]
# A second instruction inside a search means the model has to do it.
MORE = re.compile(r"(?:^| )(?:ثم|بعدين|then|puis|and (?:open|play|click|subscribe|save)|"
                  r"و(?:افتح|شغل|اضغط|سوي|اعمل|اكتب|احفظ|سكر|اشترك))(?: |$)", re.IGNORECASE)
POLITE = ("لو سمحت", "من فضلك", "ممكن", "يلا", "هلا", "please", "can you", "could you",
          "s'il te plaît", "s'il vous plaît")


def normalize(text):
    text = re.sub("[\u064b-\u0652\u0640]", "", text.lower())
    text = text.translate(str.maketrans("أإآىة’", "اااي" + "ه'"))
    text = " ".join(re.sub(r"[.!?؟،,]+", " ", text).split())
    changed = True
    while changed:
        changed = False
        for word in (normalize_word(w) for w in POLITE):
            trimmed = text.removeprefix(word + " ").removesuffix(" " + word)
            if trimmed != text:
                text, changed = trimmed, True
    return text


def normalize_word(word):
    return word.translate(str.maketrans("أإآىة", "اااي" + "ه"))


def _table(groups):
    return {normalize(p): target for target, phrases in groups for p in phrases.split("|")}


KEYS = _table((name, spec[2]) for name, spec in PHRASES.items())
TARGETS = {f"{verb} {name}": target
           for verb in (normalize(v) for v in OPEN.split("|"))
           for name, target in _table([*APPS.items(), *SITES.items()]).items()}
# The name alone ("المفكرة") also means open it.
TARGETS.update(_table([*APPS.items(), *SITES.items()]))

CLOSE_NOTEPAD = {normalize(p) for p in ("اغلق النوت|سكر النوت|اقفل النوت|اغلق المفكرة|"
                                        "سكر المفكرة|close notepad|ferme le bloc-notes").split("|")}

VK = {"win": 0x5B, "alt": 0x12, "ctrl": 0x11, "shift": 0x10, "tab": 0x09, "f4": 0x73, "f5": 0x74,
      "pageup": 0x21, "pagedown": 0x22, "left": 0x25, "up": 0x26, "down": 0x28,
      "volumemute": 0xAD, "volumedown": 0xAE, "volumeup": 0xAF, "nexttrack": 0xB0,
      "prevtrack": 0xB1, "playpause": 0xB3}
EXTENDED = {"win", "pageup", "pagedown", "left", "up", "down", "volumemute", "volumedown",
            "volumeup", "nexttrack", "prevtrack", "playpause"}
BROWSERS = ("chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe")


# No /f and no delay (a delay implies /f): a program with unsaved work can still hold it back.
POWER = {"SHUTDOWN": ["/s", "/t", "0"], "RESTART": ["/r", "/t", "0"], "SIGNOUT": ["/l"], "SLEEP": None}


def power(action):
    if sys.platform != "win32":
        raise OSError("Windows only")
    if POWER[action] is None:
        import ctypes
        ctypes.windll.powrprof.SetSuspendState(0, 0, 0)
    else:
        subprocess.run(["shutdown", *POWER[action]], check=True, creationflags=0x08000000)


def press(keys):
    """Virtual key codes, so an Arabic keyboard layout does not change the shortcut."""
    if sys.platform != "win32":
        raise OSError("Windows only")
    import ctypes
    user = ctypes.windll.user32
    if keys == "LOCK":
        user.LockWorkStation()
        return
    if keys in POWER:
        power(keys)
        return
    names = keys.split("+")
    codes = [(VK.get(n) or ord(n.upper()), 1 if n in EXTENDED else 0) for n in names]
    for code, flag in codes:
        user.keybd_event(code, 0, flag, 0)
    for code, flag in reversed(codes):
        user.keybd_event(code, 0, flag | 2, 0)


def start(target):
    os.startfile(target)


def allowed(where, window):
    if where == "any":
        return True
    lower = window.lower()
    # Unknown window, AeroPilot itself or the bare desktop (Alt+F4 there means shut down).
    if not lower or "aeropilot" in lower or re.fullmatch(r"explorer\.exe: *(program manager)?", lower):
        return False
    return where == "window" or lower.startswith(BROWSERS)


def match(request):
    """("keys", name), ("app", target), ("url", address) or None."""
    text = normalize(request)
    if text in KEYS:
        return "keys", KEYS[text]
    if text in TARGETS:
        target = TARGETS[text]
        return ("url" if target.startswith("https:") else "app"), target
    shorter = re.sub(r" (?:من|في|ب)? ?(?:ال)?(?:كروم|متصفح)$| (?:on|in) (?:chrome|the browser)$", "", text)
    if shorter != text and TARGETS.get(shorter, "").startswith("https:"):
        return "url", TARGETS[shorter]
    if text in CLOSE_NOTEPAD:
        return "keys", "close_notepad"
    original = " ".join(request.split()).strip(" .!?؟،")
    for pattern in SEARCHES:
        found = re.fullmatch(pattern, original, re.IGNORECASE)
        if found and not MORE.search(found["q"]):
            site = "youtube" if found["site"].lower().endswith(("يوتيوب", "youtube")) else "google"
            return "url", SEARCH_URL[site] + quote_plus(found["q"])
    return None


def open_installed(request):
    """'Open X' for any installed app, not only the ones listed above."""
    from agent import app_finder
    name = app_finder.spoken_name(request)
    found = app_finder.lookup(name) if name else None
    if not found:
        return False
    app_finder.open_found(found)
    return True


def run(request, window, open_url):
    """True if the command was carried out here; False leaves it to the model."""
    if os.environ.get("AEROPILOT_QUICK") == "0":
        return False
    found = match(request)
    if not found:
        return open_installed(request)
    kind, value = found
    if kind == "url":
        return open_url(value)
    if kind == "app":
        start(value)
        return True
    if value == "close_notepad":  # only when Notepad is the window in front
        if not window.lower().startswith("notepad.exe"):
            return False
        press("alt+f4")  # Notepad still asks before losing unsaved text
        return True
    keys, where, _ = PHRASES[value]
    if not allowed(where, window):
        return False
    if value in ("minimize", "maximize"):
        from agent import system_tools
        system_tools.show_window(value)
        return True
    press(keys)
    return True
