import io
import json
from pathlib import Path
import tempfile
import unittest

from app.updates import DAY, claim_daily_check, find_update, version_key


class UpdateTests(unittest.TestCase):
    def test_semantic_version_order(self):
        versions = ["1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta",
                    "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.1.0"]
        self.assertEqual(sorted(reversed(versions), key=version_key), versions)
        self.assertEqual(version_key("v1.0.0+build.4"), version_key("1.0.0"))
        for value in ("01.0.0", "1.0", "1.0.0-01", "nightly"):
            with self.assertRaises(ValueError):
                version_key(value)

    def test_prereleases_are_included_and_drafts_ignored(self):
        requests = []

        def open_response(request, timeout):
            requests.append(request)
            return io.BytesIO(json.dumps([
                {"tag_name": "v0.4.0-beta.2", "prerelease": True},
                {"tag_name": "v1.0.0", "draft": True},
                {"tag_name": "unversioned"},
            ]).encode())

        release = find_update("example/project", "0.4.0-beta.1", open_response)
        self.assertEqual(release.version, "0.4.0-beta.2")
        self.assertEqual(release.url, "https://github.com/example/project/releases/tag/v0.4.0-beta.2")
        self.assertNotIn("Authorization", requests[0].headers)
        self.assertEqual(len(requests), 1)

    def test_startup_attempt_is_limited_to_daily(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "state.json"
            self.assertTrue(claim_daily_check(path, 100000))
            self.assertFalse(claim_daily_check(path, 100000 + DAY - 1))
            self.assertTrue(claim_daily_check(path, 100000 + DAY))

    def test_unconfigured_repository_makes_no_request(self):
        def unexpected(*args, **kwargs):
            self.fail("Unexpected network request")
        self.assertIsNone(find_update("", opener=unexpected))
