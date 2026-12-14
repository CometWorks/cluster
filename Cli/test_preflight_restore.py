"""SE-2299: preflight_restore.py against a made-up managed run root."""
import contextlib
import io
from pathlib import Path
import tempfile
import unittest

import preflight_restore

CHECKPOINT = """<?xml version="1.0"?>
<MyObjectBuilder_Checkpoint>
  <Mods>
    <ModItem FriendlyName="One"><Name>111.sbm</Name><PublishedFileId>111</PublishedFileId></ModItem>
    <ModItem FriendlyName="Two"><Name>222.sbm</Name><PublishedFileId>222</PublishedFileId></ModItem>
  </Mods>
</MyObjectBuilder_Checkpoint>
"""


class PreflightRestoreTest(unittest.TestCase):
    def run_root(self, base: Path) -> Path:
        run = base / "runtime"
        (run / "world").mkdir(parents=True)
        (run / "world" / "Sandbox.sbc").write_text(CHECKPOINT)
        for slot in ("a", "b"):
            data = run / "nodes" / slot / "data"
            for mod in ("111", "222"):
                (data / "Mods" / f"{mod}.sbm").mkdir(parents=True)
                (data / "Mods" / f"{mod}.sbm" / "metadata.mod").write_text("mod")
            saves = data / "cluster" / "saves" / "P-0000000000000001"
            saves.mkdir(parents=True)
            (saves / "g00000001-s00000001.mps").write_bytes(b"x" * 200)
        return run

    def check(self, run: Path) -> tuple[int, str]:
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = preflight_restore.main(["--run-root", str(run)])
        return code, out.getvalue()

    def test_a_ready_host_passes(self):
        with tempfile.TemporaryDirectory() as directory:
            code, out = self.check(self.run_root(Path(directory)))
        self.assertEqual(0, code, out)
        self.assertIn("PASS world-mods: 2 world mod(s) in each of 2 node slot(s)", out)
        self.assertIn("PASS empty-saves: 2 save file(s)", out)

    def test_a_missing_mod_and_an_empty_save_fail(self):
        with tempfile.TemporaryDirectory() as directory:
            run = self.run_root(Path(directory))
            (run / "nodes/b/data/Mods/222.sbm/metadata.mod").unlink()
            empty = run / "nodes/a/data/cluster/saves/P-0000000000000001/g00000001-s00000001.mps"
            empty.write_bytes(b"")
            code, out = self.check(run)
        self.assertEqual(1, code, out)
        self.assertIn("FAIL world-mods: 1 mod folder(s) missing or empty", out)
        self.assertIn("nodes/b/data/Mods/222.sbm", out)
        self.assertIn("FAIL empty-saves: 1 of 2 save file(s) shorter than a valid save", out)
        self.assertIn(str(empty), out)

    def test_a_host_without_slots_yet_skips(self):
        with tempfile.TemporaryDirectory() as directory:
            run = Path(directory) / "runtime"
            run.mkdir()
            code, out = self.check(run)
        self.assertEqual(0, code, out)
        self.assertIn("SKIP world-mods", out)
        self.assertIn("PASS empty-saves: 0 save file(s)", out)


if __name__ == "__main__":
    unittest.main()
