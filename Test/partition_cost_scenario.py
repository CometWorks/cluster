"""SE-2483: per-grid simulation cost and bridge members in a node's partition report.

    python Test/partition_cost_scenario.py   (Test/'s virtualenv, host.env done)

WA + 2 regular nodes + one client (the founder flow). Five stations 20 km above the player, in a row: A (a busy Update1
PB) and A2 150 m from it, a bridge station 2.6 km on, then B (the same PB) 2.6 km further and B2 150 m past B. Gaps under
the merge distance D (3000 m) chain them into one partition, while A and B are 5.2 km apart. Then:

1. cost: the report's "cost" rows put A and B, whose PB time is now charged to their grid, far above the PB-less
   stations, and the GridCost slot (as the Octahedron plugin reads it) gives the same figures;
2. members: partition.oversizeMembers=3 and partition.bridgeSeconds=1. The partition (5 members) is over the member cap
   and stays whole at the 4000 m floor, as only the bridge station links the two sides: its "bridge" is that station,
   reason members, cut 4000 m, cores A and B, 2 members kept and 2 shed, and the Bridges slot lists it;
3. load: oversizeMembers=0 and bridgeLoadUs=1: reason load, at the split distance (12000 m), where A reaches every
   member: no cut;
4. off: bridgeLoadUs=0: no bridge, and the slot lists none.
Prints a pass/fail line per check, the rows and the timings.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError
from scenarios_core import _partitions
from scenarios_pb_worker import stations
from scenarios_wa import _founder
from scenarios_wa_ops import _poll

# 0.3 ms of wall time a run (a timed spin, as pb_quota_first_run_scenario's) at 60 runs a second: about 18000 us/s,
# against some hundred us/s for a station without a PB
BUSY = """
double[] buf = new double[64]; int n;
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update1; for (int i = 0; i < buf.Length; i++) buf[i] = i * 7 % 13; }
public void Main(string a, UpdateType t) {
  n++;
  var start = DateTime.UtcNow;
  while ((DateTime.UtcNow - start).TotalMilliseconds < 0.3) { Array.Reverse(buf); Array.Sort(buf); }
  Echo("n=" + n);
}
"""
LAYOUT = (
    ("A", 0, True),
    ("A2", 150, False),
    ("bridge", 2600, False),
    ("B", 5200, True),
    ("B2", 5350, False),
)


def row_of(bench, grids: dict) -> dict | None:
    wanted = set(grids.values())
    for row in _partitions(bench, "node-1"):
        if wanted <= {m["id"] for m in row["members"]}:
            return row
    return None


def run(bench) -> None:
    ctx = _founder(bench)
    bench.record(
        "config-defaults",
        bench.cluster.handover_config({"partition.bridgeSeconds": "1"}),
    )
    grids = {}
    for name, lateral, busy in LAYOUT:
        grids.update(
            stations(
                bench,
                "node-1",
                ctx.binding_identity,
                (
                    f"se2483-{name}",
                    lateral,
                    [(f"pbw-se2483-{name}", BUSY)] if busy else [],
                ),
            )
        )
    grids = {name.removeprefix("se2483-"): grid for name, grid in grids.items()}
    bench.record("grids", grids)
    ids = {grid: name for name, grid in grids.items()}

    # 1. One partition, and its cost rows once the A and B PBs have run for a while (the EMA is ~10 s)
    row = _poll(lambda: row_of(bench, grids), 90, 2)
    bench.check(
        "the five stations are one partition", row is not None, json.dumps(grids)
    )
    if row is None:
        raise ClusterError("the stations never formed one partition")

    def warmed():
        r = row_of(bench, grids)
        costs = {
            ids.get(c["id"], c["id"]): c["us"] for c in (r or {}).get("cost") or []
        }
        return (
            (r, costs)
            if costs.get("A", 0) > 1000 and costs.get("B", 0) > 1000
            else None
        )

    warm = _poll(warmed, 60, 2)
    pbs = [
        pb
        for pb in bench.cluster.node("node-1", "/pb-test-state")["pbs"]
        if pb["name"].startswith("pbw-se2483-")
    ]
    bench.record("pb-state", pbs)
    print(f"[pbs] {json.dumps(pbs)}", flush=True)
    ticks = {
        n: bench.cluster.node("node-1", f"/test-grid-ticks?grid={grids[n]}")
        for n in ("A", "A2")
    }
    bench.record("grid-ticks", ticks)
    print(f"[ticks] {json.dumps(ticks)}", flush=True)
    bench.check(
        "the A and B PBs run",
        len(pbs) == 2
        and all(
            pb["working"] and pb["instance"] and pb["termination"] in (None, "None")
            for pb in pbs
        ),
        json.dumps(pbs),
    )
    row, costs = warm or (row_of(bench, grids), {})
    bench.record(
        "cost-rows",
        {"cost": row.get("cost"), "simLoadUs": row.get("simLoadUs"), "named": costs},
    )
    print(
        f"[cost] simLoadUs={row.get('simLoadUs')} rows={json.dumps(costs)}", flush=True
    )
    quiet = max((costs.get(n, 0) for n in ("A2", "bridge", "B2")), default=0)
    bench.check(
        "cost rows: A and B (busy PBs) cost over 1000 us/s and over 10x any PB-less station",
        costs.get("A", 0) > 1000
        and costs.get("B", 0) > 1000
        and min(costs["A"], costs["B"]) > 10 * max(quiet, 1),
        json.dumps(costs),
    )
    bench.check(
        "cost rows are the costliest first, at most partition.costTop (10)",
        [c["us"] for c in row["cost"]]
        == sorted((c["us"] for c in row["cost"]), reverse=True)
        and len(row["cost"]) <= 10,
        json.dumps(row["cost"]),
    )
    slot = bench.cluster.node(
        "node-1", "/test-grid-cost?entities=" + ",".join(str(g) for g in grids.values())
    )
    slot_costs = {ids[int(k)]: v for k, v in slot["cost"].items()}
    bench.record("slot-cost", slot)
    bench.check(
        "the GridCost slot is published and agrees with the rows (within 50 %, they are a second apart)",
        slot["published"]
        and all(
            abs(slot_costs.get(n, -1) - costs.get(n, 0))
            <= 0.5 * max(costs.get(n, 0), 1)
            for n in ("A", "B")
        ),
        json.dumps(slot_costs),
    )
    bench.check(
        "no bridge under both thresholds",
        row.get("bridge") is None,
        json.dumps(row.get("bridge")),
    )

    def bridge_for(reason: str):
        bridge = (row_of(bench, grids) or {}).get("bridge") or {}
        return bridge if bridge.get("reason") == reason else None

    # 2. Over the member cap
    bench.record(
        "config-members",
        bench.cluster.handover_config(
            {"partition.bridgeSeconds": "1", "partition.oversizeMembers": "3"}
        ),
    )
    started = time.monotonic()
    found = _poll(lambda: bridge_for("members"), 30, 1)
    took = time.monotonic() - started
    bench.record("bridge-members", {"bridge": found, "seconds": round(took, 1)})
    print(f"[members] {json.dumps(found)} after {took:.1f} s", flush=True)
    found = found or {}
    bench.check(
        "members: the bridge is the bridge station, reason members, cut at the 4000 m floor",
        found.get("reason") == "members"
        and found.get("cutDistance") == 4000
        and found.get("members") == [grids["bridge"]],
        json.dumps(found),
    )
    bench.check(
        "members: one core on each side of the bridge, 2 members kept and 2 shed",
        len(found.get("cores") or []) == 2
        and {grids["A"], grids["A2"]} & set(found["cores"])
        and {grids["B"], grids["B2"]} & set(found["cores"])
        and (found.get("keep") or {}).get("members") == 2
        and (found.get("shed") or {}).get("members") == 2,
        json.dumps(found),
    )
    slot = bench.cluster.node("node-1", "/test-grid-cost?entities=" + str(grids["A"]))
    bench.check(
        "the Bridges slot lists the bridge station",
        slot.get("bridges") == [grids["bridge"]],
        json.dumps(slot),
    )
    bench.check(
        "the partition stays whole at the member cap (nothing removed it)",
        row_of(bench, grids) is not None,
    )

    # 3. Over the load threshold only
    bench.record(
        "config-load",
        bench.cluster.handover_config(
            {
                "partition.bridgeSeconds": "1",
                "partition.oversizeMembers": "0",
                "partition.bridgeLoadUs": "1",
            }
        ),
    )
    load = _poll(lambda: bridge_for("load"), 30, 1)
    bench.record("bridge-load", load)
    print(f"[load] {json.dumps(load)}", flush=True)
    load = load or {}
    bench.check(
        "load: reason load at the 12000 m split distance, no cut (A reaches every member)",
        load.get("reason") == "load"
        and load.get("cutDistance") == 12000
        and load.get("members") == [],
        json.dumps(load),
    )

    # 4. Both triggers off
    bench.record(
        "config-off",
        bench.cluster.handover_config(
            {"partition.oversizeMembers": "0", "partition.bridgeLoadUs": "0"}
        ),
    )
    off = _poll(
        lambda: (row_of(bench, grids) or {"bridge": 1}).get("bridge") is None or None,
        30,
        1,
    )
    slot = bench.cluster.node("node-1", "/test-grid-cost?entities=" + str(grids["A"]))
    bench.check(
        "off: no bridge, and the slot lists none",
        off is True and slot.get("bridges") == [],
        json.dumps(slot),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-partition-cost")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-PARTITION-COST",
        "SE-2483: per-grid simulation cost and bridge members in the partition report",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
