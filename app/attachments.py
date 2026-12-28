"""Read explicitly selected attachments into memory."""
from dataclasses import dataclass
from io import BytesIO
from pathlib import Path
from PIL import Image


@dataclass
class Attachment:
    name: str
    text: str = ""
    jpeg: bytes = b""


def read_attachment(filename):
    path = Path(filename)
    if path.stat().st_size > 2 * 1024 * 1024:
        raise ValueError("Attachments must be at most 2 MB each.")
    if path.suffix.lower() in (".txt", ".md", ".csv"):
        return Attachment(path.name, text=path.read_text(encoding="utf-8-sig")[:64000])
    if path.suffix.lower() in (".png", ".jpg", ".jpeg"):
        with Image.open(path) as image:
            image.thumbnail((1400, 1400))
            buffer = BytesIO()
            image.convert("RGB").save(buffer, "JPEG", quality=80)
        return Attachment(path.name, jpeg=buffer.getvalue())
    raise ValueError("Choose a text, Markdown, CSV, PNG, or JPEG file.")

