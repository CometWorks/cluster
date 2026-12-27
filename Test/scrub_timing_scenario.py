"""SE-3259: how long the plugin's scrub holds up the game thread of a node with many objects loaded.

    python Test/scrub_timing_scenario.py [--limit 16]   (Test/'s virtualenv, host.env done)

WA + node-1 + one client. The game fills the neighbor lists of grids within 2.5 m of each other, and only while they are
in a player's outermost ring, from 1,280 m on. So 300 small grids stand 2 m apart in rows of 30; the player sees them from
2 km, flies through them and goes back out. Far away, grids of cargo containers are added in steps, up to about 100,000 replicated objects.
The plugin's own scrub is off; the test runs it on the game thread and times it:

  warm    20 runs in a row at each size, nothing closed since the last one: the least it can take
  idle    seven single runs 3 s apart, as the plugin's own come once a minute, with nothing closed; the same for the
          part that clears neighbor lists
  closed  at each size, three times: 200 small grids that the player saw close, then one run

PASS when no run took longer than --limit ms. The last line has the time per 10,000 objects.
"""

from __future__ import annotations

import argparse
import json
import os
import statistics
import sys
import time
from datetime import datetime, timezone

import bench as bench_module

NODE = "node-1"
CLIENT_ID = 1234567890
FIELD = (30, 10)  # grids in a row, rows
GAP, ROW = 7, 30  # meters from one 5 m grid to the next, and between the rows
AWAY = 2_000  # the player's place, in the outermost ring
AT, FAR = 60_000, 260_000  # z of the player's field and of the far grids
STEPS = (0, 1, 2, 2)  # rows of 20 grids with 500 containers each, added at each step


def run(bench, limit: float) -> None:
    os.environ["CLUSTER_GROUP_SCRUB_SECONDS"] = "0"
    bench.start_cluster()
    bench.cluster.handover_config(
        {"unit.placement": "false", "unit.idleSeconds": "3600"}
    )

    def node(path: str, method: str = "GET") -> dict:
        return bench.cluster.node(NODE, path, method, timeout=180)

    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    count, lines = FIELD

    def rows_of(name: str, grids: int, rows: int, z: int) -> None:
        for line in range(rows):
            row = f"grids={grids}&blocks=8&row=0&gap={GAP}&z={z + line * ROW}"
            node(f"/scrub-load?name={name}&{row}", "POST")
            time.sleep(0.5)

    def go_out() -> None:
        node(f"/teleport?client={CLIENT_ID}&x={AWAY}&y=20&z={AT}", "POST")

    go_out()
    rows_of("near", count, lines, AT)
    time.sleep(40)  # the outermost ring is updated every 16 s
    node(f"/teleport?client={CLIENT_ID}&x=-60&y=20&z={AT}", "POST")
    time.sleep(3)
    leg = api.character_move_to(270, 20, AT + 270, speed="fly", timeout=60, reach=5)
    go_out()
    time.sleep(20)
    seen = node("/scrub-timing?runs=1&part=neighbors")
    print(f"FLOWN {leg.get('reached')} {json.dumps(seen)}", flush=True)
    bench.check(
        "the grids around the player have each other in their neighbor lists",
        seen["filled"] >= 200,
        json.dumps(seen),
    )

    rows, row = [], 0
    for step in STEPS:
        for _ in range(step):
            # few at a time: the game thread has to answer in between
            for first in range(0, 20, 5):
                node(f"/scrub-load?row={row}&first={first}&z={FAR}", "POST")
                time.sleep(1)
            row += 1
        time.sleep(15)
        warm = node("/scrub-timing?runs=20")
        idle, part = [], []
        for _ in range(7):
            time.sleep(3)
            idle.append(node("/scrub-timing?runs=1&part=")["scrubMs"][0])
            time.sleep(3)
            alone = node("/scrub-timing?runs=1&part=neighbors")["neighborsMs"]
            part += alone or []
        closed = []
        for _ in range(3):
            rows_of("closing", 25, 8, AT + 600)
            time.sleep(36)
            node("/scrub-timing?runs=1")
            gone = node("/scrub-close?name=closing", "POST")["grids"]
            time.sleep(3)
            closed.append({"grids": gone, **node("/scrub-timing?runs=1")})
        result = {
            "objects": warm["objects"],
            "looked": warm["looked"],
            "filled": warm["filled"],
            "warmMedianMs": round(statistics.median(warm["scrubMs"]), 2),
            "idleMedianMs": statistics.median(idle),
            "idleMs": idle,
            "neighborsMedianMs": statistics.median(part) if part else None,
            "neighborsMs": part,
            "closedMedianMs": statistics.median(e["scrubMs"][0] for e in closed),
            "closedMs": [each["scrubMs"][0] for each in closed],
            "closedInLists": [each["closed"] for each in closed],
            "lookedThen": [each["looked"] for each in closed],
        }
        rows.append(result)
        print("SCRUB " + json.dumps(result), flush=True)
        longest = max(*idle, *result["closedMs"])
        bench.check(
            f"{result['objects']} objects: the scrub takes at most {limit} ms",
            longest <= limit,
            json.dumps(result),
        )
    first, last = rows[0], rows[-1]
    bench.check("100,000 objects at the end", last["objects"] >= 90_000, str(last))
    more = (last["objects"] - first["objects"]) / 10_000
    slope = {
        name: round((last[name] - first[name]) / more, 3)
        for name in (
            "warmMedianMs",
            "idleMedianMs",
            "neighborsMedianMs",
            "closedMedianMs",
        )
        if last[name] is not None
    }
    bench.record("scrub", {"rows": rows, "msPer10000": slope})
    print("PER10000 " + json.dumps(slope), flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--limit", type=float, default=16)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-scrub-timing")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.limit)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-SCRUB-TIMING",
        "SE-3259: the scrub of closed objects keeps the node's frames short",
        "1",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for check in outcome.checks:
        if not check.passed:
            print(f"FAILED {check.label}: {check.detail}")
    passed = sum(check.passed for check in outcome.checks)
    print(f"{passed}/{len(outcome.checks)} checks passed")
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
