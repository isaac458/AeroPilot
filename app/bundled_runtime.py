"""Locate the runtimes shipped alongside the packaged application."""
from pathlib import Path
import sys


def runtime_root():
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent / "_runtime"
    return Path(__file__).resolve().parent.parent / "packaging" / "runtime"


def require_file(path):
    if not path.is_file():
        raise FileNotFoundError(f"Bundled runtime file is missing: {path.name}")
    return str(path)


def windows_command(tools):
    root = runtime_root()
    versions = list((root / "python").glob("cpython-3.14.11-windows-x86_64-none/python.exe"))
    if len(versions) != 1:
        raise FileNotFoundError("Bundled Windows-MCP Python runtime is missing.")
    return [str(versions[0]), require_file(root / "windows-mcp" / "windows_mcp_launcher.py"),
            "serve", "--tools", ",".join(tools), "--no-control"]


def browser_command():
    root = runtime_root()
    browsers = list((root / "browsers").glob("chromium-*/chrome-win64/chrome.exe"))
    if len(browsers) != 1:
        raise FileNotFoundError("Bundled Chromium executable is missing.")
    return [require_file(root / "node" / "node.exe"),
            require_file(root / "playwright" / "node_modules" / "@playwright" / "mcp" / "cli.js"),
            "--executable-path", str(browsers[0])]
