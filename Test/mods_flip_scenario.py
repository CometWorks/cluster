"""SE-3168: a ship starts on its shadow's grids at the end marker, the real mods of a world have logic on it.

    MODS_WORLD=world MODS_SOURCE=folder python Test/mods_flip_scenario.py [--cases rest,speed,lane,station,owner,fail,off]

WA + node-1 + node-2, no client. MODS_WORLD is a world whose <Mods> the run uses, MODS_SOURCE a folder with each of these
mods in a folder of its id (extracted Workshop items: nothing is downloaded). The checks want Trade Lanes MP, Relative Top
Speed, ToolCore, Modular Encounters Systems, Leak Finder, Radio Spectrometry and Octahedron's filament tools.

A ship of two grids with a pilot and one block for each mod's logic, or a station of one with a lane computer. Per flip: the target goes on with the entities it
had as ghosts, and the ship is the same as before: grids, blocks, pilot, rotor, custom data, mod storage, each type of mod
logic as often as before, none of it closed, no handler of a closed one left on a block, and the mods' own tables have the
ship as often as before.

  rest   the ship stands: to node-2 and back, twice
  speed  Relative Top Speed holds the ship at the same speed on both nodes, and in the flight over the change
  lane   a trip with Trade Lanes goes on over the change and ends at its exit
  station  a lane's station takes a ship after it changed the node and came back
  owner  all blocks go to another owner while the other node shows the ship, then it changes the node; and a load
  fail   a mod's logic throws when it starts on node-2: that grid is built again, and the ship is whole
  off    flip.keepParts off: the ship is built again, as before SE-3168, with the same result
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row, units

CASES = ["rest", "speed", "lane", "station", "owner", "fail", "off"]
WORLD = Path(os.environ.get("MODS_WORLD", ""))
SOURCE = Path(os.environ.get("MODS_SOURCE", ""))
SAME = (
    "grids blocks pilots attached data logic closedLogic storage stale transit laneIgnored speedKnown speedClosed "
    "mesKnown mesPhysics toolKnown laneOf owners"
).split()


class Ship:
    def __init__(self, bench, name: str, index: float, computer: int = 0):
        """With a lane computer Trade Lanes makes a station of it, which stands without a rotor's top."""
        self.bench, self.name = bench, name
        self.grid = node(
            bench,
            N1,
            f"/mods-ship?x={index * 200000:.0f}&y=50000&z=0&computer={computer}",
            "POST",
        )["grid"]
        time.sleep(1)
        grids = 1 if computer else 2
        if not computer:
            node(bench, N1, f"/mods-top?grid={self.grid}", "POST")
            wait_until(
                lambda: self.state(N1)["attached"] == 1,
                30,
                f"{name}: the rotor has a top",
            )
        try:
            bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={N1}")
        except Exception as exception:  # noqa: BLE001 - the unit pass was faster
            if "already has an owner row" not in str(exception):
                raise
        wait_until(
            lambda: units(bench, N1, self.grid)["role"] == "sim"
            and len(self.members()) == grids,
            60,
            f"{name}: node-1 owns a unit of {grids} grids",
        )
        node(bench, N1, f"/mods-data?grid={self.grid}&text=orders-{name}", "POST")
        time.sleep(6)

    def members(self) -> list:
        answer = node(self.bench, N1, f"/lifecycle-test-state?ids={self.grid}")
        return answer["entities"][0].get("unitGrids") or []

    def state(self, name: str) -> dict:
        return node(self.bench, name, f"/mods-state?grid={self.grid}")

    def check(self, label: str, passed: bool, detail="") -> None:
        self.bench.check(
            f"{self.name}: {label}",
            passed,
            detail if isinstance(detail, str) else json.dumps(detail),
        )

    def shadow(self, target: str) -> dict:
        """Grants the unit to the target and returns the ghost it goes on from."""

        def ready() -> bool:
            if row(self.bench, self.grid)["Grant"] is None:
                self.bench.cluster.post(
                    f"/registry/units/grant?unit={self.grid}&target={target}"
                )
            return units(self.bench, target, self.grid)["role"] == "shadow"

        wait_until(ready, 60, f"{self.name}: shadow on {target}")
        time.sleep(3)
        return self.state(target)

    def flip(self, source: str, target: str) -> None:
        flipped_at = 0.0

        def done() -> bool:
            nonlocal flipped_at
            now = row(self.bench, self.grid)
            if now["Owner"]["Node"] == target and now["Grant"] is None:
                return units(self.bench, target, self.grid)["role"] == "sim"
            if now["Owner"]["Node"] == source and time.time() - flipped_at > 20:
                flipped_at = time.time()
                node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
            return False

        wait_until(done, 90, f"{self.name}: {target} simulates the ship")

    def owner(self, name: str, index: int) -> str:
        return node(
            self.bench, name, f"/mods-owner?grid={self.grid}&index={index}", "POST"
        )["owner"]

    def change(
        self,
        source: str,
        target: str,
        label: str,
        in_place: bool,
        owner: int | None = None,
    ) -> dict:
        before = self.state(source)
        ghost = self.shadow(target)
        if owner is not None:
            to = self.owner(source, owner)
            time.sleep(2)
            before, shown = self.state(source), self.state(target)["owners"]
            print("  owners", to, before["owners"], "shown", shown, flush=True)
            self.check(
                f"{label}: every block went to the other owner, and the ghost shows it",
                all(key.startswith(to) for key in before["owners"])
                and shown == before["owners"],
                [before["owners"], shown],
            )
        log = self.bench.run_root / f"{target}.log"
        size = log.stat().st_size
        self.flip(source, target)
        time.sleep(4)
        after = self.state(target)
        lines = [
            line
            for line in log.read_bytes()[size:].decode(errors="replace").splitlines()
            if str(self.grid) in line and "ghost: unit" in line
        ]
        print("\n".join("  " + line[:300] for line in lines), flush=True)
        kept = after.get("entity") == ghost.get("entity")
        self.check(
            f"{label}: {target} "
            + (
                "goes on with the ghost's grid" if in_place else "builds the grid again"
            ),
            kept == in_place,
        )
        differs = {
            key: [before.get(key), after.get(key)]
            for key in SAME + ["mesData"] * in_place
            if before.get(key) != after.get(key)
        }
        self.check(
            f"{label}: the ship and what the mods know of it", not differs, differs
        )
        self.check(
            f"{label}: a mod counts on from what it had written",
            before["counted"] < after["counted"] < before["counted"] + 60,
            [before["counted"], after["counted"]],
        )
        self.check(
            f"{label}: every mod's logic is alive and none left a handler",
            after["closedLogic"] == 0 and not after["stale"],
            {"closed": after["closedLogic"], "stale": after["stale"]},
        )
        self.check(
            f"{label}: the game updates each mod's logic once a frame",
            not after["updates"],
            after["updates"],
        )
        gone = self.state(source)
        self.check(
            f"{label}: {source} has a ghost at most",
            not gone["present"] or gone["ghost"],
        )
        return after

    def push(self, name: str, mps: int) -> list[float]:
        node(self.bench, name, f"/mods-push?grid={self.grid}&mps={mps}", "POST")
        print(
            "  pushed", self.state(name)["speed"], self.state(name)["body"], flush=True
        )
        speeds = []
        for _ in range(12):
            time.sleep(1)
            speeds.append(round(self.state(name)["speed"], 1))
        return speeds


def rest(bench) -> None:
    ship = Ship(bench, "rest", 1)
    print(json.dumps(ship.state(N1), indent=1), flush=True)
    logic = ship.state(N1)["logic"]
    ship.check("logic of at least six mods is on the ship", len(logic) >= 6, logic)
    for turn in (1, 2):
        ship.change(N1, N2, f"change {turn}", True)
        ship.change(N2, N1, f"return {turn}", True)


def speed(bench) -> None:
    ship = Ship(bench, "speed", 2)
    first = ship.push(N1, 900)
    flying = ship.change(N1, N2, "in flight", True)
    second = ship.push(N2, 900)
    print("  speeds", first, round(flying["speed"], 1), second, flush=True)
    ship.check("the limit slows the ship on node-1", first[-1] < 850, first)
    ship.check(
        "the speed over the change",
        abs(flying["speed"] - first[-1]) < 0.05 * first[-1],
        [first[-1], flying["speed"]],
    )
    ship.check(
        "the limit on node-2 is the one on node-1",
        all(abs(a - b) < 0.05 * a for a, b in zip(first, second)),
        [first, second],
    )


def lane(bench) -> None:
    ship = Ship(bench, "lane", 3)
    lane_exit = node(
        bench, N1, f"/mods-lane?grid={ship.grid}&length=60000&mps=1000", "POST"
    )["exit"]
    time.sleep(3)
    start = ship.state(N1)
    ship.check(
        "the ship is in the lane", start["transit"] and start["laneIgnored"] > 0, start
    )
    after = ship.change(N1, N2, "in the lane", True)
    time.sleep(3)
    later = ship.state(N2)
    ship.check(
        "it flies on",
        later["transit"] and later["position"] - after["position"] > 1500,
        [start["position"], after["position"], later["position"]],
    )
    end = wait_until(
        lambda: not (now := ship.state(N2))["transit"] and now, 120, "the lane ends"
    )
    ship.check(
        "it ends at the exit, once",
        abs(end["position"] - lane_exit) < 400 and end["laneIgnored"] == 0,
        [end["position"], lane_exit, end["laneIgnored"]],
    )


def station(bench) -> None:
    ship = Ship(bench, "station", 6, computer=1)
    wait_until(
        lambda: "target=True" in ship.state(N1)["laneOf"]
        and "rings=0" not in ship.state(N1)["laneOf"],
        60,
        "the lane stands",
    )
    print("  lane", ship.state(N1)["laneOf"], flush=True)
    ship.change(N1, N2, "change", True)
    ship.change(N2, N1, "return", True)
    rider = Ship(bench, "rider", 6.01)
    lane_exit = node(
        bench, N1, f"/mods-launch?station={ship.grid}&grid={rider.grid}", "POST"
    )["exit"]
    wait_until(lambda: rider.state(N1)["transit"], 20, "the station takes the ship")
    end = wait_until(
        lambda: not (now := rider.state(N1))["transit"] and now, 120, "the lane ends"
    )
    ship.check(
        "a ship it takes gets to the lane's end",
        abs(end["position"] - lane_exit) < 400,
        [end["position"], lane_exit],
    )


def owner(bench) -> None:
    ship = Ship(bench, "owner", 7)
    ids = [ship.owner(N1, index) for index in (1, 0)]
    ship.check("the owners' ids are next to each other", len(set(ids)) == 2, ids)
    time.sleep(3)
    for turn in (1, 2):
        ship.change(N1, N2, f"change {turn}", True, owner=1)
        after = ship.change(N2, N1, f"return {turn}", True, owner=0)
    post = bench.cluster.post
    post(f"/registry/units/unload?unit={ship.grid}")
    wait_until(lambda: row(bench, ship.grid)["Offline"], 60, "the ship is offline")
    post(f"/registry/units/load?unit={ship.grid}&node={N2}")
    wait_until(lambda: ship.state(N2).get("ghost") is False, 90, "the ship is loaded")
    time.sleep(3)
    loaded = ship.state(N2)["owners"]
    ship.check(
        "the same owners after unload and load",
        loaded == after["owners"],
        [after["owners"], loaded],
    )


def fail(bench) -> None:
    ship = Ship(bench, "fail", 4)
    log = bench.run_root / f"{N2}.log"
    node(bench, N2, "/mods-fail?times=0", "POST")
    before, _ = ship.state(N1), ship.shadow(N2)
    size = log.stat().st_size
    node(bench, N2, "/mods-fail?times=1", "POST")
    ship.flip(N1, N2)
    time.sleep(4)
    after = ship.state(N2)
    text = log.read_bytes()[size:].decode(errors="replace")
    ship.check(
        "the grid whose mod failed is built again",
        bool(re.search(rf"grid {ship.grid} with \d+ blocks .*mod logic failed", text)),
    )
    differs = {k: [before[k], after[k]] for k in SAME if before[k] != after[k]}
    ship.check("the ship is whole all the same", not differs, differs)


def off(bench) -> None:
    ship = Ship(bench, "off", 5)
    bench.cluster.handover_config({**CONFIG, "flip.keepParts": "false"})
    ship.change(N1, N2, "change", False)
    ship.change(N2, N1, "return", False)
    bench.cluster.handover_config(CONFIG)


def scenario(bench, cases: list[str]) -> None:
    processes = [N1, N2, "wa-1"]
    mods = re.findall(
        r"<PublishedFileId>(\d+)</PublishedFileId>", (WORLD / "Sandbox.sbc").read_text()
    )
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for process in processes:
        for mod in mods:
            shutil.copytree(
                SOURCE / mod,
                bench.run_root / f"{process}-data/Mods/{mod}.sbm",
                dirs_exist_ok=True,
            )
    bench.cluster.start(processes)
    bench.cluster.wait_ready(nodes=processes)
    bench.cluster.handover_config(CONFIG)
    time.sleep(20)
    for name in cases:
        print("--- case", name, flush=True)
        try:
            globals()[name](bench)
        except Exception as exception:  # noqa: BLE001 - the other cases still run
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    cases = parser.parse_args().cases.split(",")

    def run(bench):
        scenario(bench, cases)

    run.world_template = WORLD
    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-mods-flip")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-MODS-FLIP",
        "SE-3168: a ship with the live mods' logic starts on its shadow's grids",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ") + item.label + f" - {item.detail}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
