#!/usr/bin/env python3
"""Diagnostic for the T2 runner (SE-1846): compare the probe grids saved before a standalone
reload (roundtrip-a.xml) with the same grids right after they were created again
(roundtrip-b.xml) and after the updates since (roundtrip-c.xml). Prints the leaf fields that
differ, keyed by entity id like the handover gate.

    uv run python mod_t2_roundtrip.py RESULTS/T2-<id> [FIELD-SUBSTRING ...]

The runner writes the three files when MOD_T2_ROUNDTRIP is set. A field that differs here too
changes on any standalone reload, so a handover gate residual on it is not a transfer loss.
"""

import sys
import xml.etree.ElementTree as ET
from pathlib import Path

XSI = "{http://www.w3.org/2001/XMLSchema-instance}type"
NOISE = (
    "PositionAndOrientation",
    "LinearVelocity",
    "AngularVelocity",
    "/Position/",
    "/Orientation",
)


def flatten(path):
    out = {}

    def walk(node, prefix):
        tag = node.tag.split("}")[-1]
        kind = node.get(XSI)
        ident = node.findtext("EntityId")
        name = tag + (f"[{kind}]" if kind else "") + (f"#{ident}" if ident else "")
        here = f"{prefix}/{name}"
        children = list(node)
        if not children:
            out[here] = (node.text or "").strip()
            for k, v in node.attrib.items():
                out[f"{here}/@{k}"] = v
            return
        seen = {}
        for child in children:
            key = child.tag
            seen[key] = seen.get(key, 0) + 1
            walk(
                child,
                (
                    here
                    if seen[key] == 1 or child.findtext("EntityId")
                    else f"{here}[{seen[key]}]"
                ),
            )

    walk(ET.parse(path).getroot(), "")
    return out


def main():
    folder = Path(sys.argv[1])
    wanted = sys.argv[2:]
    a = flatten(folder / "roundtrip-a.xml")
    for later in ("roundtrip-b.xml", "roundtrip-c.xml"):
        if not (folder / later).exists():
            continue
        b = flatten(folder / later)
        diffs = []
        for key in sorted(set(a) | set(b)):
            if a.get(key) == b.get(key) or any(n in key for n in NOISE):
                continue
            if wanted and not any(w in key for w in wanted):
                continue
            diffs.append(
                f"  {key}: {a.get(key, '<absent>')} != {b.get(key, '<absent>')}"
            )
        print(f"{later}: {len(diffs)} differences")
        print("\n".join(diffs[:60]))


if __name__ == "__main__":
    main()
