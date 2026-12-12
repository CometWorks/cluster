import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from partition_terrain import Pair, Holder, pack, unpack, cells


class TerrainTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.paths = [Path(tmp.name) / n for n in ("a", "b")]
        self.open_pair()
        self.source = bytes([255] * 512 + [7] * 512)
        self.cut = bytearray(self.source)
        self.cut[255] = 0
        self.cut[767] = 255
        self.pair.claim("earth-1", "moon", [60] * 3, 8, "P", self.source)

    def open_pair(self):
        self.a, self.b = map(Holder, self.paths)
        self.addCleanup(self.a.db.close)
        self.addCleanup(self.b.db.close)
        self.pair = Pair(self.a, self.b)

    def install(self, owner="P"):
        return self.pair.install(owner, self.source, lambda data: data)

    def edit(self, owner="P"):
        self.pair.change(owner, "edit", source=self.source, edited=self.cut)

    def test_corner_and_empty(self):
        self.assertEqual(len(self.a.head()["area"]["cells"]), 8)
        for width in (32, 64, 128):
            self.assertEqual(len(cells([127] * 3, 3, width)), 8)
            self.assertEqual(len(cells([128] * 3, 3, width)), 1)
        for side in (1, 3, 16):
            raw = os.urandom(2 * side**3)
            edited = os.urandom(len(raw))
            self.assertEqual(unpack(raw, pack(raw, edited)), edited)
        self.install()
        self.edit()
        self.assertEqual(self.install(), self.cut)

    def test_offline_restart_transfer_and_reset(self):
        self.install()
        self.edit()
        self.pair.change("P", "pin")
        pinned = self.a.head()
        self.pair.change("P", "transfer", target=None)
        self.a.db.close()
        self.b.db.close()
        self.open_pair()
        self.assertEqual(self.install(None), self.cut)
        with self.assertRaises(ValueError):
            self.edit(None)
        self.pair.change(None, "transfer", target="Q")
        with self.assertRaises(ValueError):
            self.edit("P")
        self.install("Q")
        self.pair.change("Q", "reset", source=self.source, edited=self.source)
        self.assertEqual(self.install("Q"), self.source)
        for holder in self.pair.holders:
            with self.assertRaises(ValueError):
                holder.commit(pinned)
            self.assertEqual(
                unpack(self.source, holder.read(pinned["block"])), self.cut
            )
        self.assertEqual(self.a.head()["generation"], 3)

    def test_partial_commit_and_exact_retry(self):
        self.install()
        with patch.object(self.b, "commit", side_effect=ConnectionError):
            with self.assertRaises(ConnectionError):
                self.edit()
        self.open_pair()
        with self.assertRaisesRegex(ValueError, "disagree"):
            self.install()
        manifest = self.a.head()
        block = self.a.read(manifest["block"])
        key = self.pair.publish(manifest, block)
        self.assertEqual(self.pair.publish(manifest, block), key)
        self.assertEqual(self.install(), self.cut)
        self.assertEqual(
            self.b.db.execute("select count(*) from manifests").fetchone()[0], 2
        )

    def test_reader_or_failed_install_never_grants_write(self):
        self.install("Q")
        with self.assertRaises(ValueError):
            self.edit()
        self.install()
        with self.assertRaises(ValueError):
            self.pair.install("P", self.source, lambda data: self.cut)
        with self.assertRaises(ValueError):
            self.edit()
        with self.assertRaises(ValueError):
            self.pair.install("P", self.cut, lambda data: data)

    def test_corruption(self):
        self.install()
        self.edit()
        for holder in self.pair.holders:
            with holder.db:
                holder.db.execute("update blocks set data=?", (b"bad",))
            if holder is self.a:
                self.assertEqual(self.install(), self.cut)
            else:
                with self.assertRaisesRegex(ValueError, "corrupt terrain"):
                    self.install()
        with self.a.db:
            self.a.db.execute("update manifests set body=?", (b"bad",))
        with self.assertRaisesRegex(ValueError, "Corrupt manifest"):
            self.install()


if __name__ == "__main__":
    unittest.main()
