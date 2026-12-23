"""SE-2432: a landing gear that is locked when its unit starts on a node stays locked.

    python Test/gear_relock_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture.

  gears     no client needed. Three ships of node-1: one locked to the ground, one that was locked to an asteroid and
            unlocked again, one locked to an asteroid (fresh ones for each leg). They are unloaded and loaded on node-2
            and there again; flipped to node-2 with their grids built again (ghost.keepEntity off); and the cluster
            stops cleanly and starts. After each start the locked ones are locked to the same body and have not moved,
            and the unlocked one is unlocked.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import math
import os
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import LEASE_SECONDS
from ghost_characters_scenario import Site
from scenarios_core import _lines
from scenarios_planet import _poll, _try, planet_template

N1, N2 = "node-1", "node-2"
CONFIG = {
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    # The test moves the units itself.
    "unit.idleSeconds": "3600",
    "unit.summonSeconds": "10",
}

# Where a ship is lowered, in meters beside the chosen place: the next one when its gear gets no hold.
SPOTS = [(0, 0), (30, 0), (-30, 0), (0, 30), (0, -30)]


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method)


def row(bench, unit: int) -> dict:
    rows = bench.cluster.get("/registry/units")
    return next((r for r in rows if r.get("Unit") == unit), {})


def ship_state(bench, name: str, grid: int) -> dict:
    state = node(bench, name, f"/dock-handover-test-state?grids={grid}")
    return state["grids"][str(grid)]


def lock(bench, name: str, grid: int, on: bool) -> dict:
    path = f"/gear-test-lock?grid={grid}&on={str(on).lower()}"
    return node(bench, name, path, "POST")["grids"][str(grid)]


def spawn_ship(bench, at: list, label: str) -> int:
    query = f"x={at[0]}&y={at[1]}&z={at[2]}&name={label.replace(' ', '-')}"
    return node(bench, N1, f"/gear-test-spawn?{query}", "POST")["grid"]


def locked(state: dict) -> bool:
    gears = state.get("gears") or []
    return bool(gears) and all(
        gear["lockMode"] == "Locked" and gear["attached"] for gear in gears
    )


def spawn_locked(
    bench, at: list, label: str, above: float = 1.0, below: float = 3.0
) -> int:
    """A ship over a point, lowered from ABOVE meters until its gear locks to what is below. Each step stops it, so it
    neither falls nor tips over on a slope. 0: it is not locked."""
    grid = spawn_ship(bench, [at[0], at[1] + 6.25 + above, at[2]], label)
    state = {}
    for _ in range(int((above + below) / 0.1)):
        state = lock(bench, N1, grid, True)
        if locked(state):
            break
        path = f"/test-position?entity={grid}&relativeTo={grid}&x=0&y=-0.1&z=0"
        node(bench, N1, path, "POST")
    if locked(state):
        # Settled: a gear that was pressed into the rock breaks off in this time.
        time.sleep(4)
        state = ship_state(bench, N1, grid)
    print(f"{label}: {json.dumps(state)[:600]}", flush=True)
    return grid if locked(state) else 0


def take_offline(bench, grids: list[int]) -> None:
    def asked() -> bool:
        waiting = [grid for grid in grids if not row(bench, grid).get("Offline")]
        # A node refuses to park a ship that still moves, so it is asked again.
        for grid in waiting:
            _try(lambda: bench.cluster.post(f"/registry/units/unload?unit={grid}"))
        return not waiting

    wait_until(asked, 90, "gears: the units are offline", 5)


def load(bench, grids: list[int], name: str) -> None:
    for grid in grids:
        bench.cluster.post(f"/registry/units/load?unit={grid}&node={name}")
    on_node(bench, grids, name)


def on_node(bench, grids: list[int], name: str | None) -> None:
    def simulated() -> bool:
        for grid in grids:
            owner = name or (row(bench, grid).get("Owner") or {}).get("Node")
            if not owner or (row(bench, grid).get("Owner") or {}).get("Node") != owner:
                return False
            state = _try(lambda: ship_state(bench, owner, grid)) or {}
            if not state.get("exists") or not state.get("physics"):
                return False
        return True

    wait_until(simulated, 180, f"gears: the units are simulated on {name or 'a node'}")


def rock_top(bench, rock: dict, dx: float = 0, dz: float = 0) -> list | None:
    """Where the line from above to the asteroid's center meets it; None for a hollow one."""
    x, y, z = rock["center"]
    above = f"x={x + dx}&y={y + rock['halfExtent']}&z={z + dz}"
    path = f"/voxel-test-cutout-live?entity={rock['entityId']}&{above}&dry=1"
    return (_try(lambda: node(bench, N1, path, "POST")) or {}).get("center")


def procedural_rocks(bench, near: list, count: int) -> list[dict]:
    """Asteroids of the game's generator, as live has them: their entity ids are the same on every node. (One made by
    /voxel-test-spawn-asteroid has another id on each node.) Afterwards only the ships keep them generated.
    """
    at = f"x={near[0]}&y={near[1]}&z={near[2]}"
    node(bench, N1, f"/voxel-test-track-point?{at}&radius=30000", "POST")

    def found() -> list[dict]:
        path = f"/voxel-test-asteroids?{at}&radius=60000"
        rocks = []
        for rock in _try(lambda: node(bench, N1, path)["asteroids"]) or []:
            if (
                100 < rock["halfExtent"] < 1500
                and all(
                    math.dist(rock["center"], other["center"]) > 5000 for other in rocks
                )
                and rock_top(bench, rock)
            ):
                rocks.append(rock)
        return rocks[:count] if len(rocks) >= count else []

    rocks = _poll(found, 120, interval=2) or []
    bench.check("gears: node-1 generated the asteroids", bool(rocks), json.dumps(rocks))
    return rocks


def spawn_ships(bench, site: Site, rock: dict, other: dict, leg: int) -> dict:
    """A fresh set for a leg, kilometers from the others: a ship near units of node-2 would go there."""

    def on_rock(rock: dict, dx: float, dz: float, label: str) -> int:
        top = rock_top(bench, rock, dx, dz)
        if not top:
            return 0
        return spawn_locked(bench, top, label, above=4.0, below=6.0)

    def first(places: list, spawn) -> int:
        """The first place where the gear gets a hold: a small asteroid is steep."""
        return next((grid for place in places if (grid := spawn(*place))), 0)

    ships = {
        "ground": first(
            SPOTS,
            lambda dx, dz: spawn_locked(
                bench, site.at(40 + dx, 4000.0 * leg + dz), f"ground ship {leg}"
            ),
        ),
        "asteroid": first(
            SPOTS,
            lambda dx, dz: on_rock(rock, dx, dz, f"rock ship {leg}"),
        ),
        # Not on the slope of the ground, where it slides and can't go offline.
        "unlocked": first(
            SPOTS,
            lambda dx, dz: on_rock(other, dx, dz, f"rock ship {leg} to unlock"),
        ),
    }
    bench.check(
        f"gears: the ships of leg {leg} are locked",
        all(ships.values()),
        json.dumps(ships),
    )
    lock(bench, N1, ships["unlocked"], False)
    # Stopped, a meter off the rock: a ship that drifts can't go offline.
    path = f"/test-position?entity={ships['unlocked']}&relativeTo={ships['unlocked']}&x=0&y=1&z=0"
    node(bench, N1, path, "POST")
    for name, grid in ships.items():
        wait_until(lambda: row(bench, grid), 30, f"gears: {name} is a unit")
    time.sleep(4)
    return ships


def case_gears(bench) -> None:
    site = Site(bench)
    rocks = procedural_rocks(bench, [0.0, site.origin[1] + 300000.0, 0.0], 6)
    ships, before = {}, {}

    def fresh(leg: int) -> list[int]:
        ships.update(spawn_ships(bench, site, rocks[leg], rocks[leg + 3], leg))
        before.update(
            {name: ship_state(bench, N1, grid) for name, grid in ships.items()}
        )
        bench.record(f"gears-before-{leg}", {"ships": ships, "states": before})
        return list(ships.values())

    def verify(leg: str) -> None:
        time.sleep(8)  # vanilla retries four times, and drops the lock after them
        now = {}
        for name, grid in ships.items():
            owner = row(bench, grid)["Owner"]["Node"]
            now[name] = ship_state(bench, owner, grid) | {"node": owner}
        bench.record(f"gears-{leg.replace(' ', '-')}", now)
        for name in ("ground", "asteroid"):
            was, state = before[name], now[name]
            moved = math.dist(was["position"], state["position"])
            bench.check(
                f"gears: {leg}: the ship on the {name} is locked to the same body and has not moved",
                locked(state)
                and state["gears"][0]["attached"] == was["gears"][0]["attached"]
                and moved < 0.25,
                json.dumps(
                    {
                        "moved": round(moved, 3),
                        "was": was["gears"],
                        "now": state["gears"],
                        "node": state["node"],
                    }
                ),
            )
        gears = now["unlocked"]["gears"]
        bench.check(
            f"gears: {leg}: the unlocked ship is not locked",
            bool(gears) and gears[0]["lockMode"] != "Locked",
            json.dumps(gears),
        )

    def offline() -> None:
        grids = fresh(1)
        take_offline(bench, grids)
        load(bench, grids, N2)
        verify("loaded on node-2")
        take_offline(bench, grids)
        load(bench, grids, N2)
        verify("loaded there again")

    def flip() -> None:
        grids = fresh(2)
        bench.cluster.handover_config({"ghost.keepEntity": "false"})
        time.sleep(3)
        try:
            for grid in grids:
                bench.cluster.post(f"/registry/units/pin?unit={grid}&node={N2}")
            on_node(bench, grids, N2)
            for grid in grids:
                bench.cluster.post(f"/registry/units/pin?unit={grid}&node=")
            verify("flipped to node-2 and built again")
        finally:
            bench.cluster.handover_config({"ghost.keepEntity": "true"})

    def clean_restart() -> None:
        grids = fresh(0)
        time.sleep(4)  # a save of each unit
        stopped = bench.cluster.stop(grace=240)
        bench.check("gears: the cluster stops cleanly", bool(stopped))
        bench.cluster.start()
        bench.cluster.wait_ready(serving=True)
        bench.cluster.handover_config(CONFIG)
        for grid in grids:
            if row(bench, grid).get("Offline"):
                bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")
        on_node(bench, grids, None)
        verify("after a clean restart")

    for leg in (offline, flip, clean_restart):
        try:
            leg()
        except Exception as exception:  # noqa: BLE001 - the other legs still tell
            bench.check(
                f"gears: {leg.__name__} ran to the end",
                False,
                f"{type(exception).__name__}: {exception}"[:400],
            )
    bench.record(
        "gears-log",
        {
            name: _lines(bench, name, r"landing gears locked again|gears are left")[
                -20:
            ]
            for name in (N1, N2)
        },
    )


def scenario(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=[N1, N2, "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    case_gears(bench)


def main() -> int:
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-gear-relock")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GEAR-RELOCK",
        "SE-2432: a landing gear's lock survives a start on a node",
        "2",
        results,
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
