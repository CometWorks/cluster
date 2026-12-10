#!/usr/bin/env python3
"""SE-2611: copy the current save of every live partition out of a Quasar cluster backup, read only.

A Quasar backup (Quasar/Services/ClusterBackupStore.cs) is a tar kept as a skeleton plus content objects. The skeleton
is a gzip stream of records: kind 1 = raw bytes (int64 length + data), kind 2 = an object (32-byte SHA-256 + int64
length) whose bytes are <store>/.objects/<sha[:2]>/<sha>, or <sha>.gz when stored compressed. Concatenated they are
the tar. This reads the skeleton and the registry.db from the backup, picks the current save of each live partition
(owned by a node: its newest save of the current generation; offline: the save its OfflinePartitions row names) and
copies only those objects. Nothing is written on the backup host.

usage: fetch_backup.py [--host cluster@polaris] [--store PATH] [--backup ID] OUT
  OUT/saves/P-<id>.mps   the saves, one per live partition
  OUT/Sandbox_config.sbc the world's config (its <Mods> list)
  OUT/partitions.tsv     partition, online|offline, size, path in the backup
  OUT/backup.json        the backup's manifest
"""
from __future__ import annotations

import argparse
import gzip
import json
import shutil
import sqlite3
import struct
import subprocess
from pathlib import Path

DEFAULT_STORE = "quasar-1191/Backups/Clusters/17D9EEA4BCBDBED227C27E6278EF2B62B399E57CD966DAEB40A98F7B87F0623B"


def segments(skeleton: Path):
    with gzip.open(skeleton, "rb") as stream:
        while kind := stream.read(1):
            if kind[0] == 1:
                (length,) = struct.unpack("<q", stream.read(8))
                yield "raw", stream.read(length), length
            elif kind[0] == 2:
                sha = stream.read(32).hex()
                (length,) = struct.unpack("<q", stream.read(8))
                yield "obj", sha, length
            else:
                raise ValueError("invalid backup skeleton")


def members(skeleton: Path):
    """(path, size, sha or None, inline bytes or None) for each regular file of the tar."""
    buffer = bytearray()
    held = None
    records = segments(skeleton)
    pending_name = None

    def fill(count: int) -> None:
        nonlocal held
        while len(buffer) < count and held is None:
            record = next(records, None)
            if record is None:
                return
            if record[0] == "obj":
                held = record
                return
            buffer.extend(record[1])

    while True:
        fill(512)
        if len(buffer) < 512:
            return
        header = bytes(buffer[:512])
        del buffer[:512]
        if header == bytes(512):
            continue
        name = header[0:100].rstrip(b"\0").decode()
        prefix = header[345:500].rstrip(b"\0").decode()
        field = header[124:136]
        size = int.from_bytes(field[1:], "big") if field[0] & 0x80 else int(field.rstrip(b"\0 ").decode() or "0", 8)
        kind = header[156:157]
        padded = (size + 511) // 512 * 512
        sha, inline = None, b""
        if size:
            fill(padded)
            if len(buffer) >= padded:
                inline = bytes(buffer[:size])
                del buffer[:padded]
            elif held is not None and not buffer:
                sha, length = held[1], held[2]
                held = None
                if length != size:
                    raise ValueError(f"object of {length} bytes for a {size}-byte member {name}")
                fill(padded - size)
                del buffer[: padded - size]
                inline = None
            else:
                raise ValueError(f"unexpected skeleton layout at {name}")
        if kind in (b"x", b"g"):  # pax header: a long path for the next member
            for record in inline.split(b"\n"):
                if b" path=" in record:
                    pending_name = record.split(b"path=", 1)[1].decode()
            continue
        if kind == b"L":  # GNU long name
            pending_name = inline.rstrip(b"\0").decode()
            continue
        path = pending_name or (f"{prefix}/{name}" if prefix else name)
        pending_name = None
        if kind in (b"0", b"\0"):
            yield path, size, sha, inline


def current_saves(registry: Path, index: dict[str, tuple]) -> list[tuple[int, str, str]]:
    """(partition, online|offline, backup path) of the current save of every live partition."""
    db = sqlite3.connect(registry)
    wanted: dict[int, tuple[str, int, int | None]] = {}
    for (value,) in db.execute("select v from Partitions"):
        row = json.loads(value)
        if row.get("Node"):
            wanted[row["Partition"]] = ("online", row["Generation"], None)
    (offline,) = db.execute("select v from state where k='OfflinePartitions'").fetchone()
    for row in json.loads(offline).values():
        wanted[row["Partition"]] = ("offline", row["Save"]["Generation"], row["Save"]["Sequence"])
    best: dict[int, tuple[int, list[str]]] = {}
    for (value,) in db.execute("select v from Saves"):
        row = json.loads(value)
        save = row["SaveId"]
        partition = save["Partition"]
        if partition not in wanted:
            continue
        _, generation, sequence = wanted[partition]
        if save["Generation"] != generation or sequence not in (None, save["Sequence"]):
            continue
        if partition not in best or best[partition][0] < save["Sequence"]:
            best[partition] = (save["Sequence"], row["Locations"])
    found, missing = [], []
    for partition in sorted(wanted):
        paths = [loc[loc.index("runtime/"):] for loc in best.get(partition, (0, []))[1]]
        path = next((p for p in paths if p in index), None)
        if path is None:
            missing.append(partition)
        else:
            found.append((partition, wanted[partition][0], path))
    if missing:
        print(f"[fetch] {len(missing)} live partitions have no save in the backup: {missing[:20]}")
    return found


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("out", type=Path)
    parser.add_argument("--host", default="cluster@polaris")
    parser.add_argument("--store", default=DEFAULT_STORE, help="the cluster's backup store, relative to the host's home")
    parser.add_argument("--backup", help="backup id (default: the newest)")
    args = parser.parse_args()
    out: Path = args.out.resolve()
    work = out / "work"
    if out.exists():
        shutil.rmtree(out)
    (work / "store").mkdir(parents=True)

    def ssh(command: str) -> str:
        return subprocess.run(["ssh", "-o", "BatchMode=yes", args.host, command], check=True,
                              capture_output=True, text=True).stdout

    backup = args.backup or ssh(f"cd {args.store} && ls -td */ | head -1").strip().rstrip("/")
    print(f"[fetch] backup {backup} on {args.host}")
    subprocess.run(["rsync", "-a", f"{args.host}:{args.store}/{backup}/", str(work / "backup")], check=True)
    skeleton = next((work / "backup").glob("*.tar.skeleton"))

    def fetch(shas: list[str]) -> None:
        listing = work / "objects.txt"
        listing.write_text("".join(f".objects/{s[:2]}/{s}\n.objects/{s[:2]}/{s}.gz\n" for s in shas))
        subprocess.run(["rsync", "-a", "--ignore-missing-args", f"--files-from={listing}",
                        f"{args.host}:{args.store}/", str(work / "store")], check=True)

    def read(sha: str | None, inline: bytes | None) -> bytes:
        if sha is None:
            return inline
        plain = work / "store/.objects" / sha[:2] / sha
        return plain.read_bytes() if plain.exists() else gzip.decompress(plain.with_name(sha + ".gz").read_bytes())

    index = {path: (size, sha, inline if sha is None else None) for path, size, sha, inline in members(skeleton)}
    registry = next(path for path in index if path.endswith("gateway/registry/registry.db"))
    config = next(path for path in sorted(index) if path.endswith("/data/premade-world/Sandbox_config.sbc"))
    fetch([index[p][1] for p in (registry, config) if index[p][1]])
    (work / "registry.db").write_bytes(read(index[registry][1], index[registry][2]))
    (out / "Sandbox_config.sbc").write_bytes(read(index[config][1], index[config][2]))

    saves = current_saves(work / "registry.db", index)
    fetch([index[path][1] for _, _, path in saves if index[path][1]])
    (out / "saves").mkdir()
    rows = []
    for partition, kind, path in saves:
        size, sha, inline = index[path]
        (out / "saves" / f"P-{partition:016X}.mps").write_bytes(read(sha, inline))
        rows.append(f"{partition}\t{kind}\t{size}\t{path}\n")
    (out / "partitions.tsv").write_text("".join(rows))
    shutil.copy2(work / "backup/backup.json", out / "backup.json")
    shutil.rmtree(work)
    online = sum(1 for row in saves if row[1] == "online")
    print(f"[fetch] {len(saves)} partition saves ({online} online, {len(saves) - online} offline) in {out / 'saves'}")


if __name__ == "__main__":
    main()
