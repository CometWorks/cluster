#!/usr/bin/env python3
"""SE-2611: copy the current save of every live partition out of a Quasar cluster backup, read only.

A Quasar backup (Quasar/Services/ClusterBackupStore.cs) is a tar kept as a skeleton plus content objects. The skeleton
is a gzip stream of records: kind 1 = raw bytes (int64 length + data), kind 2 = an object (32-byte SHA-256 + int64
length) whose bytes are <store>/.objects/<sha[:2]>/<sha>, or <sha>.gz when stored compressed. Concatenated they are
the tar. This reads the skeleton and the registry.db from the backup, picks the current save of each live partition
(owned by a node: its newest save of the current generation; offline: the save its OfflinePartitions row names) and
copies only those objects. Nothing is written on the backup host, and rsync is all it runs there, so the login can be
a read-only rsync jail (`command="rrsync -ro <root>"` in authorized_keys, with --root "").

usage: fetch_backup.py [--host cluster@polaris] [--root quasar-1191] [--store PATH] [--backup ID] [--plugins] [--mods DIR] [--runtime PATH] OUT
  OUT/saves/P-<id>.mps   the saves, one per live partition
  OUT/Sandbox_config.sbc the world's config (its <Mods> list)
  OUT/cluster-config.json the cluster's runtime config document (`cluster config`), as the nodes ran with it
  OUT/world-state.xml    the world's identities (all the nodes' world saves know), NPC identities and factions
  OUT/partitions.tsv     partition, online|offline, size, path in the backup
  OUT/backup.json        the backup's manifest
  OUT/plugins/<id>/      with --plugins: the local plugins a live node runs on top of the cluster package, Quasar and
                         the hub (Octahedron, Hangar, Impostors, ...), copied from its config/Local; backups hold none
  DIR/<id>.sbm           with --mods: a mirror of that node's world mods (data/Mods), kept between runs so only
                         updated mods are copied again
"""

from __future__ import annotations

import argparse
import gzip
import json
import re
import shutil
import sqlite3
import struct
import subprocess
from datetime import datetime, timezone
from pathlib import Path

# The live cluster's backup store and runtime, relative to its Quasar folder.
DEFAULT_STORE = "Backups/Clusters/17D9EEA4BCBDBED227C27E6278EF2B62B399E57CD966DAEB40A98F7B87F0623B"
# A keep-world deploy converts the runtime into a new folder; the node whose plugins changed last is the live one.
LIVE_RUNTIME = "LocalHost/state/conversions/*/runtime"

# A node's config/Local folders the test cluster gets elsewhere: the package (ClusterNode, Concealment, WorldAuthority),
# the hub (the compat plugins, Bugfixes, Performance) or nothing because they only make sense under Quasar.
NOT_COPIED = {
    "ClusterNode",
    "Concealment",
    "WorldAuthority",
    "DirectTransport",
    "dotnet-compat",
    "linux-compat",
    "error-reporting",
    "quasar-agent",
    "bugfixes",
    "454B0F55-C727-4DAB-B1A9-5AE6050A0932",
}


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
        paths = [loc[loc.index("runtime/") :] for loc in best.get(partition, (0, []))[1]]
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
    parser.add_argument("--host", default="cluster@polaris", help="ssh destination (user@host or a Host alias)")
    parser.add_argument(
        "--root", default="quasar-1191", help='the Quasar folder on the host; "" when the login is an rrsync jail there'
    )
    parser.add_argument("--store", default=DEFAULT_STORE, help="the cluster's backup store, relative to --root")
    parser.add_argument("--backup", help="backup id (default: the newest finished one)")
    parser.add_argument(
        "--plugins", action="store_true", help="copy the local plugins of the live node updated last to OUT/plugins"
    )
    parser.add_argument("--mods", type=Path, help="mirror the live node's world mods (data/Mods) into this folder")
    parser.add_argument("--runtime", default=LIVE_RUNTIME, help="the live cluster's runtime folder, relative to --root")
    args = parser.parse_args()
    out: Path = args.out.resolve()
    work = out / "work"
    if out.exists():
        shutil.rmtree(out)
    (work / "store").mkdir(parents=True)

    def remote(path: str) -> str:
        return f"{args.host}:" + (f"{args.root}/{path}" if args.root else path)

    def newest(pattern: str, directories: bool = False) -> str:
        """The path (relative to --root) of the most recently modified match of a glob, by rsync's listing."""
        listed = subprocess.run(
            ["rsync", "--list-only", "-R", *(["-d"] if directories else []), remote(pattern)],
            check=True,
            capture_output=True,
            text=True,
        ).stdout
        rows = [line.split(None, 4) for line in listed.splitlines()]
        stem = pattern.rsplit("/", 1)[-1]
        path = max((row[2] + " " + row[3], row[4]) for row in rows if len(row) == 5 and row[4].endswith(stem))[1]
        return path[len(args.root) + 1 :] if args.root else path

    # backup.json is written when a backup is complete, so the newest one names the newest finished backup.
    backup = args.backup or newest(f"{args.store}/*/backup.json").split("/")[-2]
    print(f"[fetch] backup {backup} on {args.host}")
    subprocess.run(["rsync", "-a", remote(f"{args.store}/{backup}/"), str(work / "backup")], check=True)
    skeleton = next((work / "backup").glob("*.tar.skeleton"))

    def fetch(shas: list[str]) -> None:
        listing = work / "objects.txt"
        listing.write_text("".join(f".objects/{s[:2]}/{s}\n.objects/{s[:2]}/{s}.gz\n" for s in shas))
        subprocess.run(
            [
                "rsync",
                "-a",
                "--ignore-missing-args",
                f"--files-from={listing}",
                remote(f"{args.store}/"),
                str(work / "store"),
            ],
            check=True,
        )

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
    with sqlite3.connect(work / "registry.db") as db:
        row = db.execute("select cast(v as text) from state where k='HandoverConfig'").fetchone()
    (out / "cluster-config.json").write_text(row[0] if row else "{}")

    # The test world needs live's identities and factions: a block keeps its owner only if the node knows the identity
    # (MyCubeBlock.InitOwnership), a grid stays NPC-spawned only if an NPC identity built one of its blocks
    # (MyCubeGrid.Init), and Octahedron keeps the owners of a station's computerless blocks only for the stations of the
    # OCT faction (StationDeployment). Each node's world save holds the identities it knows; the union is all of them.
    # The factions are the newest save's.
    worlds = [path for path in index if re.fullmatch(r"runtime/nodes/[^/]+/data/Saves/[^/]+/Sandbox\.sbc", path)]
    fetch([index[path][1] for path in worlds if index[path][1]])
    identities: dict[str, str] = {}
    npcs: set[str] = set()
    factions = (datetime.min.replace(tzinfo=timezone.utc), "")
    for path in worlds:
        text = read(index[path][1], index[path][2]).decode("utf-8-sig")
        for element in re.findall(r"<MyObjectBuilder_Identity>.*?</MyObjectBuilder_Identity>", text, re.S):
            identities[re.search(r"<IdentityId>(-?\d+)</IdentityId>", element).group(1)] = element
        if listed := re.search(r"<NonPlayerIdentities>(.*?)</NonPlayerIdentities>", text, re.S):
            npcs.update(re.findall(r"<long>(-?\d+)</long>", listed.group(1)))
        saved = datetime.fromisoformat(re.search(r"<LastSaveTime>([^<]+)</LastSaveTime>", text).group(1))
        if saved > factions[0] and (element := re.search(r"^  <Factions>.*?^  </Factions>", text, re.S | re.M)):
            factions = (saved, element.group(0))
    (out / "world-state.xml").write_text(
        "<World>\n<Identities>\n"
        + "\n".join(identities.values())
        + "\n</Identities>\n<NonPlayerIdentities>\n"
        + "".join(f"<long>{npc}</long>\n" for npc in sorted(npcs))
        + "</NonPlayerIdentities>\n"
        + factions[1]
        + "\n</World>\n"
    )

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
    local = newest(f"{args.runtime}/nodes/*/config/Local", directories=True) if args.plugins or args.mods else None
    if args.plugins:
        excludes = [f"--exclude=/{name}" for name in sorted(NOT_COPIED)]
        subprocess.run(
            ["rsync", "-a", "--exclude=/.*", *excludes, remote(f"{local}/"), str(out / "plugins")], check=True
        )
        print(f"[fetch] node plugins from {local}: {', '.join(sorted(p.name for p in (out / 'plugins').iterdir()))}")
    if args.mods:
        node = local[: -len("/config/Local")]
        subprocess.run(["rsync", "-a", "--delete", remote(f"{node}/data/Mods/"), str(args.mods)], check=True)
        print(f"[fetch] {len(list(args.mods.glob('*.sbm')))} world mods mirrored from {node}/data/Mods")
    shutil.rmtree(work)
    online = sum(1 for row in saves if row[1] == "online")
    print(
        f"[fetch] {len(identities)} identities ({len(npcs)} NPCs) from {len(worlds)} node world saves, factions of {factions[0]}"
    )
    print(f"[fetch] {len(saves)} partition saves ({online} online, {len(saves) - online} offline) in {out / 'saves'}")


if __name__ == "__main__":
    main()
