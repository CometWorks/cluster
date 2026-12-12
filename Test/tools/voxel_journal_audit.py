"""Audit a stopped WA's voxel directory. Run on a copy, with libxxhash installed."""

import argparse
import ctypes
import hashlib
import json
import math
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


MAX_BODY = 64 * 1024 * 1024
RANGE_HEADER = struct.Struct("<6iBi")


def checksum(body):
    return struct.pack("<Q", xxh(body, len(body)))


def read(data):
    body = data[:-8]
    if len(body) > MAX_BODY or checksum(body) != data[-8:]:
        raise ValueError("invalid length or bad xxHash3 checksum")
    name, pos = string(body, 36)
    if (
        not name.strip()
        or not any(body[4:20])
        or struct.unpack_from("<q", body, 28)[0] < 0
    ):
        raise ValueError("invalid journal identity")
    if body[:4] == b"VJR2":
        origin, pos = string(body, pos)
        x, y, z, radius, _, _ = struct.unpack("<3df??", body[pos:])
        if (
            not origin.strip()
            or radius <= 0
            or not all(map(math.isfinite, (x, y, z, radius)))
        ):
            raise ValueError("invalid cutout")
        return name, "stubs" if origin == "~superseded" else "cutouts", None, b""
    if body[:4] not in (b"VJR1", b"VJR3"):
        raise ValueError("unknown journal format")
    *box, flags, count = RANGE_HEADER.unpack_from(body, pos)
    pos += RANGE_HEADER.size
    sides = [box[i + 3] - box[i] + 1 for i in range(3)]
    if min(sides) <= 0 or (
        count != math.prod(sides) and not (count == 0 and flags & 128)
    ):
        raise ValueError("invalid range dimensions")
    if pos + count * 2 > MAX_BODY:
        raise ValueError("oversized journal range")
    payload = body[pos:]
    if body[:4] == b"VJR3":
        if not 0 < len(payload) < count * 2:
            raise ValueError("invalid compressed range length")
        stream = zlib.decompressobj(-15)
        payload = stream.decompress(payload, count * 2 + 1)
        if not stream.eof or stream.unused_data:
            raise ValueError("truncated or trailing DEFLATE data")
    if len(payload) != 2 * count:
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
