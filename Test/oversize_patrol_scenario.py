"""SE-2389: a piece the oversize split cut off stays off while it patrols across the 3000-4000 m band.

    cd Test && PYTHONPATH=$PWD uv run python oversize_patrol_scenario.py   (host.env done)

WA + one regular node, no client. partition.oversizeMembers=3. Four static 1-block grids 100 m apart are the base, a
fifth one ("drone") starts 2.5 km off its end, inside the merge distance D = 3000 m, so all five share a partition of
5 members, over the cap with no gap to cut. The bench then moves the drone (the test plugin's /test-position, which
also runs a membership pass) out to 4.6 km, past the oversize floor D + margin = 4000 m, and back to 2.5 km, six
times, and waits after each move until the node shows the change or 20 s pass. On a build without the fix every
round is a split and a merge (12 topology commits); with it the drone is cut off once and never merged back.
Last, the drone is moved to touch the base: touching grids merge over the cap on both builds.
OVERSIZE_PATROL_PARTITION_WORLDS=true runs it with physics.partitionWorlds on, as live has it since cluster 0.3.64.
Prints a pass/fail line per check and the commit counts.
"""

from __future__ import annotations

import json
import os
import re
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_core import _lines, _partitions

NODE = "node-1"
BASE_X = 400000.0  # far from the world's own content at the origin
ROUNDS = 6
OUT_M, IN_M, TOUCH_M = 4600.0, 2500.0, 3.0
WAIT_S = 20.0
# physics.partitionWorlds (SE-2533, on live): OVERSIZE_PATROL_PARTITION_WORLDS=true runs the patrol with it on.
PARTITION_WORLDS = os.environ.get("OVERSIZE_PATROL_PARTITION_WORLDS", "false").lower()


def node(bench, path: str, method: str = "GET", timeout: float = 40):
    return bench.cluster.node(NODE, path, method=method, timeout=timeout)


def require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:500]):
        raise ClusterError(f"{label}: {detail[:500]}")


def partition_of(bench, grid: int) -> int | None:
    for row in _partitions(bench, NODE):
        if any(member.get("id") == grid for member in row.get("members") or []):
            return row["id"]
    return None


def together(bench, a: int, b: int) -> bool:
    pa = partition_of(bench, a)
    return pa is not None and pa == partition_of(bench, b)


def settle(bench, a: int, b: int, want: bool) -> bool:
    """Waits until a and b share a partition (want) or not; the state at the timeout otherwise."""
    try:
        wait_until(
            lambda: together(bench, a, b) == want, WAIT_S, "layout", interval=0.5
        )
    except ClusterError:
        pass
    return together(bench, a, b)


def commits(bench, partition: int) -> tuple[int, int]:
    """Distinct merge and split commits that name the partition (each node line shows up twice in the logs)."""
    named = re.compile(rf"(inputs|outputs)=([0-9]+,)*{partition}\b")
    seen = {
        line[line.index("topology") :]
        for line in _lines(bench, NODE, r"topology (Merge|Split) committed")
    }
    seen = {line for line in seen if named.search(line)}
    return (
        sum("topology Merge" in line for line in seen),
        sum("topology Split" in line for line in seen),
    )


def place(bench, grid: int, relative: int, x: float) -> None:
    node(
        bench,
        f"/test-position?entity={grid}&relativeTo={relative}&x={x}&y=0&z=0",
        "POST",
    )


def run(bench) -> None:
    bench.start_cluster(nodes=["wa-1", NODE])
    routes = (node(bench, "/test-plugin") or {}).get("routes") or []
    require(
        bench,
        "setup: the test plugin serves /test-position and /trash-test-spawn",
        "POST /test-position" in routes and "POST /trash-test-spawn" in routes,
        f"{len(routes)} routes",
    )
    config = {
        "partition.oversizeMembers": "3",
        "physics.partitionWorlds": PARTITION_WORLDS,
    }
    bench.record("config", bench.cluster.handover_config(config))
    require(
        bench,
        f"setup: the node runs with {config}",
        wait_until(
            lambda: all(
                str((node(bench, "/cluster/config").get("values") or {}).get(key))
                == value
                for key, value in config.items()
            ),
            30,
            "config",
            interval=1,
        ),
    )
    base = []
    for i in range(4):
        spawned = node(
            bench,
            f"/trash-test-spawn?x={BASE_X + i * 100}&y=0&z=0&static=true&blocks=1",
            "POST",
        )
        base.append(int(spawned["grid"]))
    drone = int(
        node(
            bench,
            f"/trash-test-spawn?x={BASE_X + 300 + IN_M}&y=0&z=0&static=true&blocks=1",
            "POST",
        )["grid"]
    )
    place(bench, drone, base[-1], IN_M)
    try:
        wait_until(
            lambda: all(together(bench, base[0], g) for g in base[1:] + [drone]),
            60,
            "one partition",
            interval=1,
        )
    except ClusterError:
        pass
    row = next(
        (
            r
            for r in _partitions(bench, NODE)
            if r["id"] == partition_of(bench, base[0])
        ),
        {},
    )
    bench.record("00-start", row)
    require(
        bench,
        "setup: the base and the drone 2.5 km off it are one partition of 5 members (over the cap of 3)",
        together(bench, base[0], drone) and len(row.get("members") or []) == 5,
        json.dumps([m.get("id") for m in row.get("members") or []]),
    )

    time.sleep(5)  # the setup's commits reach the log before the count starts
    home = partition_of(bench, base[0])
    merges0, splits0 = commits(bench, home)
    rounds = []
    for i in range(ROUNDS):
        place(bench, drone, base[-1], OUT_M)
        out_together = settle(bench, base[0], drone, False)
        time.sleep(11)  # past the 10 s merge age gate of a piece just cut off
        place(bench, drone, base[-1], IN_M)
        in_together = settle(bench, base[0], drone, True)
        rounds.append(
            {"round": i + 1, "outTogether": out_together, "inTogether": in_together}
        )
        print(
            f"  round {i + 1}: out -> {'together' if out_together else 'apart'}, in -> {'together' if in_together else 'apart'}"
        )
    merges, splits = commits(bench, home)
    merges, splits = merges - merges0, splits - splits0
    bench.record(
        "10-patrol",
        {
            "rounds": rounds,
            "merges": merges,
            "splits": splits,
            "lines": _lines(bench, NODE, r"topology (Merge|Split) committed")[-30:],
        },
    )
    print(f"  patrol: {merges} merge(s), {splits} split(s) in {ROUNDS} rounds")
    bench.check(
        "patrol: the drone was cut off from the base",
        not rounds[0]["outTogether"],
        json.dumps(rounds[0]),
    )
    bench.check(
        "patrol: the drone never merged back while it patrolled 2.5-4.6 km off the base",
        not any(r["inTogether"] for r in rounds),
        json.dumps(rounds),
    )
    bench.check(
        "patrol: at most one split and no merge on the node",
        merges == 0 and splits <= 1,
        f"{merges} merge(s), {splits} split(s)",
    )

    # The exception: touching grids merge over the cap.
    place(bench, drone, base[-1], OUT_M)
    settle(bench, base[0], drone, False)
    time.sleep(11)
    place(bench, drone, base[-1], TOUCH_M)
    touched = settle(bench, base[0], drone, True)
    bench.record(
        "20-touch",
        {
            "together": touched,
            "lines": _lines(bench, NODE, r"topology Merge committed")[-3:],
        },
    )
    bench.check(
        "touch: the drone touching the base merges into it over the cap", touched
    )
    bench.exercised(base=base, drone=drone, merges=merges, splits=splits)


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-oversize-patrol")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-OVERSIZE-PATROL",
        "SE-2389: a piece the oversize split cut off stays off while it patrols across the 3000-4000 m band",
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
