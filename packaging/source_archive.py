"""Create a source ZIP without local settings or generated runtimes."""
from pathlib import Path
import sys
import zipfile

root = Path(__file__).resolve().parent.parent
destination = Path(sys.argv[1])
folders = ("agent", "app", "audio", "computer", "providers", "ui", "tests", "docs",
           "packaging", "vendor", "browser_extension", "scripts", "tools", ".github")
excluded = {"__pycache__", ".pytest_cache", ".git", "runtime", "runtime-downloads",
            ".playwright-mcp", "external", "config"}
files = [root / name for name in (".gitignore", "ARCHITECTURE.md", "CHANGELOG.md",
         "CONTRIBUTING.md", "LICENSE", "README.md", "main.py", "requirements.txt",
         "requirements-local-voice.txt", "pytest.ini") if (root / name).is_file()]
for folder in folders:
    directory = root / folder
    if directory.exists():
        files.extend(p for p in directory.rglob("*") if p.is_file()
                     and not excluded.intersection(p.relative_to(root).parts)
                     and p.name != "update_keys.json"
                     and p.suffix.lower() not in {".pyc", ".log", ".zip", ".env"}
                     and not any(part.startswith(".venv") for part in p.parts))
with zipfile.ZipFile(destination, "w", zipfile.ZIP_DEFLATED) as archive:
    for path in sorted(files):
        archive.write(path, "AeroPilot/" + path.relative_to(root).as_posix())
