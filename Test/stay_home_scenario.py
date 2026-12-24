"""SE-3063: a station that a plugin declares as one of the home region is never taken to another region.

Each case is a row of run_suite.py and needs the multi-region rig with two regions and the delay on:

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-STAYHOME-RESPAWN

node-1 runs on the main host (region ``home``), node-2 on the remote host (region ``far``). The test plugin declares a
grid whose name starts with ``stay-home`` (StayHomeDeclaration.cs). The client joins through the far relay, so its
region is far, and nobody plays from home. The region tier's confirm and dwell are cut to 10 s and 30 s.

  P2-STAYHOME-RESPAWN  the player dies on node-2 and selects the station's medical room on the respawn screen: the
                       button is enabled and, pressed, the player is alive on node-1, within 15 s each. It walks around the station for 70 s: no unit and no player changes the node. 10 km away its
                       body goes to node-2, and back at the station to node-1, where the client shows the station.
  P2-STAYHOME-DOCK     the player's ship flies at the station: both are on node-1 before they touch, with the pilot.
                       The ship stands beside the station for 70 s and stays. A docked pair, station and ship, is one
                       unit that stays home; undocked, the ship is a unit of its own that may leave. 400 m away the
                       player's ship goes home to node-2 while the station stays.
  P2-STAYHOME-SWAP     node-1 is recycled with the player at the station: both go to the node that replaces it and
                       never to node-2. The main host has a warm spare, as a rotation does.
  P2-STAYHOME-RESTART  the station's last save comes from node-2 (the rule was off). After a restart of the cluster the
                       player respawns there: the station loads at home and stays.
  P2-STAYHOME-NOHOME   no node serves at home: the station goes to node-2 and the player can respawn there. When a home
                       node is back the station goes home once, with the player, and stays.
  P2-STAYHOME-OFF      unit.stayHome=false: the player's respawn takes the station to node-2, as before SE-3063.
                       Switched on again it goes home, with the player, and stays.

A build without the rule fails every row but the first half of P2-STAYHOME-OFF: the station goes to node-2.
"""

from __future__ import annotations

import json
import math
import os
import time

import remote as multiregion
from cluster import wait_until
from scenarios_core import _enter_nearest_cockpit, _lines
from scenarios_wa_ops import _medical_click, _points
from units_only_region_scenario import Run, _try

PILOT = 1
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    "unit.idleSeconds": "3600",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    # A respawn holds the unit on the player's node like a pin, 90 s by default.
    "unit.summonSeconds": "10",
    "unit.stayHome": "true",
}
COST_MODEL = "RegionConfirmSeconds=10&RegionMinDwellSeconds=30"
HOME, FAR = multiregion.MAIN_REGION, multiregion.REMOTE_REGION
# Longer than a summons, the confirm and the dwell together.
STAY_SECONDS = 70
ALIVE_SECONDS = 15
BUTTON_SECONDS = 15
STATION_X = 20000.0


class Bed(Run):
    """The two-region cluster with a station on node-1 and the player, who comes in through the far relay."""

    def __init__(self, bench):
        super().__init__(bench)
        self.station = self.room = 0

    def node(self, name: str, path: str, method: str = "GET"):
        return self.bench.cluster.node(name, path, method, timeout=120)

    def check(self, label: str, ok, detail=None) -> bool:
        self.bench.check(label, bool(ok), json.dumps(detail)[:600])
        return bool(ok)

    def until(self, what, seconds: float, every: float = 0.5):
        return _try(wait_until, what, seconds, "the state", interval=every)

    def stay_home(self, on: bool) -> None:
        self.bench.cluster.handover_config({"unit.stayHome": str(on).lower()})

    def start(self, medbay: bool, spares: int) -> None:
        self.bench.start_cluster()
        self.tune()
        home, far = self.active(HOME), self.active(FAR)
        self.check("one node serves in each region", [len(home), len(far)] == [1 + spares, 1], [home, far])
        spawned = self.node(
            home[0],
            f"/shadow-test-spawn?x={STATION_X}&y=0&z=0&owner=0&pb=0&medbay={int(medbay)}&name=stay-home-station",
            "POST",
        )
        self.station, self.room = spawned["grid"], spawned["medbay"]
        self.bench.cluster.post(f"/registry/units/create?unit={self.station}&node={home[0]}")
        row = self.until(lambda: (r := self.units().get(self.station)) and r.get("StayHome") and r, 30)
        self.check("the station's unit is declared to stay home", row, self.units().get(self.station))

    def tune(self) -> None:
        self.bench.record("config", self.bench.cluster.handover_config(CONFIG))
        self.bench.cluster.post(f"/balance/cost-model?{COST_MODEL}")

    def join_far(self) -> None:
        self.bench.start_client(PILOT, remote_port=24157 + PILOT, gateway=self.far_relay)
        self.bench.wait_spawned(PILOT, timeout=420)
        self.bench.ensure_gameplay_focus(PILOT)
        wait_until(lambda: self.bound_body(PILOT), 120, "the player's body bound on a node")

    def play_far(self) -> None:
        """The player plays 10 km from everything, on a node of its own region"""
        self.join_far()
        self.place(self.station, y=10000)
        there = self.until(lambda: self.where()["player"] == FAR, 180)
        self.check("the player plays on a node of the far region", there, self.where(self.station))

    # -- where things are ----------------------------------------------------------------------------------------

    def where(self, *units: int) -> dict:
        """The region of each unit and of the player, None while one is on its way"""
        row = self.row(PILOT)
        places = {str(unit): self.region(self.owner(unit)) for unit in units}
        places["player"] = None if row.get("Transit") or row.get("Dead") else self.region(row.get("Node"))
        return places

    def all_in(self, region: str, *units: int) -> bool:
        return set(self.where(*units).values()) == {region}

    def moves(self, unit: int) -> list[str]:
        return _lines(self.bench, "gateway", rf"unit {unit} (granted to|with client)")

    def stays(self, what: str, region: str, *units: int, seconds: float = STAY_SECONDS, every=None) -> None:
        """Nothing changes its node for `seconds`; `every` runs once a round"""
        before, seen = sum(len(self.moves(u)) for u in units), []
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if every:
                _try(every)
            time.sleep(1)
            if (places := self.where(*units)) not in seen:
                seen.append(places)
        after = sum(len(self.moves(u)) for u in units)
        self.check(
            f"{what} for {seconds:.0f} s",
            seen and all(set(places.values()) == {region} for places in seen) and after == before,
            {"seen": seen, "moves": after - before},
        )

    # -- the player ----------------------------------------------------------------------------------------------

    def place(self, relative_to: int, x: float = 0, y: float = 0, z: float = 0) -> None:
        here, body = wait_until(lambda: self.bound_body(PILOT), 60, "the player's body bound on a node")
        self.node(here, f"/test-position?entity={body}&relativeTo={relative_to}&x={x}&y={y}&z={z}", "POST")

    def respawn(self, what: str, region: str) -> None:
        """The player dies, selects the station's medical room on the respawn screen and presses Respawn. The game
        enables the button once its client has the room."""
        here, body = wait_until(lambda: self.bound_body(PILOT), 60, "the player's body bound on a node")
        self.node(here, f"/respawn-test-kill?userId={PILOT}", "POST")
        wait_until(lambda: self.row(PILOT).get("Dead") or not self.character(here, PILOT), 30, "the player is dead")
        here = self.row(PILOT).get("Node") or here
        point = self.until(
            lambda: next(
                (
                    p
                    for p in _points(self.bench, "wa-1").get("points") or []
                    if p.get("RespawnEntityId") == self.room and p.get("Working")
                ),
                None,
            ),
            60,
        )
        api = self.bench.apis[PILOT]
        screen = _medical_click(self.bench, api, point["Name"])
        asked = time.monotonic()

        def ready():
            state = _try(api.get_respawn_state)
            grids = _try(api.list_grids)
            return (
                isinstance(state, dict)
                and state.get("respawnButtonEnabled") is True
                and isinstance(grids, list)
                and any(grid.get("entityId") == self.station for grid in grids)
            )

        enabled = self.until(ready, 60)
        waited = round(time.monotonic() - asked, 1)
        self.timings[f"button{len(self.timings)}.s"] = waited
        self.check(
            f"{what}: the respawn button is enabled within {BUTTON_SECONDS} s",
            enabled and waited <= BUTTON_SECONDS,
            {"seconds": waited, "state": _try(api.get_respawn_state), "where": self.where(self.station)},
        )
        api.control_click(text="Respawn", screen=screen)
        asked = time.monotonic()
        alive = self.until(lambda: (b := self.bound_body(PILOT)) and b[1] != body and b, 120, 0.25)
        seconds = time.monotonic() - asked
        self.bench.record(f"respawn-{len(self.timings)}", {"seconds": seconds, "from": here, "body": alive})
        self.timings[f"respawn{len(self.timings)}.s"] = round(seconds, 1)
        self.check(
            f"{what}: alive at the station within {ALIVE_SECONDS} s",
            alive and seconds <= ALIVE_SECONDS,
            {"seconds": round(seconds, 1), "from": here, "to": alive},
        )
        settled = self.until(lambda: self.all_in(region, self.station), 30)
        self.check(f"{what}: the station and the player are in {region}", settled, self.where(self.station))

    def walk(self) -> None:
        """A place 12 m around the station's center, another one each call"""
        turn = time.monotonic() / 10
        self.place(self.station, 12 * math.cos(turn), 8, 12 * math.sin(turn))


def case_respawn(bed: Bed) -> None:
    bed.play_far()
    bed.respawn("respawn", HOME)
    bed.stays("the station and the player who walks around it stay home", HOME, bed.station, every=bed.walk)
    character = bed.bench.living_character(PILOT)
    bed.check("the client is alive at the station", character, character)
    bed.place(bed.station, y=10000)
    left = bed.until(lambda: bed.where()["player"] == FAR, 180)
    bed.check("10 km away the player goes to its own region", left, bed.where(bed.station))
    bed.check("the station stays home", bed.region(bed.owner(bed.station)) == HOME, bed.where(bed.station))
    # SE-3007: the view of a client that respawned in another region goes along like any other.
    # Its node doesn't have the station: the way back is from where the body is.
    bed.place(bed.bound_body(PILOT)[1], x=12, y=8 - 10000)
    back = bed.until(lambda: bed.where()["player"] == HOME, 180)
    bed.check("back at the station the player is home again", back, bed.where(bed.station))
    grids = bed.until(lambda: [g for g in bed.bench.apis[PILOT].list_grids() if g.get("entityId") == bed.station], 30)
    bed.check("the client shows the station", grids, grids)
    character = bed.bench.living_character(PILOT)
    bed.check("the client is still alive", character, character)


def case_dock(bed: Bed) -> None:
    bench = bed.bench
    bed.join_far()
    api = bench.apis[PILOT]
    _enter_nearest_cockpit(bench, api)
    api.set_dampeners(False)  # they would brake the pushed ship
    row = wait_until(lambda: (r := bed.row(PILOT)).get("Carrier") and not r.get("Transit") and r, 120, "the ship")
    ship = row["Carrier"]
    arrived = bed.until(lambda: bed.all_in(FAR, ship), 300)
    bed.check("the player's ship is in the player's region", arrived, bed.where(ship))

    def motion(unit: int) -> dict:
        return bed.node(bed.owner(unit), f"/fast-test-velocity?entity={unit}")

    def push(unit: int, speed: float) -> None:
        """Along the line from the unit to the station, away from it with a negative speed"""
        here, there = motion(unit)["position"], motion(bed.station)["position"]
        far = math.dist(here, there)
        vx, vy, vz = (speed * (b - a) / far for a, b in zip(here, there))
        bed.node(bed.owner(unit), f"/ghost-hit-test-velocity?grid={unit}&vx={vx}&vy={vy}&vz={vz}", "POST")

    def distance(unit: int) -> float:
        return math.dist(motion(unit)["position"], motion(bed.station)["position"])

    at = motion(bed.station)["position"]
    dx, dy, dz = (a - b for a, b in zip(motion(ship)["position"], at))
    bed.node(bed.owner(ship), f"/lifecycle-test-move?grid={ship}&dx={-1200 - dx}&dy={-dy}&dz={-dz}", "POST")
    time.sleep(3)
    before = distance(ship)
    push(ship, 50)
    together = bed.until(lambda: bed.all_in(HOME, ship, bed.station), 60, 0.1)
    push(ship, 0)
    bed.check(
        "the ship flying at the station comes to the station's node, with its pilot",
        together and 40 < distance(ship) < before,
        {"where": bed.where(ship, bed.station), "from": round(before), "distance": round(distance(ship))},
    )
    # Into the contact range before the short dwell of this test is over: outside of it the ship may go home
    push(ship, 30)
    bed.until(lambda: distance(ship) < 80, 60, 0.1)
    push(ship, 10)
    bed.until(lambda: distance(ship) < 40, 60, 0.1)
    push(ship, 0)
    bed.stays("the station and the ship beside it stay home", HOME, bed.station, ship)
    seated = (bench.living_character(PILOT) or {}).get("state")
    bed.check("the pilot is still seated", seated == "sitting", seated)

    # A docked ship is part of the station's unit. The fixture ship has no connector, so another pair shows it.
    node = bed.owner(bed.station)
    pair = bed.node(node, f"/lifecycle-test-pair?x={at[0]}&y={at[1] + 80}&z={at[2]}&lift=0&name=stay-home-pad", "POST")
    connect = f"/lifecycle-test-connect?connector={pair['shipConnector']}"
    docked = bed.until(lambda: bed.node(node, connect, "POST")["connected"], 30)

    def one_unit():
        rows = bed.units()
        found = [rows[u] for u in (pair["station"], pair["ship"]) if u in rows]
        return found[0] if len(found) == 1 and found[0].get("StayHome") else None

    bed.check(
        "docked, station and ship are one unit that stays home",
        docked and bed.until(one_unit, 60),
        {u: bed.units().get(u) for u in (pair["station"], pair["ship"])},
    )
    bed.node(node, f"/rich-test-act?grid={pair['ship']}&action=disconnect", "POST")
    # The magnets of connectors this close hold the two in one group, so the ship lifts off
    bed.node(node, f"/lifecycle-test-move?grid={pair['ship']}&dx=0&dy=10&dz=0", "POST")
    apart = bed.until(
        lambda: len(rows := [bed.units().get(pair[k]) or {} for k in ("station", "ship")]) == 2
        and rows[0].get("StayHome") is True
        and rows[1].get("StayHome") is False,
        60,
    )
    bed.check(
        "undocked, the ship is a unit of its own that may leave",
        apart,
        {u: bed.units().get(u) for u in (pair["station"], pair["ship"])},
    )

    push(ship, -50)
    time.sleep(9)
    push(ship, 0)
    gone = bed.until(lambda: bed.where(ship) == {str(ship): FAR, "player": FAR}, 180)
    bed.check("400 m away the ship goes to its pilot's region", gone, [round(distance(ship)), bed.where(ship)])
    bed.stays("the ship stays there", FAR, ship, seconds=45)
    bed.check("the station stays home", bed.region(bed.owner(bed.station)) == HOME, bed.where(bed.station))
    seated = (bench.living_character(PILOT) or {}).get("state")
    bed.check("the pilot is still seated at home", seated == "sitting", seated)


def case_swap(bed: Bed) -> None:
    bed.play_far()
    bed.respawn("respawn", HOME)
    old = bed.owner(bed.station)
    bed.bench.record("recycle", bed.bench.cluster.nodes_stop("recycle", old, reason="SE-3063: a server swap"))
    regions: list = []

    def moved():
        place = bed.region(bed.owner(bed.station))
        if place and place not in regions:
            regions.append(place)
        now = bed.owner(bed.station)
        return now and now != old and bed.row(PILOT).get("Node") == now and now

    new = bed.until(moved, 600)
    bed.check("the station and the player are on another node", new, [old, new, bed.where(bed.station)])
    bed.check("they were never out of the home region", regions == [HOME], regions)
    bed.stays("both stay on the new node", HOME, bed.station, every=bed.walk)
    bed.check("the client is still in the game", bed.bench.living_character(PILOT), bed.row(PILOT))


def case_restart(bed: Bed) -> None:
    cluster = bed.bench.cluster
    bed.stay_home(False)
    bed.pin(bed.station, bed.active(FAR)[0], "the station on node-2")
    time.sleep(8)
    bed.check("the station is simulated and saved in the far region", bed.region(bed.owner(bed.station)) == FAR)
    bed.check("the cluster stops cleanly", cluster.stop(grace=240))
    cluster.start()
    cluster.wait_ready(serving=True)
    multiregion.start_remote_nodes(cluster, bed.bench.regular_nodes)
    cluster.config.nodes = multiregion.node_specs(cluster, bed.bench.run_root)
    multiregion.install_node_token(cluster)
    bed.bench.record("after-restart", {"row": bed.units().get(bed.station), "hosts": bed.hosts()})
    bed.tune()
    bed.play_far()
    bed.respawn("respawn after the restart", HOME)
    bed.stays("the station and the player stay home", HOME, bed.station, every=bed.walk)


def case_nohome(bed: Bed) -> None:
    cluster, host = bed.bench.cluster, bed.config.main.name
    bed.play_far()
    # No node of its region takes over from the last one, so its units go offline at the end of the drain
    last = bed.active(HOME)[0]
    bed.bench.record("home-off", cluster.nodes_stop("remove", last, timeout=10, reason="SE-3063: no home node"))
    bed.check("no home node serves", bed.until(lambda: not bed.active(HOME), 300), bed.hosts())
    bed.respawn("respawn without a home node", FAR)
    moves = len(bed.moves(bed.station))
    bed.bench.record("home-on", cluster.nodes_set(host, serving=1, reason="SE-3063: a home node again"))
    back = bed.until(lambda: bed.all_in(HOME, bed.station), 600)
    bed.check("a home node is back: the station goes home, the player with it", back, bed.where(bed.station))
    bed.check("it went once", len(bed.moves(bed.station)) == moves + 1, bed.moves(bed.station)[moves:])
    bed.stays("both stay home", HOME, bed.station, every=bed.walk)
    bed.check("the client is still in the game", bed.bench.living_character(PILOT), bed.row(PILOT))


def case_off(bed: Bed) -> None:
    bed.stay_home(False)
    bed.play_far()
    bed.respawn("switched off, a respawn takes the station to the far region", FAR)
    bed.stay_home(True)
    back = bed.until(lambda: bed.all_in(HOME, bed.station), 120)
    bed.check("switched on: the station goes home, the player with it", back, bed.where(bed.station))
    bed.stays("both stay home", HOME, bed.station, every=bed.walk)
    bed.check("the client is still in the game", bed.bench.living_character(PILOT), bed.row(PILOT))


def scenario(case, spares: int = 0):
    def run(bench) -> None:
        ready = multiregion.regions() and os.environ.get("CLUSTER_MR_DELAYED") == "1"
        bench.check("runs on the two-region rig with the delay on", bool(ready), str(multiregion.regions()))
        if not ready:
            return
        bed = Bed(bench)
        # Without a room at the station the player starts in the fixture ship
        bed.start(case is not case_dock, spares)
        case(bed)
        bed.snapshot("done")
        bench.record("timings", bed.timings)
        bench.exercised(station=bed.station, timings=bed.timings)

    run.__name__ = "p2_stayhome_" + case.__name__.removeprefix("case_")
    run.regular_nodes = 2
    run.spare_nodes = spares
    return run


SCENARIOS_STAY_HOME = {
    f"P2-STAYHOME-{name}": (scenario(case, spares), f"SE-3063: {title}", "2")
    for name, case, spares, title in (
        ("RESPAWN", case_respawn, 0, "a far player respawns at a home station: it stays, the player comes to it"),
        ("DOCK", case_dock, 0, "a far player's ship visits a home station: it stays, the ship comes and goes"),
        ("SWAP", case_swap, 1, "the node of a home station is recycled: the station stays in the home region"),
        ("RESTART", case_restart, 0, "a home station saved on a far node loads at home after a restart"),
        ("NOHOME", case_nohome, 0, "without a home node a home station runs far, and goes home once one is back"),
        ("OFF", case_off, 0, "unit.stayHome switches the rule off and on at run time"),
    )
}
