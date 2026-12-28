"""A deterministic, local Notepad workflow for checking the desktop driver."""
import threading
from agent.control import Control, Cancelled, ActionInterrupted
from agent.interruption import InputMonitor
from agent.contracts import Decision
from computer import windows
from computer.capture import observe
from computer.driver import DesktopDriver, launch_app
from computer.observation_stream import DesktopStream
import time
from PIL import ImageChops


def decision(kind, **values):
    fields = dict(kind=kind, message="", plan=[], annotation_style="box", annotations=[], x=0, y=0, x2=0, y2=0, element_id=-1, window_id=-1,
                  text="", key="", app="none", amount=0)
    fields.update(values)
    return Decision(**fields)


def editor_state(hwnd):
    """Return text and physical bounds only for a recognized Notepad editor."""
    from pywinauto import Desktop
    try:
        root = Desktop(backend="win32").window(handle=hwnd)
        editor = root.child_window(class_name="Edit").wrapper_object()
        rect = editor.rectangle()
        return editor.text_block(), (rect.left, rect.top, rect.right, rect.bottom)
    except Exception:
        root = Desktop(backend="uia").window(handle=hwnd).wrapper_object()
        for editor in root.descendants(control_type="Document"):
            try:
                text = editor.iface_text.DocumentRange.GetText(-1)
                rect = editor.rectangle()
                return text, (rect.left, rect.top, rect.right, rect.bottom)
            except Exception:
                continue
    raise RuntimeError("The new Notepad editor could not be identified.")


class LocalWorkflow:
    def __init__(self, events):
        self.events = events
        self.control = Control()
        self.thread = None

    def start(self):
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        outcome, message = "error", "Local test did not finish."
        stream = monitor = None
        try:
            prior = {w.hwnd for w in windows.windows()}
            self.events.phase.emit("Observing")
            self.events.step.emit(1, "Open blank Notepad", "running", "Local workflow test")
            self.events.event.emit("Local test · opening a new Notepad window")
            launch_app("notepad")
            driver = DesktopDriver(self.control, 80)
            hwnd = driver.wait_for_app("notepad", prior, require_new=True)
            self.events.step.emit(1, "Open blank Notepad", "completed", "")
            self.events.step.emit(2, "Enter test line", "running", "Focus the blank editor")
            self.events.phase.emit("Acting")
            self.events.target.emit(hwnd)
            self.control.in_action = True
            try:
                windows.user.ShowWindow(hwnd, 3)
                self.control.sleep(0.4)
                windows.focus(hwnd)
                text, rect = editor_state(hwnd)
                if text.strip():
                    raise RuntimeError("The new Notepad window was not blank. Test stopped.")
                stream = DesktopStream(1200)
                stream.set_busy(True)
                stream.start(hwnd)
                monitor = InputMonitor(self.control)
                monitor.start()
                before = stream.snapshot(control=self.control).observation()
                menu = next((e for e in before.elements if e["name"].lower() in ("edit", "تحرير", "تحرير...")
                             and e["type"] in ("MenuItem", "MenuBar")), None)
                if menu:
                    self.events.event.emit("Local test · opening Edit menu")
                    driver.execute(decision("click", element_id=menu["id"]), before)
                    self.control.sleep(0.25)
                    observe(hwnd, 1200, False)
                    driver.execute(decision("key", key="ESC"), before)
                else:
                    # The editor focus itself is the navigation step on localized layouts.
                    self.events.event.emit("Local test · Edit menu unavailable")
                self.events.event.emit("Local test · focusing the blank editor")
                l, t, r, b = rect
                if r <= l or b <= t:
                    raise RuntimeError("The editor has no visible area.")
                driver.move((l + r) // 2, min(t + 25, b - 1))
                self.control.commit_input(lambda: driver.mouse.click(__import__("pynput").mouse.Button.left))
                text, _ = editor_state(hwnd)
                if text.strip():
                    raise RuntimeError("The editor changed before typing. Test stopped.")
                visual_before = stream.snapshot(after=time.monotonic(), control=self.control).image
                marker = "AeroPilot local workflow test"
                driver.execute(decision("type", text=marker), before)
                self.control.sleep(0.5)
                visual_after = stream.snapshot(after=time.monotonic(), control=self.control).image
                actual, _ = editor_state(hwnd)
                self.events.phase.emit("Verifying")
                if visual_before.size != visual_after.size:
                    raise RuntimeError("The window size changed during verification.")
                delta = ImageChops.difference(visual_before, visual_after).convert("L")
                changed_pixels = sum(delta.histogram()[30:])
                if marker not in actual:
                    raise RuntimeError("The editor text could not be verified.")
                if changed_pixels < 50:
                    raise RuntimeError("A visible change could not be verified.")
                self.events.event.emit("Local test · streaming observation and editor text verified")
                self.events.event.emit(f"Local observation · {stream.sequence} frames · "
                                       f"{1000 * stream.capture_seconds / max(1, stream.sequence):.1f} ms average")
                self.events.step.emit(2, "Enter test line", "completed", "Text and visible change verified")
                self.events.highlight.emit(l + 8, t + 5, r - 8, min(t + 48, b - 1), "Verified test line", "box")
                outcome = "complete"
                message = "Local Notepad workflow passed. The unsaved test window remains open."
            finally:
                self.control.in_action = False
                self.control.reset_input()
        except (Cancelled, ActionInterrupted):
            outcome, message = "stopped", "Local test interrupted."
        except Exception as exc:
            message = type(exc).__name__ + ": " + str(exc)
        finally:
            if monitor:
                monitor.stop()
            if stream:
                stream.stop()
            self.events.phase.emit("Ready" if outcome == "complete" else "Stopped" if outcome == "stopped" else "Error")
            self.events.finished.emit(outcome, message)


class StopTest:
    """Exercise cancellation without interacting with another application."""
    def __init__(self, events):
        self.events = events
        self.control = Control()
        self.thread = None

    def start(self):
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        self.events.event.emit("Stop test · press Stop or the global shortcut within 20 seconds")
        try:
            self.control.sleep(20)
            self.events.finished.emit("question", "Stop test timed out without a stop request.")
        except Cancelled:
            self.events.finished.emit("complete", "Stop test passed. The worker stopped.")

