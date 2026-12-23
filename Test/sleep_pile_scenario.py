"""SE-3029: how a large heap and many parked ships go back to sleep as units load, and what it costs.

    python Test/sleep_pile_scenario.py [--pile 216] [--ships 30]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. A new one-block ship flies past at 4 m/s, 500 m off, in each part.

  heap    a station (a unit) loads from its save into contact with a sleeping heap of --pile one-block ships.
  ships   --ships parked one-block ships, 500 m apart, load from their saves at once. Three rounds.
  moving  some of the heap get 1 m/s and another of it is put to sleep in the same frame: the speed give-back.

Reports how many of them are awake over 60 s, and the time of SleepIsland and WithMoving per call and per frame.
PASS when the flying ship keeps its speed and all others sleep after 60 s. A package whose SleepIsland returns
nothing (before SE-3029) skips the last part. Times taken beside other work on the host are rough.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterHttpError, wait_until
from far_sleep_scenario import MPS, block, bodies, push, unload
from keep_asleep_scenario import NODE, node, station

WATCH_SECONDS = 60


def watch(bench, grids: list[int]) -> dict:
    """The number of awake grids over time from now on, the start of the load, and when the last one fell asleep for
    good."""
    counts = []
    start = time.monotonic()
    while (at := time.monotonic() - start) < WATCH_SECONDS:
        counts.append((round(at, 2), bodies(bench, grids)["awake"]))
        time.sleep(0.02 if at < 10 else 2)
    last = max((i for i, (_, awake) in enumerate(counts) if awake), default=-1)
    return {
        "first": counts[0],
        "most": max(awake for _, awake in counts),
        "asleepAfter": counts[last + 1][0] if last + 1 < len(counts) else None,
        "awakeAtEnd": bodies(bench, grids)["awake"],
        "changes": [
            c for i, c in enumerate(counts) if i == 0 or c[1] != counts[i - 1][1]
        ][:25],
    }


def load(bench, units: list[int]) -> None:
    """Loads the units at once."""
    with ThreadPoolExecutor(len(units)) as pool:
        list(
            pool.map(
                lambda unit: bench.cluster.post(
                    f"/registry/units/load?unit={unit}&node={NODE}"
                ),
                units,
            )
        )
    wait_until(
        lambda: all(
            (s := station(bench, unit))["present"] and not s["ghost"] for unit in units
        ),
        120,
        "node-1 simulates the units again",
    )


def own(bench, unit: int) -> None:
    try:
        bench.cluster.post(f"/registry/units/create?unit={unit}&node={NODE}")
    except ClusterHttpError as error:
        if "already has an owner row" not in str(error):
            raise


def part(bench, name: str, others: list[int], units: list[int], at: tuple) -> dict:
    ship = block(bench, *at)
    push(bench, ship)
    node(bench, "/sleep-stats", "POST")
    with ThreadPoolExecutor(1) as pool:
        watching = pool.submit(watch, bench, others + units)
        load(bench, units)
        watched = watching.result()
    result = {
        "watch": watched,
        "speed": bodies(bench, [ship])["speeds"][0],
        "times": node(bench, "/sleep-stats", "POST"),
    }
    bench.record(name, result)
    print(f"{name}: {json.dumps(result)}", flush=True)
    bench.check(
        f"{name}: the flying ship keeps {MPS} m/s",
        abs(result["speed"] - MPS) < 0.1,
        str(result["speed"]),
    )
    bench.check(
        f"{name}: all sleep after {WATCH_SECONDS} s",
        result["watch"]["awakeAtEnd"] == 0,
        json.dumps(result["watch"]),
    )
    return result


def run(bench, pile: int, ships: int) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                "offline.enabled": "false",
                "unit.placement": "false",
                "unit.saveSeconds": "2",
                "unit.keepAsleep": "true",
            }
        ),
    )
    z = 60000
    grid = node(
        bench, f"/shadow-test-spawn?x=0&y=0&z={z}&owner=0&pb=0&static=0", "POST"
    )["grid"]
    parked = [
        block(bench, 5000.0 + 500 * (i % 6), 500.0 * (i // 6)) for i in range(ships)
    ]
    for unit in [grid, *parked]:
        own(bench, unit)
    wait_until(
        lambda: node(bench, "/ghosts")["shadow"]["unitSaves"] >= 1 + ships,
        120,
        "the units have their first saves",
    )
    time.sleep(5)
    unload(bench, [grid, *parked])

    wide = round(pile ** (1 / 3))
    heap = node(
        bench,
        f"/shadow-test-pile?x=0&y=-2.5&z={z}&count={pile}&wide={wide}",
        "POST",
        timeout=300,
    )["grids"]
    node(bench, "/shadow-test-sleep?grids=" + ",".join(map(str, heap)), "POST")
    time.sleep(5)
    before = bodies(bench, heap)
    bench.check(
        "the heap sleeps before the load",
        before["live"] == pile and before["awake"] == 0,
        f"live {before['live']}, awake {before['awake']}",
    )
    part(bench, "heap", heap, [grid], (0.0, 500.0))
    for number in range(3):
        part(
            bench,
            f"ships {number + 1}",
            [],
            parked,
            (5000.0, -500.0 - 100 * number),
        )
        unload(bench, parked)

    for movers in (1, 20):
        node(bench, "/sleep-stats", "POST")
        beside = node(
            bench,
            f"/sleep-beside-moving?movers={movers}&grids=" + ",".join(map(str, heap)),
            "POST",
        )
        # The reply is from the same frame, and a body put to sleep loses its speed only with the next step. The last
        # ships of the heap are at its +x side: they fly off.
        time.sleep(1)
        later = bodies(bench, heap[-movers:])
        beside["later"] = {"awake": later["awake"], "slowest": min(later["speeds"])}
        beside["times"] = node(bench, "/sleep-stats", "POST")
        bench.record(f"moving {movers}", beside)
        print(f"moving {movers}: {json.dumps(beside)}", flush=True)
        if beside["slept"] is None:
            continue
        bench.check(
            f"moving {movers}: the moving ones keep their speed",
            beside["later"]["awake"] == movers and beside["later"]["slowest"] > 0.9,
            json.dumps(beside),
        )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pile", type=int, default=216)
    parser.add_argument("--ships", type=int, default=30)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-sleep-pile")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.pile, args.ships)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-SLEEP-PILE",
        "SE-3029: a large heap and many parked ships go back to sleep as units load",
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
