import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from urllib.request import Request


SCRIPT = Path(__file__).resolve().parents[2] / "script/warp-ish/stage-update.py"
SPEC = importlib.util.spec_from_file_location("stage_update", SCRIPT)
stager = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(stager)


class Response(io.BytesIO):
    def __init__(self, body, status=200, headers=None):
        super().__init__(body)
        self.status = status
        self.headers = headers or {}


class StagingTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.channel = self.root / "warp-ish-staged-updates"
        self.pending = self.channel / "pending.json"
        self.body = b"fixture payload"
        self.asset = {
            "id": 7, "name": "warp-ish-0.2.0-windows-x64-setup.exe", "size": len(self.body),
            "digest": "sha256:" + hashlib.sha256(self.body).hexdigest(), "state": "uploaded",
            "browser_download_url": "https://ignored.invalid/anything",
        }
        self.release = {"tag_name": "v0.2.0", "draft": False, "prerelease": False, "assets": [self.asset]}
        self.requests = []

    def stage(self, payload=None, installed="0.1.0"):
        def fetch(url, accept, offset=0):
            self.requests.append((url, offset))
            if accept == "application/vnd.github+json":
                self.assertEqual(stager.API + "/latest", url)
                return Response(json.dumps(self.release).encode())
            self.assertEqual(stager.API + "/assets/7", url)
            return payload(offset) if payload is not None else Response(self.body)

        return stager.stage(self.root, installed, fetch)

    def test_disabled_skips_filesystem_and_current_version_skips_asset(self):
        call = subprocess.run([sys.executable, str(SCRIPT), "--cache-dir", str(self.root)], check=True, capture_output=True)
        self.assertEqual({"status": "disabled"}, json.loads(call.stdout))
        self.assertEqual("up_to_date", self.stage(installed="0.2.0")["status"])
        self.assertEqual(1, len(self.requests))
        self.assertEqual([], list(self.root.iterdir()))

    def test_repeat_verifies_ready_setup_again_without_downloading(self):
        first = self.stage()
        self.assertEqual("staged", first["status"])
        self.assertEqual(self.body, Path(first["path"]).read_bytes())
        self.assertEqual("0.2.0", json.loads(self.pending.read_bytes())["version"])
        self.requests.clear()
        self.assertEqual(first, self.stage())
        self.assertEqual([(stager.API + "/latest", 0)], self.requests)
        Path(first["path"]).write_bytes(b"bad")
        receipt = self.pending.read_bytes()
        with self.assertRaisesRegex(ValueError, "failed verification"):
            self.stage(lambda _: Response(b"!" * len(self.body)))
        self.assertEqual(receipt, self.pending.read_bytes())
        self.assertEqual(first, self.stage())
        self.assertEqual(self.body, Path(first["path"]).read_bytes())

    def test_interruption_resumes_and_rechecks_whole_payload(self):
        with self.assertRaisesRegex(OSError, "Interrupted"):
            self.stage(lambda _: Response(self.body[:4]))
        self.assertFalse(self.pending.exists())
        def rest(offset):
            self.assertEqual(4, offset)
            return Response(self.body[offset:], 206, {"Content-Range": f"bytes 4-{len(self.body)-1}/{len(self.body)}"})
        self.assertEqual("staged", self.stage(rest)["status"])

    def test_restart_after_server_ignores_range(self):
        with self.assertRaises(OSError):
            self.stage(lambda _: Response(self.body[:3]))
        self.assertEqual("staged", self.stage()["status"])

    def test_bad_hash_response_size_and_range_never_become_pending(self):
        with self.assertRaisesRegex(ValueError, "failed verification"):
            self.stage(lambda _: Response(b"!" * len(self.body)))
        with self.assertRaisesRegex(ValueError, "exceeds"):
            self.stage(lambda _: Response(self.body + b"!"))
        with self.assertRaisesRegex(ValueError, "bounds"):
            self.stage(lambda _: Response(self.body, 206, {"Content-Range": "wrong"}))
        self.assertFalse(self.pending.exists())
        self.assertFalse(list(self.channel.glob("*.exe")))

    def test_preserves_previous_setup_during_and_after_staging(self):
        first = self.stage()
        old_receipt = self.pending.read_bytes()
        self.release["tag_name"] = "v0.2.1"
        self.asset["name"] = "warp-ish-0.2.1-windows-x64-setup.exe"
        self.body += b" next"
        self.asset.update(size=len(self.body), digest="sha256:" + hashlib.sha256(self.body).hexdigest())
        with self.assertRaises(ValueError):
            self.stage(lambda _: Response(b"?" * len(self.body)))
        self.assertEqual(old_receipt, self.pending.read_bytes())
        self.assertTrue(Path(first["path"]).is_file())
        self.assertEqual("staged", self.stage()["status"])
        self.assertTrue(Path(first["path"]).is_file())
        self.assertEqual("0.2.1", json.loads(self.pending.read_bytes())["version"])

    def test_rejects_ambiguous_asset_unpublished_release_and_unexpected_digest(self):
        self.release["assets"].append(self.asset)
        with self.assertRaises(ValueError):
            self.stage()
        self.release["assets"].pop()
        self.release["draft"] = True
        with self.assertRaises(ValueError):
            self.stage()
        self.release["draft"] = False
        self.asset["digest"] = None
        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.channel.exists())

    def test_rejects_release_redirect_outside_github_https(self):
        redirects = stager.AllowedRedirects(stager.ASSET_HOSTS)
        for url in ["https://example.org/file", "http://api.github.com/file", "https://name@api.github.com/file"]:
            with self.subTest(url=url), self.assertRaises(ValueError):
                redirects.redirect_request(Request(stager.API), None, 302, "", {}, url)

    def test_channel_lock_releases_after_an_interruption(self):
        self.channel.mkdir()
        with stager.channel_lock(self.channel):
            with self.assertRaises(OSError):
                self.stage()
        self.assertEqual("staged", self.stage()["status"])


if __name__ == "__main__":
    unittest.main()
