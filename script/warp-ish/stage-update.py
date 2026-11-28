#!/usr/bin/env python3
"""Stage the latest stable warp-ish Windows Setup for later use. Never runs Setup."""

import argparse
from contextlib import contextmanager
import hashlib
from http.client import HTTPException
import json
import os
from pathlib import Path
import re
import stat
import sys
from urllib.parse import urlsplit
from urllib.request import build_opener, HTTPRedirectHandler, Request


API = "https://api.github.com/repos/thebtf/warp-ish/releases"
ASSET_HOSTS = {"api.github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"}
VERSION = re.compile(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\Z")
SHA256 = re.compile(r"[0-9a-f]{64}\Z")


def version_number(version):
    if not isinstance(version, str) or len(version) > 64 or not VERSION.fullmatch(version):
        raise ValueError("Expected a stable warp-ish version")
    return tuple(map(int, version.split(".")))


def asset_info(release):
    if release["draft"] is not False or release["prerelease"] is not False:
        raise ValueError("Expected a published stable release")
    tag = release["tag_name"]
    if not isinstance(tag, str) or not tag.startswith("v"):
        raise ValueError("Invalid release tag")
    version = tag[1:]
    version_number(version)
    name = f"warp-ish-{version}-windows-x64-setup.exe"
    matches = [asset for asset in release["assets"] if asset["name"] == name]
    if len(matches) != 1:
        raise ValueError("Expected exactly one matching Windows Setup asset")
    asset = matches[0]
    digest = asset.get("digest")
    if (asset.get("state") != "uploaded" or type(asset.get("id")) is not int or asset["id"] < 1
            or type(asset.get("size")) is not int or asset["size"] < 1
            or not isinstance(digest, str) or not digest.startswith("sha256:") or not SHA256.fullmatch(digest[7:])):
        raise ValueError("Setup asset lacks a valid id, size or SHA256")
    return {"version": version, "asset_id": asset["id"], "size": asset["size"], "sha256": digest[7:]}


class AllowedRedirects(HTTPRedirectHandler):
    def __init__(self, hosts):
        self.hosts = hosts

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        dest = urlsplit(newurl)
        if (dest.scheme != "https" or dest.hostname not in self.hosts or dest.port not in (None, 443)
                or dest.username is not None or dest.password is not None):
            raise ValueError("Unexpected release download redirect")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(url, accept, offset=0):
    headers = {"Accept": accept, "User-Agent": "warp-ish-update-stager"}
    if offset:
        headers["Range"] = f"bytes={offset}-"
    hosts = ASSET_HOSTS if accept == "application/octet-stream" else {"api.github.com"}
    return build_opener(AllowedRedirects(hosts)).open(Request(url, headers=headers), timeout=30)


def regular_or_missing(path):
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    is_reparse = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    if not stat.S_ISREG(info.st_mode) or is_reparse or info.st_nlink > 1:
        raise ValueError(f"Unexpected entry in update cache: {path.name}")
    return True


@contextmanager
def channel_lock(directory):
    lock = directory / "stage.lock"
    regular_or_missing(lock)
    with lock.open("a+b") as handle:
        if handle.seek(0, os.SEEK_END) == 0:
            handle.write(b"\0")
            handle.flush()
        handle.seek(0)
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def file_digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def fill_partial(part, asset, fetch):
    size = asset["size"]
    offset = part.stat().st_size if regular_or_missing(part) else 0
    if offset > size:
        part.unlink()
        offset = 0
    if offset == size:
        return
    url = f"{API}/assets/{asset['asset_id']}"
    with fetch(url, "application/octet-stream", offset) as response:
        if response.status == 206:
            if response.headers.get("Content-Range") != f"bytes {offset}-{size - 1}/{size}":
                raise ValueError("Unexpected partial download bounds")
        elif response.status == 200:
            offset = 0
        else:
            raise ValueError("Unexpected asset response")
        expected = size - offset
        length = response.headers.get("Content-Length")
        if length is not None and int(length) != expected:
            raise ValueError("Unexpected asset response length")
        with part.open("ab" if offset else "wb") as output:
            while expected:
                chunk = response.read(min(1024 * 1024, expected))
                if not chunk:
                    raise OSError("Interrupted download")
                output.write(chunk)
                expected -= len(chunk)
            if response.read(1):
                raise ValueError("Setup exceeds advertised size")
            output.flush()
            os.fsync(output.fileno())


def stage(cache, installed, fetch=download):
    installed_version = version_number(installed)
    with fetch(API + "/latest", "application/vnd.github+json") as response:
        if response.status != 200:
            raise ValueError("Unexpected release response")
        # Release metadata contains JSON and text. A binary response belongs to the separate asset request.
        limit = 4 * 1024 * 1024
        data = response.read(limit + 1)
        if len(data) > limit:
            raise ValueError("Release metadata is too large")
        asset = asset_info(json.loads(data))
    if version_number(asset["version"]) <= installed_version:
        return {"status": "up_to_date", "installed": installed}

    channel = cache / "warp-ish-staged-updates"
    channel.mkdir(parents=True, exist_ok=True)
    info = channel.lstat()
    if not stat.S_ISDIR(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError("Unexpected update cache directory")
    with channel_lock(channel):
        pending = channel / "pending.json"
        previous = json.loads(pending.read_bytes()) if regular_or_missing(pending) else None
        if previous is not None and (not isinstance(previous, dict) or not isinstance(previous.get("sha256"), str)
                                     or not SHA256.fullmatch(previous["sha256"])):
            raise ValueError("Invalid pending release record")
        if previous and version_number(previous["version"]) > version_number(asset["version"]):
            raise ValueError("A newer Setup is already pending")
        if previous and previous["version"] == asset["version"] and previous["sha256"] != asset["sha256"]:
            raise ValueError("The published digest for the pending version changed")
        ready = channel / (asset["sha256"] + ".exe")
        part = channel / (asset["sha256"] + ".part")
        verified = (regular_or_missing(ready) and ready.stat().st_size == asset["size"]
                    and file_digest(ready) == asset["sha256"])
        if not verified:
            try:
                fill_partial(part, asset, fetch)
            except ValueError:
                if regular_or_missing(part):
                    part.unlink()
                raise
            if part.stat().st_size != asset["size"] or file_digest(part) != asset["sha256"]:
                part.unlink()
                raise ValueError("Downloaded Setup failed verification")
            os.replace(part, ready)
        temporary = channel / "pending.tmp"
        regular_or_missing(temporary)
        with temporary.open("w", encoding="utf-8") as stream:
            json.dump(asset, stream, indent=2)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, pending)
        return {"status": "staged", **asset, "path": str(ready)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--enable-staging", action="store_true", help="Allow a release check and a local Setup download")
    parser.add_argument("--installed-version")
    parser.add_argument("--cache-dir", type=Path)
    args = parser.parse_args()
    if not args.enable_staging:
        print('{"status":"disabled"}')
        return 0
    if args.cache_dir is None or args.installed_version is None:
        parser.error("Enabling staging requires --installed-version and --cache-dir")
    try:
        result = stage(args.cache_dir, args.installed_version)
    except (ValueError, OSError, TypeError, KeyError, OverflowError, HTTPException) as error:
        print(json.dumps({"status": "error", "error": str(error)}))
        return 1
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
