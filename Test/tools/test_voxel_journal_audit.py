import struct
import tempfile
import unittest
import zlib
from pathlib import Path
from voxel_journal_audit import audit, xxh, read


def entry(magic, side=1, reset=False):
    data = b"\x00\x01" * (side**3) if not reset else b""
    body = (
        magic
        + b"\0" * 32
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
    return body + struct.pack("<Q", xxh(body, len(body)))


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


if __name__ == "__main__":
    unittest.main()
