"""SE-3460: a ship that changes nodes while its rooms are rebuilt keeps its oxygen, no less and no more.

    python Test/room_copy_scenario.py [--flips 8]   (Test/'s virtualenv, host.env done)

No client. The ship has a sealed room half full of oxygen, a second room with a hole, and arms that make its bounding
box large, so that each block added to it starts a rebuild of some tens of milliseconds or more. Blocks are added all
the time while the ship goes there and back. The hole is closed just before the first change, so the copies of the ship
have a room that the rebuild is still making.
"""

from __future__ import annotations

import argparse
import json
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row
from scenarios_planet import _try


def settled(bench, grid: int, name: str) -> dict:
    found: dict = {}

    def quiet() -> bool:
        found.clear()
        found.update(node(bench, name, f"/room-copy-state?grid={grid}"))
        return bool(found["hull"] and found["second"] and not found["pending"])

    wait_until(quiet, 30, f"the rooms are built on {name}")
    return found


def scenario(bench, flips: int) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config({**CONFIG, "npc.sweepSeconds": "0", "unit.placement": "true"}))
    grid = node(bench, N1, "/room-copy-spawn?x=0&y=60000&z=0", "POST")["grid"]
    wait_until(lambda: _try(lambda: row(bench, grid)), 60, "a unit")
    settled(bench, grid, N1)
    before = node(bench, N1, f"/room-copy-fill?grid={grid}&part=0.5", "POST")
    print(f"  before: {json.dumps(before)}", flush=True)
    bench.check(
        "the hull is airtight and half full, the second room is open",
        before["hull"]["airtight"] and before["hull"]["oxygen"] > 0 and not before["second"]["airtight"],
        json.dumps(before),
    )
    time.sleep(5)

    done = threading.Event()
    added = {N1: 0, N2: 0}

    def build() -> None:
        while not done.is_set():
            try:
                owner = row(bench, grid)["Owner"]["Node"]
                if node(bench, owner, f"/room-copy-add?grid={grid}&close=0", "POST")["added"]:
                    added[owner] += 1
            except Exception:  # noqa: BLE001 - the ship is between two nodes
                pass
            time.sleep(0.15)

    wrong = []
    for step in range(flips):
        target = N2 if step % 2 == 0 else N1
        done.clear()
        builder = threading.Thread(target=build, daemon=True)
        builder.start()
        time.sleep(2)
        if step == 0:
            node(bench, N1, f"/room-copy-add?grid={grid}&close=1", "POST")
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node={target}")
        wait_until(lambda: row(bench, grid)["Owner"]["Node"] == target, 90, "the ship changes nodes")
        time.sleep(2)
        done.set()
        builder.join(30)
        state = settled(bench, grid, target)
        print(f"  {step} to {target}: {json.dumps(state)}", flush=True)
        hull, second = state["hull"], state["second"]
        if (
            not hull["airtight"]
            or abs(hull["oxygen"] - before["hull"]["oxygen"]) > 0.001 * hull["max"]
            or not second["airtight"]
            or second["oxygen"] > 0.001 * second["max"]
        ):
            wrong.append(f"{step}: {json.dumps(state)}")
    bench.check(
        f"the hull keeps its oxygen and the room closed meanwhile is airtight and empty after each of {flips} changes",
        not wrong,
        "; ".join(wrong)[:2000],
    )
    during = {name: node(bench, name, f"/room-copy-state?grid={grid}")["during"] for name in (N1, N2)}
    bench.check(
        "the ship was copied during rebuilds on both nodes",
        all(during.values()),
        json.dumps({"copies during a rebuild": during, "blocks added": added}),
    )
    print(f"  copies during a rebuild: {during}, blocks added: {added}", flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--flips", type=int, default=8)
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.flips)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-room-copy")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-ROOM-COPY", "SE-3460: a ship changes nodes during a room rebuild", "2", results
    )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
