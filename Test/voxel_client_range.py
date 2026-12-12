"""Opt-in client leg of bench_voxel_eviction. All offsets are from the rock center."""

import math
import os
import re
from pathlib import Path
from unittest.mock import patch

from bench_t0367 import NODES, asteroid, node, point, poll, require
from scenarios_core import CLIENT_ID, _client_partition, _partitions

# Octahedron's world settings. Cluster-Simple uses a shorter view distance.
VIEW = 15000
SYNC = 3000
CASES = (
    ((3050, 0, 0), True),
    ((8720, 0, 0), False),  # the nearest face of the 256 m rock is still inside
    ((8600, 0, 0), True),
    ((8000, 8000, 0), True),  # inside the cube, outside its inscribed sphere
    ((9500, 0, 0), False),
)


def set_distances(template):
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = template / name
        text = path.read_text()
        for key, value in (("ViewDistance", VIEW), ("SyncDistance", SYNC)):
            text, count = re.subn(
                f"<{key}>[^<]*</{key}>", f"<{key}>{value}</{key}>", text
            )
            if count != 1:
                raise ValueError(f"{path}: expected one {key}")
        path.write_text(text)


def check_client(bench, rock, probe, expected):
    manifest = Path(__file__).parent / "VoxelResetProbe/VoxelResetProbe.xml"
    with patch.dict(os.environ, {"CLUSTER_EVICTION_SAMPLE": probe}):
        api = bench.start_client(
            CLIENT_ID, render=False, dev_plugins=(manifest.resolve(),)
        )
    bench.wait_spawned(CLIENT_ID)

    def owner():
        return next(
            (n for n in NODES if _client_partition(_partitions(bench, n)) is not None),
            None,
        )

    source = poll(owner, 60)
    require(bench, "a regular node owns the player", source)
    entity = int(rock["entityId"])
    center = rock["center"]
    log = bench.clients[CLIENT_ID].log
    bench.exercised(clientNode=source, clientExpected=expected)
    for i, (offset, wanted) in enumerate(CASES):
        target = [a + b for a, b in zip(center, offset)]
        node(
            bench,
            source,
            f"/conceal-test-teleport?client={CLIENT_ID}&{point(target)}",
            "POST",
        )
        samples = []
        start = None

        def arrived():
            nonlocal start
            position = (bench.living_character(CLIENT_ID) or {}).get("position")
            if not position or math.dist(position, target) > 15:
                start = None
                return False
            if start is None:
                start = log.stat().st_size
            row = asteroid(bench, source, center, entity)
            if not row or not row["networkId"]:
                return False
            clients = [x for x in row["clients"] if x["client"] == CLIENT_ID]
            ids = api.get_replication().get("networkIds")
            if ids is None:
                return False
            listed = row["networkId"] in ids
            with log.open("rb") as stream:
                stream.seek(start)
                hashes = re.findall(
                    rb"voxel_reset_probe range hash=([0-9A-F]{64})", stream.read()
                )
            actual = hashes[-1].decode() if hashes else None
            samples.append(
                dict(
                    position=position,
                    networkId=row["networkId"],
                    listed=listed,
                    clients=clients,
                    hash=actual,
                )
            )
            if not wanted:
                return not clients and not listed
            delivered = any(not c["pending"] and not c["streaming"] for c in clients)
            return delivered and listed and actual == expected

        ok = poll(arrived, 45, interval=0.5)
        bench.record(
            f"client-range-{i}",
            dict(offset=offset, expectedReplica=wanted, samples=samples),
        )
        bench.check(
            f"offset {offset} replica expected={wanted} and edited bytes when present",
            bool(ok) and owner() == source,
            str(samples[-1:]),
        )
