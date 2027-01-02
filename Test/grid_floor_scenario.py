"""DIS-296: does a grid fall through the base it lies on, in planetary gravity, while the two load or change nodes?

    python Test/grid_floor_scenario.py [--cases NAME,...] [--rounds 3] [--width 31]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth planet world (PLANET_WORLD_ARCHIVE), no client, the default settings of placement and
of the unit pass. The base is static, WIDTH blocks wide and six blocks deep, with an open pit of 9 x 9 blocks down to its
lowest layer. A ship lies on the deck, and eight loose pieces lie in the pit. All grids are read four times a second
on the node that simulates them. One that gets more than two meters below the floor under it has fallen.

  hop          all at rest: the base goes to the other node and back
  reload       all at rest: the base is unloaded, and loads on the other node
  toss_hop     the pieces are still falling into the pit when the base goes to the other node
  toss_reload  the same when the base is unloaded; it loads again 10 s later
  split        the pieces and the ship lie on one node over the other node's base, as after a node was lost
  drop         the pieces come down from 150 m on one node, and the base is the other node's
  stir         the pieces get a push every half second while the base goes to the other node, as in a running pit
  follow       the same, and each piece that is a unit of its own is moved in the same pass, as for a player who arrives
  idle         the pieces get their pushes, nobody is near, and placement unloads all of it; then all of it loads again
  grind        all at rest, and two more pieces a second come into the pit, tumble and are closed 2 s later, as in a
               grinder pit, while the base goes to the other node and back; each move must be done in 60 s

toss_hop, toss_reload, split and drop run only when named, since their grids do fall: a base of another node has no
physics here, and a grid that comes from above is no part of the base's unit yet. In stir, follow and idle a piece that
isn't in the base's unit before the move fails the round as well, fallen or not (unit.looseMps).

Prints a line per round and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import random
import sys
import threading
import time
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_planet import _earthlike, planet_template
from unit_lifecycle_scenario import node, rows
from unit_rest_pair_scenario import N1, N2, pin

CASES = [
    "hop",
    "reload",
    "toss_hop",
    "toss_reload",
    "split",
    "drop",
    "stir",
    "follow",
    "idle",
    "grind",
]
# These grids fall, see above.
FALLING = {"toss_hop", "toss_reload", "split", "drop"}
CONFIG = {
    "offline.enabled": "false",
    # An unload is no longer held back until the base's production was observed.
    "offline.compensate": "false",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    # Nobody is near: nothing but the cases unloads the base.
    "unit.idleSeconds": "3600",
}
BLOCK = 2.5
DEPTH = 6
PIT = 4  # blocks from the middle to the wall
FALLEN = 2.0
XSI = "http://www.w3.org/2001/XMLSchema-instance"


def blueprint(path, cells) -> str:
    blocks = "".join(
        '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock"><SubtypeName>LargeBlockArmorBlock</SubtypeName>'
        f'<Min x="{x}" y="{y}" z="{z}" /></MyObjectBuilder_CubeBlock>'
        for x, y, z in cells
    )
    path.write_text(
        f'<?xml version="1.0"?><Definitions xmlns:xsi="{XSI}"><Prefabs><Prefab xsi:type="MyObjectBuilder_PrefabDefinition">'
        '<Id Type="MyObjectBuilder_PrefabDefinition" Subtype="Floor" /><CubeGrids><CubeGrid>'
        "<PersistentFlags>CastShadows InScene</PersistentFlags><PositionAndOrientation>"
        '<Position x="0" y="0" z="0" /><Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" /></PositionAndOrientation>'
        f"<GridSizeEnum>Large</GridSizeEnum><CubeBlocks>{blocks}</CubeBlocks><DisplayName>floor</DisplayName></CubeGrid>"
        "</CubeGrids></Prefab></Prefabs></Definitions>"
    )
    return str(path)


class Rig:
    def __init__(self, bench, args):
        self.bench, self.args = bench, args
        self.chance = random.Random(1)
        planet_template(bench)
        bench.start_cluster()
        bench.record("config", bench.cluster.handover_config(CONFIG))
        storage, _, _ = _earthlike(bench)
        # The pole: the planet's up is the world's Y.
        site = node(
            bench,
            N1,
            f"/voxel-fence-test-site?storage={storage}&depth=0&size=4&dx=0&dy=1&dz=0",
        )["spawn"]
        self.at = [site[0], site[1] + 100, site[2]]
        half = args.width // 2
        self.files = {
            "base": blueprint(
                bench.run_root / "base.sbc",
                [
                    (x, -y, z)
                    for y in range(DEPTH)
                    for x in range(-half, half + 1)
                    for z in range(-half, half + 1)
                    if y == DEPTH - 1 or max(abs(x), abs(z)) > PIT
                ],
            ),
            "ship": blueprint(
                bench.run_root / "ship.sbc",
                [(x, 0, z) for x in range(5) for z in range(7)],
            ),
            "piece": blueprint(bench.run_root / "piece.sbc", [(0, 0, 0), (1, 0, 0)]),
        }
        self.floors: dict[int, float] = {}
        self.names: dict[int, str] = {}
        self.home = N2
        self.base = self.unit = self.spawn(N2, "base", 0, 0, 0, static=True)
        self.pin(N2)
        self.stop = threading.Event()
        self.paths: dict[int, list] = {}

    # -- what the cases do ---------------------------------------------

    def spawn(self, name: str, what: str, x, y, z, static=False) -> int:
        ax, ay, az = self.at
        path = urllib.parse.quote(self.files[what])
        return node(
            self.bench,
            name,
            f"/blueprint-test-spawn?path={path}&x={ax + x}&y={ay + y}&z={az + z}&static={str(static).lower()}",
            "POST",
        )["grids"][0]

    def pin(self, name: str) -> None:
        self.find_unit()
        pin(self.bench, self.unit, name)
        self.home = name or self.home

    def find_unit(self) -> None:
        """A unit's id is its lowest grid's, so the base's changes with what lies on it."""
        now = self.states([self.base]).get(self.base)
        if now and now["unit"]:
            self.unit = now["unit"]

    @property
    def other(self) -> str:
        return N1 if self.home == N2 else N2

    def settled(self) -> bool:
        now = self.states([self.base]).get(self.base)
        if not now or now["node"] != self.home or not now["unit"]:
            return False
        self.unit = now["unit"]
        row = rows(self.bench).get(self.unit)
        return bool(row and not row["Offline"] and row["Grant"] is None)

    def go(self) -> None:
        self.pin(self.other)
        wait_until(self.settled, 120, f"the base is on {self.home}", interval=0.2)

    def unload(self) -> None:
        self.pin("")
        self.bench.cluster.post(f"/registry/units/unload?unit={self.unit}")
        wait_until(
            lambda: (r := rows(self.bench).get(self.unit)) and r["Offline"] or None,
            60,
            "the base is unloaded",
            interval=0.2,
        )

    def things(self, name: str, height: float, ship: bool = True) -> list[int]:
        """Eight pieces over the pit, and the ship on the deck."""
        made = []
        for i, (x, z) in enumerate(
            (x, z) for x in (-3, 0, 2) for z in (-3, 0, 3) if (x, z) != (0, 0)
        ):
            grid = self.spawn(name, "piece", x * BLOCK, height + i * 0.1, z * BLOCK)
            self.floors[grid] = (1 - DEPTH) * BLOCK + BLOCK
            self.names[grid] = f"piece{i + 1}"
            made.append(grid)
        if ship:
            grid = self.spawn(name, "ship", 6 * BLOCK, BLOCK + 0.1, -3 * BLOCK)
            self.floors[grid] = BLOCK
            self.names[grid] = "ship"
            made.append(grid)
        return made

    # -- reading ----------------------------------------------------------

    def states(self, grids) -> dict[int, dict]:
        """Each grid as the node has it that simulates it."""
        owners = {
            unit: row["Owner"]["Node"]
            for unit, row in rows(self.bench).items()
            if not row["Offline"]
        }
        found = {}
        for name in (N1, N2):
            try:
                entries = node(
                    self.bench,
                    name,
                    "/lifecycle-test-state?ids=" + ",".join(map(str, grids)),
                    timeout=15,
                )["entities"]
            except Exception:  # noqa: BLE001 - read again a quarter of a second later
                continue
            for entry in entries:
                unit = entry.get("unit")
                # A ghost has no unit, and neither has a new grid for a moment.
                if entry["exists"] and (
                    owners.get(unit) == name if unit else entry["isNew"]
                ):
                    found[entry["id"]] = {**entry, "node": name}
        return found

    def watch(self, grids) -> None:
        self.paths = {grid: [] for grid in grids}
        began = time.monotonic()
        self.stop = threading.Event()

        def loop() -> None:
            while not self.stop.wait(0.25):
                try:
                    now = self.states(grids)
                except Exception:  # noqa: BLE001
                    continue
                t = round(time.monotonic() - began, 1)
                for grid, entry in now.items():
                    above = entry["position"][1] - self.at[1] - self.floors[grid]
                    self.paths[grid].append(
                        [
                            t,
                            round(above, 1),
                            entry["node"][-1],
                            round(entry["speed"], 1),
                        ]
                    )

        self.watcher = threading.Thread(target=loop, daemon=True)
        self.watcher.start()

    def result(self, what: str, grids) -> None:
        self.stop.set()
        self.watcher.join()
        try:
            last = self.states(grids)
        except Exception:  # noqa: BLE001
            last = {}
        fell, missing = {}, []
        for grid in grids:
            lowest = min((p[1] for p in self.paths[grid]), default=None)
            if lowest is not None and lowest < -FALLEN:
                fell[self.names[grid]] = lowest
            if grid not in last:
                missing.append(self.names[grid])
        line = {
            "fell": fell,
            "missing": missing,
            "apart": self.apart(grids),
            "samples": min(len(path) for path in self.paths.values()),
        }
        print(f"GRIDS {what} {json.dumps(line)}", flush=True)
        for grid in grids:
            if self.names[grid] in fell or self.names[grid] in missing:
                path = self.paths[grid]
                print(
                    f"PATH {what} {self.names[grid]} {json.dumps(path)[:1800]}",
                    flush=True,
                )
        self.bench.check(
            f"{what}: nothing fell through the base and nothing is missing",
            not fell and not missing,
            json.dumps(line),
        )

    def clear(self, grids) -> None:
        self.close(grids)
        time.sleep(3)

    def close(self, grids) -> None:
        for name in (N1, N2):
            for grid in grids:
                try:
                    node(self.bench, name, f"/lifecycle-test-close?grid={grid}", "POST")
                except Exception:  # noqa: BLE001 - the other node has it
                    pass

    def rest(self, grids) -> None:
        """All of them lie still and are in the base's unit."""

        def together() -> bool:
            now = self.states([*grids, self.base])
            return len(now) == len(grids) + 1 and 1 == len(
                {entry["unit"] for entry in now.values()} - {0}
            )

        wait_until(
            together,
            60,
            "the base's unit has all of them",
        )

    # -- cases --------------------------------------------------------------

    def resting(self) -> list[int]:
        grids = self.things(self.home, (2 - DEPTH) * BLOCK + 0.3)
        self.rest(grids)
        self.watch(grids)
        time.sleep(1)
        return grids

    def case_hop(self) -> list[int]:
        grids = self.resting()
        for _ in range(2):
            self.go()
            time.sleep(6)
        return grids

    def case_reload(self) -> list[int]:
        grids = self.resting()
        target = self.other
        self.unload()
        time.sleep(3)
        self.pin(target)
        wait_until(self.settled, 120, "the base is loaded")
        time.sleep(10)
        return grids

    def toss(self) -> list[int]:
        # Down to the floor they need 2.3 to 5 s, and the base about 3 s to the other node.
        grids = self.things(self.home, self.chance.uniform(15, 110), ship=False)
        self.watch(grids)
        return grids

    def case_toss_hop(self) -> list[int]:
        grids = self.toss()
        self.go()
        time.sleep(15)
        return grids

    def case_toss_reload(self) -> list[int]:
        grids = self.toss()
        target = self.home
        self.unload()
        time.sleep(10)
        self.pin(target)
        wait_until(self.settled, 120, "the base is loaded")
        time.sleep(15)
        return grids

    def case_split(self) -> list[int]:
        grids = self.things(self.other, (2 - DEPTH) * BLOCK + 0.1)
        self.watch(grids)
        time.sleep(20)
        return grids

    def case_drop(self) -> list[int]:
        grids = self.things(self.other, 150, ship=False)
        self.watch(grids)
        time.sleep(30)
        return grids

    def push(self, grids) -> None:
        """Every piece jumps a bit."""
        for grid, entry in self.states(grids).items():
            vx, vz = self.chance.uniform(-2, 2), self.chance.uniform(-2, 2)
            try:
                node(
                    self.bench,
                    entry["node"],
                    f"/fast-test-velocity?entity={grid}&vx={vx}&vy=4&vz={vz}",
                    "POST",
                )
            except Exception:  # noqa: BLE001 - it is changing its node
                pass

    def stirred(self) -> list[int]:
        """Pieces that never lie still, so they stay units of their own."""
        grids = self.things(self.home, (2 - DEPTH) * BLOCK + 0.3, ship=False)
        self.watch(grids)
        for _ in range(8):
            self.push(grids)
            time.sleep(0.4)
        return grids

    def pin_units(self, grids, name: str) -> None:
        for unit in {
            entry["unit"] for entry in self.states(grids).values() if entry["unit"]
        }:
            pin(self.bench, unit, name)

    def case_stir(self, follow: bool = False) -> list[int]:
        grids = self.stirred()
        apart = self.apart(grids)
        if follow:
            self.pin_units(grids, self.other)
        self.pin(self.other)
        end = time.monotonic() + 8
        while time.monotonic() < end:
            self.push(grids)
            time.sleep(0.4)
        self.check_apart("follow" if follow else "stir", apart)
        wait_until(self.settled, 120, f"the base is on {self.home}")
        time.sleep(15)
        self.pin_units(grids, "")
        self.pin(self.home)
        return grids

    def case_follow(self) -> list[int]:
        return self.case_stir(follow=True)

    def case_idle(self) -> list[int]:
        grids = self.stirred()
        apart = self.apart(grids)
        target = self.other
        self.pin("")
        self.bench.cluster.handover_config({"unit.idleSeconds": "5"})
        try:
            end = time.monotonic() + 90
            while time.monotonic() < end and not rows(self.bench)[self.unit]["Offline"]:
                self.push(grids)
                time.sleep(0.4)
            took = round(time.monotonic() - end + 90, 1)
            print(f"UNLOAD took {took} s", flush=True)
            self.check_apart("idle", apart)
            time.sleep(12)
        finally:
            self.bench.cluster.handover_config({"unit.idleSeconds": "3600"})
        for unit, row in rows(self.bench).items():
            if row["Offline"]:
                pin(self.bench, unit, target)
        self.pin(target)
        wait_until(self.settled, 120, "the base is loaded")
        time.sleep(15)
        for unit in rows(self.bench):
            if unit != self.unit:
                pin(self.bench, unit, "")
        return grids

    def grind(self, stop: threading.Event) -> None:
        """New pieces where the base is simulated, each gone 2 s later."""
        alive: list[tuple[float, int]] = []
        while not stop.wait(0.5):
            try:
                x = self.chance.choice([-2, 1]) * BLOCK
                grid = self.spawn(
                    self.home_now, "piece", x, (2 - DEPTH) * BLOCK + 4, 1.5 * BLOCK
                )
                alive.append((time.monotonic(), grid))
                self.ground += 1
                for _, piece in alive:
                    node(
                        self.bench,
                        self.home_now,
                        f"/fast-test-velocity?entity={piece}&vx=1&vy=4&vz=-1",
                        "POST",
                    )
            except Exception:  # noqa: BLE001 - one of them is changing its node
                pass
            while alive and time.monotonic() - alive[0][0] > 2:
                self.close([alive.pop(0)[1]])
        self.close([grid for _, grid in alive])

    def lifecycle(self, name: str) -> dict:
        return node(self.bench, name, f"/lifecycle-test-state?ids={self.base}")[
            "lifecycle"
        ]

    def case_grind(self) -> list[int]:
        grids = self.resting()
        self.home_now, self.ground = self.home, 0
        stop = threading.Event()
        pit = threading.Thread(target=self.grind, args=(stop,), daemon=True)
        pit.start()
        try:
            time.sleep(3)
            before = self.lifecycle(self.home)["changed"]
            time.sleep(20)
            saves = self.lifecycle(self.home)["changed"] - before
            for _ in range(2):
                source, began = self.home, time.monotonic()
                before = self.lifecycle(source)["grantsGivenBack"]
                self.pin(self.other)
                wait_until(
                    self.settled, 60, f"the base is on {self.home}", interval=0.2
                )
                took = round(time.monotonic() - began, 1)
                self.home_now = self.home
                back = self.lifecycle(source)["grantsGivenBack"] - before
                print(
                    f"GRIND moved in {took} s, grants given back {back}, units changed in 20 s {saves}",
                    flush=True,
                )
                time.sleep(6)
        finally:
            stop.set()
            pit.join(20)
        self.bench.check(
            "grind: the pit had pieces", self.ground > 40, str(self.ground)
        )
        return grids

    def check_apart(self, case: str, apart: int) -> None:
        print(f"APART {apart} before {case}", flush=True)
        self.bench.check(
            f"{case}: the moving pieces are in the base's unit", apart == 0, str(apart)
        )

    def apart(self, grids) -> int:
        """How many of them are no part of the base's unit."""
        self.find_unit()
        now = self.states(grids)
        return sum(
            1 for grid in grids if (now.get(grid) or {}).get("unit") != self.unit
        )

    def run(self) -> None:
        wait_until(self.settled, 120, "the base is a unit")
        for case in self.args.cases.split(","):
            for n in range(1, self.args.rounds + 1):
                grids: list[int] = []
                before = set(self.names)
                try:
                    grids = getattr(self, "case_" + case)()
                    self.result(f"{case} {n}", grids)
                except Exception as error:  # noqa: BLE001 - the next round still counts
                    self.bench.check(
                        f"{case} {n} runs", False, f"{type(error).__name__}: {error}"
                    )
                    print(f"STOPPED {case} {n} {error}", flush=True)
                    self.stop.set()
                self.clear([g for g in self.names if g not in before])
                if not self.settled():
                    self.pin(N2)
                    wait_until(self.settled, 120, "the base is back")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--cases", default=",".join(c for c in CASES if c not in FALLING)
    )
    parser.add_argument("--rounds", type=int, default=3)
    parser.add_argument("--width", type=int, default=31, help="blocks")
    args = parser.parse_args()
    if unknown := set(args.cases.split(",")) - set(CASES):
        parser.error(f"unknown cases {sorted(unknown)}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-grid-floor")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        lambda bench: Rig(bench, args).run(),
        "P2-GRID-FLOOR",
        "Grids on a base that loads or changes its node",
        "2",
        results,
    )
    for check in outcome.checks:
        if not check.passed:
            print(f"FAIL {check.label}  [{check.detail[:400]}]")
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error}))
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
