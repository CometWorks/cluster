"""SE-2263: a grid handed over right after its node cut the planet around it lands in the cut on the target.

DIS-0125: a player mined a hole, the ship's partition moved to another node, and the mining was undone under the ship,
which fell through the planet. A handover carried nothing about voxels: the target thawed the grids with whatever its
journal replica held, and the source's newest cuts were still in its outbox, at the World Authority or in the target's
next fetch. The longer the World Authority lags, the longer the window.

P2-VOX-FENCE, WA + two regular nodes, the Earth planet world, no client. The first two legs hold every journal append at
the World Authority for ``SE2263_APPEND_DELAY_MS`` (a lagging World Authority), has node-1 cut a 24 m pit 20 m under the
surface, spawns an 8-block ship near the pit's floor on node-1 and hands its partition to node-2 at once. A third leg
runs without the delay:

* ``off``: ``voxel.fenceSeconds=0`` on both nodes, the behavior before SE-2263. The handover must commit inside the
  append delay (else the leg proves nothing) and node-2 must still hold the uncut rock at the commit: the race.
* ``on``: the default fence. node-2 must hold the pit when the handover returns, log ``voxel_fence ... met=True``,
  and the ship must stay in the pit.
* ``steady``: the fence with no append delay, a healthy cluster: met within 2 s, the cost on an ordinary handover.

Every leg records node-2's hash of the pit range at the commit, the time from the cut to the commit, the fence line and
the ship's track on node-2 for ``SE2263_WATCH_S`` seconds. On a build without SE-2263 ``on`` behaves like ``off`` and ``steady`` logs
no fence.
"""

from __future__ import annotations

import json
import math
import os
import re
import time

from cluster import ClusterError, wait_until
from scenarios_core import _handover_url, _lines
from scenarios_ext import node_self_test
from scenarios_offline import _put_config
from scenarios_planet import (
    _earthlike,
    _hash,
    _node,
    _query,
    _require,
    _try,
    planet_template,
)

NODES = ("node-1", "node-2")
PIT = 24
DEPTH = 20
APPEND_DELAY_MS = int(os.environ.get("SE2263_APPEND_DELAY_MS", "4000"))
WATCH_S = float(os.environ.get("SE2263_WATCH_S", "8"))
# Directions from the planet's center, one fresh pit per leg.
# (name, voxel.fenceSeconds, World Authority append delay ms, direction)
LEGS = (
    ("off", "0", APPEND_DELAY_MS, (1.0, 0.25, 0.0)),
    ("on", "5", APPEND_DELAY_MS, (0.0, 0.25, 1.0)),
    ("steady", "5", 0, (-1.0, 0.25, 0.0)),
)
STEADY_WAIT_MS = 2000
FENCE = re.compile(
    r"voxel_fence transfer=\S+ partition=(\d+) .*waited_ms=(\d+) met=(True|False)"
)


def _partition_of(bench, node: str, entity: int) -> int | None:
    rows = _try(lambda: _node(bench, node, "/partitions")["partitions"], []) or []
    return next(
        (
            row["id"]
            for row in rows
            if any(m.get("id") == entity for m in row.get("members") or [])
        ),
        None,
    )


def _grid(bench, node: str, entity: int) -> dict:
    return (
        _try(
            lambda: _node(
                bench, node, f"/voxel-fence-test-grid?entity={entity}", timeout=10
            ),
            {},
        )
        or {}
    )


def _leg(
    bench, storage: str, name: str, seconds: str, delay_ms: int, direction
) -> dict:
    for node in NODES:
        # A build without SE-2263 refuses the unknown key: both legs then run without the fence (the red run).
        bench.record(
            f"{name}-config-{node}",
            _try(
                lambda: _put_config(bench, node, {"voxel.fenceSeconds": seconds}),
                "refused",
            ),
        )
    dx, dy, dz = direction
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth={DEPTH}&size={PIT}&dx={dx}&dy={dy}&dz={dz}",
    )
    bench.record(f"{name}-site", site)
    query = _query(storage, *site["min"], PIT)
    pristine = {node: _hash(bench, node, query) for node in NODES}
    _require(
        bench,
        f"{name}: setup: both nodes hold the same uncut rock",
        len(set(pristine.values())) == 1 and None not in pristine.values(),
        json.dumps(pristine),
    )

    _node(bench, "wa-1", f"/voxel-test-append-delay?ms={delay_ms}", "POST")
    try:
        cut_at = time.monotonic()
        bench.record(
            f"{name}-write",
            _node(
                bench,
                "node-1",
                f"/voxel-test-write?{query}&content=0&material=0",
                "POST",
            ),
        )
        cut = _hash(bench, "node-1", query)
        _require(
            bench,
            f"{name}: setup: node-1 cut the pit",
            cut not in (None, pristine["node-1"]),
            cut or "",
        )
        x, y, z = site["spawn"]
        ship = int(
            _node(
                bench, "node-1", f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8", "POST"
            )["grid"]
        )
        partition = _try(
            lambda: wait_until(
                lambda: _partition_of(bench, "node-1", ship),
                15,
                "the ship's partition",
                interval=0.2,
            )
        )
        _require(
            bench,
            f"{name}: setup: the ship is a partition on node-1",
            partition is not None,
            str(ship),
        )
        before = _grid(bench, "node-1", ship)
        lines_before = len(_lines(bench, "node-2", r"voxel_fence "))
        handover_at = time.monotonic()
        answer = bench.cluster.post(
            _handover_url(bench, partition, clientless=True), timeout=120
        )
        committed_at = time.monotonic()
        at_commit = _hash(bench, "node-2", query)
        bench.record(f"{name}-handover", answer)
    finally:
        _try(lambda: _node(bench, "wa-1", "/voxel-test-append-delay?ms=0", "POST"))

    track = []
    start = before.get("position")
    deadline = time.monotonic() + WATCH_S
    while time.monotonic() < deadline:
        state = _grid(bench, "node-2", ship)
        if state.get("exists") and start:
            track.append(
                {
                    "t": round(time.monotonic() - committed_at, 2),
                    "moved": round(math.dist(start, state["position"]), 2),
                    "speed": round(state.get("speed", 0), 2),
                }
            )
        time.sleep(0.5)
    converged = _try(
        lambda: wait_until(
            lambda: _hash(bench, "node-2", query) == cut,
            60,
            "node-2 holds the pit",
            interval=1,
        ),
        False,
    )
    fence = [
        line
        for line in _lines(bench, "node-2", r"voxel_fence ")[lines_before:]
        if FENCE.search(line)
    ]
    result = {
        "pristine": pristine["node-1"],
        "cut": cut,
        "node2AtCommit": at_commit,
        "cutToHandoverS": round(handover_at - cut_at, 2),
        "cutToCommitS": round(committed_at - cut_at, 2),
        "handoverS": round(committed_at - handover_at, 2),
        "fence": fence[-1:] if fence else [],
        "maxMovedM": max((row["moved"] for row in track), default=None),
        "track": track,
        "converged": bool(converged),
    }
    bench.record(f"{name}-result", result)
    print(
        f"  [INFO] {name}: {json.dumps({k: v for k, v in result.items() if k != 'track'})}"
    )
    return result


def p2_vox_fence(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", *NODES])
    bench.cluster.post("/automatic/pause")
    for node in NODES:
        _put_config(bench, node, {"offline.enabled": "false"})
    selftest = _try(lambda: node_self_test(bench, "fast-motion-tracker"), {}) or {}
    bench.check(
        "node self-test `fast-motion-tracker` passes (the fence in the handover map)",
        bool(selftest.get("ok")),
        json.dumps(selftest)[:400],
    )
    storage, _, _ = _earthlike(bench)
    results = {leg[0]: _leg(bench, storage, *leg) for leg in LEGS}

    off, on = results["off"], results["on"]
    inside = off["cutToCommitS"] * 1000 < APPEND_DELAY_MS
    bench.check(
        "off: the handover committed inside the World Authority's append delay",
        inside,
        json.dumps({"cutToCommitS": off["cutToCommitS"], "delayMs": APPEND_DELAY_MS}),
    )
    bench.check(
        "off: node-2 thawed the ship in uncut rock (the race this fixes)",
        off["node2AtCommit"] == off["pristine"],
        json.dumps({k: off[k] for k in ("node2AtCommit", "pristine", "cut")}),
    )
    bench.check(
        "on: node-2 held the pit when the handover committed",
        on["node2AtCommit"] == on["cut"],
        json.dumps({k: on[k] for k in ("node2AtCommit", "pristine", "cut")}),
    )
    met = [FENCE.search(line) for line in on["fence"]]
    bench.check(
        "on: node-2 logged the fence met after waiting for the cut",
        bool(met) and met[-1].group(3) == "True" and int(met[-1].group(2)) > 0,
        json.dumps(on["fence"])[:400],
    )
    bench.check(
        "on: the ship stayed in the pit (moved under 5 m)",
        on["maxMovedM"] is not None and on["maxMovedM"] < 5,
        json.dumps(on["track"])[:600],
    )
    steady = results["steady"]
    waited = [FENCE.search(line) for line in steady["fence"]]
    bench.check(
        f"steady: without a lagging World Authority the fence is met within {STEADY_WAIT_MS} ms and node-2 holds the pit",
        bool(waited)
        and waited[-1].group(3) == "True"
        and int(waited[-1].group(2)) < STEADY_WAIT_MS
        and steady["node2AtCommit"] == steady["cut"],
        json.dumps({"fence": steady["fence"], "handoverS": steady["handoverS"]})[:400],
    )
    bench.check(
        "every leg: node-2 ends with the pit",
        all(result["converged"] for result in results.values()),
        "",
    )
    bench.exercised(
        offMovedM=off["maxMovedM"],
        onMovedM=on["maxMovedM"],
        offCutToCommitS=off["cutToCommitS"],
        onCutToCommitS=on["cutToCommitS"],
        onHandoverS=on["handoverS"],
        offHandoverS=off["handoverS"],
        steadyHandoverS=steady["handoverS"],
        steadyFence=steady["fence"][-1:] if steady["fence"] else [],
    )


def p2_vox_recovery(bench) -> None:
    """Kill a source with an append in flight. Its saved grid must reappear with the cut."""
    from scenarios_core import _wait_line
    from scenarios_planet import _write
    from voxel_append_hold import AppendHold

    planet_template(bench)
    hold = AppendHold(bench, peers=("node-2",))
    bench.cluster.config.lease_ttl_seconds = 3
    bench.start_cluster(nodes=["wa-1", *NODES])
    bench.cluster.post("/automatic/pause")
    for node in NODES:
        _put_config(
            bench, node, {"offline.enabled": "false", "voxel.fenceSeconds": "10"}
        )
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth={DEPTH}&size={PIT}",
    )
    query = _query(storage, *site["min"], PIT)
    before = _hash(bench, "node-2", query)
    _require(
        bench,
        "both nodes start with the same rock",
        before and before == _hash(bench, "node-1", query),
    )
    x, y, z = site["surface"]
    grid = int(
        _node(
            bench,
            "node-1",
            f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8&static=true",
            "POST",
        )["grid"]
    )
    partition = wait_until(
        lambda: _partition_of(bench, "node-1", grid), 15, "the grid partition"
    )
    _node(bench, "node-1", f"/save-capture?partition={partition}", "POST")
    _wait_line(bench, "node-2", rf"replicated save {partition}/\d+/\d+ from node-1", 45)
    delay = "/voxel-test-append-delay"
    _node(bench, "wa-1", f"{delay}?ms=9000", "POST")
    try:
        _write(bench, "node-1", query, 0, 0)
        cut = _hash(bench, "node-1", query)
        _require(bench, "the source cut the pit", cut is not None and cut != before)
        wait_until(
            lambda: hold.pending(storage),
            10,
            "the WA is holding the cut before append",
            interval=0.1,
        )
        bench.cluster.kill(slot="node-1")

        def reading():
            bench.cluster.post("/registry/leases/expire")
            return _lines(bench, "node-2", rf"recovery read save {partition}/")

        wait_until(reading, 15, "node-2 opened the replicated save", interval=0.1)
        _require(
            bench,
            "the cut is still pending when recovery begins",
            hold.pending(storage),
        )
        _require(
            bench,
            "the recovering node still holds the uncut rock",
            _hash(bench, "node-2", query) == before,
        )
        wait_until(
            lambda: _grid(bench, "node-2", grid).get("exists"),
            40,
            "node-2 recovered the grid",
            interval=0.2,
        )
        actual = _hash(bench, "node-2", query)
    finally:
        _try(lambda: _node(bench, "wa-1", f"{delay}?ms=0", "POST"))
    lines = _lines(
        bench, "node-2", rf"voxel_recovery_fence partition={partition} .*met=True"
    )
    bench.check(
        "the recovery fence saw the append in flight",
        any(
            int(match.group(1)) > 500
            for line in lines
            if (match := re.search(r"waited_ms=(\d+)", line))
        ),
        str(lines[-1:]),
    )
    bench.check(
        "the cut was applied before the grid returned",
        actual == cut,
        f"{actual} vs {cut}",
    )
    bench.exercised(partition=partition, cut=cut, atRecovery=actual, fence=lines[-1:])


SCENARIOS_VOXEL_FENCE = {
    "P2-VOX-RECOVERY": (
        p2_vox_recovery,
        "Hold a recovered grid until the replica applies the dead node's last cut at the World Authority",
        "2",
    ),
    "P2-VOX-FENCE": (
        p2_vox_fence,
        "SE-2263: a grid handed over right after its node cut the planet around it is thawed on the target only once the target holds the cut",
        "2",
    ),
}
