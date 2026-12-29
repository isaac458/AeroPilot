import hashlib
import io

import pytest

from app import updater
from app.updates import Release

URL = f"https://github.com/{updater.RELEASE_REPOSITORY}/releases/download/v9/AeroPilot-Setup.exe"


def opener(request, timeout):
    return io.BytesIO(b"installer")


def test_a_matching_installer_is_kept(tmp_path):
    release = Release("9", "page", URL, "sha256:" + hashlib.sha256(b"installer").hexdigest())
    assert updater.download(release, opener, tmp_path).read_bytes() == b"installer"


@pytest.mark.parametrize("url, digest", [(URL, "sha256:" + "0" * 64), (URL, ""),
                                         ("https://example.com/x.exe", "sha256:0")])
def test_an_untrusted_installer_is_rejected(tmp_path, url, digest):
    with pytest.raises(ValueError):
        updater.download(Release("9", "page", url, digest), opener, tmp_path)
    assert not list(tmp_path.iterdir())
