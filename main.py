"""Launch AeroPilot with Python 3.11+ on Windows."""
import ctypes
import sys


def configure_display_scaling():
    if sys.platform != "win32":
        return
    try:
        ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    except (AttributeError, OSError):
        try:
            ctypes.windll.shcore.SetProcessDpiAwareness(2)
        except (AttributeError, OSError):
            pass


if __name__ == "__main__":
    configure_display_scaling()
    if len(sys.argv) == 3 and sys.argv[1] == "--self-test":
        from app.self_test import run_self_test
        raise SystemExit(run_self_test(sys.argv[2]))
    from app.bootstrap import run
    raise SystemExit(run())

