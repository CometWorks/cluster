"""Count intersected ownership cells in an offline copy of a voxel journal."""

from collections import Counter
import hashlib
from itertools import product
import json
from pathlib import Path
import sys
from voxel_journal_audit import read


def measure(root):
    widths = (32, 64, 128)
    keys = {w: set() for w in widths}
    hist = {w: Counter() for w in widths}
    kinds = Counter()
    sha = hashlib.sha256()
    size = 0
    for path in sorted(root.glob("*/*.vjr")):
        data = path.read_bytes()
        name, kind, box, _ = read(data)
        kinds[kind] += 1
        size += len(data)
        sha.update(hashlib.sha256(data).digest())
        if box is None:
            continue
        for width in widths:
            axes = [
                range(lo // width, hi // width + 1) for lo, hi in zip(box[:3], box[3:])
            ]
            hits = list(product(*axes))
            keys[width].update((name, *cell) for cell in hits)
            hist[width][len(hits)] += 1
    if not kinds:
        raise ValueError("No journal records")
    return dict(
        sha256OfDigests=sha.hexdigest(),
        bytes=size,
        kinds=kinds,
        widths={
            w: dict(
                distinct=len(keys[w]),
                multi=sum(v for k, v in hist[w].items() if k > 1),
                references=sum(k * v for k, v in hist[w].items()),
                histogram=hist[w],
            )
            for w in widths
        },
    )


if __name__ == "__main__":
    print(json.dumps(measure(Path(sys.argv[1])), indent=2))
