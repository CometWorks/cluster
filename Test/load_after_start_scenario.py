"""SE-3363: a base that starts from its shadow doesn't report what it cost here before as load.

    MODS_SOURCE=folder python Test/load_after_start_scenario.py [--blocks 12000] [--ghost 60]

WA + node-1 + node-2, no client. The base of first_build_scenario.py (MODS_SOURCE as there) is a ghost on the other node
for --ghost seconds, gets GHOST_MS more in its counter and then changes to that node; there and back. The node's
unitsLoadUs is read four times a second: a node can't spend more than a second per second on its units.
"""

from __future__ import annotations

import argparse
import shutil
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from first_build_scenario import MODS, SOURCE, Base, world
from flip_scenario import CONFIG, N1, N2, row, units
from cluster import wait_until

GHOST_MS = 30000


def watch(bench, name: str, samples: list, stop: threading.Event) -> None:
    while not stop.wait(0.25):
        report = bench.cluster.node(name, "/cluster/partitions")
        samples.append((time.time(), report["unitsLoadUs"]))


def scenario(bench, blocks: int, ghost: int) -> None:
    processes = [N1, N2, "wa-1"]
    bench.cluster.config.world_template = world(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for process in processes:
        for mod in MODS:
            source = next(
                p for p in (SOURCE / mod, SOURCE / f"{mod}.sbm") if p.is_dir()
            )
            shutil.copytree(source, bench.run_root / f"{process}-data/Mods/{mod}.sbm")
    bench.cluster.start(processes)
    bench.cluster.wait_ready(nodes=processes)
    bench.cluster.handover_config(CONFIG)
    time.sleep(15)
    try:
        tested = bench.cluster.node(N1, "/self-test?section=load-after-start")
    except (
        Exception
    ) as exception:  # noqa: BLE001 - a build without the change has no such section
        tested = {"error": str(exception)}
    print(f"  self-test: {str(tested)[:300]}", flush=True)
    # The docked ship has the piston: its grid is built again at each move, with a new counter, and the base goes on.
    base = Base(bench, "base", 1, blocks, piston=2)
    for source, target in ((N1, N2), (N2, N1)):
        label = f"{source} -> {target}"
        bench.cluster.post(f"/registry/units/grant?unit={base.grid}&target={target}")
        wait_until(
            lambda: base.state(target)["present"], 90, f"{label}: ghosts on {target}"
        )
        time.sleep(ghost)
        # This stands for the hours the node simulated the unit before it left and came back.
        counted = bench.cluster.node(
            target, f"/test-grid-ticks?grid={base.grid}&ms={GHOST_MS}", "POST"
        )["beforeMs"]
        print(f"  {label}: {counted:.0f} ms in the ghost's counter", flush=True)
        samples, stop = [], threading.Event()
        watcher = threading.Thread(target=watch, args=(bench, target, samples, stop))
        watcher.start()
        try:
            asked = 0.0

            def moved() -> bool:
                nonlocal asked
                now = row(bench, base.grid)
                if now["Owner"]["Node"] == target:
                    return units(bench, target, base.grid)["role"] == "sim"
                if now["Grant"] is None:
                    bench.cluster.post(
                        f"/registry/units/grant?unit={base.grid}&target={target}"
                    )
                elif (
                    time.time() - asked > 20
                    and units(bench, target, base.grid)["role"] == "shadow"
                ):
                    asked = time.time()
                    bench.cluster.node(source, f"/unit-flip?unit={base.grid}", "POST")
                return False

            wait_until(moved, 120, f"{label}: {target} simulates the base")
            moved_at = time.time()
            time.sleep(40)
        finally:
            stop.set()
            watcher.join()
        loads = [load for _, load in samples]
        settled = sorted(loads[-20:])[10]
        started = next(at for at, _ in samples if at >= moved_at)
        known = next((at for at, load in samples if at >= started and load > 0), None)
        print(
            f"  {label}: peak {max(loads) / 1000:.0f} ms/s, settled {settled / 1000:.1f} ms/s, "
            f"each 2 s: {[round(load / 1000) for load in loads[::8]]}",
            flush=True,
        )
        bench.record(f"load {label}", loads)
        bench.check(f"{label}: the base is measured", settled > 0, settled)
        bench.check(
            f"{label}: no more than a second per second", max(loads) < 1e6, max(loads)
        )
        bench.check(
            f"{label}: measured within 10 s",
            known is not None and known - started < 10,
            known,
        )
        base.at = target


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--blocks", type=int, default=12000)
    parser.add_argument("--ghost", type=int, default=60)
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.blocks, args.ghost)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-load-after-start")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-LOAD-START", "SE-3363: the load after a unit's start", "2", results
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
