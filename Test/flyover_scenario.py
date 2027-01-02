"""SE-3055: a player who flies past a base takes none of it to another node (P2-FLYOVER).

    python Test/flyover_scenario.py   (Test/'s virtualenv, host.env)

WA + node-1 + node-2, one client, who sits in a ship on one node. A base stands on the other node, 5 km ahead and 700 m
to the side: three stations, a parked ship and a ship that works there at 5 m/s. Nobody else is near. The ship is pushed
past the base at 80 m/s, until the base is out of its range:

  before  with unit.passMps=0, the rule before SE-3055, units of the base go to the player's node (the known positive)
  pass    with the default, no unit of the base changes its node
  stop    the ship comes back, slows down to 10 m/s beside the base and stays: now the base goes to the player's node

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import re
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import CLIENT_ID, _enter_nearest_cockpit, _lines
from unit_contact_scenario import N1, N2, Craft, node, rows, unit_owner

CONFIG = {
    "unit.placement": "true",
    "unit.groupMoves": "false",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    # The base stays loaded while nobody is near.
    "unit.idleSeconds": "3600",
    "unit.summonSeconds": "10",
    # The sweep would remove the base's ships after five minutes, because nobody owns them.
    "npc.sweepSeconds": "0",
}
SPEED = 80.0
AHEAD, ASIDE = 5000.0, 700.0
WORK_SPEED = 5.0


class Flight:
    def __init__(self, bench, ship: int):
        self.bench, self.ship = bench, ship

    def motion(self) -> dict:
        return node(
            self.bench,
            unit_owner(self.bench, self.ship),
            f"/fast-test-velocity?entity={self.ship}",
        )

    def push(self, vx: float, vy: float = 0) -> None:
        # The ship's dampers brake it, so it is pushed again and again.
        node(
            self.bench,
            unit_owner(self.bench, self.ship),
            f"/ghost-hit-test-velocity?grid={self.ship}&vx={vx}&vy={vy}&vz=0",
            "POST",
        )

    def fly(self, vx: float, until, each=lambda: None) -> list[float]:
        speeds = []
        end = time.monotonic() + 240
        while time.monotonic() < end:
            self.push(vx)
            each()
            motion = self.motion()
            speeds.append(motion["speed"])
            if until(motion["position"][0]):
                return speeds
            time.sleep(0.25)
        raise TimeoutError("the ship did not get there")


def scenario(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    _enter_nearest_cockpit(bench, api)
    ship = wait_until(
        lambda: (rows(bench).get(str(CLIENT_ID)) or {}).get("Carrier"),
        120,
        "the player's ship",
    )
    here = wait_until(lambda: unit_owner(bench, ship), 60, "the ship has an owner")
    there = N2 if here == N1 else N1
    flight = Flight(bench, ship)
    x, y, z = flight.motion()["position"]
    base_x = x + AHEAD
    places = {
        "station 1": ((base_x, y + ASIDE, z), True),
        "station 2": ((base_x + 200, y + ASIDE, z), True),
        "station 3": ((base_x + 400, y + ASIDE, z), True),
        "parked ship": ((base_x + 200, y + ASIDE + 200, z), False),
        "working ship": ((base_x - 300, y + ASIDE + 400, z), False),
    }
    base = {
        name: Craft(bench, there, at, static) for name, (at, static) in places.items()
    }
    names = {craft.grid: name for name, craft in base.items()}

    def pin(target: str) -> None:
        for grid in names:
            bench.cluster.post(f"/registry/units/pin?unit={grid}&node={target}")

    def owners() -> dict[str, str | None]:
        return {name: unit_owner(bench, grid) for grid, name in names.items()}

    def grants() -> list[str]:
        found = []
        for line in _lines(
            bench,
            "gateway",
            r"Unit placement: unit \d+ granted to \S+ at \d+: its player",
        ):
            grid = int(re.search(r"unit (\d+) granted", line)[1])
            if grid in names:
                found.append(f"{names[grid]}: {line.split(' granted ')[1].strip()}")
        return found

    def work() -> None:
        craft = base["working ship"]
        if (owner := unit_owner(bench, craft.grid)) is not None:
            bench.cluster.node(
                owner,
                f"/ghost-hit-test-velocity?grid={craft.grid}&vx={WORK_SPEED}&vy=0&vz=0",
                "POST",
            )

    def leg(
        name: str, pass_mps: str | None, direction: int
    ) -> tuple[list[str], dict, list[float]]:
        """The base is on the other node and free, the player out of its range. Then the flight past it."""
        pin(there)
        wait_until(
            lambda: set(owners().values()) == {there},
            90,
            f"{name}: the base is on {there}",
        )
        bench.cluster.handover_config({"unit.passMps": pass_mps or "30"})
        pin("")
        time.sleep(3)
        before = len(grants())
        end = base_x + direction * AHEAD
        speeds = flight.fly(
            SPEED * direction, lambda at: (at - end) * direction >= 0, work
        )
        flight.push(0)
        time.sleep(5)
        result = grants()[before:], owners(), speeds
        bench.record(name, {"grants": result[0], "owners": result[1], "speeds": speeds})
        bench.check(
            f"{name}: the player passed at about {SPEED:.0f} m/s",
            sorted(speeds)[len(speeds) // 2] > 0.85 * SPEED
            and unit_owner(bench, ship) == here,
            f"median {sorted(speeds)[len(speeds) // 2]:.0f} m/s, on {unit_owner(bench, ship)}",
        )
        return result

    moved, _, _ = leg("before", "0", 1)
    bench.check(
        "before: without the rule the passing player takes units of the base",
        bool(moved),
        "; ".join(moved)[:500],
    )
    moved, after, _ = leg("pass", None, -1)
    bench.check(
        "pass: no unit of the base is granted to the passing player's node",
        not moved,
        "; ".join(moved)[:500],
    )
    bench.check(
        "pass: the whole base is still on its node",
        set(after.values()) == {there},
        json.dumps(after),
    )

    before = len(grants())
    flight.fly(SPEED, lambda at: at >= base_x - 300, work)
    flight.fly(10, lambda at: at >= base_x + 100, work)
    # A slow player gets what is within unit.nearMeters (500 m), so the ship turns to the stations.
    end = time.monotonic() + 120
    while (gap := y + ASIDE - flight.motion()["position"][1]) > 250:
        if time.monotonic() > end:
            raise TimeoutError(f"the ship is still {gap:.0f} m from the stations")
        flight.push(0, 20)
        work()
        time.sleep(0.25)
    flight.push(0)
    try:
        wait_until(
            lambda: all(
                owners()[name] == here for name in base if name.startswith("station")
            ),
            60,
            "the stations on the player's node",
        )
    except Exception as exception:  # noqa: BLE001
        bench.record("stop-error", str(exception))
    bench.check(
        "stop: the base goes to the node of the player who stays",
        all(owners()[name] == here for name in base if name.startswith("station")),
        json.dumps(owners()) + " " + "; ".join(grants()[before:])[:400],
    )
    bench.check("the player is alive", bench.living_character(CLIENT_ID) is not None)


def main() -> int:
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-flyover"
    )
    results.mkdir(parents=True, exist_ok=True)
    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-FLYOVER",
        "SE-3055: a player who flies past a base takes none of it along",
        "2",
        results,
    )
    for c in outcome.checks:
        print(("PASS " if c.passed else "FAIL ") + c.label + f"  [{c.detail[:600]}]")
    print(
        f"{'PASS' if outcome.passed else 'FAIL'} {outcome.error or ''} results: {results}"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
