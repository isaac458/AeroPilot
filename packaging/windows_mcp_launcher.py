"""Run the installed Windows-MCP console entry point with its bundled Python."""
import sys
sys.dont_write_bytecode = True

from importlib.metadata import distribution
from pathlib import Path
import site

site.addsitedir(str(Path(__file__).resolve().parent / "site-packages"))
entry = next(ep for ep in distribution("windows-mcp").entry_points
             if ep.group == "console_scripts" and ep.name == "windows-mcp")
sys.exit(entry.load()())
