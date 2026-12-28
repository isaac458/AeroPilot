"""Generate the Windows icon from the app logo."""
from pathlib import Path
from PIL import Image

root = Path(__file__).resolve().parent.parent
logo = Image.open(root / "ui" / "assets" / "aeropilot-logo.png").convert("RGBA")
sizes = [(size, size) for size in (16, 24, 32, 48, 64, 128, 256)]
for target in (root / "packaging" / "AeroPilot.ico", root / "ui" / "assets" / "aeropilot.ico"):
    logo.save(target, sizes=sizes)
