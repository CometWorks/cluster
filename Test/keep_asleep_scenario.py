"""SE-2898: a unit loads without waking the resting physics around it.

    python Test/keep_asleep_scenario.py [--pile 10]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. Run twice, first with unit.keepAsleep off (the old behavior, for comparison), then on. Each
run spawns a station as a ship (no programmable block), makes it a unit of node-1 and unloads it, so no node holds
it. Then node-1 spawns a row of --pile one-block ships right under where the station was, each touching the next and
the station's bottom row, and puts them to sleep: a resting pile. The Registry loads the unit on node-1 again, from
its parked save, into contact with the pile.

PASS when, with unit.keepAsleep on, node-1 logged unit_keep_asleep for the unit with the whole pile as its neighbors,
neither the pile nor the station is awake ten frames after the load, and both still sleep 3 s later. The run with the
knob off is reported (how many pile bodies the load woke), not checked: Havok puts a pile at rest in zero gravity back
to sleep on its own within seconds, so the cost of the wake is the frames in between.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _lines

NODE = "node-1"


def node(bench, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(NODE, path, method, timeout=timeout)


def station(bench, grid: int) -> dict:
    return node(bench, f"/shadow-test-state?grid={grid}")


def awake(bench, grids: list[int]) -> dict:
    state = node(bench, "/shadow-test-awake?grids=" + ",".join(map(str, grids)))
    return {"live": state["live"], "awake": state["awake"]}


def row(bench, grid: int) -> dict:
    return next(
        r for r in bench.cluster.get("/registry/units") if int(r["Unit"]) == grid
    )


def load_beside_pile(bench, on: bool, x: float, pile: int) -> dict:
    bench.cluster.handover_config({"unit.keepAsleep": str(on).lower()})
    grid = node(
        bench,
        f"/shadow-test-spawn?x={x}&y=0&z=60000&owner=0&pb=0&static=0",
        "POST",
    )["grid"]
    bench.cluster.post(f"/registry/units/create?unit={grid}&node={NODE}")
    wait_until(
        lambda: node(bench, "/ghosts")["shadow"]["unitSaves"] >= 1,
        60,
        "the unit has its first save",
    )
    bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(lambda: row(bench, grid)["Offline"], 60, "the unit goes offline")
    wait_until(
        lambda: not station(bench, grid)["present"], 30, "node-1 dropped the station"
    )
    # The station's bottom row is at y 0 (local y 0 maps to world +y): the pile sits one block under it.
    blocks = node(
        bench, f"/shadow-test-pile?x={x}&y=-2.5&z=60000&count={pile}", "POST"
    )["grids"]
    node(bench, "/shadow-test-sleep?grids=" + ",".join(map(str, blocks)), "POST")
    time.sleep(3)
    before = awake(bench, blocks)
    bench.cluster.post(f"/registry/units/load?unit={grid}&node={NODE}")
    wait_until(
        lambda: (s := station(bench, grid))["present"] and not s["ghost"],
        60,
        "node-1 simulates the unit again",
    )
    time.sleep(3)
    return {
        "grid": grid,
        "pileBefore": before,
        "pileAfter": awake(bench, blocks),
        "station": awake(bench, [grid]),
        "logged": [
            line
            for line in _lines(bench, NODE, r"unit_keep_asleep unit=")
            if f"unit={grid} " in line
        ],
    }


def run(bench, pile: int) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            # The rig unloads and loads the unit itself: placement (on by default since SE-2946) would too.
            {
                "offline.enabled": "false",
                "unit.placement": "false",
                "unit.saveSeconds": "2",
            }
        ),
    )
    off = load_beside_pile(bench, False, 0.0, pile)
    bench.record("keepAsleep=false", off)
    print(f"keepAsleep=false: {json.dumps(off)}", flush=True)
    on = load_beside_pile(bench, True, 2000.0, pile)
    bench.record("keepAsleep=true", on)
    print(f"keepAsleep=true: {json.dumps(on)}", flush=True)
    bench.check(
        "the pile slept before the load",
        on["pileBefore"] == {"live": pile, "awake": 0},
        json.dumps(on["pileBefore"]),
    )
    logged, before = fields(on), fields(off)
    bench.check(
        "node-1 logged unit_keep_asleep with the pile as neighbors",
        logged.get("neighbors") == str(pile) and logged.get("resting") == "1",
        json.dumps(logged),
    )
    bench.check(
        "ten frames after the load no pile body and not the station is awake",
        logged.get("neighborsAwake10") == "0" and logged.get("awake10") == "0",
        f"on {json.dumps(logged)}, off {json.dumps(before)}",
    )
    bench.check(
        "3 s after the load the pile and the station sleep",
        on["pileAfter"] == {"live": pile, "awake": 0}
        and on["station"] == {"live": 1, "awake": 0},
        f"pile {json.dumps(on['pileAfter'])}, station {json.dumps(on['station'])}",
    )


def fields(result: dict) -> dict:
    """The unit_keep_asleep line's key=value pairs."""
    line = result["logged"][-1] if result["logged"] else ""
    return dict(
        part.split("=", 1)
        for part in line.split("unit_keep_asleep ", 1)[-1].split()
        if "=" in part
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pile", type=int, default=10)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-keep-asleep")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.pile)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-ASLEEP",
        "SE-2898: a unit loads without waking the resting physics around it",
        "1",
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
