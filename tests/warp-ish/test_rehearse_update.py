"""Run the public maintenance command against local Git repositories."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "script/warp-ish/rehearse-update.py"


class RehearsalTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.remote = self.root / "upstream"
        self.repo = self.root / "fork"
        self.env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
        self.env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1",
                        GIT_AUTHOR_NAME="Fixture", GIT_COMMITTER_NAME="Fixture",
                        GIT_AUTHOR_EMAIL="fixture@example.invalid", GIT_COMMITTER_EMAIL="fixture@example.invalid")
        self.git(self.root, "init", "-b", "master", str(self.remote))
        self.put(self.remote, "retained", "base")
        self.put(self.remote, "removed/initial", "original")
        self.base = self.snapshot(self.remote)
        self.git(self.root, "clone", "-o", "upstream", str(self.remote), str(self.repo))
        self.git(self.repo, "rm", "-r", "removed")
        self.put(self.repo, "script/warp-ish/terminal-policy.json", json.dumps(
            {"schema_version": 1, "observed_upstream_sha": self.base, "forbidden_source_paths": {"removed": "fixture"}}))
        self.fork = self.snapshot(self.repo)

    def git(self, repo, *args):
        return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True,
                              text=True, env=self.env).stdout.strip()

    def put(self, repo, name, value):
        path = repo / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(value, encoding="utf-8")

    def snapshot(self, repo):
        self.git(repo, "add", "-A")
        self.git(repo, "commit", "-m", "fixture")
        return self.git(repo, "rev-parse", "HEAD")

    def run_rehearsal(self, expected, *args):
        # Fetch and tree construction may add objects. User-tracked state and the working copy must stay intact.
        self.put(self.repo, "untracked", "user data")
        before = self.git(self.repo, "show-ref")
        result = subprocess.run([sys.executable, str(SCRIPT), "--fork", self.fork, "--repo", str(self.repo), *args],
                                capture_output=True, text=True, env=self.env)
        self.assertEqual(expected, result.returncode, (result.stdout, result.stderr))
        self.assertEqual(before, self.git(self.repo, "show-ref"))
        self.assertEqual("?? untracked", self.git(self.repo, "status", "--short"))
        self.assertFalse((self.repo / ".git/FETCH_HEAD").exists())
        return json.loads(result.stdout)

    def test_repeat_excluded_update_identically_by_commit(self):
        self.put(self.remote, "removed/new", "new")
        self.put(self.remote, "removed/initial", "edited")
        target = self.snapshot(self.remote)
        receipt = self.run_rehearsal(0)
        self.assertEqual("unchanged_product_tree", receipt["outcome"])
        self.assertEqual(["removed/initial", "removed/new"], receipt["excluded_changes"])
        self.assertEqual(self.git(self.repo, "rev-parse", "HEAD^{tree}"), receipt["candidate_tree"])
        self.assertEqual(receipt, self.run_rehearsal(0, "--target", target))

    def test_clean_retained_update_yields_candidate(self):
        self.put(self.remote, "removed-neighbor/file", "retained")
        self.snapshot(self.remote)
        receipt = self.run_rehearsal(0)
        self.assertEqual("review_candidate", receipt["outcome"])
        self.assertEqual("retained", self.git(self.repo, "show", receipt["candidate_tree"] + ":removed-neighbor/file"))

    def test_mixed_change_cannot_restore_excluded_source(self):
        self.put(self.remote, "retained", "new")
        self.put(self.remote, "removed/silent", "introduced without a conflict")
        self.snapshot(self.remote)
        receipt = self.run_rehearsal(1)
        self.assertEqual(["removed"], receipt["reintroduced_roots"])
        self.assertNotIn("candidate_tree", receipt)

    def test_conflict_in_retained_source_stops_the_rehearsal(self):
        self.put(self.repo, "retained", "fork")
        self.fork = self.snapshot(self.repo)
        self.put(self.remote, "retained", "upstream")
        self.snapshot(self.remote)
        receipt = self.run_rehearsal(1)
        self.assertEqual(["retained"], receipt["conflicts"])
        self.assertNotIn("candidate_tree", receipt)

    def test_included_target_and_missing_remote_ref(self):
        self.assertEqual("already_included", self.run_rehearsal(0)["outcome"])
        self.assertEqual("error", self.run_rehearsal(2, "--ref", "refs/heads/missing")["outcome"])


if __name__ == "__main__":
    unittest.main()
