"""SE-2913: Havok worlds with nothing awake are stepped only every physics.idleWorldStepFrames frames.

    python Test/idle_worlds_scenario.py [--worlds 8]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. node-1 spawns --worlds one-block ships 30 km apart (each in a Havok world of its own, the
game's cluster size is 20 km) and puts them to sleep. It measures the physics step (wall time per frame) and the
worlds stepped per frame for 10 s with physics.skipIdleWorlds off, then on. Then it pushes one sleeping ship and
checks that it moves: a world that wakes is stepped again.

PASS when, with the knob on, node-1 skips worlds, its physics step takes less time per frame than with the knob off (the
game's own step runs then, uncounted), and the pushed ship moves about as far as its speed says.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module

NODE = "node-1"


def node(bench, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(NODE, path, method, timeout=timeout)


def shadow(bench) -> dict:
    return node(bench, "/ghosts")["shadow"]


def sample(bench, on: bool, seconds: float = 10) -> dict:
    bench.cluster.handover_config({"physics.skipIdleWorlds": str(on).lower()})
    time.sleep(5)  # the nodes pick the knob up, the patch reads it once a second
    first, start = shadow(bench), time.monotonic()
    time.sleep(seconds)
    last, wall = shadow(bench), time.monotonic() - start
    frames = 60 * wall
    return {
        "on": on,
        "steppedPerFrame": (
            last["physicsWorldsStepped"] - first["physicsWorldsStepped"]
        )
        / frames,
        "skippedPerFrame": (
            last["physicsWorldsSkipped"] - first["physicsWorldsSkipped"]
        )
        / frames,
        "stepUsPerFrame": (last["physicsStepUs"] - first["physicsStepUs"]) / frames,
    }


def run(bench, worlds: int) -> None:
    bench.start_cluster()
    grids = [
        node(bench, f"/shadow-test-pile?x={i * 30000.0}&y=0&z=90000&count=1", "POST")[
            "grids"
        ][0]
        for i in range(worlds)
    ]
    node(bench, "/shadow-test-sleep?grids=" + ",".join(map(str, grids)), "POST")
    time.sleep(3)
    asleep = node(bench, "/shadow-test-awake?grids=" + ",".join(map(str, grids)))
    bench.check(
        f"all {worlds} ships live and asleep",
        asleep["live"] == worlds and asleep["awake"] == 0,
        json.dumps(asleep),
    )
    off = sample(bench, False)
    on = sample(bench, True)
    bench.record("samples", {"off": off, "on": on})
    bench.check(
        "with the knob on, node-1 skips idle worlds",
        on["skippedPerFrame"] >= worlds * 0.5,
        json.dumps(on),
    )
    bench.check(
        "with the knob on, the physics step takes less time per frame",
        on["stepUsPerFrame"] < 0.8 * off["stepUsPerFrame"],
        json.dumps({"off": off, "on": on}),
    )
    print(
        f"step per frame: off {off['stepUsPerFrame']:.0f} us ({off['steppedPerFrame']:.1f} worlds), "
        f"on {on['stepUsPerFrame']:.0f} us ({on['steppedPerFrame']:.1f} worlds)",
        flush=True,
    )
    pushed = grids[worlds // 2]
    before = node(bench, f"/shadow-test-awake?grids={pushed}")["positions"][0]
    node(bench, f"/shadow-test-push?grids={pushed}&mps=10", "POST")
    time.sleep(2)
    after = node(bench, f"/shadow-test-awake?grids={pushed}")
    moved = abs(after["positions"][0][0] - before[0])
    bench.check(
        "a pushed ship in an idle world wakes and moves (10 m/s for 2 s)",
        after["awake"] == 1 and 12 <= moved <= 30,
        f"moved {moved:.1f} m, {json.dumps(after)}",
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--worlds", type=int, default=8)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-idle-worlds")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.worlds)

    scenario.regular_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-IDLE-WORLDS",
        "SE-2913: idle Havok worlds are stepped only every few frames",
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
