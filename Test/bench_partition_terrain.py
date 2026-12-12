"""One Earth contact area. Run on a fresh two-node bench with no clients.

python bench_partition_terrain.py OUTPUT [SECOND_HOLDER_UNIX_SOCKET]
The second holder runs partition_terrain.py over the other end of the pipe.
Set CLUSTER_TERRAIN_DRILLS=1 to replace the five boxes with hand and ship cuts.
Without a socket use the ordinary World Authority journal for the control.
"""

import base64
import hashlib
import math
import os
from pathlib import Path
import socket
import sys
import time

from bench import HOST, run_scenario
from cluster import wait_until
from partition_terrain import Holder, Pair, Peer, digest
from scenarios_core import _handover_url, _nodes
from scenarios_grid_delete import _capture, _newest_entities, _rows
from scenarios_offline import _put_config
from scenarios_planet import (
    _earthlike,
    _hash,
    _journal,
    _node,
    _query,
    _require,
    _write,
    planet_template,
)
from scenarios_voxel_fence import _partition_of

NODES = ("node-1", "node-2")
WA = "wa-1"
DRILLS = os.environ.get("CLUSTER_TERRAIN_DRILLS") == "1"
SIDE = 32 if DRILLS else 16


def ms(start):
    return round(1000 * (time.monotonic() - start), 2)


def scenario(b, peer):
    candidate = peer is not None
    planet_template(b)
    b.start_cluster()
    b.cluster.post("/automatic/pause")
    storage, origin, size = _earthlike(b)
    roles = (*NODES, WA)

    def state():
        return {n: _node(b, n, "/test-terrain-mode") for n in roles}

    def frames():
        return {n: _node(b, n, "/test-frames?reset=true") for n in roles}

    stats = state()
    b.record("start", stats)
    _require(
        b,
        "all roles use the requested world format",
        all(v["journal"] != candidate for v in stats.values()),
        str(stats),
    )
    for node in NODES:
        _put_config(b, node, {"offline.enabled": "false"})
    site = _node(
        b, NODES[0], f"/voxel-fence-test-site?storage={storage}&depth=160&size=16"
    )
    center = [round(v / 64) * 64 for v in site["min"]]
    low = [v - SIDE // 2 for v in center]
    query = _query(storage, *low, SIDE)
    bounds = "&".join(f"m{k}={v+SIDE-1}" for k, v in zip("xyz", low))

    def read(node):
        r = _node(b, node, f"/voxel-test-dump?{query}&{bounds}")
        return b"".join(
            base64.b64decode(r[k], validate=True) for k in ("content", "material")
        )

    def install(node, samples):
        if read(node) != samples:
            body = {
                k: base64.b64encode(samples[i * SIDE**3 : (i + 1) * SIDE**3]).decode()
                for i, k in enumerate(("content", "material"))
            }
            b.cluster.post(
                "/cluster/test-terrain-install?" + query,
                base=_nodes(b)[node].control,
                body=body,
            )
        return read(node)

    def spawn(node):
        x, y, z = site["surface"]
        grid = _node(
            b,
            node,
            f"/trash-test-spawn?x={x}&y={y+40}&z={z}&blocks=8&static=true",
            "POST",
        )["grid"]
        return grid, wait_until(
            lambda: _partition_of(b, node, int(grid)),
            30,
            "fixture partition",
            interval=0.1,
        )

    source = read(NODES[0])
    _require(
        b, "all roles agree on pristine rock", source == read(NODES[1]) == read(WA)
    )
    grid, p = spawn(NODES[0])
    owner = [p, NODES[0]]
    world = hashlib.sha256(HOST.planet_world_archive.read_bytes()).hexdigest()
    b.record(
        "area",
        dict(
            world=world,
            storage=storage,
            low=low,
            side=SIDE,
            source=digest(source),
            owner=owner,
        ),
    )
    local = b.dir / "holder.db"
    if candidate:
        pair = Pair(Holder(local), peer)
        pair.claim(world, storage, low, SIDE, owner, source)
        pair.install(owner, source, lambda data: read(NODES[0]))
    else:
        b.record("journal-start", _journal(b, NODES[1]))
    rows = []
    expected = bytearray(source)
    b.record("before-cuts", state())
    frames()

    def drill(tool, pos):
        route = "/test-voxel-hooks"

        def post(suffix):
            return _node(b, NODES[0], route + suffix, "POST")

        def finished():
            state = _node(b, NODES[0], route)
            if not state["busy"] and any(
                e["phase"] == "notify" for e in state["events"]
            ):
                return state["events"]

        post("?on=1")
        try:
            held = post(f"-cut?tool={tool}&mode=hold&" + _query(storage, *pos, 1))
            _require(
                b,
                f"{tool} waits before dispatch",
                held["held"] and read(NODES[0]) == expected,
            )
            post("-release")
            events = wait_until(finished, 5, "drill completion", interval=0.05)
            b.record(tool, events)
            writes = [e for e in events if e["phase"] == "write"]
            _require(
                b,
                f"{tool} write fits the grant",
                writes
                and all(
                    v <= a <= c < v + SIDE
                    for e in writes
                    for v, a, c in zip(low, e["min"], e["max"])
                ),
            )
            _require(
                b,
                f"{tool} reports ore",
                any(e["phase"] == "result" and e["amount"] > 0 for e in events),
            )
        finally:
            post("?on=0")

    offsets = (
        ((0, 0, 0), (8, 0, 0))
        if DRILLS
        else ((0, 0, 0), (-4, -4, -4), (4, 4, 4), (4, -4, 4), (-4, 4, -4))
    )
    for i, offset in enumerate(offsets):
        if candidate and pair.ready != owner:
            raise RuntimeError("No current grant")
        pos = [a + t for a, t in zip(center, offset)]
        if DRILLS:
            start = time.monotonic()
            drill(("hand", "ship")[i], pos)
            edited = read(NODES[0])
            captured = ms(start)
            _require(
                b,
                f"cut {i+1} removed rock",
                sum(edited[: SIDE**3]) < sum(expected[: SIDE**3]),
                digest(edited),
            )
            expected[:] = edited
        else:
            relative = [v + SIDE // 2 - 2 for v in offset]
            for z in range(relative[2], relative[2] + 4):
                for y in range(relative[1], relative[1] + 4):
                    j = (z * SIDE + y) * SIDE + relative[0]
                    expected[j : j + 4] = bytes(4)
                    j += SIDE**3
                    expected[j : j + 4] = b"\xff" * 4
            start = time.monotonic()
            _write(b, NODES[0], _query(storage, *(v - 2 for v in pos), 4), 0, 255)
            edited = read(NODES[0])
            captured = ms(start)
            _require(
                b,
                f"cut {i+1} matches both planes including untouched neighbors",
                edited == expected and edited != source,
                digest(edited),
            )
        durable = None
        if candidate:
            pair.change(owner, "edit", source=source, edited=edited)
            durable = ms(start)
            pair.install(None, source, lambda data: install(NODES[1], data))
        else:
            wait_until(
                lambda: _hash(b, NODES[1], query) == digest(edited).upper(),
                20,
                "replica edit",
                interval=0.025,
            )
        visible = ms(start)
        _require(
            b,
            f"reader and WA match the format after cut {i+1}",
            read(NODES[1]) == edited and read(WA) == (source if candidate else edited),
        )
        if candidate:
            pair.install(owner, source, lambda data: read(NODES[0]))
        rows.append(
            dict(
                cut=i + 1,
                capturedMs=captured,
                bothHoldersMs=durable,
                readerMs=visible,
                sha256=digest(edited),
            )
        )
        b.record("cuts", rows)
    b.record("cut-frames", frames())
    b.record("after-cuts", state())
    root = b.cluster.config.node_data(_nodes(b)[WA]) / "cluster/voxel"
    journal = list(root.rglob("*.vjr"))
    _require(
        b,
        "WA journal artifacts match format",
        not root.exists() if candidate else len(journal) > 0,
    )
    if not candidate:
        b.record("journal-end", _journal(b, NODES[1]))
    start = time.monotonic()
    if candidate:
        pair.change(owner, "pin")
    _capture(b, p)
    wait_until(lambda: _newest_entities(b, p), 20, "partition save", interval=0.1)
    save = ms(start)
    b.record("save", dict(elapsedMs=save, frames=frames()))
    start = time.monotonic()
    if candidate:
        pair.change(owner, "transfer", target=None)
    handover = time.monotonic()
    answer = b.cluster.post(_handover_url(b, p, clientless=True), timeout=120)
    transfer = ms(handover)
    b.record("handover", answer)
    _require(
        b,
        "grid transferred onto edited terrain",
        read(NODES[1]) == edited and _partition_of(b, NODES[1], int(grid)) == p,
        str(answer)[:240],
    )
    if candidate:
        owner = [p, NODES[1]]
        pair.change(None, "transfer", target=owner)
        pair.install(owner, source, lambda data: read(NODES[1]))
    total = ms(start)
    b.record("handover-frames", frames())
    if candidate:
        pair.change(owner, "transfer", target=None)
    _node(b, NODES[1], f"/test-close-entity?entity={grid}", "POST")
    wait_until(
        lambda: _partition_of(b, NODES[1], int(grid)) is None,
        20,
        "original grid gone",
        interval=0.1,
    )
    wait_until(lambda: p not in _rows(b), 30, "empty partition reaped", interval=0.25)
    b.record(
        "before-restart",
        dict(
            transferMs=transfer,
            totalMs=total,
            journalFiles=len(journal),
            journalBytes=sum(f.stat().st_size for f in journal),
        ),
    )
    if candidate:
        pair.holders[0].db.close()
        pair = None
    b.cluster.kill()
    start = time.monotonic()
    b.cluster.start()
    b.cluster.wait_ready(serving=True)
    b.cluster.post("/automatic/pause")
    cold = ms(start)
    if candidate:
        pair = Pair(Holder(local), peer)
        regenerated = read(NODES[1])
        _require(b, "cold map is pristine before discovery", regenerated == source)
        start = time.monotonic()
        pair.install(None, regenerated, lambda data: install(NODES[1], data))
        restore = ms(start)
    else:
        restore = None
    _require(
        b,
        "tunnel survives a cold return",
        read(NODES[1]) == edited,
        digest(read(NODES[1])),
    )
    newgrid, q = spawn(NODES[1])
    _require(b, "returning grid is new", grid != newgrid)
    if candidate:
        owner = [q, NODES[1]]
        pair.change(None, "transfer", target=owner)
        pair.install(owner, source, lambda data: read(NODES[1]))
        b.record("returned-manifest", pair.current)

    b.cluster.post("/automatic/resume")

    # In this player-free fixture the only arrival is the static grid above the mine.
    # Require the Registry to see it and judge all eight 64 m cells before a reset.
    def clearance():
        report = b.cluster.get("/registry/voxel-reset-occupancy")
        b.record("occupancy", report)
        if not report["complete"] or report["ageSeconds"] > 5:
            return None
        distances = []
        for x, y, z, radius, *_ in report["spheres"]:
            gaps = [
                max(0, abs(v - o + size / 2 - c) - 64)
                for v, o, c in zip((x, y, z), origin, center)
            ]
            distances.append(math.hypot(*gaps) - radius)
        return min(distances, default=None)

    def protected():
        d = clearance()
        return d if d is not None and d < 400 else None

    d = wait_until(protected, 30, "grid covers the mine at 400 m", interval=0.25)
    _require(
        b,
        "grid blocks 400 m reset and leaves 50 m clear",
        50 < d < 400 and read(NODES[1]) == edited,
        str(d),
    )
    frames()
    start = time.monotonic()
    if candidate:
        fresh = clearance()
        if fresh is None or fresh <= 50:
            raise RuntimeError("Missing or occupied reset pass")
        pair.change(owner, "reset", source=source, edited=source)
        pair.install(owner, source, lambda data: install(NODES[1], data))
        pair.holders[0].db.close()
    else:
        b.cluster.handover_config(
            {
                "offline.enabled": "false",
                "voxelReset.enabled": "true",
                "voxelReset.ageSeconds": "5",
                "voxelReset.scanSeconds": "2",
                "voxelReset.gridMeters": "50",
            }
        )
    wait_until(
        lambda: all(read(n) == source for n in roles),
        30,
        "pristine reset",
        interval=0.2,
    )
    b.record("reset", dict(elapsedMs=ms(start), clearance=d, frames=frames()))
    b.exercised(
        world=world,
        hash=digest(edited),
        transferMs=transfer,
        totalMs=total,
        coldMs=cold,
        restoreMs=restore,
        holderBytes=local.stat().st_size if candidate else None,
        peerTx=peer.sent if peer else None,
        peerRx=peer.received if peer else None,
    )


if __name__ == "__main__":
    with socket.socket(socket.AF_UNIX) as sock:
        peer = None
        if len(sys.argv) == 3:
            sock.settimeout(30)
            sock.connect(sys.argv[2])
            peer = Peer(sock.makefile("rwb"))
        result = run_scenario(
            lambda b: scenario(b, peer),
            "P2-TERRAIN",
            "Partition terrain contact",
            "2",
            Path(sys.argv[1]),
        )
        raise SystemExit(not result.passed)
