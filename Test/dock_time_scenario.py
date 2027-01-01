"""SE-3168: how long the target stands still when a ship starts there, docked at another one and free, and that the
connectors hold afterwards: locked, one physics group, no drift, items pass, and the ship undocks and docks again.

    python Test/dock_time_scenario.py [--flips 8] [--parts true|false|""]   (Test/'s virtualenv, host.env done)

No client. Ships of 1,000, 3,000 and 8,000 blocks go there and back, one in ten blocks with a mod's logic.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row

SIZES = (1000, 3000, 8000)


def scenario(bench, flips: int, parts: str) -> None:
    bench.start_cluster()
    config = {**CONFIG, "npc.sweepSeconds": "0", "unit.placement": "true"}
    if parts:
        config["flip.keepParts"] = parts
    bench.record("config", bench.cluster.handover_config(config))
    time.sleep(10)
    ships: dict[int, tuple[str, bool]] = {}
    for i, (extra, docked) in enumerate((e, d) for e in SIZES for d in (True, False)):
        name = f"{extra}-{'docked' if docked else 'free'}"
        grid = node(
            bench,
            N1,
            f"/keep-view-spawn?x={i * 3000}&y=60000&z=0&name={name}&extra={extra}&docked={str(docked).lower()}",
            "POST",
        )["grid"]
        time.sleep(3)
        node(bench, N1, f"/keep-view-link?grid={grid}", "POST")
        wait_until(lambda: row(bench, grid), 60, "a unit")
        ships[grid] = name, docked
    time.sleep(10)
    times: dict[str, list[int]] = {name: [] for name, _ in ships.values()}
    hitches: dict[str, list[float]] = {name: [] for name, _ in ships.values()}
    loose = []
    for step in range(flips):
        target = N2 if step % 2 == 0 else N1
        for grid, (name, docked) in ships.items():
            log = bench.run_root / f"{target}.log"
            size = log.stat().st_size
            bench.cluster.post(f"/registry/units/pin?unit={grid}&node={target}")
            wait_until(lambda: row(bench, grid)["Owner"]["Node"] == target, 90, name)
            time.sleep(4)
            with log.open("rb") as file:
                file.seek(size)
                text = file.read().decode(errors="replace")
            took = re.findall(rf"unit {grid} simulated here.* \+ (\d+) ms\)", text)
            times[name] += map(int, took)
            hitches[name].append(
                max([0.0, *map(float, re.findall(r"hitch ms=([\d.]+)", text))])
            )
            links = node(bench, target, f"/changes-dock?grid={grid}")
            holds = [
                link
                for link in links
                if link["Connected"] and link["sameGroup"] and link["speed"] < 0.05
            ]
            items = docked and node(
                bench, target, f"/changes-dock-act?grid={grid}&action=move", "POST"
            )
            if (
                len(holds) != docked
                or items
                and not (items["moved"] and items["arrived"])
            ):
                loose.append(f"{step} {name}: {json.dumps([links, items])}")
            print(
                f"  {step} {name} to {target}: {took} ms, {json.dumps([links, items])}",
                flush=True,
            )
    opened = {}
    for grid, (name, docked) in ships.items():
        if docked:
            node(bench, target, f"/changes-dock-act?grid={grid}&action=open", "POST")
            time.sleep(1)
            free = node(bench, target, f"/changes-dock?grid={grid}")
            node(bench, target, f"/changes-dock-act?grid={grid}&action=close", "POST")
            time.sleep(1)
            opened[name] = free, node(bench, target, f"/changes-dock?grid={grid}")
    print(f"  undocked and docked: {json.dumps(opened)}", flush=True)
    bench.check(
        "each ship undocks and docks again",
        all(
            not any(link["Connected"] for link in free)
            and any(link["Connected"] for link in again)
            for free, again in opened.values()
        ),
        json.dumps(opened)[:2000],
    )
    for name in times:
        print(
            f"  {name}: start {times[name]} ms, longest frame {hitches[name]} ms",
            flush=True,
        )
    bench.check(
        f"the connectors hold and pass items on after each of {flips} node changes",
        not loose,
        "; ".join(loose)[:2000] or json.dumps(times),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--flips", type=int, default=8)
    parser.add_argument("--parts", default="")
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.flips, args.parts)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-dock-time")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-DOCK-TIME", "SE-3168: the start of a docked ship", "2", results
    )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
