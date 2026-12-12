"""Audit a stopped WA's voxel directory. Run on a copy, with libxxhash installed."""

import argparse
import ctypes
import hashlib
import json
import struct
import time
import zlib
from collections import Counter, defaultdict, deque
from pathlib import Path

xxh = ctypes.CDLL("libxxhash.so.0").XXH3_64bits
xxh.argtypes = [ctypes.c_char_p, ctypes.c_size_t]
xxh.restype = ctypes.c_uint64


def string(data, pos):
    size = 0
    for shift in range(0, 35, 7):
        byte = data[pos]
        size |= (byte & 127) << shift
        pos += 1
        if byte < 128:
            end = pos + size
            if end > len(data):
                raise ValueError("short string")
            return data[pos:end].decode(), end
    raise ValueError("invalid string length")


def read(data):
    body = data[:-8]
    if xxh(body, len(body)) != int.from_bytes(data[-8:], "little"):
        raise ValueError("bad xxHash3 checksum")
    name, pos = string(body, 36)
    if body[:4] == b"VJR2":
        origin, _ = string(body, pos)
        return name, "stubs" if origin == "~superseded" else "cutouts", None, b""
    if body[:4] not in (b"VJR1", b"VJR3"):
        raise ValueError("unknown journal format")
    *box, flags, count = struct.unpack_from("<6iBi", body, pos)
    payload = body[pos + 29 :]
    if body[:4] == b"VJR3":
        payload = zlib.decompress(payload, -15)
    if len(payload) != 2 * count or (not count and not flags & 128):
        raise ValueError("bad range length")
    return name, "resets" if flags & 128 else "ranges", tuple(box), payload


def contains(outer, inner):
    return all(outer[i] <= inner[i] and outer[i + 3] >= inner[i + 3] for i in range(3))


def audit(root, now):
    rows = defaultdict(Counter)
    # Match the bounded append scan. Walk backward so each window holds later writes.
    for folder in sorted(root.iterdir()):
        later = deque(maxlen=256)
        seen = set()
        for file in sorted(folder.glob("*.vjr"), reverse=True):
            data = file.read_bytes()
            try:
                name, kind, box, payload = read(data)
            except Exception as error:
                raise ValueError(f"{file}: {error}") from error
            row = rows[name]
            row.update(
                entries=1,
                diskBytes=len(data),
                payloadBytes=len(payload),
                deflatedPayloadBytes=(
                    len(zlib.compress(payload, 1, wbits=-15)) if payload else 0
                ),
            )
            row[kind] += 1
            row["oldestSeconds"] = max(
                row["oldestSeconds"], int(now - file.stat().st_mtime)
            )
            if kind == "ranges":
                key = (box, hashlib.sha256(payload).digest())
                if key in seen:
                    row["repeats"] += 1
                    row["repeatBytes"] += len(payload)
                seen.add(key)
                if any(b and contains(b, box) for b in later):
                    row["coveredWithin256"] += 1
            later.append(box)
    return dict(rows)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    result = audit(parser.parse_args().root, time.time())
    total = Counter()
    for row in result.values():
        total.update(row)
    total["oldestSeconds"] = max(
        (r["oldestSeconds"] for r in result.values()), default=0
    )
    print(json.dumps(dict(total=total, storages=result), indent=2))
