"""SE-2331: the in-region handover freeze of a live-sized partition on the multi-region rig.

On the rehearsal's live Octahedron world (0.3.55, real 138 ms link, 0% loss) a partition with a 1.5 MB body and about
200 entities froze 2.3-3.3 s (capture to active) moving between two nodes of the region host, where the rig's probe (one
3000-block grid, a 103 KB body) freezes about 0.85 s. This scenario builds a partition of that size: ``SE2331_GRIDS``
(150) grids of ``SE2331_BLOCKS`` (300) blocks, a few metres apart in one partition, half of them slowly spinning so the
target's round-trip gate runs its full compare as for ships in use. The partition moves main -> remote once, then
``SE2331_ROUNDS`` (3) times each between the two remote nodes and between the two main-host nodes (``handover.fetch``
auto), clientless. ``SE2331_CONFIG`` sets handover config keys for the run (a fix to try).

Recorded per leg: the transfer's state times, the freeze (captured -> active), the body bytes and whether the body went
node to node (the Gateway's ``fetch=direct``), and the target's ``handover_phase`` lines summed per phase (game-thread
ms) next to their wall-clock spread. main-main pays no link, so remote-remote minus main-main is the link's share and
main-main itself is what the partition's content costs. Checks: every grid arrives once, and remote-remote takes the
sector node to node. The freeze is reported, not judged: the scenario is the bed for a fix, not its acceptance.
"""

from __future__ import annotations

import json
import os
import re
import statistics
import time

from cluster import ClusterError, wait_until
from scenarios_core import _lines

GRIDS = int(os.environ.get("SE2331_GRIDS", "150"))
BLOCKS = int(os.environ.get("SE2331_BLOCKS", "300"))
ROUNDS = int(os.environ.get("SE2331_ROUNDS", "3"))
SPACING_M = float(os.environ.get("SE2331_SPACING_M", "25"))
# e.g. "import.stageWorkers=4,import.activatePerFrame=50": handover config for the whole run, to try a fix
CONFIG = dict(
    kv.split("=", 1) for kv in os.environ.get("SE2331_CONFIG", "").split(",") if kv
)
ORIGIN = 900_000.0
MR = os.environ.get("CLUSTER_MR") == "1"
MAIN, REMOTE = (
    (("node-1", "node-2"), ("node-3", "node-4"))
    if MR
    else (("node-3", "node-4"), ("node-1", "node-2"))
)
PHASE = re.compile(
    r"^(\S+ \S+): \[ClusterPlugin\] handover_phase transferId=(\S+) partition=\d+ phase=(\S+) "
    r"gameThreadMs=([0-9.]+) entities=(\d+) bytes=(\d+)"
)


def _states(row: dict) -> dict[str, float]:
    return {s["State"]: s["AtMs"] for s in row["States"]}


def _phases(bench, node: str, transfer: str) -> dict:
    """The target's handover_phase lines of TRANSFER: game-thread ms, entities and bytes per phase, and the wall-clock
    seconds from its first to its last line."""
    out: dict[str, dict] = {}
    stamps = []
    for line in _lines(bench, node, r"handover_phase transferId=" + transfer):
        match = PHASE.search(line.strip())
        if not match:
            continue
        stamp, _, phase, ms, entities, size = match.groups()
        stamps.append(stamp)
        row = out.setdefault(
            phase, {"n": 0, "gameThreadMs": 0.0, "entities": 0, "bytes": 0}
        )
        row["n"] += 1
        row["gameThreadMs"] = round(row["gameThreadMs"] + float(ms), 1)
        row["entities"] += int(entities)
        row["bytes"] += int(size)
    return {
        "phases": out,
        "first": stamps[0] if stamps else None,
        "last": stamps[-1] if stamps else None,
    }


def _trace(bench) -> None:
    """SE2331_TRACE=node-2:/path/out.nettrace: the runtime of that node writes a CPU sampling trace (EventPipe) for
    the whole run, to see what an import's entity builds spend their time on. `dotnet-trace convert` reads it.
    """
    spec = os.environ.get("SE2331_TRACE", "")
    if not spec:
        return
    node, _, path = spec.partition(":")
    bench.cluster.config.node_env_by_id.setdefault(node, {}).update(
        {
            "DOTNET_EnableEventPipe": "1",
            "DOTNET_EventPipeOutputPath": path,
            "DOTNET_EventPipeOutputStreaming": "1",
            "DOTNET_EventPipeConfig": "Microsoft-DotNETCore-SampleProfiler:0:5,Microsoft-Windows-DotNETRuntime:4c14fccbd:5",
        }
    )
    bench.record("trace", {"node": node, "path": path})


def p2_region_big_handover(bench) -> None:
    """SE-2331, see the module docstring."""
    _trace(bench)
    bench.start_cluster()
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)

    def homes(grids):
        snapshot = bench.diag("entities")
        return [bench.entity_owner(snapshot, grid) for grid in grids]

    grids = []
    for index in range(GRIDS):
        spin = "&static=false&spin=0.02" if index % 2 else "&static=true"
        x = ORIGIN + (index % 10) * SPACING_M
        y = (index // 10) * SPACING_M
        answer = bench.cluster.node(
            MAIN[0],
            f"/trash-test-spawn?x={x}&y={y}&z=0&builtBy=0&blocks={BLOCKS}{spin}",
            "POST",
            timeout=120,
        )
        if not answer.get("grid"):
            raise ClusterError(f"spawn {index} returned no grid: {answer}")
        grids.append(answer["grid"])
    bench.record("spawned", {"grids": len(grids), "blocks": BLOCKS})

    def one_partition(node: str):
        places = homes(grids)
        if not all(len(p) == 1 and p[0][0] == node for p in places):
            return None
        partitions = {p[0][1] for p in places}
        return partitions.pop() if len(partitions) == 1 else None

    try:
        partition = wait_until(
            lambda: one_partition(MAIN[0]),
            180,
            f"all {GRIDS} grids in one {MAIN[0]} partition",
        )
    except ClusterError:
        bench.check(
            f"the {GRIDS} grids share one {MAIN[0]} partition",
            False,
            json.dumps(sorted({str(p) for p in homes(grids)}))[:600],
        )
        return
    bench.check(
        f"the {GRIDS} grids share one {MAIN[0]} partition",
        True,
        f"partition {partition}",
    )
    rows: dict[str, list[dict]] = {}

    def move(label: str, source: str, target: str) -> None:
        bench.quiesce(timeout=120)
        bench.cluster.post(
            f"/handover?source={nodes[source].control}&target={nodes[target].control}"
            f"&backend={nodes[target].backend}&partition={partition}&clientless=true",
            timeout=600,
        )
        wait_until(
            lambda: one_partition(target) is not None or None,
            300,
            f"every grid once on {target}",
        )
        row = wait_until(
            lambda: next(
                (
                    r
                    for r in reversed(bench.cluster.get("/registry/handovers/history"))
                    if int(r["Partition"]) == partition
                    and r["SourceNode"] == source
                    and r["TargetNode"] == target
                    and "released" in _states(r)
                ),
                None,
            ),
            60,
            "the released transfer row",
        )
        states = _states(row)
        rows.setdefault(label, []).append(
            {
                "transfer": row["TransferId"],
                "source": source,
                "target": target,
                "states": states,
                "freezeMs": round(
                    states.get("active", states["released"]) - states["captured"], 1
                ),
                "totalMs": round(states["released"] - states["begun"], 1),
            }
        )

    bench.record(
        "config", bench.cluster.handover_config({"handover.fetch": "auto", **CONFIG})
    )
    move("main-main", MAIN[0], MAIN[1])
    move("main-remote", MAIN[1], REMOTE[0])
    for _ in range(ROUNDS):
        move("remote-remote", REMOTE[0], REMOTE[1])
        move("remote-remote", REMOTE[1], REMOTE[0])
    move("remote-main", REMOTE[0], MAIN[0])
    for _ in range(ROUNDS):
        move("main-main", MAIN[0], MAIN[1])
        move("main-main", MAIN[1], MAIN[0])

    if MR:
        time.sleep(
            6
        )  # the remote host's node logs reach this host through a 3 s mirror
    captured = _lines(
        bench, "gateway", r"state=captured|direct capture fetch .* failed"
    )
    for legs in rows.values():
        for leg in legs:
            line = next((x for x in captured if leg["transfer"] in x), "")
            body = re.search(r"bodyBytes=(\d+)", line)
            leg["bodyBytes"] = int(body.group(1)) if body else None
            leg["fetch"] = "direct" if "fetch=direct" in line else "gateway"
            leg["target_phases"] = _phases(bench, leg["target"], leg["transfer"])
    fallbacks = [x for x in captured if "failed" in x]
    bench.record("handovers", rows)
    summary = {
        label: {
            "n": len(legs),
            "freezeMedianMs": statistics.median(leg["freezeMs"] for leg in legs),
            "totalMedianMs": statistics.median(leg["totalMs"] for leg in legs),
            "bodyBytes": legs[-1]["bodyBytes"],
            "targetGameThreadMs": {
                phase: v["gameThreadMs"]
                for phase, v in legs[-1]["target_phases"]["phases"].items()
            },
        }
        for label, legs in rows.items()
    }
    bench.record("summary", summary)
    print("SE-2331 big handover summary:", json.dumps(summary))
    bench.check(
        "every remote-remote leg took the sector node to node, none through the Gateway",
        all(leg["fetch"] == "direct" for leg in rows["remote-remote"])
        and not fallbacks,
        json.dumps(
            {
                "fetch": [leg["fetch"] for leg in rows["remote-remote"]],
                "fallbacks": fallbacks[:3],
            }
        ),
    )
    bench.check("the grids ended on one node, once", one_partition(MAIN[0]) is not None)
    bench.exercised(
        grids=GRIDS,
        blocks=BLOCKS,
        **{f"{k}FreezeMs": v["freezeMedianMs"] for k, v in summary.items()},
    )


p2_region_big_handover.regular_nodes = 4

SCENARIOS_REGION_BIG = {
    "P2-REGION-BIG-HANDOVER": (
        p2_region_big_handover,
        "SE-2331: freeze of a live-sized partition (1.5 MB, ~150 grids) within the region host",
        "2",
    ),
}
