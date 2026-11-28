"""Boot the packaged migration probe with disposable synthetic profiles on Windows."""

from contextlib import ExitStack, closing
import ctypes
from ctypes import wintypes
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import uuid
import winreg

def known_folder(identifier):
    shell = ctypes.windll.shell32
    result = ctypes.c_wchar_p()
    if shell.SHGetKnownFolderPath(ctypes.byref((ctypes.c_ubyte * 16).from_buffer_copy(
            uuid.UUID(identifier).bytes_le)), wintypes.DWORD(0), None, ctypes.byref(result)) != 0:
        raise OSError("Cannot resolve Windows known folder")
    try:
        return Path(result.value)
    finally:
        ctypes.windll.ole32.CoTaskMemFree(ctypes.cast(result, ctypes.c_void_p))


def probe(gui, version, expected, profile_roots, fixture):
    nonce = uuid.uuid4().hex
    profile = "update-" + nonce
    home, local, roaming = profile_roots
    roots = [home / (".warp-ish-" + profile), local / "warpish" / ("WarpIsh-" + profile),
             roaming / "warpish" / ("WarpIsh-" + profile)]
    key = r"Software\Warp.dev\WarpIsh-" + profile
    for path in roots:
        fixture.safe_directory(path)
        fixture.require(not path.exists(), f"Fixture path already exists: {path}")
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key):
            raise RuntimeError("Fixture registry entry already exists")
    except FileNotFoundError:
        pass
    with ExitStack() as cleanup:
        cleanup.callback(fixture.remove_settings_key, key)
        for path in roots:
            cleanup.callback(fixture.remove_fixture, path)
        data = roots[1] / "data" / "warp.sqlite"
        data.parent.mkdir(parents=True)
        with closing(sqlite3.connect(data)) as db, db:
            db.execute("CREATE TABLE updater_fixture(value)")
            db.execute("INSERT INTO updater_fixture VALUES (?)", (nonce,))
        env = {**os.environ, "WARP_DATA_PROFILE": profile, "WARP_ISH_UPDATE_HEALTH": nonce,
               "WARP_ISH_EXPECTED_VERSION": version}
        result = subprocess.run([str(gui), "--finish-update"], env=env, timeout=150, check=False)
        fixture.require(result.returncode == expected, f"Expected {expected}, got {result.returncode}")
        with closing(sqlite3.connect(data)) as db:
            fixture.require(db.execute("SELECT value FROM updater_fixture").fetchone() == (nonce,),
                            "Original fixture data was lost during migration")
            fixture.require(db.execute("SELECT COUNT(*) FROM __diesel_schema_migrations").fetchone()[0] > 0,
                            "The real application did not apply its migrations")
    fixture.require(not any(path.exists() for path in roots), "Disposable profile remained on disk")


def main(package):
    fixture_module = Path(__file__).with_name("mcp-windows-acceptance.py")
    spec = importlib.util.spec_from_file_location("fixture_helpers", fixture_module)
    fixture = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(fixture)
    manifest = json.loads((package / "manifest.json").read_text(encoding="utf-8-sig"))
    for name in ["warp-ish.exe", "warp-ish-updater.exe"]:
        record, = (x for x in manifest["files"] if x["path"] == name)
        with (package / "app" / name).open("rb") as binary:
            fixture.require(hashlib.file_digest(binary, "sha256").hexdigest() == record["sha256"], name + " digest mismatch")
    home = known_folder("5E6C858F-0E22-4760-9AFE-EA3317B67173")
    local = known_folder("F1B32785-6FBA-4FCF-9D55-7B8E7F157091")
    roaming = known_folder("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D")
    selector = local / "warpish/WarpIsh/config/active-import-profile"
    before = fixture.fingerprint(selector)
    gui = package / "app/warp-ish.exe"
    probe(gui, manifest["version"].removeprefix("v"), 67, (home, local, roaming), fixture)
    probe(gui, "unexpected-release", 1, (home, local, roaming), fixture)
    fixture.require(fixture.fingerprint(selector) == before, "Active import profile changed")
    print(json.dumps({"passed": True, "version": manifest["version"], "migration": True,
                      "conpty_expected_exit": 37, "probe_exit": 67, "wrong_version_exit": 1}))


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(strict=True))
