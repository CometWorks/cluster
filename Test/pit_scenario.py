"""SE-3484: ships that rest inside a grinder pit of another node slide out of it and onto its node.

    python Test/pit_scenario.py [--arm push|stay|force] [--cases small,four,...]

(Test/'s virtualenv, host.env done; the player case starts a client, so it needs Pulsar.) WA + node-1 + node-2 on the
Earth fixture. node-2 simulates a static pit, node-1 the ships, which stand in natural gravity inside the pit's floor,
on the terrain or held up by their thrusters, or float in it far from the planet. Each ship is granted to node-2 and
flipped; as long as it did not get there, its next grant follows when the last one is given back, as placement does.

  small      96 blocks
  drone      600 blocks, as large as the drones of the live case
  deep       the same, 3 m deep
  two, four  as many ships next to each other
  big        the drone in a pit of more than 1,750 blocks
  hover      a ship held up by its thrusters and dampeners, 40 m above the ground
  autopilot  the same with its autopilot on, which holds it in the pit's floor against the slide
  rotor      a ship with a rotor and its top, in space
  docked     two ships docked to each other, in space
  player     a player sits in the ship: still seated, unhurt and on node-2 after it
  person     somebody stands beside the ship: it does not move
  zone       a safe zone right above the pit: the ship does not enter it
  inside     a ship in a safe zone hardly larger than itself: it stays in the zone
  in-large   a ship in a larger safe zone: it gets out of the pit and stays in the zone
  half-in    a ship that is partly in a safe zone: it gets out
  returned   node-2 never takes the ship over: it is lowered to where it was and not dropped
  walk-in    somebody comes beside the ship while it slides: it stops, and doesn't come down on them
  held       a ship whose landing gear is locked to the ground: it gives up after three ways and stays locked

Arms: push is the default; stay switches the way out off (ghost.pushOutMps 0), force also the guard, so that the ships
are taken over inside the pit.

Prints a line per ship, a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import (
    CONFIG,
    LEASE_SECONDS,
    N1,
    N2,
    blocks,
    clear_faults,
    entity,
    fault,
    flips,
    node,
    row,
    seat,
    station,
    units,
)
from gear_relock_scenario import locked, ship_state, spawn_locked
from ghost_characters_scenario import Site
from scenarios_core import _character
from scenarios_planet import CLIENT_ID, planet_template

ARMS = {
    "stay": {"ghost.pushOutMps": "0"},
    "force": {"ghost.pushOutMps": "0", "flip.overlapGuard": "false"},
    "push": {"ghost.pushOutMps": "1"},
}
SMALL, DRONE = (5, 3, 7), (9, 7, 13)
BIG = {"half": 9, "layers": 2, "walls": 14}
# ships as (dx, size); depth: how deep the lowest face is in the pit's floor; stays: it is right that it stays.
CASES = {
    "small": {"ships": [(0.0, SMALL)]},
    "drone": {"ships": [(0.0, DRONE)]},
    "deep": {"ships": [(0.0, DRONE)], "depth": 3.0},
    "two": {"ships": [(-3.0, SMALL), (3.0, SMALL)]},
    "four": {"ships": [(x, SMALL) for x in (-6.0, -2.0, 2.0, 6.0)]},
    "big": {"ships": [(0.0, DRONE)], "pit": BIG},
    "hover": {"ships": [(0.0, DRONE)], "up": 40.0, "thrust": True},
    "autopilot": {"ships": [(0.0, DRONE)], "up": 40.0, "thrust": True, "keep": True},
    "rotor": {"space": "rotor"},
    "docked": {"space": "docked"},
    "player": {"ships": [(0.0, DRONE)], "player": True},
    "person": {"ships": [(0.0, SMALL)], "person": True, "stays": True},
    "zone": {"ships": [(0.0, SMALL)], "zone": True},
    "inside": {
        "ships": [(0.0, DRONE)],
        "depth": 6.0,
        "pit": {"half": 7, "layers": 3, "walls": 0},
        "holds": (0.0, 3.0, 10),
        "stays": True,
    },
    "in-large": {"ships": [(0.0, DRONE)], "holds": (0.0, 3.0, 25)},
    "half-in": {"ships": [(0.0, DRONE)], "holds": (11.0, 2.0, 10), "partly": True},
    "returned": {"ships": [(0.0, DRONE)], "stays": True, "fault": True},
    "walk-in": {"ships": [(0.0, DRONE)], "stays": True, "walk": True},
    "held": {"gear": True, "stays": True, "seconds": 75},
}
WATCH_SECONDS = 90
SPACE = (3_000_000.0, 3_000_000.0, 3_000_000.0)


def post(bench, name: str, path: str, at=None, **values) -> dict:
    query = {**(dict(zip("xyz", at)) if at else {}), **values}
    return node(
        bench, name, path + "?" + "&".join(f"{k}={v}" for k, v in query.items()), "POST"
    )


def real(bench, name: str, grid: int) -> bool:
    state = station(bench, name, grid)
    return bool(state.get("present") and not state.get("ghost"))


def a_unit(bench, name: str, grid: int) -> None:
    try:
        bench.cluster.post(f"/registry/units/create?unit={grid}&node={name}")
    except Exception as exception:  # noqa: BLE001 - the unit pass may have been first
        if "already has an owner row" not in str(exception):
            raise
    wait_until(
        lambda: units(bench, name, grid)["role"] == "sim",
        30,
        f"{grid} is a unit of {name}",
    )


def grids_of(bench, name: str, unit: int) -> list[int]:
    return node(bench, name, f"/lifecycle-test-state?ids={unit}")["entities"][0][
        "unitGrids"
    ]


def in_space(bench, kind: str, at) -> tuple[dict, list[dict]]:
    """A ship of several grids with its lowest 1 m in the floor of a pit, far from the planet."""
    if kind == "docked":
        made = post(
            bench, N1, "/lifecycle-test-pair", at, static="false", seat="true", owner=1
        )
        ship = {"grid": made["station"]}
        wait_until(
            lambda: post(
                bench, N1, "/lifecycle-test-connect", connector=made["shipConnector"]
            )["connected"],
            20,
            "the two ships are docked",
        )
    else:
        ship = post(
            bench, N1, "/shadow-test-spawn", at, owner=0, rotor=1, static=0, bodies=0
        )
    floor = [at[0], at[1] - 1.25 + 1.0 - 1.25, at[2]]
    pit = post(bench, N2, "/pit-test-pit", floor)
    wait_until(
        lambda: node(bench, N1, f"/shadow-test-state?grid={ship['grid']}").get(
            "groupGrids"
        )
        == 2,
        30,
        f"{kind}: two grids",
    )
    return pit, [ship]


def on_planet(bench, site: Site, index: int, case: dict) -> tuple[dict, list[dict]]:
    x = 400.0 * index
    at = site.at(x, 0.0, case.get("up", 0.0))
    held = 0
    if case.get("gear"):
        # Not every slope gives the gear a hold.
        for dz in range(40, 640, 40):
            at = site.at(x, dz)
            if held := spawn_locked(bench, at, "held"):
                break
        else:
            raise RuntimeError("no slope here gives the landing gear a hold")
    depth = case.get("depth", 1.0)
    pit = post(
        bench,
        N2,
        "/pit-test-pit",
        [at[0], at[1] + depth - 1.25, at[2]],
        **case.get("pit", {}),
    )
    if held:
        return pit, [{"grid": held}]
    if case.get("holds"):
        # There before the ship, and open to everybody: one that isn't throws the ship out.
        right, up, radius = case["holds"]
        middle = case["middle"] = [at[0] + right, at[1] + up, at[2]]
        route = "/block-test-admin-safezone"
        zone = post(bench, N1, route, middle, op="create")["zone"]
        post(
            bench,
            N1,
            route,
            op="update",
            id=zone,
            radius=radius,
            allowed="All",
            open="true",
        )
        time.sleep(3)
    made = []
    for dx, (sx, sy, sz) in case["ships"]:
        level = at[1] if "up" in case else site.at(x + dx, 0.0)[1]
        made.append(
            post(
                bench,
                N1,
                "/pit-test-ship",
                [
                    at[0] + dx,
                    level + (0.0 if "up" in case else 0.3),
                    at[2],
                ],
                sx=sx,
                sy=sy,
                sz=sz,
                thrust=str(case.get("thrust", False)).lower(),
                pilot=str(not case.get("player")).lower(),
            )
        )
    return pit, made


def reach(bench, name: str, grid: int, case: dict) -> float:
    """How far the ship's farthest corner is from the middle of the case's safe zone."""
    x, y, z = case["middle"]
    path = f"/pit-test-reach?grid={grid}&x={x}&y={y}&z={z}"
    return node(bench, name, path)["meters"]


def run_case(bench, site: Site, index: int, name: str, arm: str) -> None:
    case = CASES[name]
    if case.get("space"):
        at = [SPACE[0] + 2000.0 * index, *SPACE[1:]]
        pit, ships = in_space(bench, case["space"], at)
    else:
        pit, ships = on_planet(bench, site, index, case)
    a_unit(bench, N2, pit["grid"])
    for ship in ships:
        a_unit(bench, N1, ship["grid"])
    if case.get("space"):
        wait_until(
            lambda: len(grids_of(bench, N1, ships[0]["grid"])) == 2,
            30,
            f"{name}: both grids are one unit",
        )
    api = bench.apis.get(CLIENT_ID)
    if case.get("player"):
        here = entity(bench, N1, ships[0]["grid"])["position"]
        post(bench, N1, "/teleport", [here[0], here[1] + 12, here[2]], client=CLIENT_ID)
        time.sleep(5)
        post(bench, N1, "/pilot-test-seat", client=CLIENT_ID, block=ships[0]["cockpit"])
        wait_until(
            lambda: (_character(api) or {}).get("state") == "sitting",
            30,
            "the player sits",
        )
    if case.get("person"):
        here = entity(bench, N1, ships[0]["grid"])["position"]
        post(bench, N1, "/lifecycle-test-body", [here[0] + 1.6, here[1] + 0.3, here[2]])
    if case.get("zone"):
        # Its lowest point is 1 m above the cockpit.
        here = entity(bench, N1, ships[0]["grid"])["position"]
        above = [here[0], here[1] + 15, here[2]]
        route = "/block-test-admin-safezone"
        zone = post(bench, N1, route, above, op="create")["zone"]
        post(bench, N1, route, above, op="update", id=zone, radius=11, allowed="All")
    post(
        bench,
        N1,
        "/ghost-watch",
        source=N2,
        grid=pit["grid"],
        detail="full",
        keepIds="true",
    )
    wait_until(
        lambda: station(bench, N1, pit["grid"]).get("ghost"),
        30,
        f"{name}: node-1 shows the pit",
    )
    if case.get("keep"):
        wait_until(
            lambda: post(bench, N1, "/pit-test-station-keep", grid=ships[0]["grid"])[
                "on"
            ],
            10,
            "the autopilot is on",
        )
    time.sleep(5)
    if case.get("fault"):
        fault(bench, N2, ack=1000)
    members = [
        grids_of(bench, N1, ship["grid"]) if case.get("space") else [ship["grid"]]
        for ship in ships
    ]
    full = [[blocks(bench, N1, grid) for grid in own] for own in members]
    start = [entity(bench, N1, ship["grid"]) for ship in ships]
    health = (_character(api) or {}).get("health") if case.get("player") else None
    failed = flips(bench, N1)["pushOut"]["failed"]
    farthest = reach(bench, N1, ships[0]["grid"], case) if case.get("holds") else 0.0
    before = farthest
    asked = time.time()
    taken: list[float | None] = [None] * len(ships)
    flipped: dict[int, int] = {}
    fastest = highest = 0.0
    walked = kept = False
    seconds = (
        case.get("seconds", 45) if case.get("stays") or arm != "push" else WATCH_SECONDS
    )
    while time.time() - asked < seconds and None in taken:
        for i, ship in enumerate(ships):
            if taken[i] is not None:
                continue
            grid = ship["grid"]
            if real(bench, N2, grid):
                taken[i] = round(time.time() - asked, 1)
                continue
            now = entity(bench, N1, grid)
            fastest = max(fastest, now.get("speed", 0))
            if "position" in now:
                highest = max(highest, now["position"][1] - start[i]["position"][1])
            if case.get("holds"):
                farthest = max(farthest, reach(bench, N1, grid, case))
            if case.get("keep"):
                kept = post(bench, N1, "/pit-test-station-keep", grid=grid)["on"]
            if case.get("walk") and highest > 1.5 and not walked:
                walked = True
                x, y, z = now["position"]
                # The ship is 4.5 m wide.
                post(bench, N1, "/lifecycle-test-body", [x + 2.6, y, z])
            owner = row(bench, grid)
            once = case.get("fault") and i in flipped
            if owner["Grant"] is None and not owner.get("Probing"):
                if once:
                    continue
                # The next grant, as from placement.
                try:
                    bench.cluster.post(f"/registry/units/grant?unit={grid}&target={N2}")
                except Exception as exception:  # noqa: BLE001 - the row moved on
                    print("GRANT", exception, flush=True)
            elif (
                flipped.get(i) != (epoch := units(bench, N2, grid)["epoch"])
                and units(bench, N2, grid)["role"] == "shadow"
            ):
                flipped[i] = epoch
                node(bench, N1, f"/unit-flip?unit={grid}", "POST")
        time.sleep(0.1)
    time.sleep(12)
    clear_faults(bench)
    for i, ship in enumerate(ships):
        owner = N2 if taken[i] is not None else N1
        now = entity(bench, owner, ship["grid"])
        left = [blocks(bench, owner, grid) for grid in members[i]]
        shift = [round(b - a, 2) for a, b in zip(start[i]["position"], now["position"])]
        print(
            "PIT",
            json.dumps(
                {
                    "case": name,
                    "ship": i,
                    "arm": arm,
                    "takenAfter": taken[i],
                    "blocks": [full[i], left],
                    "pit": [pit["blocks"], blocks(bench, N2, pit["grid"])],
                    "shift": shift,
                    "speedBefore": round(start[i]["speed"], 2),
                    "fastest": round(fastest, 2),
                    "highest": round(highest, 2),
                    "speedAfter": round(now["speed"], 2),
                }
            ),
            flush=True,
        )
        if case.get("stays"):
            bench.check(
                f"{name} {i}: stays on its node", taken[i] is None, str(taken[i])
            )
            bench.check(
                f"{name} {i}: "
                + ("hangs there" if case.get("walk") else "is where it was"),
                shift[1] > 0.5 if case.get("walk") else max(map(abs, shift)) < 0.5,
                str(shift),
            )
        else:
            bench.check(
                f"{name} {i}: on the pit's node", taken[i] is not None, str(taken[i])
            )
        bench.check(
            f"{name} {i}: no block lost", left == full[i], f"{full[i]} -> {left}"
        )
        # The autopilot goes on flying, at 1 m/s at most.
        calm = 1.5 if case.get("keep") else 0.5
        bench.check(f"{name} {i}: it is calm", now["speed"] < calm, str(now["speed"]))
        if not (case.get("space") or case.get("player") or case.get("gear")):
            sits = seat(bench, owner, ship["grid"])
            bench.check(
                f"{name} {i}: the pilot sits", sits["seated"] == 1, json.dumps(sits)
            )
    if case.get("player"):
        body = wait_until(lambda: _character(api), 30, "the player's body") or {}
        bench.check(
            f"{name}: the player still sits, unhurt",
            body.get("state") == "sitting" and body.get("health") == health,
            f"{body.get('state')}, health {health} -> {body.get('health')}",
        )
    if case.get("person"):
        bench.check(
            f"{name}: it never moved",
            highest < 0.1 and fastest < 0.5,
            f"{highest:.2f} m",
        )
    if case.get("fault"):
        bench.check(f"{name}: it had been out", highest > 1, f"{highest:.2f} m")
        bench.check(f"{name}: it was not dropped", fastest < 1.6, f"{fastest:.2f} m/s")
    if case.get("keep"):
        bench.check(f"{name}: the autopilot was on to the end", kept)
    if case.get("gear"):
        state = ship_state(bench, N1, ships[0]["grid"])
        bench.check(f"{name}: the gear is still locked", locked(state))
        gave_up = flips(bench, N1)["pushOut"]["failed"] - failed
        bench.check(f"{name}: it gave up once", gave_up == 1, str(gave_up))
    if case.get("holds"):
        radius = case["holds"][2]
        owner = N2 if taken[0] is not None else N1
        farthest = max(farthest, reach(bench, owner, ships[0]["grid"], case))
        reached = f"{before:.2f} -> {farthest:.2f} m of {radius}"
        if case.get("partly"):
            bench.check(
                f"{name}: it began partly in the zone", before > radius, reached
            )
        else:
            bench.check(f"{name}: it began in the zone", before < radius, reached)
            bench.check(f"{name}: it never left the zone", farthest < radius, reached)
    if case.get("zone"):
        bench.check(f"{name}: below the zone", highest < 1.0, f"{highest:.2f} m up")
    same = blocks(bench, N2, pit["grid"])
    bench.check(
        f"{name}: the pit is whole", same == pit["blocks"], f"{pit['blocks']} -> {same}"
    )


def scenario_of(selected: list[str], arm: str):
    def scenario(bench) -> None:
        planet_template(bench)
        bench.start_cluster(nodes=[N1, N2, "wa-1"])
        bench.record(
            "config",
            bench.cluster.handover_config(
                {
                    **CONFIG,
                    "unit.restJoinMeters": "0",
                    "character.hopMeters": "0",
                    "character.hopAtMeters": "0",
                    **ARMS[arm],
                }
            ),
        )
        if "player" in selected:
            bench.start_client(CLIENT_ID)
            bench.wait_spawned(CLIENT_ID)
        site = Site(bench)
        for index, name in enumerate(selected):
            print(f"--- case {name}", flush=True)
            try:
                run_case(bench, site, index, name, arm)
            except Exception as exception:  # noqa: BLE001 - the other cases still tell
                bench.check(
                    f"{name}: ran to the end",
                    False,
                    f"{type(exception).__name__}: {exception}"[:400],
                )
            finally:
                clear_faults(bench)
        for name in (N1, N2):
            print("PUSHES", name, json.dumps(flips(bench, name)["pushOut"]), flush=True)

    scenario.regular_nodes = 2
    return scenario


#: The suite's run: without the client and the cases that only repeat others.
p2_pit = scenario_of(
    [
        "small",
        "drone",
        "two",
        "big",
        "hover",
        "rotor",
        "person",
        "returned",
        "inside",
        "in-large",
        "half-in",
    ],
    "push",
)
SCENARIOS_PIT = {
    "P2-PIT": (
        p2_pit,
        "SE-3484: a ship inside a grid of another node slides out of it and is taken over whole",
        "2",
    ),
}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--arm", default="push", choices=ARMS)
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    if unknown := [name for name in selected if name not in CASES]:
        parser.error(f"unknown cases {unknown}")
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-pit")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario_of(selected, args.arm),
        "P2-PIT",
        SCENARIOS_PIT["P2-PIT"][1],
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
