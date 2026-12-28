"""Collect installed Python package license notices for the runtime bundle."""
from importlib.metadata import distributions
from pathlib import Path
import shutil
import sys

root = Path(sys.argv[1]).resolve()
site = root / "windows-mcp" / "site-packages"
licenses = root / "licenses" / "windows-mcp-python"
licenses.mkdir(parents=True, exist_ok=True)
for dist in distributions(path=[str(site)]):
    name = dist.metadata["Name"]
    destination = licenses / (name + "-" + dist.version)
    destination.mkdir(exist_ok=True)
    (destination / "metadata.txt").write_text(
        "Name: " + name + "\nVersion: " + dist.version + "\n" +
        "License: " + (dist.metadata.get("License-Expression") or dist.metadata.get("License") or "See package metadata") + "\n",
        encoding="utf-8")
    for item in dist.files or ():
        if item.name.upper().startswith(("LICENSE", "COPYING", "NOTICE")) and ".." not in item.parts:
            source = Path(dist.locate_file(item))
            if source.is_file():
                shutil.copyfile(source, destination / item.name)
