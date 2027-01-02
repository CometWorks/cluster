"""SE-3526: a ship that flies into the glass of a hollow station is not stuck in it for good (suite row P2-ARRIVAL).

    python Test/arrival_scenario.py [--arm back|stay] [--cases glass,landed,locked,held,flip-ship,flip-station,placement]

Each ship has magnetic plates below its hull and gets a station of its own: closed, hollow, with a front of sloped windows,
in an admin safe zone where nothing breaks. It flies in belly first and keeps its thrust on for a moment after the hit.
Havok's continuous collision detection keeps such a ship in front of the glass. `glass` switches it off for the ship, as the
game does by itself when physics is overloaded: then the plates go through the glass and hold the ship there, and no thrust
frees it. In `flip-ship` and `flip-station` the ship or the station changes nodes during the approach, and in `placement`
the Gateway brings the two together by itself: the ship is a ghost to the station's node and passes through its walls.

After the landing every ship is pulled away from the glass with 20 m/s² for 6 s: one that hardly moves is stuck.

In `held` the plates lock behind the glass, and the pilot unlocks them for the pull. The ships of `landed` and `locked` are
fine where they are, and must stay.

Arms: back is the default; stay switches the way back off (ghost.putBackMps 0) and has to leave ships stuck.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import shutil
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from flip_scenario import CONFIG, LEASE_SECONDS, N1, N2, flips, node, row, units
from pit_scenario import a_unit, post, real

AT = (3_000_000.0, 3_000_000.0, 3_000_000.0)
ZONE = "/block-test-admin-safezone"
ARMS = {"stay": "0", "back": "10"}
OUT = 1 / math.sqrt(3)

FLIGHTS = [
    dict(speed=speed, belly=belly, push=push, accel=accel, spin=spin)
    for speed in (60, 100)
    for belly in (0, 10, -40)
    for push, accel, spin in ((3, 60, 4), (3, 60, 8), (1, 20, 6), (3, 20, 0))
]
CASES = {
    # Without continuous collision detection: what gets a ship stuck.
    "glass": dict(flights=FLIGHTS, debris="true"),
    # With it, as most ships arrive: none is moved.
    "landed": dict(flights=FLIGHTS[::3]),
    # The plates lock to the glass: the ship is the pilot's to free.
    "locked": dict(
        flights=[dict(speed=15, belly=4, push=push, accel=20, spin=0) for push in (1, 2, 3, 4)],
        autolock="true",
        **{"from": 60},
    ),
    # The plates are through the glass and lock behind it. The ship is stuck once its pilot unlocks them.
    "held": dict(flights=FLIGHTS[1::3], debris="true", autolock="true", unlock=True),
    "flip-ship": dict(flights=FLIGHTS[::3], flips="ship"),
    "flip-station": dict(flights=FLIGHTS[::3], flips="station"),
    # The station is on the other node and placement brings the two together, as on a live cluster.
    "placement": dict(flights=FLIGHTS[::3], flips="placement", **{"from": 1200}),
}


def state(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/arrival-test-state?grid={grid}")


def simulates(bench, grid: int) -> str:
    return N2 if real(bench, N2, grid) else N1


class Ship:
    def __init__(self, bench, index: int, line: int, case: dict, flight: dict):
        self.flight, self.case = flight, case
        at = [AT[0] + 3000.0 * index, AT[1], AT[2] + 3000.0 * line]
        # The glass runs through the cells at x + y - z = 11.5, in cells of 2.5 m.
        middle = 2.5 * 11.5 / 3
        self.glass = [at[0] + middle, at[1] - middle, at[2] - middle]
        owner = N2 if case.get("flips") else N1
        self.station = post(bench, owner, "/arrival-test-station", at)["grid"]
        zone = post(bench, owner, ZONE, at, op="create")["zone"]
        post(bench, owner, ZONE, op="update", id=zone, radius=250, allowed="LandingGearLock", open="true")
        self.grid = post(
            bench,
            N1,
            "/arrival-test-ship",
            self.out(case.get("from", 300)),
            pilot="false",
            turn=index + 1,
            belly=flight["belly"],
            autolock=case.get("autolock", "false"),
        )["grid"]
        self.moves = {"ship": (self.grid, N1, N2), "station": (self.station, N2, N1)}.get(case.get("flips"))

    def out(self, meters: float) -> list[float]:
        """The place that many meters in front of the glass."""
        return [c + sign * meters * OUT for c, sign in zip(self.glass, (1, -1, -1))]

    def fly(self, bench) -> None:
        flight = {key: value for key, value in self.flight.items() if key != "belly"}
        post(
            bench,
            N1,
            "/arrival-test-fly",
            self.out(-20),
            grid=self.grid,
            debris=self.case.get("debris", "false"),
            **{"from": flight["speed"]},
            **flight,
        )

    def pull(self, bench) -> None:
        self.node = simulates(bench, self.grid)
        self.before = state(bench, self.node, self.grid)
        # The locked case is about ships that stay where they are.
        unlock = str(self.case.get("unlock", False)).lower()
        post(
            bench,
            self.node,
            "/arrival-test-fly",
            self.out(3000),
            grid=self.grid,
            speed=20,
            push=6,
            unlock=unlock,
            **{"from": 0},
        )

    def result(self, bench) -> None:
        now = state(bench, self.node, self.grid)
        self.pulled = math.dist(now["position"], self.before["position"])
        self.stuck = self.pulled < 20 and (self.case.get("unlock", False) or not self.before["locked"])
        print(
            "ARR",
            json.dumps(
                {
                    **self.flight,
                    "node": self.node,
                    "deep": round(self.before["deep"], 2),
                    "past": round(self.before["beyond"], 2),
                    "locked": self.before["locked"],
                    "blocks": self.before["blocks"],
                    "pulled": round(self.pulled, 1),
                    "stuck": self.stuck,
                }
            ),
            flush=True,
        )


def flip_them(bench, ships: list[Ship], seconds: float) -> None:
    """Gives each ship or station to the other node while the ship flies, and asks again when it was refused."""
    asked: dict[int, int] = {}
    deadline = time.time() + seconds
    while time.time() < deadline:
        for ship in ships:
            grid, _, target = ship.moves
            there = units(bench, target, grid)
            if there["role"] == "sim":
                continue
            try:
                owner = row(bench, grid)
            except StopIteration:  # it joined the other one's unit
                continue
            if owner["Grant"] is None and not owner.get("Probing"):
                try:
                    bench.cluster.post(f"/registry/units/grant?unit={grid}&target={target}")
                except Exception as exception:  # noqa: BLE001 - the row moved on
                    print("GRANT", exception, flush=True)
            elif there["role"] == "shadow" and asked.get(grid) != there["epoch"]:
                asked[grid] = there["epoch"]
                try:
                    node(bench, ship.moves[1], f"/unit-flip?unit={grid}", "POST")
                except Exception as exception:  # noqa: BLE001 - the grant ran out
                    print("GRANT", exception, flush=True)
                    asked.pop(grid)
        time.sleep(0.1)


def run_case(bench, name: str, line: int, arm: str) -> None:
    case = CASES[name]
    bench.cluster.handover_config({"unit.placement": str(case.get("flips") == "placement").lower()})
    ships = [Ship(bench, index, line, case, flight) for index, flight in enumerate(case["flights"])]
    if case.get("flips"):
        for ship in ships:
            a_unit(bench, N2, ship.station)
            a_unit(bench, N1, ship.grid)
    for who in (N1, N2):
        node(bench, who, "/unit-flips?reset=true")
    for ship in ships:
        ship.fly(bench)
    if case.get("flips") == "placement":
        time.sleep(35)
    elif case.get("flips"):
        flip_them(bench, ships, 30)
    else:
        time.sleep(18)
    back = {who: flips(bench, who)["putBack"] for who in (N1, N2)}
    for ship in ships:
        ship.pull(bench)
    time.sleep(8)
    for ship in ships:
        ship.result(bench)
    print("BACK", name, json.dumps(back), flush=True)
    bench.record(name, {"putBack": back, "stuck": sum(ship.stuck for ship in ships)})
    moved = sum(one["putBack"] for one in back.values())
    stuck = [ship.flight for ship in ships if ship.stuck]
    if arm == "stay" and name in ("glass", "held", "placement", "flip-ship"):
        bench.check(f"{name}: ships are stuck without the way back", bool(stuck), f"{len(stuck)} of {len(ships)}")
        return
    bench.check(f"{name}: no ship is stuck", not stuck, f"{len(stuck)} of {len(ships)} {json.dumps(stuck)}")
    if arm == "back" and name == "glass":
        bench.check("glass: ships were put back", moved > 0, str(moved))
    # Without the zone, which doesn't change nodes with the station, a crash at this speed breaks blocks.
    if case.get("flips") == "station":
        return
    if name in ("landed", "locked"):
        bench.check(f"{name}: no ship was moved", moved == 0, str(moved))
    if name == "locked":
        held = sum(ship.before["locked"] > 0 for ship in ships)
        bench.check("locked: the plates hold", held == len(ships), f"{held} of {len(ships)}")
    bench.check(
        f"{name}: every ship is whole",
        all(ship.before["blocks"] == 377 for ship in ships),
        str([ship.before["blocks"] for ship in ships]),
    )


def performance_config(bench) -> None:
    """ARRIVAL_PERFORMANCE_CFG: the nodes run Performance with this configuration, as on a live cluster."""
    config = os.environ.get("ARRIVAL_PERFORMANCE_CFG")
    if not config:
        return
    prepare = bench.cluster.prepare

    def with_config(*args, **kwargs):
        prepare(*args, **kwargs)
        for name in (N1, N2):
            data = bench.run_root / f"{name}-data"
            data.mkdir(parents=True, exist_ok=True)
            shutil.copy(config, data / "Performance.cfg")

    bench.cluster.prepare = with_config


def scenario_of(selected: list[str], arm: str):
    def scenario(bench) -> None:
        performance_config(bench)
        bench.start_cluster(nodes=[N1, N2, "wa-1"])
        bench.cluster.handover_config(
            {
                **CONFIG,
                "character.hopMeters": "0",
                "character.hopAtMeters": "0",
                "ghost.putBackMps": ARMS[arm],
            }
        )
        for line, name in enumerate(selected):
            print(f"--- case {name}", flush=True)
            run_case(bench, name, line, arm)

    scenario.regular_nodes = 2
    return scenario


SCENARIOS_ARRIVAL = {
    "P2-ARRIVAL": (
        scenario_of(list(CASES), "back"),
        "SE-3526: a ship that went through a wall of a station goes back to the front of it",
        "2",
    ),
}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--arm", choices=ARMS, default="back")
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-arrival")
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario_of(args.cases.split(","), args.arm),
        "P2-ARRIVAL",
        SCENARIOS_ARRIVAL["P2-ARRIVAL"][1],
        "2",
        results,
    )
    for item in outcome.checks:
        print("ok" if item.passed else "FAILED", item.label, item.detail)
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
