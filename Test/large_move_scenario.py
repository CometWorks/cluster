"""SE-3377: a large base with large blueprints in its projectors changes nodes over a slow link.

    python Test/large_move_scenario.py [--blocks 12000] [--projectors 12] [--blueprint 12000] [--bases 1] [--seconds 60] [--delay 105]
        [--set key=value] [--measure]

P2-LARGE-MOVE-REGION runs it between two regions, over a link with a delay and a bandwidth of its own:

    CLUSTER_MR_REGIONS=1 CLUSTER_MR_DELAY_MS=52 CLUSTER_MR_JITTER_MS=2 CLUSTER_MR_RATE_MBIT=100 LARGE_MOVE_ARGS="--measure"
        .venv/bin/python multiregion/rig.py --bed netns --delay on P2-LARGE-MOVE-REGION

WA + node-1 + node-2, no client; node-2 answers as if it were --delay ms (round trip) away. Every state of the base costs the
target seconds to compare: a container of it is scratched twice a second, which a shadow can't take in place, so it is compared
with what the shadow shows, and a projector gives its blueprint new ids whenever it is registered. Each base goes there
and back with flip.auto, as placement does, and a grant that failed is given again at once.

For each move: the attempts that failed after the base was stopped, how long the base stood still in all and at most in one
attempt, and the longest answer of the target's control server. It fails on a failed attempt, a standstill over --limit ms or
a changed base; --measure only prints them. The last line starts with LARGE-MOVE and has the numbers as JSON.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row, units

OTHER = {N1: N2, N2: N1}
# The timers of a live cluster: they are what the move has to fit in.
LIVE = {
    "offline.enabled": "false",
    "unit.placement": "false",
    "flip.auto": "true",
}


class Probe(threading.Thread):
    """The longest answer of a node's control server while a move runs."""

    def __init__(self, bench, name: str):
        super().__init__(daemon=True)
        self.bench, self.name_, self.longest, self.on = bench, name, 0.0, True

    def run(self) -> None:
        while self.on:
            started = time.time()
            try:
                node(self.bench, self.name_, "/units")
            except Exception:  # noqa: BLE001 - a time limit counts as that long
                pass
            self.longest = max(self.longest, time.time() - started)
            time.sleep(0.2)


class Scratches(threading.Thread):
    """Damages the base a little twice a second, on whichever node simulates it."""

    def __init__(self, bench, grid: int):
        super().__init__(daemon=True)
        self.bench, self.grid, self.on = bench, grid, True

    def run(self) -> None:
        while self.on:
            for name in (N1, N2):
                try:
                    node(
                        self.bench,
                        name,
                        f"/projector-base-damage?grid={self.grid}",
                        "POST",
                    )
                except Exception:  # noqa: BLE001 - the next one comes in half a second
                    pass
            time.sleep(0.5)


class Move:
    def __init__(self, bench, grid: int, source: str):
        self.bench, self.grid, self.source, self.target = (
            bench,
            grid,
            source,
            OTHER[source],
        )

    def stands(self, sizes: dict[str, int]) -> list[tuple[int, str, str]]:
        """Each stop of the unit: how long until its grids ran again, the node that stopped it and the one that ran it."""
        moments = []
        for name, size in sizes.items():
            text = (self.bench.run_root / f"{name}.log").read_bytes()[size:]
            for line in text.decode(errors="replace").splitlines():
                stopped = f"unit {self.grid} stopped at T " in line
                if stopped or f"unit {self.grid} simulated here " in line:
                    when = datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f")
                    moments.append((when, name, stopped))
        found, last = [], None
        for when, name, stopped in sorted(moments):
            if stopped:
                last = (when, name)
            elif last:
                found.append(
                    (round((when - last[0]).total_seconds() * 1000), last[1], name)
                )
                last = None
        return found

    def run(self, label: str, seconds: float) -> dict:
        started = time.time()
        sizes = {
            name: (self.bench.run_root / f"{name}.log").stat().st_size
            for name in (N1, N2)
        }
        probe = Probe(self.bench, self.target)
        probe.start()
        grants = 0

        def moved() -> bool:
            nonlocal grants
            now = row(self.bench, self.grid)
            if now["Grant"] is not None:
                return False
            if now["Owner"]["Node"] == self.target:
                return units(self.bench, self.target, self.grid)["role"] == "sim"
            if units(self.bench, self.source, self.grid)["role"] == "sim":
                self.bench.cluster.post(
                    f"/registry/units/grant?unit={self.grid}&target={self.target}"
                )
                grants += 1
            return False

        try:
            wait_until(
                moved, seconds, f"{label}: {self.target} simulates the base", 0.5
            )
            done = True
        except (
            Exception
        ) as exception:  # noqa: BLE001 - a build that never moves it is a result, too
            print(f"  {label}: {exception}", flush=True)
            done = False
        probe.on = False
        probe.join()
        if done:
            # The role changes before the grids are built.
            wait_until(
                lambda: node(
                    self.bench, self.target, f"/projector-base-state?grid={self.grid}"
                )["simulates"],
                60,
                f"{label}: the base has its physics",
            )
        # The rig copies the far node's log every 3 s.
        time.sleep(4 if os.environ.get("CLUSTER_MR") else 1)
        stands = self.stands(sizes)
        cost = {
            "moved": done,
            "seconds": round(time.time() - started, 1),
            "grants": grants,
            "failed": sum(stopped == resumed for _, stopped, resumed in stands),
            "stoodMs": sum(ms for ms, _, _ in stands),
            "longestMs": max((ms for ms, _, _ in stands), default=0),
            "targetAnswerMs": round(probe.longest * 1000),
        }
        print(f"  {label} -> {self.target} {json.dumps(cost)}", flush=True)
        return cost


def there_and_back(bench, args, index: int) -> list[dict]:
    """A new base moves to node-2, which shows it as it was built, and back to node-1, which doesn't know what its ghost shows."""
    grid = node(
        bench,
        N1,
        f"/projector-base-spawn?x={(index + 1) * 200000}&y=300000&z=0&blocks={args.blocks}"
        f"&projectors={args.projectors}&blueprint={args.blueprint}",
        "POST",
    )["grid"]
    try:
        bench.cluster.post(f"/registry/units/create?unit={grid}&node={N1}")
    except Exception as exception:  # noqa: BLE001 - the unit pass was faster
        if "already has an owner row" not in str(exception):
            raise
    wait_until(
        lambda: units(bench, N1, grid)["role"] == "sim", 90, "node-1 owns the base"
    )
    time.sleep(10)

    def state(name: str) -> dict:
        return node(bench, name, f"/projector-base-state?grid={grid}")

    scratches = Scratches(bench, grid)
    scratches.start()
    result = []
    for at in (N1, N2):
        label = f"base {index + 1} {'there' if at == N1 else 'back'}"
        # The other node shows the base with the ids its projectors had before.
        node(bench, at, f"/projector-base-remap?grid={grid}", "POST")
        before = state(at)
        move = Move(bench, grid, at)
        cost = move.run(label, args.seconds)
        result.append(cost)
        if not cost["moved"]:
            bench.check(f"{label}: the base moved", args.measure, json.dumps(cost))
            break
        time.sleep(5)
        after = state(move.target)
        bench.check(
            f"{label}: the base is whole and its scripts count on",
            before["blocks"] == after["blocks"]
            and before["projected"] == after["projected"]
            and all(b < a for b, a in zip(before["scripts"], after["scripts"])),
            json.dumps([before, after]),
        )
        if not args.measure:
            bench.check(
                f"{label}: no attempt failed", cost["failed"] == 0, json.dumps(cost)
            )
            bench.check(
                f"{label}: it stood still for at most {args.limit} ms",
                cost["stoodMs"] <= args.limit,
                json.dumps(cost),
            )
    scratches.on = False
    scratches.join()
    if index + 1 < args.bases and cost["moved"]:
        bench.cluster.post(f"/registry/units/unload?unit={grid}")
    return result


def scenario(bench, args) -> None:
    if os.environ.get("CLUSTER_MR"):
        bench.start_cluster()  # the link of the rig has the delay
    else:
        bench.cluster.config.node_env_by_id.setdefault(N2, {}).update(
            CLUSTER_TEST_LINK_DELAY_MS=str(args.delay)
        )
        bench.cluster.kill()
        bench.cluster.prepare(wipe=True)
        bench.cluster.start([N1, N2, "wa-1"])
        bench.cluster.wait_ready(nodes=[N1, N2, "wa-1"])
    bench.cluster.handover_config(
        {key: None for key in CONFIG}
        | LIVE
        | dict(item.split("=", 1) for item in args.set)
    )
    time.sleep(10)
    result = []
    for index in range(args.bases):
        result += there_and_back(bench, args, index)
    bench.record("large-move", result)
    print("LARGE-MOVE " + json.dumps(result), flush=True)


def arguments(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--blocks", type=int, default=12000)
    parser.add_argument("--projectors", type=int, default=12)
    parser.add_argument("--blueprint", type=int, default=12000)
    parser.add_argument("--seconds", type=float, default=60)
    parser.add_argument("--bases", type=int, default=1)
    parser.add_argument("--delay", type=int, default=105)
    parser.add_argument("--limit", type=int, default=5000)
    parser.add_argument("--set", action="append", default=[])
    parser.add_argument("--measure", action="store_true")
    return parser.parse_args(argv)


def p2_large_move_region(bench) -> None:
    scenario(bench, arguments(os.environ.get("LARGE_MOVE_ARGS", "").split()))


p2_large_move_region.regular_nodes = 2

SCENARIOS_LARGE_MOVE = {
    "P2-LARGE-MOVE-REGION": (
        p2_large_move_region,
        "SE-3377: a large base changes between nodes of two regions, no attempt fails",
        "2",
    ),
}


def main() -> int:
    args = arguments()

    def run(bench):
        scenario(bench, args)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-large-move")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-LARGE-MOVE",
        "SE-3377: a large base changes nodes over a slow link",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ")
            + f"{item.label} - {str(item.detail)[:600]}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
