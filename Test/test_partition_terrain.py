import io
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from partition_terrain import Pair, Holder, Peer, pack, unpack, cells, digest, encode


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

    def test_holder_process_stops_at_publication_boundaries(self):
        # The holder exits without unwinding SQLite's connection or replying.
        program = """
import os, sys
from partition_terrain import Holder, serve
write = Holder.commit
def interrupt(self, manifest, block):
    if sys.argv[2] == "after":
        write(self, manifest, block)
    os._exit(77)
Holder.commit = interrupt
serve(sys.argv[1])
"""
        self.install()
        command = dict(
            self.a.head(),
            op="edit",
            parent=digest(encode(self.a.head())),
            revision=1,
            samples=digest(self.cut),
            block=digest(pack(self.source, self.cut)),
        )
        payload = pack(self.source, self.cut)
        for index, edge in ((0, "before"), (0, "after"), (1, "before"), (1, "after")):
            with self.subTest(index=index, edge=edge):
                with subprocess.Popen(
                    [sys.executable, "-c", program, str(self.paths[index]), edge],
                    cwd=Path(__file__).parent,
                    stdin=subprocess.PIPE,
                    bufsize=0,
                    stdout=subprocess.PIPE,
                ) as proc:
                    with io.BufferedRWPair(proc.stdout, proc.stdin) as pipe:
                        holders = [self.a, self.b]
                        holders[index] = Peer(pipe)
                        interrupted = Pair(*holders)
                        with self.assertRaises(ConnectionError):
                            interrupted.publish(command, payload)
                        self.assertIsNone(interrupted.current)
                        self.assertEqual(proc.wait(timeout=5), 77)
                self.a.db.close()
                self.b.db.close()
                self.open_pair()
                if index == 0 and edge == "before":
                    self.assertEqual(self.install(), self.source)
                elif index == 1 and edge == "after":
                    self.assertEqual(self.install(), self.cut)
                else:
                    with self.assertRaisesRegex(ValueError, "disagree"):
                        self.install()
        self.pair.publish(command, payload)
        for holder in self.pair.holders:
            self.assertEqual(
                holder.db.execute("select count(*) from manifests").fetchone()[0], 2
            )

    def test_conflicting_retry_cannot_fork_lagging_holder(self):
        self.install()
        stale = Pair(self.b, self.a)
        parent = stale.recover()
        with patch.object(self.b, "commit", side_effect=ConnectionError):
            with self.assertRaises(ConnectionError):
                self.edit()
        pending = self.a.head()
        with self.assertRaises(ValueError):
            stale.change("P", "pin")
        self.assertEqual(self.b.head(), parent)
        self.assertIsNone(stale.current)
        stale.publish(pending, self.a.read(pending["block"]))
        self.assertEqual(self.install(), self.cut)

    def test_successor_cannot_skip_partial_commit(self):
        self.install()
        with patch.object(self.b, "commit", side_effect=ConnectionError):
            with self.assertRaises(ConnectionError):
                self.edit()
        pending = self.a.head()
        successor = dict(pending, op="pin", revision=2, parent=digest(encode(pending)))
        with self.assertRaises(ValueError):
            self.pair.publish(successor)
        self.assertEqual(self.a.head(), pending)
        self.pair.publish(pending, self.a.read(pending["block"]))
        self.pair.publish(successor)
        self.assertEqual(self.install(), self.cut)

    def test_retry_requires_identical_manifest_and_valid_block(self):
        claim = self.a.head()
        with self.assertRaises(ValueError):
            self.a.commit(dict(claim, revision=0.0))
        with self.assertRaises(ValueError):
            self.pair.publish(claim, b"wrong")
        self.assertEqual(self.install(), self.source)

    def test_pin_retry_repairs_damaged_block_and_survives_reset(self):
        self.install()
        self.edit()
        with self.b.db:
            self.b.db.execute(
                "update blocks set data=? where hash=?",
                (b"bad", self.a.head()["block"]),
            )
        with self.assertRaisesRegex(ValueError, "corrupt terrain"):
            self.pair.change("P", "pin")
        with self.assertRaisesRegex(ValueError, "disagree"):
            self.pair.recover()
        pin = self.a.head()
        key = self.pair.publish(pin, self.a.read(pin["block"]))
        self.install()
        self.pair.change("P", "reset", source=self.source, edited=self.source)
        self.a.db.close()
        self.b.db.close()
        self.open_pair()
        self.assertEqual(self.install(), self.source)
        for holder in self.pair.holders:
            row = holder.db.execute(
                "select body from manifests where hash=?", (key,)
            ).fetchone()
            self.assertEqual(row, (encode(pin),))
            self.assertEqual(unpack(self.source, holder.read(pin["block"])), self.cut)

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
