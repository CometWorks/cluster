"""SE-3050: a ship flown by its script when its node change goes wrong, its node dies, or a player is beside it.

    python Test/flight_failures_scenario.py --case refused|rebuilt|crash|player|pilot [--off] [--set KEY=VALUE]
    (Test/'s virtualenv, host.env done)

The ships, their script and their track are those of ``flight_handover_scenario.py``: ``inplace`` is one grid,
``rebuilt`` has a rotor and its top. One case per run:

  refused  WA + node-1 + node-2, no client. The ship flies at 8 m/s through a row of armor that only node-2 simulates.
           In the middle of it the ship is flipped to node-2, which acks blind and then finds the overlap: it doesn't
           start the ship, and node-1 takes it back in the entity it had (rebuilt: builds it again). node-1 has to
           survive that (SE-3064: the connector of the ship stopped it with a NullReferenceException in
           CreateBodyConstraint or UpdateHavokCollisionSystemID). The script has to go on with its memory: same points,
           times and path as the ship that was never flipped, no brake, and in the end the ship docks at a station of
           node-1 with that connector.
  rebuilt  the refused case without the ship that is taken back in place, for a build whose node-1 dies of that.
  crash    the same cluster. node-1 is SIGKILLed while the ships fly at 20 m/s, and node-2 loads them from their
           saves. A save holds no script memory, so the script starts again: the ship has to brake, with its overrides
           off and the dampeners on. A patrol of AI blocks has to fly on.
  player   node control and a hot spare, one client. The client sits in the fixture's ship, a few hundred meters from
           two ships that fly two laps. Their node is recycled: with a player near they aren't unloaded but granted to
           the drain's receiver, in flight. Same points, times and path as ships far away that change no node.
  pilot    WA + node-1 + node-2, one client. The refused case with the client as the pilot of the fixture's ship, which
           flies at 8 m/s: alive and unhurt after it, still in the seat (flip.resumeInPlace=false: or beside it), and
           able to sit down again. --speed and --dampeners fly it faster and leave the ship's dampeners on.

--off turns the carried state and the brake off (flip.scriptMemory, flip.autopilotState, flip.brakeRestarted): the red
arm. Every build before SE-3050 behaves like that. --set sets one more handover setting, for example
flip.resumeInPlace=false.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import signal
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
import flight_handover_scenario as flight
from cluster import wait_until
from flight_handover_scenario import FLIGHTS, Ship, judge, off_path
from flip_scenario import CONFIG, LEASE_SECONDS, N1, N2, fault, flips, row
from scenarios_core import CLIENT_ID, _enter_nearest_cockpit, _lines

SPARE = "node-3"
OFF = dict.fromkeys(
    ("flip.scriptMemory", "flip.autopilotState", "flip.brakeRestarted"), "false"
)
# The row of armor on node-2: 40 blocks along +x, inside the ship's cubes on every axis while it passes.
ROW = {"dx": 20.0, "dy": 0.6, "dz": 0.4, "count": 40}
FLIP_AT = 45.0  # m into the first leg: the row reaches from 20 to 120 m
SETTINGS: dict[str, str] = {}  # --set
PILOT = {"speed": 8.0, "dampeners": False}  # --speed, --dampeners
STOP_SECONDS = 25
STOP_WITHIN = 100.0

FLIGHTS["through"] = {
    "kind": "script",
    "legs": [
        ("in", 8, 150, 0, 0),
        ("up", 20, 150, 120, 0),
        ("line", 8, 150, 120, -80),
        ("dock", 1.5, 150, 120, -100),
    ],
    "end": "done",
    "station": True,
}
_square = FLIGHTS["script"]["legs"]
FLIGHTS["laps"] = {
    "kind": "script",
    "legs": [(name + str(lap), *leg) for lap in (1, 2) for name, *leg in _square],
    "end": "done",
}


class Placed(Ship):
    """A ship whose start is moved by ``base``: near the player instead of on the empty x axis."""

    base = (0.0, 0.0, 0.0)

    @property
    def start(self):
        return self._start

    @start.setter
    def start(self, value):
        self._start = tuple(a + b for a, b in zip(self.base, value))


def spawn(bench, flight_name: str, arm: str, index: float, base=(0.0, 0.0, 0.0)):
    kind = type("PlacedAt", (Placed,), {"base": tuple(base)})
    ship = kind(bench, flight_name, arm, index)
    ship.unit(ship.grid)
    if arm == "rebuilt":
        # The unit pass that adds the rotor's top gives a grant back.
        wait_until(
            lambda: len(
                bench.cluster.node(N1, f"/lifecycle-test-state?ids={ship.grid}")[
                    "entities"
                ][0]["unitGrids"]
            )
            == 2,
            30,
            f"{ship.name}: the unit holds the rotor's top",
        )
    return ship


def evidence(bench, ship: Ship, **more) -> None:
    bench.record(
        ship.name.replace(" ", "-"),
        {
            "grid": ship.grid,
            "legs": ship.legs(),
            "flips": ship.flips,
            "info": getattr(ship, "info", None),
            "samples": ship.samples,
        }
        | more,
    )


def configure(bench, off: bool, **extra) -> None:
    config = CONFIG | extra | (OFF if off else {}) | SETTINGS
    bench.record("config", bench.cluster.handover_config(config))


def compared(bench, stay: Ship, ship: Ship, by: str) -> None:
    bench.check(f"{ship.name}: flew to the end", ship.over(), ship.legs())
    judge(bench, stay, ship, by)


def follow(ship: Ship, until, seconds: float) -> bool:
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        ship.poll()
        if until():
            return True
        time.sleep(0.25)
    return False


# --- refused ---------------------------------------------------------------------------------------------------------


def fly_refused(bench, ship: Ship) -> dict:
    """Flips the ship inside the row on node-2 and waits until node-1 has it back; then follows it to its end."""
    granted = bench.cluster.post(f"/registry/units/grant?unit={ship.grid}&target={N2}")[
        "grant"
    ]
    inside = follow(
        ship,
        lambda: ship.samples
        and ship.samples[-1][5] == "in"
        and ship.samples[-1][1] >= FLIP_AT,
        60,
    )
    at = ship.samples[-1] if ship.samples else None
    bench.cluster.node(N1, f"/unit-flip?unit={ship.grid}", "POST")
    asked = time.monotonic()
    back = follow(
        ship,
        lambda: (r := row(bench, ship.grid))["Owner"]["Node"] == N1
        and r["Epoch"] > granted
        and r["Grant"] is None,
        60,
    )
    seconds = round(time.monotonic() - asked, 1)
    result = {
        "grant": granted,
        "inside": inside,
        "at": at,
        "back": back,
        "seconds": seconds,
        "row": row(bench, ship.grid),
    }
    time.sleep(3)
    follow(
        ship,
        lambda: ship.over() or ship.samples[-1][5] == "idle",
        flight.FLIGHT_SECONDS,
    )
    time.sleep(3)
    ship.poll()
    return result


def refused(bench, off: bool, arms=("inplace", "rebuilt")) -> None:
    bench.start_cluster()
    # As in flip_scenario's overlap cases: two units that rest on each other must not become one.
    configure(bench, off, **{"unit.restJoinMeters": "0"})
    stay = spawn(bench, "through", "stay", 1)
    ships = [spawn(bench, "through", arm, i) for i, arm in enumerate(arms, 2)]
    for ship in ships:
        x, y, z = ship.world((ROW["dx"], ROW["dy"], ROW["dz"]))
        bench.cluster.node(
            N2,
            f"/overlap-test-row?x={x}&y={y}&z={z}&count={ROW['count']}"
            "&subtype=LargeBlockArmorBlock&name=flight-obstacle",
            "POST",
        )
    time.sleep(5)
    before = {name: flips(bench, name) for name in (N1, N2)}
    fault(bench, N2, blindAnnounce=1)
    try:
        for ship in (stay, *ships):
            ship.go()
        with ThreadPoolExecutor(3) as pool:
            reference = pool.submit(stay.fly, "none")
            jobs = [(ship, pool.submit(fly_refused, bench, ship)) for ship in ships]
        reference.result()
        results = {ship.arm: job.result() for ship, job in jobs}
    finally:
        fault(bench, N2, blindAnnounce=0)
    if not bench.check(
        "node-1 survived the refusals",
        not _lines(bench, N1, "game loop exception"),
        _lines(bench, N1, "game loop exception|MyShipConnector")[:4],
    ):
        return
    after = {name: flips(bench, name) for name in (N1, N2)}
    bench.record("refused", {"results": results, "before": before, "after": after})
    evidence(bench, stay)
    bench.check("the ship that stayed flew to the end", stay.over(), stay.legs())

    def rose(name: str, key: str) -> int:
        return after[name][key] - before[name][key]

    for ship in ships:
        result = results[ship.arm]
        evidence(bench, ship)
        bench.check(
            f"{ship.name}: flipped in flight, inside the row",
            result["inside"] and result["at"][4] > 5,
            json.dumps(result["at"]),
        )
        bench.check(
            f"{ship.name}: node-1 has it back at a new epoch",
            result["back"],
            json.dumps(result),
        )
        ship.poll()
        bench.check(
            f"{ship.name}: node-2 never simulated it",
            all(s[7] == N1 for s in ship.samples),
            sorted({s[7] for s in ship.samples}),
        )
        # judge() expects node changes of the moving arms: this ship has none.
        arm, ship.arm = ship.arm, "refused"
        compared(bench, stay, ship, "none")
        ship.arm = arm
        # A script that lost its memory leaves the ship drifting: started again, it has to dock as well.
        again = not ship.over()
        if again:
            ship.go()
            follow(ship, ship.over, 240)
        # The script says "done" only once its connector is locked; the node says so as well.
        track = bench.cluster.node(N1, f"/flight-test-track?grid={ship.grid}&from=0")
        bench.check(
            f"{ship.name}: its connector works, the ship docked at the station"
            + (", its script started again" if again else ""),
            track["connected"] and ship.over(),
            json.dumps({"connected": track["connected"], "legs": ship.legs()}),
        )
    bench.check(
        "node-2 refused every ship at the end marker",
        rose(N2, "overlapRefusals") == len(ships),
        rose(N2, "overlapRefusals"),
    )
    bench.check(
        "node-1 went on in the entity it had with a single grid only, and only if flip.resumeInPlace is on",
        rose(N1, "resumesInPlace")
        == arms.count("inplace") * (SETTINGS.get("flip.resumeInPlace") != "false"),
        rose(N1, "resumesInPlace"),
    )
    scripts = (before[N1].get("scripts") or {}, after[N1].get("scripts") or {})
    got = {k: scripts[1].get(k, 0) - scripts[0].get(k, 0) for k in scripts[1]}
    bench.check(
        "the scripts went on with their memory, no ship braked",
        got.get("restored") == len(ships) and got.get("braked") == 0,
        json.dumps(got),
    )
    bench.exercised(refusals=rose(N2, "overlapRefusals"), scripts=got)


# --- crash -----------------------------------------------------------------------------------------------------------


def crash(bench, off: bool) -> None:
    bench.start_cluster()
    configure(bench, off)
    ships = [
        spawn(bench, "script", "inplace", 1),
        spawn(bench, "script", "rebuilt", 2),
        spawn(bench, "patrol", "inplace", 3),
    ]
    time.sleep(5)
    for ship in ships:
        ship.go()

    # Every ship has saves made in flight by then: the scripts are 2.5 s into their second leg.
    def flying() -> bool:
        for ship in ships:
            ship.poll()
        return all(
            ship.samples
            and ship.samples[-1][4] > 5
            and (
                ship.flight == "patrol"
                or (ship.aim()[0] == "out2" and ship.aim()[1] > 2.5)
            )
            for ship in ships
        )

    together = False
    deadline = time.monotonic() + 60
    while time.monotonic() < deadline and not (together := flying()):
        time.sleep(0.25)
    bench.check(
        "all ships were in full flight at the crash",
        together,
        [ship.samples[-1] if ship.samples else None for ship in ships],
    )
    pid = bench.cluster._node_pid(N1)
    if not bench.check("node-1 has a process", pid is not None):
        return
    os.kill(pid, signal.SIGKILL)
    killed = time.monotonic()
    crashed_ms = int(time.time() * 1000)

    def elsewhere(ship: Ship) -> bool:
        return any(s[7] == N2 for s in ship.samples)

    def poll(ship: Ship) -> dict:
        found = follow(ship, lambda: elsewhere(ship), 240)
        seconds = round(time.monotonic() - killed, 1)
        first = next((s for s in ship.samples if s[7] == N2), None)
        # The patrol's laps take 40 s; the scripts have to stand still long before.
        wait = 60 if ship.flight == "patrol" else STOP_SECONDS
        if first:
            follow(
                ship, lambda: ship.samples[-1][0] > first[0] + wait * 1000, wait + 30
            )
        return {"loaded": found, "seconds": seconds}

    with ThreadPoolExecutor(len(ships)) as pool:
        results = list(pool.map(poll, ships))
    scripts = flips(bench, N2).get("scripts") or {}
    bench.record("crash", {"ms": crashed_ms, "results": results, "scripts": scripts})
    for ship, result in zip(ships, results):
        evidence(bench, ship, crash=result)
        if not bench.check(
            f"{ship.name}: node-2 loaded it from its save",
            result["loaded"],
            json.dumps([result, row(bench, ship.grid)]),
        ):
            continue
        before = [s for s in ship.samples if s[7] == N1]
        after = [s for s in ship.samples if s[7] == N2]
        path = [s[1:4] for s in before]
        first, end = after[0], after[-1]
        behind = (before[-1][0] - _time_at(before, first)) / 1000
        bench.check(
            f"{ship.name}: it came back on its path, at most 5 s before the crash",
            off_path(first[1:4], path) < 25 and behind <= 5,
            f"{off_path(first[1:4], path):.1f} m off, {behind:.1f} s back",
        )
        blocks = [s[6] for s in ship.samples]
        bench.check(
            f"{ship.name}: lost no block",
            min(blocks) == blocks[0],
            f"{blocks[0]} -> {min(blocks)}",
        )
        if ship.flight == "patrol":
            aims = [aim for aim, at in ship.legs() if at >= first[0]]
            bench.check(
                f"{ship.name}: it flies on, from point to point",
                len(aims) >= 3 and max(s[4] for s in after[-200:]) > 5,
                aims,
            )
            continue
        bench.check(
            f"{ship.name}: flew with overrides on before",
            before[-1][8].split("/")[0] != "0" and before[-1][8].endswith("/off"),
            before[-1][8],
        )
        bench.check(f"{ship.name}: its script started again", end[5] == "idle", end[5])
        bench.check(
            f"{ship.name}: overrides off and dampeners on",
            end[8] == "0/0/on",
            end[8],
        )
        rest = [s for s in after if s[0] > end[0] - 5000]
        drift = math.dist(rest[0][1:4], end[1:4])
        bench.check(
            f"{ship.name}: stands still",
            end[4] < 0.1 and drift < 0.5,
            f"{end[4]:.2f} m/s, {drift:.2f} m in 5 s",
        )
        way = math.dist(first[1:4], end[1:4])
        bench.check(
            f"{ship.name}: stopped within {STOP_WITHIN:.0f} m of where it was loaded",
            way < STOP_WITHIN,
            f"{way:.1f} m",
        )
    bench.check(
        "node-2 braked both script-flown ships",
        scripts.get("braked") == 2,
        json.dumps(scripts),
    )
    bench.exercised(killed=N1, seconds=[r["seconds"] for r in results])


def _time_at(samples: list[tuple], point: tuple) -> int:
    """When the track was closest to a sample's place."""
    return min(samples, key=lambda s: math.dist(s[1:4], point[1:4]))[0]


# --- player ----------------------------------------------------------------------------------------------------------


def player(bench, off: bool) -> None:
    import rotation_aboard_scenario as aboard

    api, seat = aboard.setup(bench)
    if not api or not seat:
        return
    if aboard.owner(bench, seat) != N1:
        bench.cluster.post(f"/registry/units/pin?unit={seat}&node={N1}")
        wait_until(
            lambda: aboard.owner(bench, seat) == N1
            and aboard.row(bench).get("Node") == N1,
            120,
            "the client's ship is on node-1",
        )
        bench.cluster.post(f"/registry/units/pin?unit={seat}&node=")
    configure(bench, off)
    place = (bench.living_character(CLIENT_ID) or {})["position"]
    bench.record("player", {"position": place, "ship": seat})
    # 300 and 700 m beside the player; the route takes them up to 250 m further.
    ships = [
        spawn(bench, "laps", "inplace", 300 / flight.SPACING, place),
        spawn(bench, "laps", "rebuilt", 700 / flight.SPACING, place),
    ]
    stay = spawn(bench, "laps", "stay", 5)
    stay.flip()
    stay.flips.clear()
    # A drain is placement's work, which would have undone the flip above.
    configure(
        bench,
        off,
        **{
            "unit.placement": "true",
            "unit.spread": "false",
            "unit.idleSeconds": "3600",
            "offline.compensate": "false",
        },
    )
    time.sleep(5)
    owners = {ship.name: row(bench, ship.grid)["Owner"]["Node"] for ship in ships}
    bench.check(
        "the ships near the player are on its node",
        set(owners.values()) == {N1},
        json.dumps(owners),
    )
    forced = len(_lines(bench, "gateway", aboard.FORCED))
    for ship in (stay, *ships):
        ship.go()
    with ThreadPoolExecutor(3) as pool:
        jobs = [(ship, pool.submit(ship.fly, "player")) for ship in (stay, *ships)]
        time.sleep(8)
        bench.record(
            "recycle", bench.cluster.nodes_stop("recycle", N1, reason="SE-3050")
        )
        while not all(job.done() for _, job in jobs):
            try:
                bench.cluster.actualize_step()
            except (
                Exception
            ) as exception:  # noqa: BLE001 - a step can meet the node as it ends
                print(f"actualize: {exception}", flush=True)
            time.sleep(1)
    for ship, job in jobs:
        lines = _lines(bench, "gateway", rf"[Uu]nit {ship.grid}\b")
        evidence(bench, ship, gateway=lines[-20:], error=str(job.exception()))
    bench.check("the ship that stayed flew to the end", stay.over(), stay.legs())
    for ship in ships:
        compared(bench, stay, ship, "player")
        gone = _lines(bench, "gateway", rf"[Uu]nit {ship.grid}\b.*(unloaded|offline)")
        bench.check(
            f"{ship.name}: never unloaded, a player was near", not gone, gone[-3:]
        )
    late = _lines(bench, "gateway", aboard.FORCED)[forced:]
    bench.check("the client was never force-reconnected", not late, late[-3:])
    bench.check(
        "the client is alive in its ship",
        bench.living_character(CLIENT_ID) is not None
        and aboard.row(bench).get("Carrier") == seat,
        json.dumps(aboard.row(bench)),
    )
    bench.exercised(flips={ship.name: ship.flips for ship in ships})


# --- pilot -----------------------------------------------------------------------------------------------------------


def pilot(bench, off: bool) -> None:
    import rotation_aboard_scenario as aboard

    api, ship = aboard.setup(bench)
    if not api or not ship:
        return
    if aboard.owner(bench, ship) != N1:
        bench.cluster.post(f"/registry/units/pin?unit={ship}&node={N1}")
        wait_until(
            lambda: aboard.owner(bench, ship) == N1
            and aboard.row(bench).get("Node") == N1,
            120,
            "the client's ship is on node-1",
        )
        bench.cluster.post(f"/registry/units/pin?unit={ship}&node=")
    configure(bench, off, **{"unit.restJoinMeters": "0"})

    def node(path: str, method: str = "GET", name: str = N1) -> dict:
        return bench.cluster.node(name, path, method)

    character = aboard.row(bench)["Character"]
    fast = PILOT["speed"] > 50

    def push(speed: float) -> None:
        node(f"/ghost-hit-test-velocity?grid={ship}&vx={speed}&vy=0&vz=0", "POST")

    def body() -> dict:
        return bench.living_character(CLIENT_ID) or {}

    def now() -> dict:
        seen = body()
        return {
            "t": round(time.time(), 2),
            "client": {k: seen.get(k) for k in ("state", "health", "position")},
            "seats": node(f"/overlap-test-seat?grid={ship}"),
            "ship": node(f"/fast-test-velocity?entity={ship}"),
            "row": aboard.row(bench),
            "beside": aboard._try(
                node,
                f"/fast-test-velocity?entity={character}&relativeTo={ship}",
            ),
        }

    # Away from the other grids around the spawn. Dampeners that are on brake the pushed ship, from the push on.
    node(f"/lifecycle-test-move?grid={ship}&dx=0&dy=400&dz=0", "POST")
    api.set_dampeners(PILOT["dampeners"])
    time.sleep(5)
    blocks = [
        b
        for b in api.find_nearby_blocks(max_distance=40, limit=200)
        if b["gridId"] == ship
    ]
    seat = next(b for b in blocks if b["entityId"] and "Cockpit" in str(b))
    origin = now()["ship"]["position"]
    # The row meets the block farthest beside the seat, so that it doesn't run through the pilot.
    x, y, z = max(
        (b["worldPosition"] for b in blocks),
        key=lambda at: math.dist(at[1:], seat["worldPosition"][1:]),
    )
    bench.record(
        "ship", {"blocks": blocks, "seat": seat["worldPosition"], "row": [x, y, z]}
    )
    node(
        f"/overlap-test-row?x={x + ROW['dx']}&y={y + ROW['dy']}&z={z + ROW['dz']}"
        f"&count={ROW['count'] * (5 if fast else 1)}&subtype=LargeBlockArmorBlock&name=flight-obstacle",
        "POST",
        N2,
    )
    time.sleep(5)
    before, counts = now(), flips(bench, N2)["overlapRefusals"]
    granted = bench.cluster.post(f"/registry/units/grant?unit={ship}&target={N2}")[
        "grant"
    ]
    time.sleep(3)
    fault(bench, N2, blindAnnounce=1)
    try:
        push(PILOT["speed"])
        time.sleep(FLIP_AT / PILOT["speed"])
        flying = now()
        node(f"/unit-flip?unit={ship}", "POST")
        back = bool(
            aboard._poll(
                lambda: (r := row(bench, ship))["Owner"]["Node"] == N1
                and r["Epoch"] > granted
                and r["Grant"] is None,
                60,
                0.25,
            )
        )
    finally:
        fault(bench, N2, blindAnnounce=0)
    if not bench.check(
        "node-1 survived the refusal",
        not _lines(bench, N1, "game loop exception"),
        _lines(bench, N1, "game loop exception|MyShipConnector")[:4],
    ):
        return
    after = []
    until = time.monotonic() + 10
    while time.monotonic() < until:
        after.append(now())
        time.sleep(0.25)
    bench.record("pilot", {"before": before, "flying": flying, "after": after})
    bench.check(
        "the pilot flew the ship inside the row",
        flying["client"]["state"] == "sitting" and flying["seats"]["seated"] == 1,
        json.dumps(flying)[:400],
    )
    bench.check(
        "node-2 refused it and node-1 has it back",
        back and flips(bench, N2)["overlapRefusals"] == counts + 1,
        json.dumps(row(bench, ship))[:300],
    )
    last = after[-1]
    apart = [
        (
            round(a["t"] - flying["t"], 1),
            round(math.dist(a["beside"]["place"], flying["beside"]["place"]), 1),
            round(a["ship"]["speed"], 1),
            a["client"]["health"],
        )
        for a in after
        if (a["beside"] or {}).get("found")
    ]
    print(f"seconds, m from the seat, ship m/s, health: {apart}", flush=True)
    bench.record("apart", apart)
    bench.check(
        "the pilot is alive 10 s later, with the health it had",
        (last["client"]["health"] or 0) >= (before["client"]["health"] or 0) - 0.01
        and not last["row"].get("Dead"),
        json.dumps([before["client"], *(a["client"] for a in after[::8])])[:500],
    )
    kept = SETTINGS.get("flip.resumeInPlace") != "false"
    bench.check(
        (
            "the pilot is still seated"
            if kept
            else "the pilot is seated or beside its seat"
        ),
        last["seats"]["seated"] == 1 or (not kept and last["seats"]["beside"] == 1),
        json.dumps([a["seats"] for a in after[::8]]),
    )
    if body().get("state") != "sitting":
        # First in flight, then with the ship stopped.
        for speed in ("in flight", "stopped"):
            if speed == "stopped":
                push(0)
                time.sleep(3)
            try:
                cockpit = [
                    a + b - c
                    for a, b, c in zip(
                        now()["ship"]["position"], seat["worldPosition"], origin
                    )
                ]
                if math.dist(cockpit, body()["position"]) > 8:
                    api.character_move_to(*cockpit, speed="fly", timeout=90)
                _enter_nearest_cockpit(bench, api)
                error = ""
            except Exception as exception:  # noqa: BLE001 - the answer is the result
                error = str(exception)
            bench.record("sit-again-" + speed.replace(" ", "-"), error or now())
            if not error:
                break
        bench.check("the pilot sat down again", not error, f"{speed}: {error}")
    settled = aboard._poll(
        lambda: (n := now())["seats"]["seated"] == 1
        and n["row"].get("Carrier") == ship
        and n["row"].get("Node") == N1
        and n,
        30,
    )
    bench.check(
        "the pilot sits in the ship, one body in all",
        bool(settled) and settled["seats"]["beside"] == 0,
        json.dumps(settled or now())[:400],
    )
    forced = _lines(bench, "gateway", aboard.FORCED)
    bench.check("the client was never force-reconnected", not forced, forced[-3:])
    bench.exercised(refusals=1, seated=after[0]["seats"]["seated"])


CASES = {
    "refused": refused,
    "rebuilt": lambda bench, off: refused(bench, off, ("rebuilt",)),
    "crash": crash,
    "player": player,
    "pilot": pilot,
}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--case", choices=tuple(CASES), required=True)
    parser.add_argument("--off", action="store_true")
    parser.add_argument("--set", action="append", default=[], metavar="KEY=VALUE")
    parser.add_argument("--speed", type=float, default=8.0, help="pilot: m/s")
    parser.add_argument("--dampeners", action="store_true", help="pilot: leave them on")
    args = parser.parse_args()
    PILOT.update(speed=args.speed, dampeners=args.dampeners)
    SETTINGS.update(item.split("=", 1) for item in args.set)
    if args.case == "crash":
        os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = f"%Y%m%d-%H%M%SZ-flight-{args.case}"
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(label)
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        CASES[args.case](bench, args.off)

    scenario.regular_nodes = 2
    if args.case == "player":
        scenario.node_control = True
        scenario.spare_nodes = 1
        flight.WATCHERS.append(SPARE)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-FLIGHT-FAILURES",
        f"SE-3050: a script-flown ship, {args.case}",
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
