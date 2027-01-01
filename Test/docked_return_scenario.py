"""SE-3458: what is docked stays docked when its unit comes back to a node that had it before.

    python Test/docked_return_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. In space, a base with a ship docked to its connector, and a ship on a landing gear and
one on a magnetic plate locked to it: one unit. Three times, each time with another grid as the unit's root: the base, the
docked ship and the ship on the gear. The root starts first, when the grid it holds is not in the physics world yet.

  flips  the unit goes to node-2 and back, twice. After each start every connector and gear is locked and its link is in the
         physics world. At the end the base alone gets a speed of 10 m/s: the others move with it
  lost   the docked ship's link is taken out of the physics world: the node's check puts it back. The gear ship's and, in
         the last round, the docked ship's are taken out and the ship moved 500 m: they let go and are units of their own
  far    a docked pair is built from a save in which the two are 5 km apart: they undock and become two units

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import math
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

N1, N2 = "node-1", "node-2"
PARTS = ("docked", "geared", "plate")
CONFIG = {
    "unit.placement": "false",
    "unit.idleSeconds": "3600",
    "unit.savesPerSecond": "1000",
}


class Run:
    def __init__(self, bench, first: str, at: tuple[float, float, float]):
        self.bench, self.first, self.node = bench, first, bench.cluster.node
        x, y, z = at
        self.grids = self.node(
            N1,
            f"/dock-handover-test-spawn?x={x}&y={y}&z={z}&static=false&first={first}",
            "POST",
        )
        self.base = self.grids["base"]
        self.ids = [self.base, *(self.grids[part] for part in PARTS)]

    def state(self, name: str) -> dict:
        ids = ",".join(map(str, self.ids))
        path = f"/dock-handover-test-state?grids={ids}&base={self.base}"
        return self.node(name, path)["grids"]

    def rows(self) -> dict[int, str]:
        return {
            r["Unit"]: r["Owner"]["Node"]
            for r in self.bench.cluster.get("/registry/units")
        }

    def unit(self) -> int:
        """The one unit of all four grids on node-1, 0 until there is one."""
        ids = ",".join(map(str, self.ids))
        seen = self.node(N1, f"/lifecycle-test-state?ids={ids}")
        units = {entry["unit"] for entry in seen["entities"]}
        return units.pop() if len(units) == 1 else 0

    def check(self, label: str, ok: bool, detail) -> None:
        self.bench.check(f"{self.first} first: {label}", bool(ok), json.dumps(detail))

    def locked(self, name: str) -> tuple[bool, dict]:
        state = self.state(name)
        ship = state[str(self.grids["docked"])]
        found = {"docked": [(c["status"], c["held"]) for c in ship["connectors"]]}
        for part in PARTS[1:]:
            gears = state[str(self.grids[part])]["gears"]
            found[part] = [(g["lockMode"], g["held"]) for g in gears]
        good = {"docked": "Connected", "geared": "Locked", "plate": "Locked"}
        return all(found[p] == [(good[p], True)] for p in PARTS), found

    def settle(self, label: str, name: str) -> None:
        last: dict = {}

        def ready() -> bool:
            ok, last["links"] = self.locked(name)
            return ok

        try:
            ok = bool(wait_until(ready, 15, label))
        except Exception:  # noqa: BLE001 - the check has the last state
            ok = False
        self.check(label, ok, last)

    def setup(self) -> None:
        time.sleep(2)
        holder = "base" if self.first == "base" else "docked"
        grid = self.state(N1)[str(self.grids[holder])]
        block = grid["connectors"][0]["block"]

        def connect() -> bool:
            done = self.node(N1, f"/dock-connect-test?connector={block}", "POST")
            return done["connected"] and done["master"]

        wait_until(connect, 20, "the ship docks")
        for part in PARTS[1:]:
            self.node(N1, f"/gear-test-lock?grid={self.grids[part]}", "POST")
        self.settle("all locked at the start", N1)

    def flips(self) -> None:
        unit = wait_until(self.unit, 60, "the four grids are one unit")
        root = self.grids[self.first]
        self.check("it is the root of their unit", unit == root, [unit, root])
        wait_until(lambda: self.rows().get(unit) == N1, 60, "node-1 owns it")
        for i, (source, target) in enumerate(((N1, N2), (N2, N1)) * 2):
            path = f"/registry/units/grant?unit={unit}&target={target}"
            self.bench.cluster.post(path)
            time.sleep(3)  # the shadow and one delta
            self.node(source, f"/unit-flip?unit={unit}", "POST")
            wait_until(lambda t=target: self.rows().get(unit) == t, 30, f"flip {i + 1}")
            time.sleep(1)
            self.settle(f"flip {i + 1}: all locked and held on {target}", target)
        before = self.state(N1)
        path = f"/fast-test-velocity?entity={self.base}&vx=10&vy=0&vz=0"
        self.node(N1, path, "POST")
        time.sleep(5)
        after = self.state(N1)
        gaps = {}
        for part in PARTS:
            key = str(self.grids[part])
            was, now = before[key]["relative"], after[key]["relative"]
            gaps[part] = round(math.dist(was["position"], now["position"]), 2)
        moved = math.dist(
            before[str(self.base)]["position"], after[str(self.base)]["position"]
        )
        self.check("the base moves", moved > 3, moved)
        self.check("all move with it", max(gaps.values()) < 0.5, gaps)

    def two_units(self, label: str, grids: list[int]) -> None:
        def apart() -> bool:
            # The base may form a unit with the loose ships beside it.
            ids = ",".join(map(str, grids))
            seen = self.node(N1, f"/lifecycle-test-state?ids={ids}")
            units = {entry["unit"] for entry in seen["entities"]}
            return len(units) == 2 and 0 not in units

        try:
            ok = bool(wait_until(apart, 30, "two units"))
        except Exception:  # noqa: BLE001 - the check reports it
            ok = False
        self.check(label, ok, grids)

    def lost(self) -> None:
        ship, geared = self.grids["docked"], self.grids["geared"]
        broken = self.node(N1, f"/dock-break-test?grid={ship}&meters=0", "POST")
        self.check("lost: the link is out", broken["broken"] == 1, broken)
        self.settle("lost: the link is back", N1)
        self.leave(geared, "the gear ship")
        if self.first == "geared":
            self.leave(ship, "the docked ship")

    def leave(self, grid: int, name: str) -> None:
        self.node(N1, f"/dock-break-test?grid={grid}&meters=500", "POST")
        time.sleep(3)
        state = self.state(N1)[str(grid)]
        links = [c["other"] for c in state["connectors"]]
        links += [g["attached"] for g in state["gears"]]
        self.check(f"lost: {name} let go", links == [0], links)
        self.two_units(f"lost: {name} is in another unit", [self.base, grid])

    def far(self) -> None:
        path = (
            f"/dock-far-test?ship={self.grids['docked']}&base={self.base}&meters=5000"
        )
        self.ids = [self.grids["docked"], self.base]
        built = self.node(N1, path, "POST")
        self.check("far: the save has both docked", built["docked"] == 2, built)
        self.ids, self.base = [built["base"], built["ship"]], built["base"]
        time.sleep(5)
        state = self.state(N1)
        other = [[c["other"] for c in g["connectors"]] for g in state.values()]
        self.check("far: they undocked", other == [[0], [0]], state)

        self.two_units("far: they are in two units", self.ids)


def scenario(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for i, first in enumerate(("base", "docked", "geared")):
        run = Run(bench, first, (100000.0, 5000.0 * i, 30000.0))
        run.setup()
        run.flips()
        run.lost()
        if first != "geared":
            run.far()


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-docked-return")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-DOCKED-RETURN",
        "SE-3458: what is docked stays docked when its unit comes back",
        "2",
        results,
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
