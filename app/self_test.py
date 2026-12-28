"""Offline startup check for source and bundled builds."""
import importlib
import json
import os
from pathlib import Path
import sys


def run_self_test(report_path):
    os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
    checks = {}
    for name in ("PySide6.QtSvg", "app.bootstrap", "agent.orchestrator",
                 "providers.registry", "providers.catalog", "providers.anthropic_provider",
                 "computer.capture", "audio.local_voice", "ui.edge_glow",
                 "ui.activity_capsule", "providers.gemini_router", "audio.gemini_live"):
        try:
            importlib.import_module(name)
            checks[name] = "ok"
        except Exception as exc:
            checks[name] = type(exc).__name__ + ": " + str(exc)
    try:
        from PySide6.QtWidgets import QApplication
        from ui.icons import icon
        app = QApplication.instance() or QApplication([])
        checks["svg assets"] = "ok" if not icon("settings").pixmap(24, 24).isNull() else "empty"
    except Exception as exc:
        checks["svg assets"] = type(exc).__name__ + ": " + str(exc)
    if getattr(sys, "frozen", False):
        try:
            from app.bundled_runtime import browser_command, runtime_root, windows_command
            import subprocess
            root = runtime_root()
            windows_command(())
            browser_command()
            for name, executable in (("Node.js", root / "node" / "node.exe"),
                                     ("uv", root / "uv" / "uv.exe")):
                subprocess.run([str(executable), "--version"], check=True, timeout=15,
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                               creationflags=subprocess.CREATE_NO_WINDOW)
                checks[name] = "ok"
            checks["MCP runtimes"] = "ok"
        except Exception as exc:
            checks["MCP runtimes"] = type(exc).__name__ + ": " + str(exc)
    if importlib.util.find_spec("faster_whisper"):
        try:
            importlib.import_module("faster_whisper")
            checks["local transcription"] = "ok"
        except Exception as exc:
            checks["local transcription"] = type(exc).__name__ + ": " + str(exc)
    passed = all(value == "ok" for value in checks.values())
    report = {"passed": passed, "frozen": bool(getattr(sys, "frozen", False)), "checks": checks}
    Path(report_path).write_text(json.dumps(report, indent=2), encoding="utf-8")
    return 0 if passed else 1
