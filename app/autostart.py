"""Start AeroPilot when the current user signs in to Windows."""
import sys

KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
NAME = "AeroPilot"


def available():
    """Only the packaged Windows app has a stable executable to start."""
    return sys.platform == "win32" and bool(getattr(sys, "frozen", False))


def is_enabled():
    if not available():
        return False
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, KEY) as key:
            return winreg.QueryValueEx(key, NAME)[0] == f'"{sys.executable}"'
    except OSError:
        return False


def set_enabled(on):
    if not available():
        return
    import winreg
    with winreg.CreateKey(winreg.HKEY_CURRENT_USER, KEY) as key:
        if on:
            winreg.SetValueEx(key, NAME, 0, winreg.REG_SZ, f'"{sys.executable}"')
        else:
            try:
                winreg.DeleteValue(key, NAME)
            except FileNotFoundError:
                pass
