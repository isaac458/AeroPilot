"""Application lifecycle logs and opt-in conversation recovery."""
import json
import faulthandler
import logging
from logging.handlers import RotatingFileHandler
from traceback import format_tb
import os
from pathlib import Path
import sys


class Lifecycle:
    def __init__(self, recover=False, directory=None):
        self.directory = Path(directory or Path(os.environ.get("LOCALAPPDATA", Path.home())) / "AeroPilot")
        self.recover = recover
        self.lock = None
        self.handler = None
        self.diagnostics_handler = None
        self.crash_file = None
        self.previous_hook = None
        self.crashed = False
        self.previous_history = []
        self.marker = self.directory / "running.flag"
        self.journal = self.directory / "recovery.json"
        self.log = logging.getLogger("aeropilot.lifecycle")

    def start(self):
        """Only the process holding the application journal lock owns recovery."""
        try:
            import msvcrt
            self.directory.mkdir(parents=True, exist_ok=True)
            lock = (self.directory / "session.lock").open("a+b")
            lock.seek(0, 2)
            if lock.tell() == 0:
                lock.write(b"0")
                lock.flush()
            lock.seek(0)
            try:
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError:
                lock.close()
                return
            self.lock = lock
            self.crashed = self.marker.exists()
            if not self.recover:
                self.journal.unlink(missing_ok=True)
            if self.crashed and self.recover and self.journal.exists():
                try:
                    data = json.loads(self.journal.read_text(encoding="utf-8"))
                    if isinstance(data, list):
                        self.previous_history = [s for s in data if isinstance(s, str)][-100:]
                except (OSError, ValueError):
                    pass
            self.marker.write_text("running", encoding="utf-8")
            log_dir = self.directory / "logs"
            log_dir.mkdir(exist_ok=True)
            self.handler = RotatingFileHandler(log_dir / "application.log", maxBytes=1_000_000,
                                               backupCount=3, encoding="utf-8")
            self.handler.setFormatter(logging.Formatter("%(asctime)s %(levelname)s %(message)s"))
            self.diagnostics_handler = RotatingFileHandler(
                log_dir / "task-diagnostics.log", maxBytes=500_000,
                backupCount=2, encoding="utf-8")
            self.diagnostics_handler.setFormatter(
                logging.Formatter("%(asctime)s %(message)s"))
            diagnostics = logging.getLogger("aeropilot.diagnostics")
            diagnostics.addHandler(self.diagnostics_handler)
            diagnostics.setLevel(logging.INFO)
            diagnostics.propagate = False
            self.log.addHandler(self.handler)
            self.log.setLevel(logging.INFO)
            # Live diagnostics log under these packages; without a handler
            # their INFO records are silently discarded.
            for name in (
                "agent", "audio", "computer", "providers",
                "vendor.openskydive.openskydive.live",
            ):
                logger = logging.getLogger(name)
                logger.addHandler(self.handler)
                logger.setLevel(logging.INFO)
            self.log.info("Application started%s", " after an unclean exit" if self.crashed else "")
            self.previous_hook = sys.excepthook
            def exception_hook(kind, value, traceback):
                # Record where it failed, without the message, which may hold user content.
                frames = "".join(format_tb(traceback))
                self.log.error("Unhandled exception: %s\n%s", kind.__name__, frames)
                self.previous_hook(kind, value, traceback)
            sys.excepthook = exception_hook
            # Native crashes (COM, Qt, audio drivers) bypass excepthook.
            self.crash_file = open(log_dir / "crash.log", "a", encoding="utf-8")
            faulthandler.enable(self.crash_file)
        except (OSError, ImportError):
            if self.lock:
                self.lock.close()
                self.lock = None

    def record(self, history):
        if not self.lock or not self.recover:
            return
        try:
            temporary = self.journal.with_suffix(".tmp")
            temporary.write_text(json.dumps([s[:8000] for s in history[-100:]], ensure_ascii=False),
                                 encoding="utf-8")
            temporary.replace(self.journal)
        except OSError:
            self.log.warning("Conversation recovery could not be updated")

    def set_recovery(self, enabled):
        self.recover = bool(enabled)
        if self.lock and not self.recover:
            try:
                self.journal.unlink(missing_ok=True)
            except OSError:
                self.log.warning("Conversation recovery could not be cleared")

    def finish(self):
        if not self.lock:
            return
        try:
            self.log.info("Application stopped")
            self.marker.unlink(missing_ok=True)
            self.journal.unlink(missing_ok=True)
        except OSError:
            self.log.warning("Application lifecycle files could not be cleaned up")
        finally:
            if self.previous_hook:
                sys.excepthook = self.previous_hook
            if self.handler:
                for name in (
                    "aeropilot.lifecycle", "agent", "audio", "computer", "providers",
                    "vendor.openskydive.openskydive.live",
                ):
                    logging.getLogger(name).removeHandler(self.handler)
                self.handler.close()
            if self.diagnostics_handler:
                logging.getLogger("aeropilot.diagnostics").removeHandler(self.diagnostics_handler)
                self.diagnostics_handler.close()
            if self.crash_file:
                # faulthandler holds this native handle open; disable it before
                # closing so Windows can remove temporary diagnostic files.
                try:
                    faulthandler.disable()
                except RuntimeError:
                    pass
                self.crash_file.close()
                self.crash_file = None
            self.lock.close()
            self.lock = None
