"""SE-3026: two units on nodes of two regions on a contact course come onto one node before they touch.

``P2-UNIT-CONTACT-REGION`` needs the multi-region rig with two regions and the delay on:

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-UNIT-CONTACT-REGION

node-1 runs on the main host (region ``home``), node-2 on the remote host (region ``far``). Ships and stations are the
test station of ``unit_contact_scenario.py``, pushed with /ghost-hit-test-velocity; nothing steers them. The first
four cases have no client, so only the contact course moves a unit:

  control  with unit.contactRegionSeconds=0 a ship of node-2 flies at the station of node-1 at 90 m/s: no grant,
           node-2 keeps the ship (what every build before this one did)
  base     the same with the default: the Gateway grants the ship to node-1 as a region move, and node-1 simulates
           it while the gap between the two spheres is still open
  headon   a ship on each node, 2.4 km apart, at 50 m/s each: one is granted to the other's node in time
  creep    a ship of node-2 40 m from the station of node-1, at 2 m/s: on the station's node before they touch

  home     client 1 comes in through the far relay and sits in the fixture ship, which the region tier takes to
           node-2. Client 2 comes in through the main relay and waits at a station of node-1. The ship flies at
           the station: it is granted to node-1 with its pilot, who stays seated. Parked within the contact range
           it stays on node-1 past the region tier's dwell (the Gateway logs why). 400 m away the tier takes it
           back to node-2, and there it stays for 45 s: client 2, 400 m from it, doesn't win it back while its pilot
           is on the way. Then the ship is granted to node-1 over and over and the tier takes it home each time: with
           unit.keepMoved=false client 2 wins it back (rounds until the first time, at most 10), with the default
           never (5 rounds). The tier's confirm and dwell are cut to 10 s and 30 s (POST /balance/cost-model).

base, headon and creep print the seconds from the Gateway's grant line to the unit running on its new node and check
them against unit.contactRegionTakeoverSeconds (3.5). The Gateway stamps whole seconds, so the figure reads up to 1 s
long. A failure of this check alone means the default is too short for the link, not that the takeover is broken.

Knob: ``SE3026_CASES`` (default ``control,base,headon,creep,home``).
"""

from __future__ import annotations

import json
import math
import os
import re
import time

from cluster import wait_until
from scenarios_core import _enter_nearest_cockpit, _lines

import remote as multiregion
from unit_contact_scenario import (
    N1,
    N2,
    SPEED,
    Craft,
    course_lines,
    meet,
    node,
    rider_check,
)
from units_only_region_scenario import Run, _try

CASES = [
    c
    for c in os.environ.get("SE3026_CASES", "control,base,headon,creep,home").split(",")
    if c
]
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    # Keep placement from unloading a unit that no player is near while its case runs.
    "unit.idleSeconds": "3600",
    # A respawn at the ship's medical room holds the ship on that player's node, 90 s by default. The region tier waits
    # for the end of it, and both clients respawn there.
    "unit.summonSeconds": "10",
}
COST_MODEL = "RegionConfirmSeconds=10&RegionMinDwellSeconds=30"
TAKEOVER_BUDGET = 3.5
PILOT, DWELLER = 1, 2
STAMP = re.compile(r"^\s*(?:\d{4}-\d\d-\d\d )?(\d\d):(\d\d):(\d\d)(?:[.,](\d+))?")


def stamp(line: str) -> float | None:
    """Seconds of the day of a log line that starts with HH:MM:SS[.fff], with or without the date before it."""
    found = STAMP.match(line)
    if not found:
        return None
    hours, minutes, seconds, fraction = found.groups()
    return (
        int(hours) * 3600
        + int(minutes) * 60
        + int(seconds)
        + float("0." + (fraction or "0"))
    )


def region_lines(bench, mover: int, keeper: int) -> list[str]:
    return _lines(
        bench,
        "gateway",
        rf"unit {mover} granted to \S+ at \d+: on a contact course with unit {keeper} .*; a region move, ",
    )


def takeover(bench, name: str, a: Craft, b: Craft) -> None:
    """Checks that the pair's grant was a region move and how long the takeover took, from the logs."""
    if bench.log_mirror is not None:
        bench.log_mirror.sync()
    lines = region_lines(bench, a.grid, b.grid) + region_lines(bench, b.grid, a.grid)
    bench.check(
        f"{name}: the grant is logged as a region move",
        len(lines) == 1,
        "; ".join(lines)[:300],
    )
    if len(lines) != 1:
        return
    unit, target = re.search(r"unit (\d+) granted to (\S+) at ", lines[0]).groups()
    started = _lines(bench, target, rf"unit {unit} \w+ -> sim at epoch ")
    granted_at, running_at = stamp(lines[0]), stamp(started[-1]) if started else None
    if granted_at is None or running_at is None:
        bench.check(
            f"{name}: the takeover's time is in the logs",
            False,
            json.dumps({"grant": lines[0][:120], "running": started[-1:]}),
        )
        return
    seconds = (running_at - granted_at) % 86400
    print(
        f"INFO {name}: {seconds:.2f} s from the grant to unit {unit} running on {target}"
        " (up to 1 s long: the Gateway stamps whole seconds)",
        flush=True,
    )
    bench.record(f"{name}-takeover", {"seconds": seconds, "unit": unit, "to": target})
    bench.check(
        f"{name}: the takeover across regions took at most {TAKEOVER_BUDGET:.1f} s",
        seconds <= TAKEOVER_BUDGET,
        f"{seconds:.2f} s",
    )


def case_control(run: Run, x: float) -> None:
    bench = run.bench
    bench.cluster.handover_config({"unit.contactRegionSeconds": "0"})
    station = Craft(bench, N1, (x, 0, 0), static=True)
    ship = Craft(bench, N2, (x + 1500, 0, 0), static=False)
    ship.push(N2, -SPEED)
    try:
        wait_until(
            lambda: (owner := ship.owner()) is not None
            and ship.center(owner)[0] < x - 300,
            60,
            "control: the ship has passed the station",
        )
    except Exception as exception:  # noqa: BLE001
        bench.check("control: the ship has passed the station", False, str(exception))
    finally:
        if (owner_now := ship.owner()) is not None:
            ship.push(owner_now, 0)
        bench.cluster.handover_config({"unit.contactRegionSeconds": None})
    lines = course_lines(bench, ship, station) + course_lines(bench, station, ship)
    bench.check(
        "control: with unit.contactRegionSeconds=0 node-2 keeps the ship and nothing is granted",
        ship.owner() == N2 and not lines,
        "; ".join(lines)[:300],
    )


def case_base(run: Run, x: float) -> None:
    station = Craft(run.bench, N1, (x, 0, 0), static=True)
    ship = Craft(run.bench, N2, (x + 2000, 0, 0), static=False)
    ship.push(N2, -SPEED)
    meet(run.bench, "base", ship, station)
    run.bench.check("base: the station stays on node-1", station.owner() == N1)
    takeover(run.bench, "base", ship, station)


def case_headon(run: Run, x: float) -> None:
    one = Craft(run.bench, N1, (x, 0, 0), static=False)
    two = Craft(run.bench, N2, (x + 2400, 0, 0), static=False)
    one.push(N1, 50)
    two.push(N2, -50)
    meet(run.bench, "headon", one, two)
    takeover(run.bench, "headon", one, two)


def case_creep(run: Run, x: float) -> None:
    station = Craft(run.bench, N1, (x, 0, 0), static=True)
    # The ship is the same blueprint, so the same sphere: 40 m between the two, inside the contact range of 50 m.
    ship = Craft(run.bench, N2, (x + 2 * station.radius + 40, 0, 0), static=False)
    ship.push(N2, -2)
    meet(run.bench, "creep", ship, station)
    takeover(run.bench, "creep", ship, station)


def case_home(run: Run, x: float) -> None:
    bench = run.bench
    home_node, far_node = N1, N2

    def position(grid: int) -> list[float] | None:
        owner = run.owner(grid)
        return (
            owner
            and node(bench, owner, f"/fast-test-velocity?entity={grid}")["position"]
        )

    # The direction of the flight, set below: away from the other grids around the spawn.
    heading = [1.0, 0.0, 0.0]

    def push(grid: int, speed: float) -> None:
        vx, vy, vz = (speed * h for h in heading)
        if (owner := run.owner(grid)) is not None:
            node(
                bench,
                owner,
                f"/ghost-hit-test-velocity?grid={grid}&vx={vx}&vy={vy}&vz={vz}",
                "POST",
            )

    def seated() -> bool:
        return (bench.living_character(PILOT) or {}).get("state") == "sitting"

    api = bench.start_client(PILOT, remote_port=24157 + PILOT, gateway=run.far_relay)
    bench.wait_spawned(PILOT, timeout=420)
    bench.ensure_gameplay_focus(PILOT)
    _enter_nearest_cockpit(bench, api)
    api.set_dampeners(False)  # they would brake the pushed ship
    row = wait_until(
        lambda: (r := run.row(PILOT)).get("Carrier") and not r.get("Transit") and r,
        120,
        "the pilot's row names its ship",
    )
    ship = row["Carrier"]
    far_since: list[float] = []

    def settled_far(seconds: float = 20) -> bool:
        """The ship and its pilot have been on node-2 for `seconds` without a break."""
        if run.owner(ship) == far_node and run.row(PILOT).get("Node") == far_node:
            far_since[:] = far_since or [time.monotonic()]
            return time.monotonic() - far_since[0] >= seconds
        far_since.clear()
        return False

    _try(
        wait_until,
        settled_far,
        300,
        "the region tier to take the ship with its pilot to node-2",
    )
    bench.check(
        "home: the pilot's ship is on node-2, in its pilot's region",
        run.owner(ship) == far_node and seated(),
        json.dumps({"owner": run.owner(ship), "row": run.row(PILOT)})[:300],
    )

    # The station 1 km ahead of the ship, on node-1, with client 2 beside it: a station that no player of its own
    # node is near would go to the pilot's node by the nearest-player rule, and there would be no pair to test.
    at = position(ship)
    near = [
        where
        for unit in run.units()
        if unit != ship
        and (where := _try(position, unit))
        and math.dist(where, at) < 300
    ]
    axes = [[s * float(i == a) for i in range(3)] for a in range(3) for s in (1, -1)]
    heading[:] = max(
        axes,
        key=lambda axis: min(
            (sum(h * (a - w) for h, a, w in zip(axis, at, where)) for where in near),
            default=0,
        ),
    )
    print(f"INFO home: {len(near)} grids within 300 m, heading {heading}", flush=True)
    station = Craft(
        bench,
        home_node,
        tuple(a + 1000 * h for a, h in zip(at, heading)),
        static=True,
    )
    bench.start_client(DWELLER, remote_port=24157 + DWELLER)
    bench.wait_spawned(DWELLER, timeout=420)
    here, body = wait_until(
        lambda: run.bound_body(DWELLER), 120, "client 2's body bound on a node"
    )
    node(
        bench,
        here,
        f"/test-position?entity={body}&relativeTo={station.grid}"
        f"&x={station.offset[0]}&y={station.offset[1] + station.radius + 5}&z={station.offset[2]}",
        "POST",
    )
    wait_until(
        lambda: run.row(DWELLER).get("Node") == home_node
        and run.owner(station.grid) == home_node,
        120,
        "client 2 and the station on node-1",
    )
    # Client 2 respawned aboard the ship, which summoned it to that node for unit.summonSeconds.
    far_since.clear()
    _try(wait_until, settled_far, 300, "the ship back on node-2")
    bench.check(
        "home: before the flight the ship is on node-2",
        run.owner(ship) == far_node,
        json.dumps({"owner": run.owner(ship), "row": run.row(PILOT)})[:300],
    )

    since = time.strftime("%H:%M:%S")
    push(ship, 50)
    arrived = _try(
        wait_until,
        lambda: run.owner(ship) == home_node
        and run.row(PILOT).get("Node") == home_node,
        60,
        "the ship and its pilot on node-1",
        interval=0.1,
    )
    push(ship, 0)
    grants = [
        line
        for line in region_lines(bench, ship, station.grid)
        if line.strip()[:8] >= since
    ]
    bench.check(
        "home: the ship flying at the other region's station is granted to its node, with its pilot",
        bool(arrived) and len(grants) == 1 and "home<-far" in grants[0],
        json.dumps({"owner": run.owner(ship), "row": run.row(PILOT), "grants": grants})[
            :500
        ],
    )
    bench.check("home: the pilot is still seated after the takeover", seated())
    bench.check(
        "home: the station stays on node-1", run.owner(station.grid) == home_node
    )

    # Park inside the contact range. The pilot comes in through far, so the tier wants the ship there, and waits.
    def distance() -> float:
        return math.dist(position(ship), station.center(home_node))

    push(ship, 10)
    _try(
        wait_until,
        lambda: distance() < station.radius + 45,
        120,
        "the ship beside the station",
        interval=0.2,
    )
    push(ship, 0)
    time.sleep(60)
    waits = _lines(
        bench,
        "gateway",
        rf"Region move: unit {ship} stays on {home_node}, not to far: ",
    )
    bench.check(
        "home: parked beside the station the ship stays on node-1 past the tier's dwell, and the Gateway says why",
        run.owner(ship) == home_node and bool(waits),
        json.dumps(
            {
                "owner": run.owner(ship),
                "distance": round(distance()),
                "waits": waits[-1:],
            }
        )[:400],
    )

    # 400 m away nothing keeps it: the tier takes it home.
    left = time.strftime("%H:%M:%S")
    push(ship, -50)
    time.sleep(8)
    push(ship, 0)
    back = _try(
        wait_until,
        lambda: run.owner(ship) == far_node and run.row(PILOT).get("Node") == far_node,
        180,
        "the region tier to take the ship home",
    )
    moves = [
        line
        for line in _lines(
            bench, "gateway", rf"Region move: unit {ship} with client\(s\) "
        )
        if line.strip()[:8] >= left
    ]
    bench.check(
        "home: away from the station the region tier takes the ship back to its pilot's region",
        bool(back) and bool(moves),
        json.dumps({"owner": run.owner(ship), "moves": moves[-1:]})[:400],
    )
    owners = []
    for _ in range(45):
        time.sleep(1)
        owners.append(run.owner(ship))
    bench.check(
        "home: the ship stays in its pilot's region for 45 s",
        set(owners) == {far_node},
        json.dumps({name: owners.count(name) for name in {str(o) for o in owners}}),
    )
    bench.check("home: the pilot is still seated at home", seated())

    def send() -> None:
        """An operator's grant puts the ship on node-1, and the tier takes it home."""
        if run.owner(ship) != home_node:
            bench.cluster.post(f"/registry/units/grant?unit={ship}&target={home_node}")
        wait_until(
            lambda: run.owner(ship) == home_node
            and run.row(PILOT).get("Node") == home_node,
            60,
            "the ship and its pilot on node-1",
        )
        wait_until(
            lambda: run.owner(ship) == far_node,
            180,
            "the region tier to take the ship home",
            interval=0.1,
        )

    rider_check(bench, "home", home_node, ship, send, 5)
    bench.check("home: the pilot is still seated after all moves", seated())
    for client in (PILOT, DWELLER):
        bench.kill_client(client)


def p2_unit_contact_region(bench) -> None:
    """SE-3026, see the module docstring."""
    ready = multiregion.regions() and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    bench.check(
        "runs on the two-region rig with the delay on",
        bool(ready),
        json.dumps({"regions": multiregion.regions()}),
    )
    if not ready:
        return
    run = Run(bench)
    bench.start_cluster()
    bench.record(
        "config",
        {
            "handover": bench.cluster.handover_config(CONFIG),
            "costModel": bench.cluster.post(f"/balance/cost-model?{COST_MODEL}"),
        },
    )
    bench.check(
        "setup: node-1 serves in home and node-2 in far",
        run.region(N1) == multiregion.MAIN_REGION
        and run.region(N2) == multiregion.REMOTE_REGION,
        json.dumps({N1: run.region(N1), N2: run.region(N2)}),
    )
    cases = {}
    for index, name in enumerate(CASES, start=1):
        print(f"--- case {name}", flush=True)
        first = len(bench.result.checks)
        try:
            globals()["case_" + name](run, index * 20000.0)
        except (
            Exception
        ) as error:  # noqa: BLE001 - a failed case must not hide the next one
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(error).__name__}: {error}"[:400],
            )
        checks = bench.result.checks[first:]
        failed = [c.label for c in checks if not c.passed]
        cases[name] = "PASS" if not failed else "FAIL"
        print(
            f"CASE {name}: {cases[name]} ({len(checks) - len(failed)}/{len(checks)} checks)"
            + (f" failed: {'; '.join(failed)}" if failed else ""),
            flush=True,
        )
    bench.record("cases", cases)
    print("CASES " + " ".join(f"{k}={v}" for k, v in cases.items()), flush=True)
    bench.exercised(cases=cases)


p2_unit_contact_region.regular_nodes = 2

SCENARIOS_UNIT_CONTACT_REGION = {
    "P2-UNIT-CONTACT-REGION": (
        p2_unit_contact_region,
        "SE-3026: units of two regions on a contact course come onto one node; the region tier takes the mover home",
        "2",
    ),
}
