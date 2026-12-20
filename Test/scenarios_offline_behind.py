"""SE-2412: a directed offline load is not held while the target node's voxel replica is behind.

``P2-OFFLINE-BEHIND-LOAD``: WA + node-1, no client. A probe's partition goes offline; node-1's recovery claims are then
held as if its voxel replica were behind (``/test-voxel-behind``, SE-2326's hold, ``voxel.behindClaimHoldSeconds`` 600 s
here) and an approach aims a directed load at node-1. Only node-1 may take that row.

Before SE-2412 the hold skipped the whole claim request, so the base stayed offline for as long as the replica was
behind (up to the hold, 120 s in production) although the player was on its way. With SE-2412 the held node still asks
for its directed loads: the probe is back online within seconds. Clearing the seam at the end shows the load was only
held, not lost, on a build without the fix.
"""

from __future__ import annotations

import json
import time

from cluster import ClusterError, wait_until

from scenarios_core import _partitions

NODE = "node-1"
FAR = 700_000.0
HOLD_S = 600
LOAD_LIMIT_S = 30


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:1500]):
        raise ClusterError(f"{label}: {detail[:1500]}")


def _members(bench) -> dict[int, int]:
    """grid id -> the node-1 partition holding it."""
    return {
        m["id"]: int(row["id"])
        for row in _partitions(bench, NODE)
        for m in row.get("members") or []
    }


def _offline(bench) -> dict[int, list[int]]:
    return {
        int(row["Partition"]): [int(x) for x in row.get("Members") or []]
        for row in bench.cluster.get("/registry/partitions/offline").get(
            "Partitions", []
        )
    }


def _capture(bench, partition: int) -> None:
    def queued():
        try:
            bench.cluster.node(NODE, f"/save-capture?partition={partition}", "POST")
            return True
        except ClusterError:
            return None

    wait_until(queued, 60, f"a save of partition {partition} queued")


def p2_offline_behind_load(bench) -> None:
    bench.start_cluster(nodes=[NODE, "wa-1"])
    bench.record(
        "config-setup",
        bench.cluster.handover_config(
            {"offline.enabled": "false", "voxel.behindClaimHoldSeconds": str(HOLD_S)}
        ),
    )
    probe = bench.cluster.node(
        NODE, f"/trash-test-spawn?x={FAR}&y=0&z=0&static=true&blocks=27", "POST"
    )
    grid = int(probe["grid"])
    bench.record("probe", probe)
    partition = wait_until(
        lambda: _members(bench).get(grid), 120, "the probe in a node-1 partition"
    )
    _capture(bench, partition)
    bench.record(
        "config-offline",
        bench.cluster.handover_config(
            {
                "offline.enabled": "true",
                "offline.minOnlineSeconds": "0",
                "offline.graceSeconds": "0",
            }
        ),
    )
    try:
        wait_until(
            lambda: grid in _offline(bench).get(partition, []),
            180,
            "the probe's partition offline",
        )
        went = True
    except ClusterError:
        went = False
    _require(
        bench,
        "setup: the probe's partition went offline",
        went,
        json.dumps(_offline(bench))[:300],
    )
    # The woken partition stays online for the rest of the run.
    bench.record(
        "config-woken",
        bench.cluster.handover_config({"offline.minOnlineSeconds": "600"}),
    )

    bench.record(
        "behind-on", bench.cluster.node(NODE, "/test-voxel-behind?on=1", "POST")
    )
    started = time.time()
    bench.record(
        "load",
        bench.cluster.post(
            f"/registry/partitions/offline/load?partition={partition}&node={NODE}&reason=approach"
        ),
    )
    try:
        wait_until(
            lambda: grid in _members(bench),
            LOAD_LIMIT_S,
            "the probe back online on node-1",
        )
        loaded = round(time.time() - started, 1)
    except ClusterError:
        loaded = None
    bench.check(
        f"the directed load lands within {LOAD_LIMIT_S} s while node-1's replica is held behind",
        loaded is not None,
        json.dumps({"offline": _offline(bench).get(partition)}),
    )

    bench.record(
        "behind-off", bench.cluster.node(NODE, "/test-voxel-behind?on=0", "POST")
    )
    if loaded is None:
        bench.record(
            "load-again",
            bench.cluster.post(
                f"/registry/partitions/offline/load?partition={partition}&node={NODE}&reason=approach"
            ),
        )
        try:
            wait_until(
                lambda: grid in _members(bench), 60, "the probe back once the hold ends"
            )
            after_hold = round(time.time() - started, 1)
        except ClusterError:
            after_hold = None
        bench.record("after-hold", {"loadedAtS": after_hold})
    bench.exercised(loadedAtS=loaded, holdS=HOLD_S)


SCENARIOS_OFFLINE_BEHIND = {
    "P2-OFFLINE-BEHIND-LOAD": (
        p2_offline_behind_load,
        "SE-2412: a directed offline load is taken while the target node's voxel replica is behind",
        "2",
    ),
}
