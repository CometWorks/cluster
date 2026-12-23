"""SE-3029: a unit put to sleep as it loads doesn't stop a ship flying far away.

    python Test/far_sleep_scenario.py [--rounds 10]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. In every round a new one-block ship flies at 4 m/s in open space and node-1 loads one to three
parked one-block ships, 500 m or more from it and 500 m from each other, from their saves, and puts them to sleep
(unit.keepAsleep). Havok keeps the flying ship and a parked one in the same island, though nothing connects them. The
ship is new each time because Havok seldom does that with one that was stopped or split off before.

PASS when the ship still flies at 4 m/s after every round, the parked ships sleep within 3 s of the load and they still
sleep at the end of the round. A load of several ships at once can wake one of them again, so ten frames after the load
one may be awake; that count is printed.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterHttpError, wait_until
from keep_asleep_scenario import NODE, node, row, station
from scenarios_core import _lines

MPS = 4.0
SLEEP_SECONDS = 3.0  # a parked ship sleeps by then, and still at that time


def bodies(bench, grids: list[int]) -> dict:
    return node(bench, "/shadow-test-awake?grids=" + ",".join(map(str, grids)))


def block(bench, x: float, y: float) -> int:
    return node(bench, f"/shadow-test-pile?x={x}&y={y}&z=60000&count=1", "POST")[
        "grids"
    ][0]


def push(bench, grid: int) -> None:
    node(bench, f"/shadow-test-push?grids={grid}&mps={MPS}", "POST")


def unload(bench, units: list[int]) -> None:
    for unit in units:
        bench.cluster.post(f"/registry/units/unload?unit={unit}")
    for unit in units:
        wait_until(
            lambda: row(bench, unit)["Offline"] and not station(bench, unit)["present"],
            60,
            f"node-1 dropped {unit}",
        )


def run(bench, rounds: int) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            # The rig unloads and loads the units itself.
            {
                "offline.enabled": "false",
                "unit.placement": "false",
                "unit.saveSeconds": "2",
                "unit.keepAsleep": "true",
            }
        ),
    )
    parked = [block(bench, 0.0, 500.0 * i) for i in range(1, 4)]
    for unit in parked:
        try:
            bench.cluster.post(f"/registry/units/create?unit={unit}&node={NODE}")
        except ClusterHttpError as error:
            # node-1's own unit pass was faster.
            if "already has an owner row" not in str(error):
                raise
    wait_until(
        lambda: node(bench, "/ghosts")["shadow"]["unitSaves"] >= len(parked),
        60,
        "the parked ships have their first saves",
    )
    unload(bench, parked)
    results = []
    for number in range(rounds):
        ship = block(bench, 0.0, -100.0 * number)
        push(bench, ship)
        units = parked[: 1 + number % len(parked)]
        before = bodies(bench, [ship])
        logged = len(_lines(bench, NODE, r"unit_keep_asleep unit="))
        for unit in units:
            bench.cluster.post(f"/registry/units/load?unit={unit}&node={NODE}")
        for unit in units:
            wait_until(
                lambda: (s := station(bench, unit))["present"] and not s["ghost"],
                60,
                f"node-1 simulates {unit} again",
            )
        loaded = time.monotonic()
        # Both sleeps are over once the line is there, ten frames after the load.
        wait_until(
            lambda: len(_lines(bench, NODE, r"unit_keep_asleep unit=")) - logged
            >= len(units),
            30,
            "node-1 logged unit_keep_asleep for each",
        )
        after = bodies(bench, [ship])
        rest = bodies(bench, units)
        flew = after["positions"][0][0] - before["positions"][0][0]
        awake = rest["awake"]
        while awake and time.monotonic() - loaded < SLEEP_SECONDS:
            time.sleep(0.1)
            awake = bodies(bench, units)["awake"]
        asleep_after = None if awake else round(time.monotonic() - loaded, 1)
        time.sleep(max(0.0, SLEEP_SECONDS - (time.monotonic() - loaded)))
        results.append(
            {
                "parked": len(units),
                "before": before["speeds"][0],
                "after": after["speeds"][0],
                "flew": round(flew, 1),
                "parkedAwake": rest["awake"],
                "asleepAfter": asleep_after,
                "awakeAtEnd": bodies(bench, units)["awake"],
            }
        )
        print(json.dumps(results[-1]), flush=True)
        node(bench, f"/shadow-test-push?grids={ship}&mps=0", "POST")
        node(bench, f"/shadow-test-sleep?grids={ship}", "POST")
        unload(bench, units)
        time.sleep(0.5)
    bench.record("rounds", results)
    kept = [r for r in results if abs(r["after"] - MPS) < 0.1]
    bench.check(
        f"the ship 500 m away keeps {MPS} m/s in all {rounds} rounds",
        len(kept) == rounds and all(r["before"] > MPS - 0.1 for r in results),
        f"kept in {len(kept)}: " + json.dumps(results),
    )
    awake10 = sum(r["parkedAwake"] for r in results)
    print(f"awake ten frames after the load: {awake10} parked ships", flush=True)
    asleep = [
        r for r in results if r["asleepAfter"] is not None and r["awakeAtEnd"] == 0
    ]
    bench.check(
        f"the parked ships sleep within {SLEEP_SECONDS:g} s of the load and at the end of the round",
        len(asleep) == rounds,
        f"in {len(asleep)} of {rounds}; awake ten frames after the load: {awake10}",
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=10)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-far-sleep")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.rounds)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-FAR-SLEEP",
        "SE-3029: a unit put to sleep as it loads doesn't stop a ship flying far away",
        "1",
        results,
    )
    print(json.dumps({"error": outcome.error, "results": str(results)}))
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ") + f"{item.label} - {item.detail}"
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
