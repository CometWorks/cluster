"""SE-2893: hundreds of owned units save without flooding the Registry.

    python Test/unit_saves_scenario.py [--units 300] [--changing 60] [--toggled 20] [--seconds 90]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. node-1 spawns --units static stations far from the origin and the Registry makes each one a
unit owned by node-1. unit.saveSeconds is 5, so every unit is looked at every 5 s. Each pass the scenario adds stone
to --changing of them, more each pass so it stays over 5 % of what they hold. On the third pass it also turns a
battery off in --toggled of the others, a setting change. The rest stay as they are. While this runs for --seconds, the scenario times a Registry read
every 0.2 s, which waits for the same lock as the node heartbeats.

PASS when the Registry stays fast (no read over 250 ms, no heartbeat_slow line), no save fails,
the changing units are saved about once per pass and the toggled ones once more, the unchanged ones are skipped, and node-1 reports the age of its
units' saves.
"""

from __future__ import annotations

import argparse
import json
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterHttpError, wait_until
from scenarios_core import _lines

NODE = "node-1"
SAVE_SECONDS = 5
LATENCY_MS = 250


def node(bench, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(NODE, path, method, timeout=timeout)


def counters(bench) -> dict:
    return node(bench, "/ghosts")["shadow"]


def run(bench, units: int, changing: int, toggled: int, seconds: float) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                "offline.enabled": "false",
                # node-1 must keep every unit loaded: placement (on by default since SE-2946) would unload idle ones.
                "unit.placement": "false",
                "unit.saveSeconds": str(SAVE_SECONDS),
                "unit.saveMaxSeconds": "600",
                "unit.savesPerSecond": "30",
            }
        ),
    )
    # Far from the origin, so the stations stay on node-1 (see the flip rigs).
    grids = []
    for i in range(units):
        x, y = (i % 20) * 120.0, (i // 20) * 120.0
        spawned = node(
            bench, f"/shadow-test-spawn?x={x}&y={y}&z=60000&owner=0&pb=0", "POST"
        )
        grids.append(spawned["grid"])
    for grid in grids:
        try:
            bench.cluster.post(f"/registry/units/create?unit={grid}&node={NODE}")
        except ClusterHttpError as error:
            # node-1's own unit pass was faster.
            if "already has an owner row" not in str(error):
                raise
    wait_until(
        lambda: counters(bench)["unitSaves"] >= units,
        120,
        "every unit has its first save",
    )
    moving = grids[:changing]
    switched = grids[changing : changing + toggled]
    before = counters(bench)
    slow_before = len(_lines(bench, NODE, r"heartbeat_slow ms="))

    latencies: list[float] = []
    stop = threading.Event()

    def probe() -> None:
        while not stop.is_set():
            started = time.perf_counter()
            bench.cluster.get("/registry/units")
            latencies.append((time.perf_counter() - started) * 1000)
            stop.wait(0.2)

    prober = threading.Thread(target=probe, daemon=True)
    prober.start()
    passes = 0
    ends = time.time() + seconds
    while time.time() < ends:
        passes += 1
        node(
            bench,
            f"/shadow-test-cargo?grids={','.join(map(str, moving))}&kg={100 * passes}",
            "POST",
        )
        if passes == 3:
            node(
                bench,
                f"/shadow-test-toggle?grids={','.join(map(str, switched))}",
                "POST",
            )
        time.sleep(SAVE_SECONDS)
    stop.set()
    prober.join()
    time.sleep(SAVE_SECONDS)
    after = counters(bench)

    saves = after["unitSaves"] - before["unitSaves"]
    unchanged = after["unitSavesUnchanged"] - before["unitSavesUnchanged"]
    errors = after["unitSaveErrors"] - before["unitSaveErrors"]
    slow = len(_lines(bench, NODE, r"heartbeat_slow ms=")) - slow_before
    latencies.sort()
    summary = {
        "units": units,
        "changing": changing,
        "toggled": toggled,
        "passes": passes,
        "saves": saves,
        "unchanged": unchanged,
        "deferred": after["unitSavesDeferred"] - before["unitSavesDeferred"],
        "errors": errors,
        "registryReads": len(latencies),
        "readP50Ms": round(latencies[len(latencies) // 2], 1),
        "readP99Ms": round(latencies[int(len(latencies) * 0.99)], 1),
        "readMaxMs": round(latencies[-1], 1),
        "heartbeatSlow": slow,
        "ownedUnits": after["ownedUnits"],
        "oldestSaveAgeS": after["oldestUnitSaveAgeS"],
        "p95SaveAgeS": after["p95UnitSaveAgeS"],
    }
    bench.record("summary", summary)
    print("SUMMARY " + json.dumps(summary))
    bench.check("no save failed", errors == 0, str(errors))
    bench.check(
        f"every Registry read under {LATENCY_MS} ms",
        summary["readMaxMs"] < LATENCY_MS,
        json.dumps(summary),
    )
    bench.check(
        "no heartbeat_slow",
        slow == 0,
        str(slow),
    )
    bench.check(
        "the changing units are saved about once per pass, the toggled ones once",
        changing * (passes - 1) + toggled <= saves <= changing * (passes + 2) + toggled,
        f"{saves} saves, {changing} x {passes} passes + {toggled}",
    )
    bench.check(
        "the unchanged units are skipped",
        unchanged >= (units - changing) * (passes - 1) - toggled,
        f"{unchanged} skipped, {units - changing} x {passes} passes",
    )
    bench.check(
        "node-1 reports its units' save ages",
        after["ownedUnits"] == units and 0 < after["p95UnitSaveAgeS"] <= 600,
        json.dumps(summary),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--units", type=int, default=300)
    parser.add_argument("--changing", type=int, default=60)
    parser.add_argument("--toggled", type=int, default=20)
    parser.add_argument("--seconds", type=float, default=90)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-saves")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.units, args.changing, args.toggled, args.seconds)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-SAVES",
        "SE-2893: hundreds of owned units save without flooding the Registry",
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
