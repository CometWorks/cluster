"""SE-2849: a node with hundreds of units that have antennas keeps its frames short.

    python Test/unit_antennas_scenario.py [--units 300] [--seconds 120] [--limit 500]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. Spawns --units static stations on node-1, each with a battery and a radio antenna, every third
one with a remote control and every fiftieth with a laser antenna. Once node-1 owns them all as units, it measures the
node's frames for --seconds. The report of the units' offline facts, every 5 s, once read all antennas of the node per
unit: with 300 real units a frame of about 2 s came every 5 s.

PASS when node-1 owns every station, all their antennas and remote controls work, no measured frame took longer than
--limit ms, and the simulation ran at 0.95 or more of full speed.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from keep_asleep_scenario import NODE


def spawn(bench, count: int, owner: int = 0, at=(0.0, 0.0, 60000.0), name=NODE) -> int:
    """COUNT stations 90 m apart, in layers of 15 x 15. Returns how many were spawned."""

    def one(n: int) -> bool:
        x, y, z = n % 15 - 7, n // 15 % 15 - 7, n // 225
        path = (
            f"/antenna-station-spawn?x={at[0] + x * 90}&y={at[1] + y * 90}&z={at[2] + z * 90}&owner={owner}"
            f"&size={20 if n % 60 == 0 else 12 if n % 12 == 0 else 6}"
            f"&remote={int(n % 3 == 0)}&laser={int(n % 50 == 0)}"
        )
        return bool(bench.cluster.node(name, path, "POST", timeout=120)["grid"])

    with ThreadPoolExecutor(8) as pool:
        return sum(pool.map(one, range(count)))


def utc(text: str) -> float:
    return (
        datetime.fromisoformat(text[:26].rstrip("Z"))
        .replace(tzinfo=timezone.utc)
        .timestamp()
    )


def measure(bench, seconds: int, name=NODE) -> dict:
    """NAME's frames over 50 ms, with the time of each, and its simulation speed over the next SECONDS."""
    bench.cluster.handover_config({"hitch.thresholdMs": "50"})
    time.sleep(3)
    first = bench.cluster.node(name, "/antenna-station-state", timeout=120)
    begin = time.time()
    time.sleep(seconds)
    last = bench.cluster.node(name, "/antenna-station-state", timeout=120)
    took = time.time() - begin
    rows = bench.cluster.node(name, "/hitches", timeout=120)["hitches"]
    slow = [
        (round(utc(row["Utc"]) - begin, 1), round(row["Ms"]))
        for row in rows
        if begin <= utc(row["Utc"]) <= begin + took
    ]
    frames = sorted((ms for _, ms in slow), reverse=True)
    return {
        **last,
        "seconds": round(took, 1),
        "longestMs": frames[0] if frames else 50,
        "longest": frames[:8],
        "over250PerMinute": round(sum(ms > 250 for ms in frames) / took * 60, 1),
        "over50PerMinute": round(len(frames) / took * 60, 1),
        "simSpeed": round((last["frame"] - first["frame"]) / took / 60, 3),
        # The rhythm names the source: every 5 s the report of the units' offline facts, every 1 s the lifecycle.
        "slowAtMs": slow[:150],
    }


def run(bench, units: int, seconds: int, limit: int) -> None:
    bench.start_cluster()
    # No player is near: the stations would go offline after unit.idleSeconds. The save rate is for the
    # setup only, or the first saves of the new units run into the measurement.
    bench.cluster.handover_config(
        {
            "unit.placement": "false",
            "unit.savesPerSecond": "1000",
            "unit.saveBytesPerSecond": "200000000",
        }
    )
    made = spawn(bench, units)
    owned = lambda: sum(
        not u["Offline"] and u["Owner"]["Node"] == NODE
        for u in bench.cluster.get("/registry/units")
    )
    wait_until(lambda: owned() >= made, 180, f"{NODE} owns the {made} stations")
    time.sleep(20)
    bench.cluster.handover_config(
        {"unit.savesPerSecond": "4", "unit.saveBytesPerSecond": "2097152"}
    )
    result = measure(bench, seconds)
    bench.record("frames", result)
    print("ROW frames " + json.dumps(result), flush=True)
    bench.check(
        "every station is there and its antenna and remote control work",
        result["stations"] == made == units
        and result["antennas"] == units
        and result["remotes"] == (units + 2) // 3,
        json.dumps(result),
    )
    bench.check(
        f"no frame took longer than {limit} ms",
        result["longestMs"] <= limit,
        f"longest {result['longest']}, over 250 ms {result['over250PerMinute']} a minute",
    )
    bench.check(
        "the node kept its simulation speed",
        result["simSpeed"] >= 0.95,
        str(result["simSpeed"]),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--units", type=int, default=300)
    parser.add_argument("--seconds", type=int, default=120)
    parser.add_argument("--limit", type=int, default=500)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-antennas")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.units, args.seconds, args.limit)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-ANTENNAS",
        "SE-2849: a node with hundreds of units that have antennas keeps its frames short",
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
