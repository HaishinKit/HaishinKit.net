"""Exercise release guards and retry behavior without GitHub or NuGet credentials."""

import io
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import release


class ReleaseTests(unittest.TestCase):
    def test_release_gate(self):
        for version in ["0.1.0", "0.1.0-preview.1"]:
            tag = version
            repo = {"full_name": release.REPO, "visibility": "public"}
            item = {"tag_name": tag, "draft": False, "prerelease": "-" in version}
            event = {"action": "published", "repository": repo, "release": item}
            with patch.dict(os.environ, GITHUB_REF="refs/tags/" + tag):
                release.check_event(event, version)
                for bad in [
                    {"action": "edited"},
                    {"release": dict(item, draft=True)},
                    {"release": dict(item, tag_name="2.0.0")},
                    {"release": dict(item, tag_name="v" + version)},
                    {"release": dict(item, prerelease=not item["prerelease"])},
                    {"repository": dict(repo, visibility="private")},
                    {"repository": dict(repo, full_name="fork/HaishinKit.net")},
                ]:
                    with self.assertRaises(SystemExit):
                        release.check_event({**event, **bad}, version)

            with patch.dict(os.environ, GITHUB_REF="refs/tags/v" + version), self.assertRaises(SystemExit):
                release.check_event({**event, "release": dict(item, tag_name="v" + version)}, version)

    @patch("release.subprocess.check_output")
    def test_asset_upload_policy(self, api):
        item = dict(id=5, draft=False, tag_name="1.0.0", prerelease=False)
        for flags, allowed in [({"immutable": True}, False), ({"immutable": False}, True), ({}, False)]:
            api.side_effect = ['{"visibility":"public"}', json.dumps({**item, **flags}),
                               '{"object":{"type":"commit","sha":"expected"}}']
            with patch.dict(os.environ, GITHUB_SHA="expected"):
                self.assertEqual(release.check_live(item), allowed)

    @patch("release.subprocess.check_output")
    def test_moved_tag(self, api):
        item = dict(id=5, draft=False, tag_name="1.0.0", prerelease=False)
        api.side_effect = ['{"visibility":"public"}', json.dumps(item),
                           '{"object":{"type":"tag","sha":"tag"}}',
                           '{"object":{"type":"commit","sha":"other"}}']
        with patch.dict(os.environ, GITHUB_SHA="expected"), self.assertRaises(SystemExit):
            release.check_live(item)

    @patch("release.urlopen")
    def test_signed_retry(self, download):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "HaishinKit.1.0.0.nupkg"
            with ZipFile(path, "w") as package:
                package.writestr("asset", b"expected")
            for contents in [b"expected", b"conflict"]:
                data = io.BytesIO()
                with ZipFile(data, "w") as archive:
                    archive.writestr("asset", contents)
                    archive.writestr(".signature.p7s", b"signature")
                data.seek(0)
                download.return_value = data
                if contents == b"expected":
                    self.assertTrue(release.already_published(path, "HaishinKit", "1.0.0"))
                else:
                    with self.assertRaises(SystemExit):
                        release.already_published(path, "HaishinKit", "1.0.0")
            download.side_effect = HTTPError("url", 404, "", {}, None)
            self.assertFalse(release.already_published(path, "HaishinKit", "1.0.0"))
            download.side_effect = HTTPError("url", 503, "", {}, None)
            with self.assertRaises(HTTPError):
                release.already_published(path, "HaishinKit", "1.0.0")

    @patch("release.subprocess.run")
    @patch("release.already_published", side_effect=[True, False, False])
    def test_stop_on_push_failure(self, exists, run):
        run.return_value.returncode = 1
        packages = [dict(id=p, file=p + ".nupkg") for p in ("base", "provider", "all")]
        with patch.dict(os.environ, NUGET_API_KEY="test"), self.assertRaises(SystemExit):
            release.push(Path("."), "1.0.0", packages)
        run.assert_called_once()
        self.assertEqual(run.call_args.args[0][3], Path("provider.nupkg"))


if __name__ == "__main__":
    unittest.main()
