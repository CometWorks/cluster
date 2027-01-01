"""SE-3458: what is docked stays docked when its unit comes back to a node that had it before.

    python Test/docked_return_scenario.py [--cases round,chain,undocked,stale,jump,fast]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. In space, a base with a ship docked to its connector, and a ship on a landing gear and
one on a magnetic plate locked to it: one unit. Three times, each time with another grid as the unit's root: the base, the
docked ship and the ship on the gear. The root starts first, when the grid it holds is not in the physics world yet.

  flips  the unit goes to node-2 and back, twice. After each start every connector and gear is locked and its link is in the
         physics world. At the end the base alone gets a speed of 10 m/s: the others move with it
  lost   the docked ship's link is taken out of the physics world: the node's check puts it back. The gear ship's and, in
         the last round, the docked ship's are taken out and the ship moved 500 m: they let go and are units of their own
  far    a docked pair is built from a save in which the two are 5 km apart: they undock and become two units

  chain  base, ship and a third ship docked on top of it: the unit goes to node-2 and back, twice. Once the node keeps all
         grids, once it builds only the third ship again and once only the base
  undocked  the ship undocks on node-2 right before the unit goes home: node-1, which kept both docked, leaves them undocked
  stale  a lock whose grids are apart must not throw them: a pair is built docked from a save with the two 5, 67 and 450 km
         apart and its base turns. Then a docked ship loses its link and is pushed, and 6 s later its base gets into a
         physics world anew or is converted to a station
  jump   the base jumps with its docked ship, with one that lost its link 20 or 300 m before, and with one that was loaded
         far apart: no grid is thrown
  fast   the unit flies at 100 m/s, changes nodes four times and is loaded from a save: it stays docked

P2-DOCKED-RETURN-REGION runs "chain" between two regions, so that the unit crosses the region border each time:

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-DOCKED-RETURN-REGION

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
import remote as multiregion
from cluster import wait_until

N1, N2 = "node-1", "node-2"
PARTS = ("docked", "geared", "plate")
CONFIG = {
    "unit.placement": "false",
    "unit.idleSeconds": "3600",
    "unit.savesPerSecond": "1000",
}


class Run:
    def __init__(self, bench, first: str, at: tuple[float, float, float], tail=""):
        self.bench, self.first, self.node = bench, first, bench.cluster.node
        x, y, z = at
        self.grids = self.node(
            N1,
            f"/dock-handover-test-spawn?x={x}&y={y}&z={z}&static=false&first={first}&tail={'true' if tail else 'false'}",
            "POST",
        )
        self.base = self.grids["base"]
        self.tail = tail
        self.parts = (*PARTS, "tail") if tail else PARTS
        self.ids = [self.base, *(self.grids[part] for part in self.parts)]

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
        """The one unit of all the grids on node-1, 0 until there is one."""
        ids = ",".join(map(str, self.ids))
        seen = self.node(N1, f"/lifecycle-test-state?ids={ids}")
        units = {entry["unit"] for entry in seen["entities"]}
        return units.pop() if len(units) == 1 else 0

    def check(self, label: str, ok: bool, detail) -> None:
        tail = f", tail {self.tail}" if self.tail else ""
        self.bench.check(
            f"{self.first} first{tail}: {label}", bool(ok), json.dumps(detail)
        )

    def locked(self, name: str) -> tuple[bool, dict]:
        state = self.state(name)
        ship = state[str(self.grids["docked"])]
        found = {"docked": [(c["status"], c["held"]) for c in ship["connectors"]]}
        for part in PARTS[1:]:
            gears = state[str(self.grids[part])]["gears"]
            found[part] = [(g["lockMode"], g["held"]) for g in gears]
        good = {part: [("Locked", True)] for part in PARTS[1:]}
        good["docked"] = [("Connected", True)]
        if self.tail:
            tail = state[str(self.grids["tail"])]["connectors"]
            found["tail"] = [(c["status"], c["held"]) for c in tail]
            good["tail"], good["docked"] = good["docked"], good["docked"] * 2
        return found == good, found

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
        state = self.state(N1)
        blocks = [state[str(self.grids[holder])]["connectors"][0]["block"]]
        if self.tail:
            blocks += [
                c["block"] for c in state[str(self.grids["docked"])]["connectors"]
            ]
            blocks = blocks[1:] if holder == "docked" else [blocks[0], blocks[2]]

        def connect(block: int) -> bool:
            done = self.node(N1, f"/dock-connect-test?connector={block}", "POST")
            return done["connected"] and done["master"]

        for block in blocks:
            wait_until(lambda b=block: connect(b), 20, "the ship docks")
        for part in PARTS[1:]:
            self.node(N1, f"/gear-test-lock?grid={self.grids[part]}", "POST")
        self.settle("all locked at the start", N1)

    def flips(self) -> None:
        unit = wait_until(self.unit, 60, "the grids are one unit")
        root = self.grids[self.first]
        self.check("it is the root of their unit", unit == root, [unit, root])
        wait_until(lambda: self.rows().get(unit) == N1, 60, "node-1 owns it")
        for i, (source, target) in enumerate(((N1, N2), (N2, N1)) * 2):
            path = f"/registry/units/grant?unit={unit}&target={target}"
            self.bench.cluster.post(path)
            time.sleep(3)  # the shadow and one delta
            again = {"rebuilt": "tail", "base-rebuilt": "base"}.get(self.tail)
            if again and i:  # the first start on node-2 builds all of them
                grid = self.grids[again]
                self.node(target, f"/dock-outdated-test?grid={grid}", "POST")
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
        for part in self.parts:
            key = str(self.grids[part])
            was, now = before[key]["relative"], after[key]["relative"]
            gaps[part] = round(math.dist(was["position"], now["position"]), 2)
        moved = math.dist(
            before[str(self.base)]["position"], after[str(self.base)]["position"]
        )
        self.check("the base moves", moved > 3, moved)
        self.check("all move with it", max(gaps.values()) < 0.5, gaps)

    def undocked_there(self) -> None:
        """The ship undocks on node-2 just before the flip home, so both are kept grids of one unit on node-1."""
        unit = wait_until(self.unit, 60, "the grids are one unit")
        wait_until(lambda: self.rows().get(unit) == N1, 60, "node-1 owns it")
        ship = str(self.grids["docked"])
        for source, target in ((N1, N2), (N2, N1)):
            path = f"/registry/units/grant?unit={unit}&target={target}"
            self.bench.cluster.post(path)
            time.sleep(3)  # the shadow and one delta
            if source == N2:
                block = self.state(N2)[ship]["connectors"][0]["block"]
                path = f"/dock-unlock-test?connector={block}"
                done = self.node(N2, path, "POST")
                self.check(
                    "undocked: it undocks on node-2", not done["connected"], done
                )
            self.node(source, f"/unit-flip?unit={unit}", "POST")
            wait_until(lambda t=target: self.rows().get(unit) == t, 30, "the flip")
        time.sleep(3)
        state = self.state(N1)
        # Connectors in reach of each other hold by their magnets ("held") without being docked.
        links = [
            c["status"]
            for grid in (ship, str(self.base))
            for c in state[grid]["connectors"]
        ]
        free = "Connected" not in links
        self.check("undocked: it stays undocked on node-1", free, links)
        before = state[ship]["relative"]["position"]
        path = f"/fast-test-velocity?entity={self.base}&vx=0&vy=-10&vz=0"
        self.node(N1, path, "POST")
        gaps = []
        for _ in range(
            10
        ):  # the magnets take some of its speed, more or less in each run
            time.sleep(1)
            now = self.state(N1)[ship]["relative"]["position"]
            gaps.append(round(math.dist(before, now), 1))
        self.check("undocked: the base leaves without it", gaps[-1] > 5, gaps)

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
        if self.first == "base":
            broken = self.node(N1, f"/dock-break-test?grid={geared}&meters=0", "POST")
            self.check("lost: the gear's link is out", broken["broken"] == 1, broken)
            self.settle("lost: the gear's link is back", N1)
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

    def speeds(self, grids: list[int], seconds: float = 10) -> dict:
        """The top linear speed (m/s) and spin (rad/s) of each grid, and how far it went (m)."""
        start = {g: self.node(N1, f"/fast-test-velocity?entity={g}") for g in grids}
        top = {g: [0.0, 0.0, 0.0] for g in grids}
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            for grid in grids:
                seen = self.node(N1, f"/fast-test-velocity?entity={grid}")
                went = math.dist(seen["position"], start[grid]["position"])
                now = (seen["speed"], seen["spin"], went)
                top[grid] = [round(max(a, b), 3) for a, b in zip(top[grid], now)]
            time.sleep(0.1)
        return top

    def stale_load(self, meters: int) -> None:
        ship = self.grids["docked"]
        path = f"/dock-far-test?ship={ship}&base={self.base}&meters={meters}"
        built = self.node(N1, path, "POST")
        time.sleep(1)
        path = f"/fast-test-velocity?entity={built['base']}&vx=0&vy=0&vz=0&wy=0.05"
        self.node(N1, path, "POST")
        top = self.speeds([built["base"], built["ship"]])
        label = f"stale: loaded {meters / 1000:g} km apart, the base turns"
        turns, still = top[built["base"]], top[built["ship"]]
        self.check(label, turns[1] > 0.02 and turns[0] < 2 and still[0] < 2, top)

    def stale_link(self, change: str) -> None:
        """The lost link is still on the base's list, made for two grids that touch."""
        ship = self.grids["docked"]
        self.node(N1, f"/dock-break-test?grid={ship}&meters=0", "POST")
        self.node(N1, f"/fast-test-velocity?entity={ship}&vx=0&vy=50&vz=0", "POST")
        time.sleep(6)
        self.node(N1, f"/dock-{change}-test?grid={self.base}", "POST")
        top = self.speeds([ship, self.base])
        label = (
            f"stale: {change} of the base 300 m from its docked ship, nothing is thrown"
        )
        self.check(label, max(t[0] for t in top.values()) < 55, top)

    def jump(self, meters: int) -> None:
        """A jump takes the bodies out of the physics world and puts them back, with every link on their lists."""
        ship, label = self.grids["docked"], "the link is there"
        if meters:
            self.node(N1, f"/dock-break-test?grid={ship}&meters=0", "POST")
            path = f"/fast-test-velocity?entity={ship}&vx=0&vy=50&vz=0"
            self.node(N1, path, "POST")
            time.sleep(meters / 50)
            label = f"the ship lost its link {meters} m ago"
        self.node(N1, f"/dock-jump-test?grid={self.base}&meters=20000", "POST")
        top = self.speeds([ship, self.base])
        fastest = max(t[0] for t in top.values())
        self.check(f"jump: {label}, nothing is thrown", fastest < 55, top)
        if not meters:
            self.settle("jump: all locked and held after it", N1)

    def jump_far(self, meters: int) -> None:
        path = (
            f"/dock-far-test?ship={self.grids['docked']}&base={self.base}"
            f"&meters={meters}"
        )
        built = self.node(N1, path, "POST")
        time.sleep(3)
        self.node(N1, f"/dock-jump-test?grid={built['base']}&meters=20000", "POST")
        top = self.speeds([built["base"], built["ship"]])
        label = f"jump: loaded {meters / 1000:g} km apart, nothing is thrown"
        self.check(label, max(t[0] for t in top.values()) < 2, top)

    def near(self) -> None:
        ship = self.grids["docked"]
        self.node(N1, f"/dock-break-test?grid={ship}&meters=20", "POST")
        time.sleep(3)
        state = self.state(N1)[str(ship)]["connectors"]
        other = [c["other"] for c in state]
        self.check(
            "near: a pair 20 m apart without a link undocks", other == [0], state
        )
        self.two_units("near: it is two units", [self.base, ship])

    def fast(self) -> None:
        """A docked pair at 100 m/s stays docked when it changes nodes and when it comes from a save."""
        unit = wait_until(self.unit, 60, "the grids are one unit")
        wait_until(lambda: self.rows().get(unit) == N1, 60, "node-1 owns it")
        ids = ",".join(map(str, self.ids))
        self.node(N1, f"/dock-speed-test?grids={ids}&speed=100", "POST")
        # The loose ships beside the base were in its unit and stay behind: the unit changes, and a grant would be lost.
        time.sleep(8)
        for i, (source, target) in enumerate(((N1, N2), (N2, N1)) * 2):
            path = f"/registry/units/grant?unit={unit}&target={target}"
            self.bench.cluster.post(path)
            time.sleep(3)
            self.node(source, f"/unit-flip?unit={unit}", "POST")
            wait_until(lambda t=target: self.rows().get(unit) == t, 30, f"flip {i + 1}")
            time.sleep(1)
            self.settle(f"fast: flip {i + 1}: all locked and held on {target}", target)
            speed = self.state(target)[str(self.base)]["speed"]
            self.check(f"fast: flip {i + 1}: it flies on", speed > 90, speed)
        ship = self.grids["docked"]
        built = self.node(
            N1, f"/dock-far-test?ship={ship}&base={self.base}&meters=0", "POST"
        )
        time.sleep(3)
        ids = f"{built['ship']},{built['base']}"
        state = self.node(
            N1, f"/dock-handover-test-state?grids={ids}&base={built['base']}"
        )["grids"]
        found = [
            (c["status"], c["held"], grid["speed"] > 90)
            for grid in state.values()
            for c in grid["connectors"]
        ]
        docked = found == [("Connected", True, True)] * 2
        self.check("fast: loaded from a save it is docked and flies on", docked, found)


CASES = ("round", "chain", "undocked", "stale", "jump", "fast")


def scenario(bench, cases=CASES) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for i, first in enumerate(("base", "docked", "geared") if "round" in cases else ()):
        run = Run(bench, first, (100000.0, 5000.0 * i, 30000.0))
        run.setup()
        run.flips()
        run.lost()
        if first != "geared":
            run.far()
    if "round" in cases:
        run = Run(bench, "base", (100000.0, 15000.0, 30000.0))
        run.setup()
        run.near()
    chains = (
        ("base", "kept"),
        ("docked", "kept"),
        ("docked", "rebuilt"),
        ("docked", "base-rebuilt"),
    )
    for i, (first, tail) in enumerate(chains if "chain" in cases else ()):
        run = Run(bench, first, (150000.0, 5000.0 * i, 30000.0), tail)
        run.setup()
        run.flips()
    if "undocked" in cases:
        for i, first in enumerate(("base", "docked")):
            run = Run(bench, first, (-150000.0, 5000.0 * i, -90000.0))
            run.setup()
            run.undocked_there()
    if "stale" in cases:
        for i, meters in enumerate((5000, 67000, 450000)):
            run = Run(bench, "base", (-200000.0, 60000.0 * i, 30000.0))
            run.setup()
            run.stale_load(meters)
        for i, change in enumerate(("reenter", "convert")):
            run = Run(bench, "base", (-200000.0, -60000.0 * (i + 1), 30000.0))
            run.setup()
            run.stale_link(change)
    if "jump" in cases:
        for i, meters in enumerate((0, 300, 20)):
            run = Run(bench, "base", (-400000.0, 60000.0 * i, -200000.0))
            run.setup()
            run.jump(meters)
        for i, meters in enumerate((5000, 67000, 450000)):
            run = Run(bench, "base", (-400000.0, -60000.0 * (i + 1), -200000.0))
            run.setup()
            run.jump_far(meters)
    if "fast" in cases:
        run = Run(bench, "base", (400000.0, 0.0, -400000.0))
        run.setup()
        run.fast()


def p2_docked_return_region(bench) -> None:
    ready = multiregion.regions() and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    bench.check("runs on the two-region rig with the delay on", bool(ready), str(ready))
    if ready:
        scenario(bench, ("chain",))


p2_docked_return_region.regular_nodes = 2

SCENARIOS_DOCKED_RETURN = {
    "P2-DOCKED-RETURN-REGION": (
        p2_docked_return_region,
        "SE-3458: what is docked stays docked when its unit crosses a region border and back",
        "2",
    ),
}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--cases", default=",".join(CASES))
    cases = parser.parse_args().cases.split(",")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-docked-return")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        lambda bench: scenario(bench, cases),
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
