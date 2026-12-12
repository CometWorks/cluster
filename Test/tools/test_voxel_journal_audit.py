import hashlib
import struct
import tempfile
import unittest
import zlib
from pathlib import Path
from voxel_journal_audit import audit, checksum, read
from voxel_journal_inflate import inflate


def entry(magic, side=1, reset=False, sequence=1):
    data = b"\x00\x01" * (side**3) if not reset else b""
    body = (
        magic
        + struct.pack("<QQqq", sequence, 1, 7, sequence)
        + b"\x04Moon"
        + struct.pack(
            "<6iBi",
            0,
            0,
            0,
            side - 1,
            side - 1,
            side - 1,
            131 if reset else 3,
            len(data) // 2,
        )
    )
    body += zlib.compress(data, wbits=-15) if magic == b"VJR3" else data
    return body + checksum(body)


class JournalAudit(unittest.TestCase):
    def test_mixed_versions(self):
        with tempfile.TemporaryDirectory() as root:
            folder = Path(root) / "map"
            folder.mkdir()
            for i, data in enumerate(
                (
                    entry(b"VJR1", 4),
                    entry(b"VJR3", 4),
                    entry(b"VJR1", 8, True),
                    entry(b"VJR1", 9),
                )
            ):
                (folder / f"{i}.vjr").write_bytes(data)
            row = audit(Path(root), 0)["Moon"]
            self.assertEqual(
                (
                    row["entries"],
                    row["repeats"],
                    row["resets"],
                    row["coveredWithin256"],
                ),
                (4, 1, 1, 2),
            )

    def test_checksum(self):
        with self.assertRaises(ValueError):
            read(entry(b"VJR1")[:-1])


class Rollback(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.source = Path(temp.name) / "voxel"
        self.source.mkdir(mode=0o700)
        self.dest = self.source.with_name("rollback")
        self.storage = Path(hashlib.sha256(b"Moon").hexdigest().upper())
        (self.source / self.storage).mkdir(parents=True)
        self.first = self.storage / f"{1:020}.vjr"

    def test_round_trip(self):
        header = b"VJR2" + struct.pack("<QQqq", 3, 1, 7, 3) + b"\x04Moon\x0b~superseded"
        stub = header + struct.pack("<3df??", 1e9, 1e9, 1e9, 1, False, False)
        files = {
            self.first: entry(b"VJR3", 32),
            self.storage / f"{2:020}.vjr": entry(b"VJR1", 1, sequence=2),
            self.storage / f"{3:020}.vjr": stub + checksum(stub),
            self.storage / f"{4:020}.vjr": entry(b"VJR3", 8, sequence=4),
            Path("operations.oplog"): b"retained operation ids",
        }
        for path, data in files.items():
            (self.source / path).write_bytes(data)
        self.assertEqual(inflate(self.source, self.dest), (4, 2))
        self.assertEqual(self.dest.stat().st_mode, self.source.stat().st_mode)
        plain = dict(files)
        plain[self.first] = entry(b"VJR1", 32)
        plain[self.storage / f"{4:020}.vjr"] = entry(b"VJR1", 8, sequence=4)
        for path, data in files.items():
            self.assertEqual((self.source / path).read_bytes(), data)
            self.assertEqual((self.dest / path).read_bytes(), plain[path])
            self.assertEqual(
                (self.dest / path).stat().st_mtime_ns,
                (self.source / path).stat().st_mtime_ns,
            )

    def test_reject_invalid_entries(self):
        data = entry(b"VJR3", 8)
        body = data[:-8]
        for damaged in (
            body[:70] + zlib.compress(b"x" * 2048, wbits=-15),
            body + b"trailing",
            body[:-1],
            b"VJR9" + body[4:],
            body[:41] + struct.pack("<i", 1) + body[45:],
        ):
            self.rejected(damaged + checksum(damaged))
        self.rejected(data[:-1])
        self.rejected(entry(b"VJR1", 8, True))
        self.rejected(entry(b"VJR1", sequence=2))

    def test_duplicates_and_partial_output(self):
        data = entry(b"VJR3", 8)
        (self.source / self.first).write_bytes(data)
        duplicate = data[:28] + struct.pack("<q", 2) + data[36:-8]
        second = self.source / self.storage / f"{2:020}.vjr"
        second.write_bytes(duplicate + checksum(duplicate))
        with self.assertRaisesRegex(ValueError, "duplicate operation"):
            inflate(self.source, self.dest)
        self.assertEqual(list(self.source.parent.iterdir()), [self.source])

    def rejected(self, data):
        (self.source / self.first).write_bytes(data)
        with self.assertRaises(ValueError):
            inflate(self.source, self.dest)
        self.assertFalse(self.dest.exists())
        self.assertEqual((self.source / self.first).read_bytes(), data)

    def test_no_overwrite_or_links(self):
        (self.source / self.first).write_bytes(entry(b"VJR3", 8))
        for destination in (self.source, self.source / self.storage):
            with self.assertRaises(FileExistsError):
                inflate(self.source, destination)
        with self.assertRaises(ValueError):
            inflate(self.source, self.source / "nested")
        (self.source / "other").symlink_to(self.source / self.first)
        with self.assertRaises(ValueError):
            inflate(self.source, self.dest)
        self.assertFalse(self.dest.exists())


if __name__ == "__main__":
    unittest.main()
