"""SE-3026: two units of different nodes on a contact course come onto one node before they touch.

    python Test/unit_contact_scenario.py [--cases base,headon,flyby,swarm,rest,dock|rider|remote]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2. A ship is the test station spawned as a dynamic grid (ShadowTestHarness, static=0), a unit of
its node, pushed with /ghost-hit-test-velocity; nothing steers it. Placement is on. The first four cases have no
client and no player is near, so only the contact course rule moves a unit:

  base     a station on node-1 and a ship on node-2 flying at it at 90 m/s from 1.5 km: the Gateway grants the ship to
           node-1 on a contact course, and node-1 simulates it while the gap between the two spheres is still open
  headon   a ship on each node, 2 km apart, flying at each other at 50 m/s each: one is granted to the other's node,
           and both run on one node while the gap is still open
  flyby    a ship on node-2 passes the station of node-1 at 90 m/s, 600 m to the side: no grant, node-2 keeps it

  swarm    a ship on each node, 900 m apart, and four more that fly back and forth between them for 90 s (SE-3476). With
           unit.contactSwarm=false the four change nodes at each end, which is what every build before this one did; with
           the default all six come onto one node, each moves once at most, and then none moves again

The last two have two clients and no unit moves until the case says so. Client 1 sits in the ship it spawned at.
A station is spawned on the other node, about 12 m from that ship, with client 2 on foot beside it: a player of the
station's node, so the nearest-player rule leaves the station where it is. An admin pin holds the station until
client 2 is there (a pinned unit takes no partner, so the pin comes off before the case starts):

  rest     with unit.contactAtRest=false ship and station stay on two nodes for 15 s (what every build before this
           one did); with the default the Gateway grants one of them as parked, and one node simulates both
  dock     with the default the two are on one node before anything moves; the ship is then pushed at the station at
           3 m/s for 25 s and is stopped by it. Through a ghost it would come out on the far side. After rest it
           uses the same ship and station

``--cases rider`` runs alone, on two clients as well: the station of the other node, with client 2 beside it, is 400 m
from the ship client 1 sits in. The ship is granted to the station's node and back, over and over. Each grant back opens
the seconds in which the ship runs on its new node and the pilot is still on the way. With unit.keepMoved=false client
2's node wins the ship in them (rounds until the first time, at most UNIT_RIDER_OFF_ROUNDS, 10); with the default it
never does (10 rounds).

``--cases remote`` runs alone too. Client 1 steers a ship far away by remote control, so a summons holds the ship on
client 1's node. A station of the other node, with client 2 on foot beside it, is below that ship, which comes down to it
at 3 m/s, connector to connector. With unit.contactHeld=false the two stay on two nodes. With the default the station
comes to the ship's node with client 2 and the connectors lock. Client 1 keeps the control, both players keep their
place and inventory, both grids their blocks, and no unit moves again for two minutes.

A ship is stopped as soon as its case has its answer. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _enter_nearest_cockpit, _lines
from scenarios_wa_ops import _client_identity

N1, N2 = "node-1", "node-2"
CASES = ["base", "headon", "flyby", "swarm", "rest", "dock"]
ALONE = ["rider", "remote"]  # places the two clients differently
RIDER_ROUNDS = 10
RIDER_OFF_ROUNDS = int(os.environ.get("UNIT_RIDER_OFF_ROUNDS", "10"))
PILOT, DWELLER = 1, 2
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    # No player is near: keep placement from unloading the units while a case runs.
    "unit.idleSeconds": "3600",
    # A respawn at the ship's medical room holds the ship on that node like a pin, 90 s by default. Both clients respawn
    # there, and a held unit neither moves nor takes a partner.
    "unit.summonSeconds": "10",
}
SPEED = 90
SWARM_SECONDS = 90
HEADON_SPEED = 50
TAKEOVER_SECONDS = 60


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def simulates(bench, name: str, grid: int) -> bool:
    return any(
        row["unit"] == grid and row["role"] == "sim"
        for row in node(bench, name, "/units")
    )


class Craft:
    """A test station as a unit of `owner`; `center` and `radius` are its bounding sphere where it was spawned."""

    def __init__(self, bench, owner: str, at: tuple[float, float, float], static: bool):
        self.bench, self.at = bench, at
        spawned = node(
            bench,
            owner,
            f"/shadow-test-spawn?x={at[0]}&y={at[1]}&z={at[2]}&owner=0&pb=0"
            f"&static={int(static)}",
            "POST",
        )
        self.grid, self.radius = spawned["grid"], spawned["radius"]
        self.offset = [c - a for c, a in zip(spawned["center"], at)]
        bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={owner}")
        wait_until(
            lambda: simulates(bench, owner, self.grid),
            30,
            f"{owner} owns unit {self.grid}",
        )

    def owner(self) -> str | None:
        return next(
            (name for name in (N1, N2) if simulates(self.bench, name, self.grid)), None
        )

    def center(self, owner: str) -> list[float]:
        motion = node(self.bench, owner, f"/fast-test-velocity?entity={self.grid}")
        return [p + o for p, o in zip(motion["position"], self.offset)]

    def push(self, owner: str, vx: float) -> None:
        node(
            self.bench,
            owner,
            f"/ghost-hit-test-velocity?grid={self.grid}&vx={vx}&vy=0&vz=0",
            "POST",
        )


def gap(a: Craft, b: Craft, owner: str) -> float:
    return math.dist(a.center(owner), b.center(owner)) - a.radius - b.radius


def course_lines(bench, mover: Craft, keeper: Craft) -> list[str]:
    return _lines(
        bench,
        "gateway",
        rf"unit {mover.grid} granted to \S+ at \d+: on a contact course with unit {keeper.grid} ",
    )


def meet(bench, name: str, a: Craft, b: Craft) -> None:
    """Waits until one node simulates both crafts, then checks the gap there and the Gateway's line."""

    def together():
        owner = a.owner()
        return owner if owner is not None and owner == b.owner() else None

    try:
        owner = wait_until(
            together, TAKEOVER_SECONDS, f"{name}: one node simulates both", interval=0.1
        )
    except Exception as exception:  # noqa: BLE001
        bench.check(f"{name}: one node simulates both units", False, str(exception))
        return
    finally:
        for craft in (a, b):
            if (owner_now := craft.owner()) is not None:
                craft.push(owner_now, 0)
    open_gap = gap(a, b, owner)
    bench.check(
        f"{name}: one node simulates both units while the gap is open",
        open_gap > 0,
        f"{open_gap:.0f} m on {owner}",
    )
    lines = course_lines(bench, a, b) + course_lines(bench, b, a)
    bench.check(
        f"{name}: the Gateway granted one unit on a contact course",
        len(lines) == 1,
        "; ".join(line.strip() for line in lines)[:300],
    )


def case_base(bench, x: float) -> None:
    station = Craft(bench, N1, (x, 0, 0), static=True)
    ship = Craft(bench, N2, (x + 1500, 0, 0), static=False)
    ship.push(N2, -SPEED)
    meet(bench, "base", ship, station)
    bench.check("base: the station stays on node-1", station.owner() == N1)


def case_headon(bench, x: float) -> None:
    one = Craft(bench, N1, (x, 0, 0), static=False)
    two = Craft(bench, N2, (x + 2000, 0, 0), static=False)
    one.push(N1, HEADON_SPEED)
    two.push(N2, -HEADON_SPEED)
    meet(bench, "headon", one, two)


def case_flyby(bench, x: float) -> None:
    station = Craft(bench, N1, (x, 0, 0), static=True)
    ship = Craft(bench, N2, (x + 1500, 600, 0), static=False)
    ship.push(N2, -SPEED)
    started = time.monotonic()
    try:
        wait_until(
            lambda: (owner := ship.owner()) is not None
            and ship.center(owner)[0] < x - 300,
            60,
            "flyby: the ship has passed the station",
        )
    except Exception as exception:  # noqa: BLE001
        bench.check("flyby: the ship has passed the station", False, str(exception))
    finally:
        if (owner_now := ship.owner()) is not None:
            ship.push(owner_now, 0)
    bench.check(
        "flyby: node-2 keeps the ship",
        ship.owner() == N2,
        f"{time.monotonic() - started:.0f} s of flight",
    )
    lines = course_lines(bench, ship, station) + course_lines(bench, station, ship)
    bench.check(
        "flyby: no grant on a contact course", not lines, "; ".join(lines)[:300]
    )


def fly_swarm(
    bench, name: str, x: float
) -> tuple[list[Craft], list[tuple[float, int]]]:
    """A ship on node-1 and one on node-2, 900 m apart, and four that fly back and forth between them. The four come from
    the node whose ship has the higher id: then both have lower ids than the four and keep their nodes against them. Returns the ships and the grants, as (seconds since the
    start, unit)."""
    ends = [
        Craft(bench, N1, (x, 0, 0), static=False),
        Craft(bench, N2, (x + 900, 0, 0), static=False),
    ]
    home = N1 if ends[0].grid > ends[1].grid else N2
    shuttles = [
        Craft(bench, home, (x + 700, y, 0), static=False) for y in (70, -70, 140, -140)
    ]
    ships = ends + shuttles
    units = "|".join(str(ship.grid) for ship in ships)
    ways = {ship.grid: -1 for ship in ships}
    grants: list[tuple[float, int]] = []
    begin = time.monotonic()
    while (now := time.monotonic() - begin) < SWARM_SECONDS:
        for ship in ships:
            try:
                if (owner := ship.owner()) is None:
                    continue
                if ship in ends:
                    speed = 5 if int(now / 5) % 2 else -5
                else:
                    along = ship.center(owner)[0] - x
                    if along < 150 or along > 750:
                        ways[ship.grid] = 1 if along < 150 else -1
                    speed = 45 * ways[ship.grid]
                # A new node may start the ship with the speed it had: push it every time.
                ship.push(owner, speed)
            except Exception:  # noqa: BLE001 - it left that node in between
                pass
        lines = _lines(bench, "gateway", rf"unit ({units}) granted to ")
        grants += [
            (round(now, 1), int(line.split(" unit ")[1].split()[0]))
            for line in lines[len(grants) :]
        ]
        time.sleep(0.3)
    for ship in ships:
        if (owner := ship.owner()) is not None:
            ship.push(owner, 0)
    print(f"SWARM {name} " + json.dumps(grants), flush=True)
    return ships, grants


def case_swarm(bench, x: float) -> None:
    bench.cluster.handover_config({"unit.contactSwarm": "false"})
    _, before = fly_swarm(bench, "off", x)
    bench.cluster.handover_config({"unit.contactSwarm": None})
    ships, after = fly_swarm(bench, "on", x + 8000)
    bench.check(
        "swarm: with unit.contactSwarm=false the ships keep changing nodes",
        len(before) > 8 and before[-1][0] > SWARM_SECONDS / 2,
        f"{len(before)} moves, last at {before[-1][0] if before else 0} s",
    )
    counts = [sum(unit == ship.grid for _, unit in after) for ship in ships]
    bench.check(
        "swarm: each ship moves once at most and none after half the time",
        bool(after) and max(counts) == 1 and after[-1][0] < SWARM_SECONDS / 2,
        f"{len(after)} moves: {after}",
    )
    owners = {ship.owner() for ship in ships}
    bench.check(
        "swarm: one node has all ships",
        len(owners) == 1 and None not in owners,
        f"{owners}",
    )


def rows(bench) -> dict:
    return (bench.cluster.get("/registry/character-units") or {}).get("rows") or {}


def unit_owner(bench, unit: int) -> str | None:
    row = next(
        (
            r
            for r in bench.cluster.get("/registry/units") or []
            if r.get("Unit") == unit
        ),
        None,
    )
    return (
        None if not row or row.get("Offline") else (row.get("Owner") or {}).get("Node")
    )


def parked_lines(bench, a: int, b: int) -> list[str]:
    return [
        line
        for mover, keeper in ((a, b), (b, a))
        for line in _lines(
            bench,
            "gateway",
            rf"unit {mover} granted to \S+ at \d+: parked \d+ m from unit {keeper} ",
        )
    ]


PARKED: dict = {}


def park(bench, x_gap: float = 12.0, keep_pin: bool = False) -> tuple[int, Craft]:
    """Client 1 seated in its ship on one node, a station of the other node about `x_gap` m from the ship with
    client 2 on foot beside it. Returns the ship's unit and the station. Set up once per run, with
    unit.contactAtRest false when it is new. `keep_pin` leaves the station pinned to its node.
    """
    if PARKED:
        return PARKED["ship"], PARKED["station"]
    bench.cluster.handover_config({"unit.contactAtRest": "false"})
    api = bench.start_client(PILOT, remote_port=24157 + PILOT)
    bench.wait_spawned(PILOT, timeout=420)
    bench.ensure_gameplay_focus(PILOT)
    _enter_nearest_cockpit(bench, api)
    ship = wait_until(
        lambda: (rows(bench).get(str(PILOT)) or {}).get("Carrier"),
        120,
        "the pilot's row names its ship",
    )
    here = wait_until(lambda: unit_owner(bench, ship), 60, "the ship has an owner")
    there = N2 if here == N1 else N1
    at = node(bench, here, f"/fast-test-velocity?entity={ship}")["position"]
    # The same blueprint spawned 5 km off tells the station's sphere. The ship's own reach is not known here: 10 m
    # is a small ship. The Gateway's line has the gap it counted between the boxes.
    radius = Craft(bench, there, (at[0], at[1] + 5000, at[2]), static=True).radius
    station = Craft(
        bench, there, (at[0] + radius + x_gap + 10, at[1], at[2]), static=True
    )
    bench.cluster.post(f"/registry/units/pin?unit={station.grid}&node={there}")
    try:
        bench.start_client(DWELLER, remote_port=24157 + DWELLER)
        bench.wait_spawned(DWELLER, timeout=420)
        row = wait_until(
            lambda: (r := rows(bench).get(str(DWELLER)) or {}).get("Node")
            and not r.get("Transit")
            and not r.get("Dead")
            and r,
            120,
            "client 2's row names its node",
        )
        body = node(bench, row["Node"], f"/respawn-test-player?userId={DWELLER}")[
            "character"
        ]
        # On the far side from the ship, 3 m outside the station's sphere.
        node(
            bench,
            row["Node"],
            f"/test-position?entity={body}&relativeTo={station.grid}"
            f"&x={station.offset[0] + station.radius + 3}&y={station.offset[1]}&z={station.offset[2]}",
            "POST",
        )
        wait_until(
            lambda: (rows(bench).get(str(DWELLER)) or {}).get("Node") == there
            and unit_owner(bench, station.grid) == there,
            180,
            f"client 2 beside the station on {there}",
        )
        # The station's node has to report client 2 before the pin goes, or the station follows client 2's last place on
        # the other node. The hold of client 2's respawn on the ship ends in this time too.
        time.sleep(15)
    finally:
        if not keep_pin:
            bench.cluster.post(f"/registry/units/pin?unit={station.grid}&node=")
    bench.record(
        "parked",
        {
            "ship": ship,
            "on": here,
            "station": station.grid,
            "there": there,
            "rows": rows(bench),
        },
    )
    PARKED.update(ship=ship, station=station)
    return ship, station


def together(bench, ship: int, station: Craft) -> str | None:
    owner = unit_owner(bench, ship)
    return owner if owner is not None and owner == station.owner() else None


def case_rest(bench, x: float) -> None:
    ship, station = park(bench)
    started = unit_owner(bench, ship), station.owner()
    time.sleep(15)
    bench.check(
        "rest: with unit.contactAtRest=false the parked pair stays on two nodes",
        (unit_owner(bench, ship), station.owner()) == started
        and started[0] != started[1]
        and not parked_lines(bench, ship, station.grid),
        json.dumps({"before": started, "rows": rows(bench)})[:400],
    )
    bench.cluster.handover_config({"unit.contactAtRest": None})
    try:
        owner = wait_until(
            lambda: together(bench, ship, station), 60, "one node simulates both"
        )
    except Exception as exception:  # noqa: BLE001
        owner = None
        bench.check("rest: one node simulates both units", False, str(exception))
    lines = parked_lines(bench, ship, station.grid)
    bench.check(
        "rest: with the default the Gateway grants one of the two as parked, and one node simulates both",
        owner is not None and len(lines) == 1,
        "; ".join(line.strip() for line in lines)[:300],
    )


def case_dock(bench, x: float) -> None:
    ship, station = park(bench)
    bench.cluster.handover_config({"unit.contactAtRest": None})
    try:
        owner = wait_until(
            lambda: together(bench, ship, station),
            60,
            "one node simulates both before the start",
        )
    except Exception as exception:  # noqa: BLE001
        bench.check(
            "dock: one node simulates both before the start", False, str(exception)
        )
        return
    bench.check("dock: one node simulates both before the start", True, owner)

    def ship_x() -> float:
        return node(bench, owner, f"/fast-test-velocity?entity={ship}")["position"][0]

    start, goal = ship_x(), station.center(owner)[0]
    deadline = time.monotonic() + 25
    while time.monotonic() < deadline:
        # The pilot's dampers brake a pushed ship: push again twice a second.
        node(
            bench,
            owner,
            f"/ghost-hit-test-velocity?grid={ship}&vx=3&vy=0&vz=0",
            "POST",
        )
        time.sleep(0.5)
    node(bench, owner, f"/ghost-hit-test-velocity?grid={ship}&vx=0&vy=0&vz=0", "POST")
    end = ship_x()
    bench.check(
        "dock: the ship pushed at the station from rest is stopped by it",
        start < end < goal and together(bench, ship, station) == owner,
        json.dumps({"start": start, "end": end, "station": goal, "owner": owner}),
    )


def won_back(bench, ship: int, name: str) -> list[str]:
    """The Gateway's lines of placement granting the ship to `name` for a player near it."""
    return _lines(
        bench,
        "gateway",
        rf"Unit placement: unit {ship} granted to {name} at \d+: its player is ",
    )


def rider_rounds(bench, name: str, there: str, ship: int, send, rounds: int) -> list:
    """Calls `send` up to `rounds` times: it moves the ship away from `there`, with its pilot. Watches each time for
    15 s whether placement gives the ship back to `there`. Returns the rounds' answers: the line, or None. With
    unit.keepMoved false it stops at the first line, which is all the red arm has to show.
    """
    answers = []
    for number in range(1, rounds + 1):
        before = len(won_back(bench, ship, there))
        send()
        deadline = time.monotonic() + 15
        lines: list[str] = []
        while time.monotonic() < deadline and not lines:
            time.sleep(1)
            if bench.log_mirror is not None:
                bench.log_mirror.sync()
            lines = won_back(bench, ship, there)[before:]
        answers.append(lines[0].strip() if lines else None)
        print(f"INFO {name} round {number}: {answers[-1] or 'stays'}", flush=True)
        if lines and name.endswith("off"):
            break
    bench.record(name, answers)
    return answers


def rider_check(bench, case: str, there: str, ship: int, send, rounds: int) -> None:
    """The two arms of a case: unit.keepMoved false, then the default."""
    bench.cluster.handover_config({"unit.keepMoved": "false"})
    try:
        red = rider_rounds(bench, f"{case}-off", there, ship, send, RIDER_OFF_ROUNDS)
    finally:
        bench.cluster.handover_config({"unit.keepMoved": None})
    bench.check(
        f"{case}: with unit.keepMoved=false the other node's player wins the ship while its pilot is on the way",
        any(red),
        f"round {len(red)}: {red[-1]}"[:300],
    )
    time.sleep(10)  # the ship is on its way back: a grant now would be refused
    green = rider_rounds(bench, f"{case}-on", there, ship, send, rounds)
    bench.check(
        f"{case}: with the default the ship stays where it was moved, {rounds} of {rounds} times",
        not any(green),
        json.dumps([line for line in green if line])[:300],
    )


def case_rider(bench, x: float) -> None:
    ship, station = park(bench, x_gap=400, keep_pin=True)
    here, there = unit_owner(bench, ship), station.owner()

    def move(target: str) -> None:
        """Grants the ship to `target` and waits until it runs there."""
        bench.cluster.post(f"/registry/units/grant?unit={ship}&target={target}")
        wait_until(
            lambda: unit_owner(bench, ship) == target,
            60,
            f"{target} owns the ship",
            interval=0.1,
        )

    def send() -> None:
        if unit_owner(bench, ship) != there:
            move(there)
        wait_until(
            lambda: (r := rows(bench).get(str(PILOT)) or {}).get("Node") == there
            and not r.get("Transit"),
            60,
            f"the pilot's row names {there}",
        )
        # Placement decides on a unit once in 10 s: the round must not hide behind the last one's decision.
        time.sleep(12)
        move(here)

    rider_check(bench, "rider", there, ship, send, RIDER_ROUNDS)
    bench.check(
        "rider: the pilot is still seated",
        (bench.living_character(PILOT) or {}).get("state") == "sitting",
    )


def case_remote(bench, x: float) -> None:
    # The hold is the production one: a node renews it every 30 s, more than the 10 s of the other cases.
    bench.cluster.handover_config(
        {"unit.contactHeld": "false", "unit.summonSeconds": None}
    )
    api = bench.start_client(PILOT, remote_port=24157 + PILOT)
    bench.wait_spawned(PILOT, timeout=420)
    bench.ensure_gameplay_focus(PILOT)
    identity = _client_identity(bench, PILOT)
    here = wait_until(
        lambda: (rows(bench).get(str(PILOT)) or {}).get("Node"),
        120,
        "client 1's row names its node",
    )
    there = N2 if here == N1 else N1
    # The suit reaches 200 m: this makes the relay antenna beside client 1 (and a station that is not used).
    node(bench, here, f"/rc-test-ensure?owner={identity}", "POST")
    pair = node(
        bench,
        here,
        f"/lifecycle-test-pair?x={x}&y=0&z=0&lift=90&owner={identity}",
        "POST",
    )
    bench.record("remote-pair", pair)
    station, ship, block = pair["station"], pair["ship"], pair["remote"]
    for grid in (station, ship):
        wait_until(
            lambda: unit_owner(bench, grid) == here, 60, f"{grid} is a unit of {here}"
        )

    def radio_on() -> bool:
        return any(
            row.get("radioOn")
            for row in node(bench, here, "/characters").get("characters") or []
            if identity in (row.get("controllingIdentity"), row.get("identityOwner"))
        )

    def controlled() -> bool:
        status = node(bench, here, f"/rc-test-status?block={block}")
        return (
            status.get("controlled") is True
            and status.get("controllingIdentity") == identity
            and api.get_remote_control(block).get("controlledByMe") is True
        )

    # A remote control needs the suit's antenna, which is off after a spawn (key O).
    for _ in range(8):
        if radio_on():
            break
        api.key("O")
        time.sleep(2)
    for _ in range(8):
        try:
            if api.take_remote_control(ship, block, timeout=10).get("controlledByMe"):
                break
        except Exception as exception:  # noqa: BLE001 - tried again
            print(f"INFO remote: the take failed: {exception}", flush=True)
        time.sleep(2)
    bench.check("remote: client 1 steers the ship from afar", controlled())
    # The control: the same two grids on one node that no unit ever left. A connector reaches 0.3 m, which is the
    # gap at the docking spot: both ships go 0.15 m below it.
    twin = node(
        bench,
        here,
        f"/lifecycle-test-pair?x={x + 500}&y=0&z=0&lift=10&owner={identity}",
        "POST",
    )
    time.sleep(5)
    node(
        bench,
        here,
        f"/lifecycle-test-move?grid={twin['ship']}&dx=0&dy=-10.15&dz=0",
        "POST",
    )

    def twin_docks() -> bool:
        connector = twin["shipConnector"]
        path = f"/lifecycle-test-connect?connector={connector}"
        return node(bench, here, path, "POST").get("connected") is True

    try:
        docks = wait_until(twin_docks, 30, "the control pair locks")
    except Exception:  # noqa: BLE001
        docks = False
    bench.check(
        "remote: a pair that never left the node locks its connectors",
        docks is True,
        json.dumps(
            node(
                bench,
                here,
                f"/dock-handover-test-state?grids={twin['ship']},{twin['station']}&base={twin['station']}",
            )
        )[:1200],
    )

    bench.cluster.post(f"/registry/units/pin?unit={station}&node={there}")
    try:
        wait_until(
            lambda: unit_owner(bench, station) == there,
            60,
            f"the station is on {there}",
        )
        bench.start_client(DWELLER, remote_port=24157 + DWELLER)
        bench.wait_spawned(DWELLER, timeout=420)
        where = wait_until(
            lambda: (r := rows(bench).get(str(DWELLER)) or {}).get("Node")
            and not r.get("Transit")
            and not r.get("Dead")
            and r["Node"],
            120,
            "client 2's row names its node",
        )
        body = node(bench, where, f"/respawn-test-player?userId={DWELLER}")["character"]
        at = bench.apis[DWELLER].get_character()["position"]
        # 15 m beside the station's middle, relative to the body itself: this node may not know the station.
        spot = [x + 15 - at[0], -at[1], -at[2]]
        node(
            bench,
            where,
            f"/test-position?entity={body}&relativeTo={body}"
            f"&x={spot[0]}&y={spot[1]}&z={spot[2]}",
            "POST",
        )
        wait_until(
            lambda: (rows(bench).get(str(DWELLER)) or {}).get("Node") == there
            and unit_owner(bench, station) == there,
            180,
            f"client 2 beside the station on {there}",
        )
        time.sleep(15)  # as in park(): the station's node has to report client 2 first
    finally:
        bench.cluster.post(f"/registry/units/pin?unit={station}&node=")

    def height() -> float:
        """The ship's height above its docking spot, 5.3 m above the station's middle."""
        motion = node(bench, here, f"/fast-test-velocity?entity={ship}")
        return motion["position"][1] - 5.3

    def push(speed: float) -> None:
        node(
            bench,
            here,
            f"/ghost-hit-test-velocity?grid={ship}&vx=0&vy={-speed}&vz=0",
            "POST",
        )

    def descend(seconds: float, until, speed: float = 3) -> bool:
        """Sends the ship down until `until` answers true, then stops it; whether it did."""
        deadline = time.monotonic() + seconds
        try:
            while time.monotonic() < deadline:
                push(speed)
                time.sleep(0.25)
                if until():
                    return True
            return False
        finally:
            push(0)

    def grants(unit: int, target: str) -> list[str]:
        return _lines(bench, "gateway", rf"unit {unit} granted to {target} at \d+: ")

    def belongings(station_on: str) -> dict:
        """What has to stay as it is: the players' places, health and items, and the grids' blocks."""
        players = {}
        for client in (PILOT, DWELLER):
            on = rows(bench)[str(client)]["Node"]
            state = node(bench, on, f"/player-belongings-test?userId={client}")
            players[client] = {
                "position": [round(v, 1) for v in state["position"]],
                "items": state["items"],
            }
        return {
            "players": players,
            "blocks": {
                grid: node(bench, on, f"/fast-test-grid-state?grid={grid}")["blocks"]
                for grid, on in ((station, station_on), (ship, here))
            },
        }

    # With the switch off: from 90 m to 30 m, far longer in the contact range than a grant and a takeover need.
    descend(40, lambda: height() < 30)
    owners = unit_owner(bench, ship), unit_owner(bench, station)
    bench.check(
        "remote: with unit.contactHeld=false the station stays on its node while the held ship comes to 30 m",
        owners == (here, there)
        and height() < 31
        and not grants(station, here)
        and not grants(ship, there),
        json.dumps({"owners": owners, "height": round(height(), 1)}),
    )
    before = belongings(there)
    bench.record("remote-before", before)
    moved = len(grants(station, there))

    bench.cluster.handover_config({"unit.contactHeld": None})
    came = descend(9, lambda: unit_owner(bench, station) == here)
    lines = grants(station, here)
    bench.check(
        "remote: with the default the station comes to the held ship before they touch",
        came
        and height() > 0
        and len(lines) == 1
        and f"on a contact course with unit {ship} " in lines[0],
        f"height {height():.1f} m; {'; '.join(line.strip() for line in lines)}"[:400],
    )
    descend(40, lambda: height() < 3)
    descend(60, lambda: height() < -0.1, speed=0.2)
    locked: dict = {}

    def dock() -> bool:
        locked.update(
            node(
                bench,
                here,
                f"/lifecycle-test-connect?connector={pair['shipConnector']}",
                "POST",
            )
        )
        return locked.get("connected") is True

    try:
        wait_until(dock, 30, "the connectors lock")
    except Exception as exception:  # noqa: BLE001
        locked["error"] = str(exception)
    bench.check(
        "remote: the ship's connector locks to the station's",
        locked.get("connected") is True
        and locked.get("other") == pair["stationConnector"],
        json.dumps(
            {
                **locked,
                "height": round(height(), 2),
                "state": node(
                    bench,
                    here,
                    f"/dock-handover-test-state?grids={ship},{station}&base={station}",
                ),
            }
        )[:1500],
    )
    bench.check("remote: client 1 still steers the ship", controlled())
    docked = time.monotonic()
    time.sleep(120)
    after = belongings(here)
    bench.record("remote-after", after)
    shifts = {
        client: round(
            math.dist(
                before["players"][client]["position"],
                after["players"][client]["position"],
            ),
            1,
        )
        for client in (PILOT, DWELLER)
    }
    bench.check(
        "remote: the players are where they were, with their items, and the grids have all their blocks",
        max(shifts.values()) < 1
        and all(
            before["players"][c]["items"] == after["players"][c]["items"]
            for c in (PILOT, DWELLER)
        )
        and before["blocks"] == after["blocks"],
        json.dumps(
            {
                "shifts": shifts,
                "blocks": [before["blocks"], after["blocks"]],
                "items": [len(before["players"][c]["items"]) for c in (PILOT, DWELLER)],
            }
        ),
    )
    owners = [
        name
        for name in (N1, N2)
        for row in node(bench, name, "/units")
        if row["role"] == "sim" and row["unit"] in (ship, station)
    ]
    bench.check(
        "remote: no unit moved again in two minutes",
        set(owners) == {here}
        and len(grants(station, here)) == 1
        and len(grants(station, there)) == moved
        and not grants(ship, there),
        json.dumps({"simulated by": owners, "s": round(time.monotonic() - docked)}),
    )
    reconnects = _lines(bench, "gateway", r"Force reconnect client \d+:")
    bench.check(
        "remote: client 2 came along, client 1 still steers, nobody reconnected",
        (rows(bench).get(str(DWELLER)) or {}).get("Node") == here
        and controlled()
        and not reconnects,
        "; ".join(reconnects)[:300],
    )

    # The end of the hold: client 1 lets go, and 90 s after the last summons placement is free to move the docked group.
    before_end = len(_lines(bench, "gateway", r"Unit placement: unit \d+ granted to "))
    node(bench, here, f"/rc-test-release?block={block}", "POST")
    time.sleep(150)  # the hold, unit.contactQuietSeconds and a few passes
    ended = {
        "units": {
            grid: node(bench, here, f"/partition-of?entity={grid}").get("unit")
            for grid in (ship, station)
        },
        "group": node(
            bench,
            here,
            f"/dock-handover-test-state?grids={ship},{station}&base={station}",
        )["grids"],
        "grants": _lines(bench, "gateway", r"Unit placement: unit \d+ granted to ")[
            before_end:
        ],
        "summons": _lines(bench, "gateway", rf"unit ({ship}|{station}) summoned to ")[
            -1:
        ],
    }
    bench.record("remote-hold-ended", ended)
    bench.check(
        "remote: after the hold ends the docked group stays together on its node, with no further move",
        len(set(ended["units"].values())) == 1
        and unit_owner(bench, ended["units"][ship]) == here
        and all(
            grid["exists"] and grid["connectors"][0]["status"] == "Connected"
            for grid in ended["group"].values()
        )
        and not ended["grants"],
        json.dumps(ended)[:900],
    )


def run(bench, selected: list[str]) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](bench, index * 20000.0)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES + ALONE]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    if len(selected) > 1 and set(selected) & set(ALONE):
        parser.error(f"{ALONE} run alone")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-contact")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-CONTACT",
        "SE-3026: units on a contact course come onto one node before they touch",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
