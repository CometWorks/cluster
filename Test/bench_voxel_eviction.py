"""Run python bench_voxel_eviction.py OUTPUT_DIR on an isolated two-node bench.

Default: rely on the cluster to replicate and reinstall the edit. With the journal
disabled, CLUSTER_EVICTION_RESTORE=manual instead tests the engine alone. The rig
copies the writer's uniform cut into each pristine replica in that mode.
CLUSTER_EVICTION_RESTORE=pair uses a local holder and a partition_terrain.py
peer on CLUSTER_TERRAIN_SOCKET. Use a fresh output directory and peer database
with CLUSTER_TEST_TERRAIN_FORMAT=partition-v1 for that run.
CLUSTER_EVICTION_CLIENT=1 adds one headless client and uses Octahedron's distances.
"""

import base64
import hashlib
import os
import socket
import sys
import time
from contextlib import closing
from pathlib import Path
from urllib.parse import quote

from bench import run_scenario
from bench_t0367 import (
    POINT,
    REPLICA,
    SEARCH_RADIUS,
    TRACK_RADIUS,
    WRITER,
    absent,
    asteroid,
    asteroids,
    node,
    point,
    poll,
    release,
    require,
    track,
)
from partition_terrain import Holder, Pair, Peer, encode
from scenarios_core import _nodes
from scenarios_ext import _procedural_template
from scenarios_planet import _query

SIDE = 8
CHANNELS = ("content", "material")


def digest(data):
    return {key: hashlib.sha256(data[key]).hexdigest() for key in CHANNELS}


def cut_box(pristine):
    """The inner cube is empty. Preserve the one-sample shell on all six sides."""
    width = SIDE + 2
    result = {}
    for key, value in zip(CHANNELS, (0, 255)):
        channel = bytearray(pristine[key])
        if len(channel) != width**3:
            raise ValueError(f"Truncated {key} sample")
        for z in range(1, width - 1):
            for y in range(1, width - 1):
                start = (z * width + y) * width + 1
                channel[start : start + SIDE] = bytes([value]) * SIDE
        result[key] = bytes(channel)
    return result


def check(bench):
    mode = os.environ.get("CLUSTER_EVICTION_RESTORE", "auto")
    if mode in ("auto", "manual"):
        return scenario(bench, mode)
    if mode != "pair":
        raise ValueError("Expected auto, manual or pair")
    if os.environ.get("CLUSTER_TEST_TERRAIN_FORMAT") != "partition-v1":
        raise ValueError("The pair needs a disposable partition-v1 world")
    with socket.socket(socket.AF_UNIX) as sock:
        sock.settimeout(30)
        sock.connect(os.environ["CLUSTER_TERRAIN_SOCKET"])
        with sock.makefile("rwb") as stream:
            scenario(bench, mode, Peer(stream))


def scenario(bench, mode, peer=None):
    bench.exercised(restore=mode)
    bench.cluster.config.world_template = _procedural_template(bench)
    client = os.environ.get("CLUSTER_EVICTION_CLIENT") == "1"
    if client:
        from voxel_client_range import set_distances

        set_distances(bench.cluster.config.world_template)
    bench.start_cluster(nodes=[WRITER, REPLICA, "wa-1"])
    bench.cluster.post("/automatic/pause")
    if peer:
        roles = {
            n: node(bench, n, "/test-terrain-mode") for n in (WRITER, REPLICA, "wa-1")
        }
        bench.record("terrain-mode", roles)
        require(
            bench,
            "all three roles have the journal off",
            all(not r["journal"] for r in roles.values()),
        )
    track(bench, WRITER, POINT, SEARCH_RADIUS, "track-writer")
    found = poll(
        lambda: [
            a
            for a in asteroids(bench, WRITER, POINT, SEARCH_RADIUS) or []
            if not a["save"] and not a["contentChanged"]
        ],
        60,
    )
    require(bench, "a pristine procedural asteroid", found)
    rock = found[0]
    bench.record("asteroid", rock)
    entity, storage, center = int(rock["entityId"]), rock["storage"], rock["center"]
    reach = rock["halfExtent"] + 50
    origins = []
    for sign in (1, -1):
        for axis in range(3):
            start = list(center)
            start[axis] += sign * reach
            origins.append(start)
    track(bench, REPLICA, center, TRACK_RADIUS, "track-reader")

    def loaded():
        return (asteroid(bench, REPLICA, center, entity) or {}).get(
            "storage"
        ) == storage

    def surface(name, start):
        route = f"/voxel-test-surface?entity={entity}&{point(start)}"
        return node(bench, name, route, "POST")

    require(bench, "the reader generated the same asteroid", poll(loaded, 60))
    probes = []

    def find_surface():
        for start in origins:
            hit = surface(WRITER, start)
            probes.append({"origin": start, **hit})
            if hit.get("voxel"):
                return start, hit
            if not hit["rigidBody"]:
                break

    selected = poll(find_surface, 5, interval=0.1)
    bench.record("pristine-rays", probes)
    require(bench, "Havok hit the pristine asteroid", selected, str(probes[-1]))
    origin, before = selected
    bench.record("pristine-surface", before)
    low = [
        max(1, min(x - SIDE // 2, before["size"] - SIDE - 1)) for x in before["voxel"]
    ]
    name = quote(storage, safe="")
    box = "&".join(f"{a}={v-1}&m{a}={v+SIDE}" for a, v in zip("xyz", low))
    coords = "&".join(f"{a}={v}" for a, v in zip("xyz", low))
    write = f"/voxel-test-write?storage={name}&{coords}&size={SIDE}"

    def sample(role):
        raw = node(bench, role, f"/voxel-test-dump?storage={name}&{box}")
        return {key: base64.b64decode(raw[key], validate=True) for key in CHANNELS}

    def planes(data):
        return data["content"] + data["material"]

    pristine = sample(WRITER)
    edited = cut_box(pristine)
    bench.record(
        "expected", {"low": low, "pristine": digest(pristine), "cut": digest(edited)}
    )
    require(
        bench,
        "the cut changes both channels",
        all(edited[k] != pristine[k] for k in CHANNELS),
    )
    require(bench, "the reader agrees before the cut", sample(REPLICA) == pristine)
    corner = [v - 1 for v in low]
    side = SIDE + 2

    def cut():
        node(bench, WRITER, write + "&content=0&material=255", "POST")
        captured = sample(WRITER)
        require(
            bench,
            "the writer cleared only the intended samples",
            captured == edited,
            str(digest(captured)),
        )
        return captured

    if peer:
        # The fixture has no ships. Name the simulated partition explicitly.
        owner = ["synthetic-rock", WRITER]
        template = bench.cluster.config.world_template
        world = hashlib.sha256(
            b"".join(
                (template / file).read_bytes()
                for file in ("Sandbox.sbc", "Sandbox_config.sbc")
            )
        ).hexdigest()
        local = Holder(bench.dir / "holder.db")
        with closing(local.db):
            pair = Pair(local, peer)
            pair.claim(world, storage, corner, side, owner, planes(pristine))
            pair.install(owner, planes(pristine), lambda _: planes(sample(WRITER)))
            cut_start = time.monotonic()
            captured = cut()
            committed = pair.change(
                owner, "edit", source=planes(pristine), edited=planes(captured)
            )
            bench.exercised(
                editToCommitMs=(time.monotonic() - cut_start) * 1000, manifest=committed
            )
            bench.record("terrain-manifest", pair.current)
    else:
        captured = cut()

    def moved():
        hit = surface(WRITER, origin)
        return (
            hit
            if hit["distance"] is not None and hit["distance"] > before["distance"] + 1
            else None
        )

    after = poll(moved, 10, interval=0.1)
    require(bench, "the first collision moved at least a meter into the cut", after)
    bench.record("cut-surface", after)

    def restore(stage):
        source = sample(REPLICA)
        require(bench, f"{stage} starts pristine", source == pristine)
        local_copy = Holder(bench.dir / "holder.db")
        with closing(local_copy.db):
            # Prefer the other host on the second visit. Both heads must still agree.
            reader = (
                Pair(local_copy, peer)
                if stage == "replicated"
                else Pair(peer, local_copy)
            )

            def install(data):
                if hashlib.sha256(encode(reader.current)).hexdigest() != committed:
                    raise ValueError("Reader recovered a different revision")
                count = side**3
                body = {
                    key: base64.b64encode(data[i * count : (i + 1) * count]).decode()
                    for i, key in enumerate(CHANNELS)
                }
                bench.cluster.post(
                    "/cluster/test-terrain-install?" + _query(storage, *corner, side),
                    base=_nodes(bench)[REPLICA].control,
                    body=body,
                )
                return planes(sample(REPLICA))

            reader.install(REPLICA, planes(source), install)

    def verify_reader(stage):
        if peer:
            restore(stage)

        if mode == "manual":
            require(bench, f"{stage} starts pristine", sample(REPLICA) == pristine)
            # cut_box verified every sample inside the cube is the same pair.
            first = (SIDE + 2) ** 2 + (SIDE + 2) + 1
            node(
                bench,
                REPLICA,
                write
                + f"&content={captured['content'][first]}&material={captured['material'][first]}",
                "POST",
            )
        samples = []

        def ready():
            pair = sample(REPLICA)
            hit = surface(REPLICA, origin)
            samples.append(
                {
                    "elapsedMs": (time.monotonic() - started) * 1000,
                    **digest(pair),
                    **hit,
                }
            )
            return (
                pair == captured
                and hit["distance"] is not None
                and abs(hit["distance"] - after["distance"]) < 0.02
            )

        passed = poll(ready, 30, interval=0.1)
        bench.record(stage, samples)
        require(
            bench,
            f"{stage} matches content, material, neighbors and collision within 2 cm",
            passed,
            str(samples[-1]),
        )
        return samples[-1]["elapsedMs"]

    started = time.monotonic()
    verify_reader("replicated")
    # Only the reader drops its copy. The writer keeps the authoritative edit.
    reverted = node(
        bench, REPLICA, f"/voxel-test-revert-settings?entity={entity}", "POST"
    )
    require(
        bench, "the generator can unload the edited reader", reverted["save"] is False
    )
    started = time.monotonic()
    release(bench, REPLICA, "release-reader")
    require(
        bench,
        "the reader unloaded the asteroid",
        poll(lambda: absent(bench, REPLICA, center, entity), 60, interval=0.1),
    )
    unload_ms = (time.monotonic() - started) * 1000
    started = time.monotonic()
    track(bench, REPLICA, center, TRACK_RADIUS, "return-reader")
    require(
        bench,
        "the reader regenerated the same asteroid",
        poll(loaded, 60, interval=0.1),
    )
    generation_ms = (time.monotonic() - started) * 1000
    ready_ms = verify_reader("restored")
    if peer:
        bench.exercised(peerTx=peer.sent, peerRx=peer.received)
    bench.check("the writer still holds the edit", sample(WRITER) == captured)
    bench.exercised(
        asteroid=storage,
        unloadMs=unload_ms,
        generatedMs=generation_ms,
        collisionReadyMs=ready_ms,
        pristineDistance=before["distance"],
        editedDistance=after["distance"],
        **digest(captured),
    )
    if client:
        from voxel_client_range import check_client

        probe = ",".join([storage, *map(str, corner), str(side)])
        expected = hashlib.sha256(planes(captured)).hexdigest()
        check_client(bench, rock, probe, expected.upper())


if __name__ == "__main__":
    result = run_scenario(
        check,
        "P2-VOX-EVICTION",
        "Regenerate a distant asteroid and query the edited collision surface",
        "2",
        Path(sys.argv[1]),
    )
    raise SystemExit(0 if result.passed else 1)
