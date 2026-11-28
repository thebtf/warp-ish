#!/usr/bin/env python3
"""Preview a pinned Warp update against the accepted fork without moving Git refs."""

import argparse
import json
import os
import subprocess
import sys

from maintain import SHA_PATTERN, commit, git, repo_root


def names(data):
    return [value.decode("utf-8", "surrogateescape") for value in data.split(b"\0") if value]


def upstream_target(repo, remote, ref):
    if not ref.startswith(("refs/heads/", "refs/tags/")):
        raise ValueError("Use a full branch or tag ref")
    git(repo, "check-ref-format", ref)
    git(repo, "remote", "get-url", "--", remote)
    rows = git(repo, "ls-remote", "--exit-code", "--", remote, ref, ref + "^{}").stdout.splitlines()
    advertised = dict((name.decode(), oid.decode()) for oid, name in (row.split(b"\t") for row in rows))
    oid = advertised.get(ref + "^{}", advertised.get(ref))
    if not oid or not SHA_PATTERN.fullmatch(oid):
        raise ValueError(f"The remote did not advertise {ref}")
    git(repo, "fetch", "--no-tags", "--no-write-fetch-head", "--no-auto-maintenance",
        "--no-recurse-submodules", "--refmap=", "--", remote, oid)
    return commit(repo, oid)


def tree_entries(repo, tree, paths):
    if not paths:
        return set()
    return set(names(git(repo, "--literal-pathspecs", "ls-tree", "--full-tree", "-z", "--name-only",
                         tree, "--", *paths).stdout))


def rehearse(repo, fork, target):
    policy = json.loads(git(repo, "show", f"{fork}:script/warp-ish/terminal-policy.json").stdout)
    if policy.get("schema_version") != 1:
        raise ValueError("Unsupported policy in the accepted fork")
    base = commit(repo, policy["observed_upstream_sha"])
    for descendant in (fork, target):
        git(repo, "merge-base", "--is-ancestor", base, descendant)
    fork_tree = git(repo, "rev-parse", f"{fork}^{{tree}}").stdout.decode().strip()
    result = {"fork": fork, "base": base, "target": target, "fork_tree": fork_tree}
    if git(repo, "merge-base", "--is-ancestor", target, fork, check=False).returncode == 0:
        return dict(result, outcome="already_included", candidate_tree=fork_tree)

    boundaries = policy["forbidden_source_paths"]
    if not isinstance(boundaries, dict) or any(
        not root or any(part in ("", ".", "..") for part in root.split("/")) or "\\" in root
        for root in boundaries
    ):
        raise ValueError("Invalid excluded source paths in the accepted policy")
    changed = names(git(repo, "diff", "--no-ext-diff", "--no-renames", "--name-only", "-z", base, target).stdout)
    absent_roots = sorted(set(boundaries) - tree_entries(repo, fork, sorted(boundaries)))
    excluded = [path for path in changed if any(path == root or path.startswith(root + "/") for root in absent_roots)]
    excluded_set = set(excluded)
    retained = [path for path in changed if path not in excluded_set]
    result.update(excluded_changes=excluded, retained_changes=retained)
    if not retained:
        return dict(result, outcome="unchanged_product_tree", candidate_tree=fork_tree)

    preview = git(repo, "merge-tree", "--write-tree", "--no-messages", "--name-only", "-z",
                  f"--merge-base={base}", fork, target, check=False)
    if preview.returncode not in (0, 1):
        raise RuntimeError(preview.stderr.decode(errors="replace").strip())
    entries = names(preview.stdout)
    if not entries or not SHA_PATTERN.fullmatch(entries[0]):
        raise ValueError("Invalid tree in Git merge preview")
    merged_tree, conflicts = entries[0], entries[1:]
    if preview.returncode:
        return dict(result, outcome="needs_adaptation", conflicts=conflicts)
    reintroduced = tree_entries(repo, merged_tree, absent_roots)
    if reintroduced:
        return dict(result, outcome="needs_adaptation", reintroduced_roots=sorted(reintroduced))
    return dict(result, outcome="review_candidate", candidate_tree=merged_tree)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", default=".")
    parser.add_argument("--fork", required=True, help="Full accepted fork commit SHA")
    target = parser.add_mutually_exclusive_group()
    target.add_argument("--target", help="Already local full upstream commit SHA")
    target.add_argument("--ref", help="Official branch or tag ref, defaults to refs/heads/master")
    parser.add_argument("--remote", default="upstream")
    args = parser.parse_args()
    try:
        if any(os.environ.get(key) for key in ("GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR",
                                              "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY")):
            raise ValueError("Unset Git repository, worktree, index and object directory overrides")
        repo = repo_root(args.repo)
        fork = commit(repo, args.fork)
        pin = commit(repo, args.target) if args.target else upstream_target(repo, args.remote, args.ref or "refs/heads/master")
        result = rehearse(repo, fork, pin)
    except (ValueError, OSError, RuntimeError, KeyError, subprocess.TimeoutExpired) as error:
        result = {"outcome": "error", "error": str(error)}
    print(json.dumps(result, indent=2, ensure_ascii=True))
    return {"error": 2, "needs_adaptation": 1}.get(result["outcome"], 0)


if __name__ == "__main__":
    sys.exit(main())
