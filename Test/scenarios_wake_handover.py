"""SE-2311: a co-location handover of a partition its node is still loading out of the offline state.

Live 2026-12-05 07:17Z (cluster 0.3.47): an approach woke offline partition 145547 onto local-node-2 (placed off the
demander's overloaded node). The staged recovery adopted its members slice by slice for 7 s, the heartbeat reported
the pending claim with those members, and the registry ended the offline state on that report. The Gateway then
handed the partition over towards the demander twice while the load had not set the node's generation: the capture
answered 500 'Transfer generation does not match local partition generation', the thaw 'Unknown transfer', and both
attempts counted toward the handover backoff. A periodic save of the half-adopted partition went out under the
default generation 1 and was fenced.

The fixture is the live sequence on two nodes with timers in seconds: eight small static grids on node-2 go offline,
then a heavy spinning grid appears 1.5 km away on node-1. offline.wakeOverloadRatio=0.01 places the wake on the
idle node-2, recovery.activatePerFrame=1 makes one slice per grid, and the bench seam CLUSTER_TEST_STAGED_SLICE_GAP_MS
spaces the slices 1 s apart, so the load takes ~7 s like the live one.
"""

from __future__ import annotations

import re
import time
from datetime import datetime

from cluster import ClusterError
from scenarios_core import _lines
from scenarios_fast import _poll, _spawn, _where

SLICE_GAP_MS = 1000
GRIDS = 8
BASE = 2_100_000.0
SPACING = 60.0  # one partition: well inside the merge distance
DEMANDER_AT = (
    -1500.0
)  # inside the 3 km merge distance of the first grid, no overlap: a "merge" wake
STAMP = re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+)")


def _offline_row(bench, entity: int) -> dict | None:
    rows = bench.cluster.get("/registry/partitions/offline").get("Partitions", [])
    return next((row for row in rows if entity in (row.get("Members") or [])), None)


def _stamp(line: str) -> datetime | None:
    match = STAMP.match(line)
    return (
        datetime.strptime(match.group(1)[:23], "%Y-%m-%d %H:%M:%S.%f")
        if match
        else None
    )


def p2_off_wake_handover(bench) -> None:
    env = bench.cluster.config.node_env_by_id
    for node in ("node-1", "node-2"):
        env[node] = {
            **env.get(node, {}),
            "CLUSTER_TEST_STAGED_SLICE_GAP_MS": str(SLICE_GAP_MS),
        }
    bench.start_cluster()
    bench.quiesce()
    bench.record(
        "config-fixture",
        bench.cluster.handover_config(
            {
                "recovery.mode": "staged",
                "recovery.activatePerFrame": "1",
                "offline.wakeOverloadRatio": "0.01",
            }
        ),
    )

    grids = [_spawn(bench, "node-2", BASE + i * SPACING) for i in range(GRIDS)]
    time.sleep(15)  # every layout past the 10 s merge maturity: one partition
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
    went = _poll(lambda: _offline_row(bench, grids[0]), 90)
    bench.record(
        "config-online", bench.cluster.handover_config({"offline.enabled": "false"})
    )
    if not went:
        raise ClusterError("the grids did not go offline")
    partition = went["Partition"]
    missing = [grid for grid in grids if grid not in (went.get("Members") or [])]
    if missing:
        raise ClusterError(
            f"the grids went offline in more than one partition: {missing} not in {partition}"
        )

    demander = bench.cluster.node(
        "node-1",
        f"/trash-test-spawn?x={BASE + DEMANDER_AT}&y=0&z=0&static=false&blocks=1000&spin=0.3",
        "POST",
    )["grid"]
    bench.record(
        "fixture", {"grids": grids, "partition": partition, "demander": demander}
    )
    loaded_pattern = (
        rf"recovery loaded partition {partition} generation (\d+) with (\d+) members"
    )
    loaded = _poll(lambda: _lines(bench, "node-2", loaded_pattern) or None, 120)
    wakes = _lines(bench, "gateway", rf"Offline wake: partition {partition} ")
    claimed = _lines(
        bench, "node-2", rf"recovery claimed partition {partition} generation "
    )
    bench.record("wake", {"wakes": wakes, "claimed": claimed, "loaded": loaded})
    # The condition: a wake by a node-1 partition, loaded on node-2, over several seconds of slices.
    bench.check(
        "the demander on node-1 woke the partition onto node-2 (placed off node-1)",
        any("on node-1" in line and "requested:node-2" in line for line in wakes),
        str(wakes[:2]),
    )
    window = None
    if claimed and loaded and _stamp(claimed[0]) and _stamp(loaded[0]):
        window = (_stamp(loaded[0]) - _stamp(claimed[0])).total_seconds()
    bench.check(
        "node-2 adopted the slices over at least 4 s (the load window exists)",
        window is not None and window >= 4,
        f"{window} s",
    )

    # Co-location afterwards: the demander and the woken grids end up on one node.
    def together():
        nodes = {_where(bench, entity)[0] for entity in [demander, *grids]}
        return nodes if len(nodes) == 1 and None not in nodes else None

    joined = _poll(together, 60)
    bench.check(
        "the woken grids and the demander end up on one node",
        bool(joined),
        str({entity: _where(bench, entity)[0] for entity in [demander, *grids]}),
    )

    mismatch = _lines(
        bench,
        "node-2",
        r"Transfer generation does not match local partition generation",
    )
    unknown = _lines(bench, "node-2", r"Unknown transfer")
    failed = _lines(bench, "gateway", rf"Partition {partition} handover has failed")
    fenced = _lines(bench, "node-2", rf"save registration fenced: {partition}$")
    refused = _lines(
        bench,
        "gateway",
        rf"partition={partition} state=aborted reason=registry-apply-pending",
    )
    bench.record(
        "outcome",
        {
            "mismatch": mismatch,
            "unknownTransfer": unknown,
            "failed": failed,
            "fenced": fenced,
            "refusedWhileLoading": refused,
        },
    )
    bench.check(
        "node-2 loaded every grid",
        bool(loaded) and int(re.search(loaded_pattern, loaded[0]).group(2)) == GRIDS,
        str(loaded[:1]),
    )
    bench.check(
        "no capture refused for a generation mismatch", not mismatch, str(mismatch[:2])
    )
    bench.check("no thaw of an unknown transfer", not unknown, str(unknown[:2]))
    bench.check(
        "no failed handover attempt of the woken partition", not failed, str(failed[:2])
    )
    bench.check(
        "no save of the half-loaded partition fenced", not fenced, str(fenced[:2])
    )
    bench.exercised(
        partition=partition,
        grids=GRIDS,
        sliceGapMs=SLICE_GAP_MS,
        loadWindowS=window,
        attemptsRefusedWhileLoading=len(refused),
    )


SCENARIOS_WAKE_HANDOVER = {
    "P2-OFF-WAKE-HANDOVER": (
        p2_off_wake_handover,
        "SE-2311: a partition woken onto another node than its demander is not handed over while its staged load "
        "adopts slices: no generation mismatch, no unknown-transfer thaw, no failed attempt, no fenced save; "
        "co-located after the load",
        "2",
    ),
}
