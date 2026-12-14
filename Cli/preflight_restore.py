#!/usr/bin/env python3
"""SE-2299: checks one host's managed run root before a keep-world deploy or restore.

Run it on each host, for example over ssh: ``python3 <package>/cli/preflight_restore.py --run-root <runRoot>``.
It prints one ``PASS``/``FAIL``/``SKIP`` line per check and exits 1 if any check failed.

- ``world-mods``: every mod of the world is in each node slot's ``data/Mods/<id>.sbm``. A node never downloads
  world mods (LocalWorldModsPatch), so a missing folder fails its load ("N of N mod folder(s) missing").
- ``empty-saves``: no partition save file on this host is shorter than a valid one. Live had partitions whose only
  save was 0 bytes on both holders after a host crash; after a restore no node can recover them.
"""
from __future__ import annotations

import argparse
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

#: PartitionSaveFile: a 100-byte header and a 16-byte trailer around the body; anything shorter is not a save.
MIN_SAVE_BYTES = 116


def world_mods(world: Path) -> list[str]:
    """The world's mod ids, from its checkpoint."""
    root = ET.parse(world / "Sandbox.sbc").getroot()
    return [item.findtext("PublishedFileId", "0") for item in root.iterfind("Mods/ModItem")]


def slot_data(run_root: Path) -> list[Path]:
    return sorted(path for path in run_root.glob("nodes/*/data") if path.is_dir())


def check_world_mods(run_root: Path, world: Path) -> tuple[str, str]:
    if not (world / "Sandbox.sbc").is_file():
        return "SKIP", f"no world checkpoint at {world / 'Sandbox.sbc'}"
    mods = world_mods(world)
    slots = slot_data(run_root)
    if not mods or not slots:
        return "SKIP", f"{len(mods)} world mod(s), {len(slots)} node slot(s) with data"
    missing = []
    for data in slots:
        for mod in mods:
            folder = data / "Mods" / f"{mod}.sbm"
            if not folder.is_dir() or not any(folder.iterdir()):
                missing.append(str(folder))
    if missing:
        return "FAIL", f"{len(missing)} mod folder(s) missing or empty: " + ", ".join(missing[:10])
    return "PASS", f"{len(mods)} world mod(s) in each of {len(slots)} node slot(s)"


def check_empty_saves(run_root: Path) -> tuple[str, str]:
    files = [path for data in slot_data(run_root) for path in (data / "cluster" / "saves").glob("*/*.mps")]
    short = sorted(str(path) for path in files if path.stat().st_size < MIN_SAVE_BYTES)
    if short:
        return "FAIL", f"{len(short)} of {len(files)} save file(s) shorter than a valid save: " + ", ".join(short[:10])
    return "PASS", f"{len(files)} save file(s), none shorter than {MIN_SAVE_BYTES} bytes"


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n", 1)[0])
    parser.add_argument("--run-root", type=Path, required=True, help="the host's managed run root")
    parser.add_argument("--world", type=Path, help="the world folder (default: <run root>/world)")
    args = parser.parse_args(argv)
    if not args.run_root.is_dir():
        print(f"FAIL run-root: {args.run_root} is not a folder")
        return 1
    world = args.world or args.run_root / "world"
    failed = False
    for name, (verdict, detail) in (
        ("world-mods", check_world_mods(args.run_root, world)),
        ("empty-saves", check_empty_saves(args.run_root)),
    ):
        print(f"{verdict} {name}: {detail}")
        failed |= verdict == "FAIL"
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
