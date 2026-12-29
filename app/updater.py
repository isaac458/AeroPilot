"""Download the release installer and check it before it is run."""
import hashlib
from pathlib import Path
import tempfile
from urllib.request import Request, urlopen

from app.version import RELEASE_REPOSITORY


def download(release, opener=urlopen, folder=None):
    """Return the installer path. Raise ValueError if it cannot be trusted."""
    prefix = f"https://github.com/{RELEASE_REPOSITORY}/releases/download/"
    if not release.installer.startswith(prefix) or not release.digest.startswith("sha256:"):
        raise ValueError("The release has no verifiable installer")
    path = Path(folder or tempfile.mkdtemp(prefix="AeroPilot-update-")) / "AeroPilot-Setup.exe"
    digest = hashlib.sha256()
    request = Request(release.installer, headers={"User-Agent": "AeroPilot"})
    with opener(request, timeout=30) as response, path.open("wb") as file:
        while chunk := response.read(1 << 20):
            digest.update(chunk)
            file.write(chunk)
    if digest.hexdigest() != release.digest.removeprefix("sha256:").lower():
        path.unlink()
        raise ValueError("The installer does not match its published checksum")
    return path
