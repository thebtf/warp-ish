"""Compile and exercise the Windows update transaction on disposable fixture directories."""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
UPDATER = ROOT / "script/warp-ish/windows-update"


@unittest.skipUnless(os.name == "nt", "Windows update transaction")
class WindowsUpdateTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.root = Path(cls.temp.name)
        cls.fixture = cls.root / "fixture.exe"
        compiler = Path(os.environ["SystemRoot"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        common = [str(compiler), "/nologo", "/warnaserror", "/platform:x64", "/optimize+",
                  "/reference:System.Security.dll", "/reference:System.Web.Extensions.dll"]
        sources = sorted(map(str, UPDATER.glob("*.cs")))
        subprocess.run([*common, "/target:winexe", f"/out:{cls.root / 'warp-ish-updater.exe'}", *sources], check=True)
        subprocess.run([*common, "/main:Fixture", "/target:exe", f"/out:{cls.fixture}", *sources,
                        str(Path(__file__).with_name("WindowsUpdateFixture.cs"))], check=True)

    def test_transaction(self):
        for case in ["success", "rollback", "busy", "unverified", "interrupted", "corrupt", "restore_staging",
                     "private_registry", "feed", "disabled_portable", "offline_apply", "headless_recovery", "corrupt_staging_hint",
                     "handoff_missing", "handoff_invalid"]:
            with self.subTest(case=case):
                subprocess.run([str(self.fixture), str(self.root / case), case], check=True)


if __name__ == "__main__":
    unittest.main()
