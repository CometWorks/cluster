"""Make a rollback copy of a stopped World Authority's cluster/voxel directory."""

import argparse
import ctypes
import hashlib
import os
import shutil
import struct
import tempfile
import zlib
from pathlib import Path

from voxel_journal_audit import MAX_BODY, RANGE_HEADER, checksum, read, string


def convert(source, target, operations):
    if source.stat().st_size > MAX_BODY + 8:
        raise ValueError("oversized entry")
    data = source.read_bytes()
    name, kind, _, payload = read(data)
    sequence = struct.unpack_from("<q", data, 28)[0]
    folder = hashlib.sha256(name.encode()).hexdigest().upper()
    if source.parent.name != folder or source.name != f"{sequence:020}.vjr":
        raise ValueError("journal path does not match storage and sequence")
    operation = data[4:20]
    if operation in operations:
        raise ValueError("duplicate operation")
    operations.add(operation)
    if kind == "resets" and not payload:
        raise ValueError(
            "legacy readers cannot apply a reset marker without its payload"
        )
    compressed = data[:4] == b"VJR3"
    if compressed:
        _, pos = string(data, 36)
        body = b"VJR1" + data[4 : pos + RANGE_HEADER.size] + payload
        data = body + checksum(body)
    target.write_bytes(data)
    saved = target.read_bytes()
    if saved != data or read(saved)[3] != payload:
        raise ValueError("copy failed verification")
    shutil.copystat(source, target)
    return compressed


def inflate(source, destination):
    if source.is_symlink():
        raise ValueError("source is a symlink")
    source = source.resolve(strict=True)
    if os.path.lexists(destination):
        raise FileExistsError(destination)
    destination = destination.resolve()
    if destination.is_relative_to(source):
        raise ValueError("destination is inside source")
    operations = set()
    converted = 0

    with tempfile.TemporaryDirectory(dir=destination.parent) as temp:
        staged = Path(temp) / "voxel"
        staged.mkdir()

        def copy(folder, output):
            nonlocal converted
            for item in folder.iterdir():
                target = output / item.name
                if item.is_symlink() or not (item.is_file() or item.is_dir()):
                    raise ValueError(f"{item}: expected regular file or directory")
                if item.is_dir():
                    target.mkdir()
                    copy(item, target)
                elif item.name.lower().endswith(".vjr"):
                    if folder.parent != source:
                        raise ValueError(f"{item}: expected one storage directory")
                    try:
                        converted += convert(item, target, operations)
                    except (ValueError, IndexError, struct.error, zlib.error) as error:
                        raise ValueError(f"{item}: {error}") from error
                else:
                    shutil.copy2(item, target)
            shutil.copystat(folder, output)

        copy(source, staged)
        if not operations and not (staged / "operations.oplog").is_file():
            raise ValueError("no journal entries or operation log found")
        # Linux renameat2 with RENAME_NOREPLACE prevents even a racing empty
        # directory from being overwritten when we publish the checked copy.
        libc = ctypes.CDLL(None, use_errno=True)
        if libc.renameat2(-100, os.fsencode(staged), -100, os.fsencode(destination), 1):
            code = ctypes.get_errno()
            raise OSError(code, os.strerror(code), destination)
    return len(operations), converted


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    args = parser.parse_args()
    try:
        count, converted = inflate(args.source, args.destination)
    except (ValueError, OSError) as error:
        parser.exit(1, f"Rollback copy failed: {error}\n")
    print(f"Verified {count} journal entries, inflated {converted} VJR3 ranges")
