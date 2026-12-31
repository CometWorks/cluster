"""SE-3063: a station that a plugin declares as one of the home region is never taken to another region.

Each case is a row of run_suite.py and needs the multi-region rig with two regions and the delay on:

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-STAYHOME-RESPAWN

node-1 runs on the main host (region ``home``), node-2 on the remote host (region ``far``). The test plugin declares a
grid whose name starts with ``stay-home`` (StayHomeDeclaration.cs). The client joins through the far relay, so its
region is far, and nobody plays from home. The region tier's confirm and dwell are cut to 10 s and 30 s.

  P2-STAYHOME-RESPAWN  the player asks for the station's terminal from node-2 and is told to come closer. It dies and
                       selects the station's medical room on the respawn screen: the button is enabled and, pressed, the
                       player is alive on node-1, within 15 s each. It walks around the station for 70 s: no unit and no
                       player changes the node. 10 km away its body goes to node-2, and back at the station to
                       node-1, where the client shows the station.
  P2-STAYHOME-QUICK    station A on node-1, station B on node-2, both at home, and a clinic in the player's region: the
                       dead player selects several of them quickly, or changes its mind while its session is under way,
                       and respawns. Each time it is alive at the last one selected, with one body and no reconnect.
                       CLUSTER_TEST_QUICK=name,... runs some of the sequences (QUICK below).
  P2-STAYHOME-ROOMS    SE-3104: the same while the node its session leaves is slow or dies, or the selected station moves
                       (ROOMS below). CLUSTER_TEST_ROUNDS=N runs the sequences N times, those that end something once.
  P2-STAYHOME-BASE     SE-3098: the dead player selects the station and 1.5 s later a base in its own region, where one
                       player stands and one sits in a docked ship. Its session comes back from node-1: the base stays
                       on node-2 with everyone. -NEIGHBOR has a grid 40 m from the base, -DWELL a base that the region
                       tier has just moved, and in -RETIRES node-2 retires before the second click, so the base comes
                       to the player. CLUSTER_TEST_BASE_SECONDS (60) is how long they are watched.
  P2-STAYHOME-VISIT    SE-3377: the dead player selects a base of the home region that no plugin declares, where a friend
                       stands: the base stays with the friend and the player comes to it. 0.4.54 brings it to node-2.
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

A build without the rule fails every row but the first half of P2-STAYHOME-OFF: the station goes to node-2. In the
P2-STAYHOME-BASE rows, except -RETIRES, 0.4.42 brings the base to node-1.
"""

from __future__ import annotations

import json
import math
import os
import time

import remote as multiregion
from bench import survival_template
from cluster import wait_until
from rotation_aboard_scenario import node_at
from scenarios_core import _enter_nearest_cockpit, _lines
from scenarios_wa import _session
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
OFF_SECONDS = 5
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
        self.check(
            "one node serves in each region",
            [len(home), len(far)] == [1 + spares, 1],
            [home, far],
        )
        spawned = self.node(
            home[0],
            f"/shadow-test-spawn?x={STATION_X}&y=0&z=0&owner=0&pb=0&antenna=1&medbay={int(medbay)}&name=stay-home-station",
            "POST",
        )
        self.station, self.room = spawned["grid"], spawned["medbay"]
        self.bench.cluster.post(
            f"/registry/units/create?unit={self.station}&node={home[0]}"
        )
        row = self.until(
            lambda: (r := self.units().get(self.station)) and r.get("StayHome") and r,
            30,
        )
        self.check(
            "the station's unit is declared to stay home",
            row,
            self.units().get(self.station),
        )

    def tune(self) -> None:
        self.bench.record("config", self.bench.cluster.handover_config(CONFIG))
        self.bench.cluster.post(f"/balance/cost-model?{COST_MODEL}")

    def join_far(self) -> None:
        self.bench.start_client(
            PILOT, remote_port=24157 + PILOT, gateway=self.far_relay
        )
        self.bench.wait_spawned(PILOT, timeout=420)
        self.bench.ensure_gameplay_focus(PILOT)
        wait_until(
            lambda: self.bound_body(PILOT), 120, "the player's body bound on a node"
        )

    def play_far(self) -> None:
        """The player plays 10 km from everything, on a node of its own region"""
        self.join_far()
        self.place(self.station, y=10000)
        there = self.until(lambda: self.where()["player"] == FAR, 180)
        self.check(
            "the player plays on a node of the far region",
            there,
            self.where(self.station),
        )

    # -- where things are ----------------------------------------------------------------------------------------

    def where(self, *units: int) -> dict:
        """The region of each unit and of the player, None while one is on its way"""
        row = self.row(PILOT)
        places = {str(unit): self.region(self.owner(unit)) for unit in units}
        places["player"] = (
            None
            if row.get("Transit") or row.get("Dead")
            else self.region(row.get("Node"))
        )
        return places

    def all_in(self, region: str, *units: int) -> bool:
        return set(self.where(*units).values()) == {region}

    def moves(self, unit: int) -> list[str]:
        return _lines(self.bench, "gateway", rf"unit {unit} (granted to|with client)")

    def stays(
        self,
        what: str,
        region: str,
        *units: int,
        seconds: float = STAY_SECONDS,
        every=None,
    ) -> None:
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
            seen
            and all(set(places.values()) == {region} for places in seen)
            and after == before,
            {"seen": seen, "moves": after - before},
        )

    # -- the player ----------------------------------------------------------------------------------------------

    def place(self, relative_to: int, x: float = 0, y: float = 0, z: float = 0) -> None:
        here, body = wait_until(
            lambda: self.bound_body(PILOT), 60, "the player's body bound on a node"
        )
        self.node(
            here,
            f"/test-position?entity={body}&relativeTo={relative_to}&x={x}&y={y}&z={z}",
            "POST",
        )

    def points(self, *rooms: int) -> list[str]:
        """The names of the medical rooms on the respawn screen, once the World Authority lists them all"""

        def listed():
            points = _points(self.bench, "wa-1").get("points") or []
            names = {
                p.get("RespawnEntityId"): p["Name"] for p in points if p.get("Working")
            }
            return all(room in names for room in rooms) and [
                names[room] for room in rooms
            ]

        return wait_until(listed, 60, "the World Authority lists the rooms")

    def die(self) -> tuple[str, int]:
        here, body = wait_until(
            lambda: self.bound_body(PILOT), 60, "the player's body bound on a node"
        )
        self.node(here, f"/respawn-test-kill?userId={PILOT}", "POST")
        wait_until(
            lambda: self.row(PILOT).get("Dead") or not self.character(here, PILOT),
            30,
            "the player is dead",
        )
        return self.row(PILOT).get("Node") or here, body

    def respawn(self, what: str, region: str) -> None:
        """The player dies, selects the station's medical room on the respawn screen and presses Respawn. The game
        enables the button once its client has the room."""
        here, body = self.die()
        (name,) = self.points(self.room)
        api = self.bench.apis[PILOT]
        screen = _medical_click(self.bench, api, name)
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
            {
                "seconds": waited,
                "state": _try(api.get_respawn_state),
                "where": self.where(self.station),
            },
        )
        api.control_click(text="Respawn", screen=screen)
        asked = time.monotonic()
        alive = self.until(
            lambda: (b := self.bound_body(PILOT)) and b[1] != body and b, 120, 0.25
        )
        seconds = time.monotonic() - asked
        self.bench.record(
            f"respawn-{len(self.timings)}",
            {"seconds": seconds, "from": here, "body": alive},
        )
        self.timings[f"respawn{len(self.timings)}.s"] = round(seconds, 1)
        self.check(
            f"{what}: alive at the station within {ALIVE_SECONDS} s",
            alive and seconds <= ALIVE_SECONDS,
            {"seconds": round(seconds, 1), "from": here, "to": alive},
        )
        settled = self.until(lambda: self.all_in(region, self.station), 30)
        self.check(
            f"{what}: the station and the player are in {region}",
            settled,
            self.where(self.station),
        )

    def walk(self) -> None:
        """A place 12 m around the station's center, another one each call"""
        turn = time.monotonic() / 10
        self.place(self.station, 12 * math.cos(turn), 8, 12 * math.sin(turn))


def case_respawn(bed: Bed) -> None:
    bed.play_far()
    # The station's antenna is in every node's list within a few seconds
    api, seen = bed.bench.apis[PILOT], []

    def told():
        bed.node(
            bed.row(PILOT)["Node"],
            f"/stay-home-demand?userId={PILOT}&grid={bed.station}",
            "POST",
        )
        time.sleep(3)
        seen[:] = [
            n.get("text")
            for n in api.get_hud_notifications().get("notifications") or []
        ]
        return any(
            "runs on another server. Come closer" in (text or "") for text in seen
        )

    bed.check(
        "a terminal request from the far region is told to come closer",
        bed.until(told, 60, 10),
        seen[-5:],
    )
    bed.check(
        "the station stays home",
        bed.region(bed.owner(bed.station)) == HOME,
        bed.where(bed.station),
    )
    bed.respawn("respawn", HOME)
    bed.stays(
        "the station and the player who walks around it stay home",
        HOME,
        bed.station,
        every=bed.walk,
    )
    character = bed.bench.living_character(PILOT)
    bed.check("the client is alive at the station", character, character)
    bed.place(bed.station, y=10000)
    left = bed.until(lambda: bed.where()["player"] == FAR, 180)
    bed.check(
        "10 km away the player goes to its own region", left, bed.where(bed.station)
    )
    bed.check(
        "the station stays home",
        bed.region(bed.owner(bed.station)) == HOME,
        bed.where(bed.station),
    )
    # SE-3007: the view of a client that respawned in another region goes along like any other.
    # Its node doesn't have the station: the way back is from where the body is.
    bed.place(bed.bound_body(PILOT)[1], x=12, y=8 - 10000)
    back = bed.until(lambda: bed.where()["player"] == HOME, 180)
    bed.check(
        "back at the station the player is home again", back, bed.where(bed.station)
    )
    grids = bed.until(
        lambda: [
            g
            for g in bed.bench.apis[PILOT].list_grids()
            if g.get("entityId") == bed.station
        ],
        30,
    )
    bed.check("the client shows the station", grids, grids)
    character = bed.bench.living_character(PILOT)
    bed.check("the client is still alive", character, character)


# What a dead player does on the respawn screen: a station to select, seconds to wait, "ready" for an enabled button, or
# "press" for the Respawn button, enabled or not. Each sequence ends with waiting for the button and pressing it. The
# game asks for a room 0.5 s after its selection.
QUICK = {
    "three": ["a", 0.5, "clinic", 0.5, "b"],
    "three-slow": ["a", 1.0, "clinic", 1.0, "b"],
    "back-early": ["a", 0.7, "clinic"],
    "back-under-way": ["a", 1.0, "clinic"],
    "back-late": ["a", 1.6, "clinic"],
    "back-after": ["a", "ready", "clinic"],
    "linger": ["a", 1.0, "clinic", 12.0],
    "again": ["a", 0.8, "clinic", 0.8, "a"],
    "to-and-fro": ["a", 1.0, "b", 1.0, "a"],
    "press-early": ["b", "ready", "a", "press"],
    "press-under-way": ["a", 1.0, "press"],
    "fast": ["a", 0.6, "b", 0.6, "a"],
    # The same room a second time within the 10 s in which the node drops a repeated request
    "undecided": ["a", 1.0, "b", 1.0, "a", 1.0, "b"],
    "pod-back": ["pod", 1.0, "a"],
    "pod-late": ["a", "ready", "pod"],
    "pod-early": ["a", 1.0, "pod"],
}
# From then on the game respawns the player at its own pod without a respawn screen, so a run has one of them, the last
LAST = ("pod-late", "pod-early")
# SE-3104: a node that is slow, or dies, just as the session leaves it. "a2" is a third station, on station A's node.
# A dict is a fault of the node the player's session is on (RespawnFaultRoutes), "home" goes there alive and dies,
# "moves" has the selected station change its node. "stays" watches the button that long at the end, after "ready".
ROOMS = {
    # The old node still serves the player when the second station on it is selected
    "same-node": ["a", "ready", {"beforeMs": 1500}, "clinic", 0.8, "a2"],
    "same-node-back": [
        "a",
        "ready",
        {"beforeMs": 1500},
        "clinic",
        0.8,
        "a",
        {"stays": 14},
    ],
    # The client gets the removals so late that it still has the station selected last, and asks for nothing
    "slow-node": ["a", "ready", {"stallMs": 1500}, "clinic", 0.8, "a", {"stays": 14}],
    # The button is on for a moment more, and is pressed while the node lets the player go
    "pressed-early": ["a", "ready", {"stallMs": 1500}, "clinic", 0.8, "a"],
    # Another station, and Respawn at once: the screen hasn't named it yet
    "pressed-other": ["b", "ready", "a", "press"],
    "slow-late": ["a", "ready", {"afterMs": 1500}, "clinic", 0.8, "b"],
    # The station the player has just left is kept on its client for flip.keepViewSeconds only
    "early-death": ["home", "a", {"stays": 14}],
    # The same with another station right after it, and with a second death right after the respawn
    "early-other": ["home", "a", 0.8, "b"],
    "early-twice": ["home", "a", "ready", "dies"],
    "station-moves": ["a", "ready", "moves", {"stays": 14}],
    # A selected station the player may not use any more, or that is gone: nobody asks for it on and on
    "station-refused": ["a2", "ready", "refused", "quiet", "b"],
    "station-gone": ["a2", "ready", "gone", "quiet", "b"],
    # The old node takes the last selection with it. It is gone then: one of these, as the last
    "node-dies": ["a", "ready", {"afterMs": 1500, "dies": "true"}, "clinic", 0.8, "b"],
    # The same with a station that the client still has, so that its screen doesn't ask for the room
    "node-dies-near": ["home", {"afterMs": 1500, "dies": "true"}, "clinic", 0.8, "a"],
}
NODE_DIES = ("node-dies", "node-dies-near")
ROOMS_ONCE = ("station-refused", "station-gone", "node-dies")
ON_REQUEST = (LAST[0], "node-dies-near")


def case_rooms(bed: Bed) -> None:
    case_quick(bed, ROOMS)


def case_quick(bed: Bed, sequences: dict = QUICK) -> None:
    bench = bed.bench
    home, far = bed.active(HOME), bed.active(FAR)
    grids, rooms = {"a": bed.station}, {"a": bed.room}
    others = [
        ("b", home[1], 3000, "stay-home-other"),
        ("clinic", far[0], 10000, "far-clinic"),
    ]
    if sequences is ROOMS:
        others.append(("a2", home[0], -6000, "stay-home-second"))
    for key, node, y, name in others:
        path = f"/shadow-test-spawn?x={STATION_X}&y={y}&z=0&owner=0&pb=0&medbay=1&name={name}"
        spawned = bed.node(node, path, "POST")
        grids[key], rooms[key] = spawned["grid"], spawned["medbay"]
        bench.cluster.post(f"/registry/units/create?unit={grids[key]}&node={node}")
    at_home = [HOME if key != "clinic" else FAR for key in grids]
    placed = bed.until(
        lambda: [bed.owner(grids[k]) for k in grids]
        == [home[0], home[1], far[0], home[0]][: len(grids)],
        30,
    )
    bed.check(
        "station A, station B and the clinic are on a node each",
        placed,
        {k: bed.owner(grids[k]) for k in grids},
    )
    bed.join_far()
    api = bench.apis[PILOT]
    names = dict(zip(rooms, bed.points(*rooms.values())), pod="Space Pod")
    chosen = [n for n in os.environ.get("CLUSTER_TEST_QUICK", "").split(",") if n]
    if not chosen:
        chosen = [n for n in sequences if n not in (*ON_REQUEST, *ROOMS_ONCE)] * int(
            os.environ.get("CLUSTER_TEST_ROUNDS", "1")
        )
        chosen += [n for n in ROOMS_ONCE if n in sequences]

    if any(label in (*LAST, *NODE_DIES) for label in chosen[:-1]):
        raise ValueError(f"only the last sequence can be one of {LAST} or {NODE_DIES}")

    def state() -> dict:
        found = _try(api.get_respawn_state)
        return found if isinstance(found, dict) else {}

    def ready():
        return state().get("respawnButtonEnabled") is True

    def connected():
        return (_session(bench, PILOT) or {}).get("connectedAt")

    def bodies() -> dict:
        found = {
            n: _try(bed.node, n, f"/respawn-test-player?userId={PILOT}") or {}
            for n in home + far
        }
        return {
            n: p["character"]
            for n, p in found.items()
            if p.get("character") and p.get("dead") is not True
        }

    def go(height: float) -> None:
        """60 m beside the stations' line. The node the player is on need not have any of the three."""
        here, living = wait_until(
            lambda: bed.bound_body(PILOT), 60, "the player's body bound on a node"
        )
        x, y, z = bed.node(here, f"/fast-test-velocity?entity={living}")["position"]
        bed.place(living, STATION_X + 60 - x, height - y, -z)

    def arm(fault: dict) -> None:
        here = node_at(bench, (_session(bench, PILOT) or {}).get("backend"))
        bed.node(
            here,
            "/debug/respawn-fault?" + "&".join(f"{k}={v}" for k, v in fault.items()),
            "POST",
        )

    def requests() -> dict[str, int]:
        """What the serving nodes were asked for, and how often they summoned a unit for a respawn."""
        counts: dict[str, int] = {}
        for node in [*bed.active(HOME), *bed.active(FAR)]:
            answer = _try(bed.node, node, "/debug/room-requests") or {}
            for key, n in (answer.get("outcomes") or {}).items():
                counts[key] = counts.get(key, 0) + n
            text = (bench.run_root / f"{node}.log").read_text(errors="replace")
            counts["summons"] = counts.get("summons", 0) + text.count(
                "respawn summons unit"
            )
        return counts

    for label in chosen:
        steps = sequences[label]
        target = [step for step in steps if isinstance(step, str) and step in names][-1]
        stays = max(
            [step.get("stays", 0) for step in steps if isinstance(step, dict)],
            default=0,
        )
        # Away from everything, so its body goes to the far region. Then beside the clinic there, which its client has
        # therefore. A body beside a unit doesn't change the region without it.
        go(20000)
        bed.until(lambda: bed.where()["player"] == FAR, 180)
        if bed.owner(grids["clinic"]) != far[0]:
            bed.pin(grids["clinic"], far[0], "the clinic on the far node")
        go(10000)
        time.sleep(5)
        for key in ("a", "a2"):
            if key in grids and bed.owner(grids[key]) != home[0]:
                bed.pin(grids[key], home[0], f"station {key} on its node")
        settled = bed.until(
            lambda: list(bed.where(*grids.values()).values()) == [*at_home, FAR], 60
        )
        bed.check(
            f"{label}: the player is by the clinic in the far region",
            settled,
            bed.where(*grids.values()),
        )
        before = connected()
        if steps[0] == "home":
            # Beside station A, and then its body alone goes to station B's node. Its client has station A still.
            steps = steps[1:]
            bed.place(bed.bound_body(PILOT)[1], y=-10000)
            bed.until(lambda: bed.row(PILOT).get("Node") == home[0], 180)
            time.sleep(8)
            # Placement would send the station after the player, who stands and dies beside it
            bench.cluster.post(f"/registry/units/pin?unit={grids['a']}&node={home[0]}")
            follow = f"client={PILOT}&source={home[0]}&target={home[1]}&unit=0&grant=-1"
            bench.cluster.post(f"/registry/character-units/follow?{follow}")
            moved = bed.until(
                lambda: node_at(bench, (_session(bench, PILOT) or {}).get("backend"))
                == home[1]
                and (bed.bound_body(PILOT) or [None])[0] == home[1],
                60,
                0.05,
            )
            bed.check(
                f"{label}: the player has just come to station B's node",
                moved,
                bed.row(PILOT).get("Node"),
            )
        if isinstance(steps[0], dict):
            arm(steps[0])
            steps = steps[1:]
        _, body = bed.die()
        screen = _medical_click(bench, api, names[steps[0]])
        took = []
        for step in steps[1:]:
            at = time.monotonic()
            if isinstance(step, dict):
                if "stays" not in step:
                    arm(step)
                continue
            if step == "moves":
                bed.pin(grids[target], home[1], f"station {target} on another node")
            elif step == "refused":
                owner = bed.node(
                    home[0], f"/debug/respawn-owner?grid={grids['a2']}", "POST"
                )["owner"]
            elif step == "gone":
                bed.node(
                    home[0], f"/lifecycle-test-close?grid={grids.pop('a2')}", "POST"
                )
                at_home.pop()
            elif step == "quiet":
                time.sleep(5)
                first = requests()
                time.sleep(30)
                more = {
                    key: n - first.get(key, 0)
                    for key, n in requests().items()
                    if n != first.get(key, 0)
                }
                # The screen drops the station from its list and selects another one, once
                again = max(
                    more.get("room-again", 0),
                    more.get("room-named", 0),
                    more.get("summons", 0),
                )
                bed.check(
                    f"{label}: nobody asks for the station again and again",
                    again <= 2,
                    more,
                )
                if label == "station-refused":
                    bed.node(
                        home[0],
                        f"/debug/respawn-owner?grid={grids['a2']}&owner={owner}",
                        "POST",
                    )
            elif step in names:
                api.control_click(text=names[step], screen=screen)
            elif step == "ready":
                time.sleep(0.6)
                bed.until(ready, 60, 0.05)
            elif step == "press":
                api.control_click(text="Respawn", screen=screen)
            elif step == "dies":
                # Right after the respawn: this death needs a screen of its own
                api.control_click(text="Respawn", screen=screen)
                wait_until(
                    lambda: (bed.bound_body(PILOT) or [0, body])[1] != body,
                    60,
                    "the player is alive",
                    0.05,
                )
                _, body = bed.die()
                screen = _medical_click(bench, api, names[target])
            else:
                time.sleep(step)
            took.append([step, round(time.monotonic() - at, 2)])
        asked = time.monotonic()

        def done():
            found = bed.bound_body(PILOT)
            return found and found[1] != body and found

        time.sleep(0.6)  # the button is enabled until the game asks for the room
        enabled = bed.until(lambda: done() or ready(), 60, 0.05)
        waited = round(time.monotonic() - asked, 1)
        shown = state()
        bed.check(
            f"{label}: the respawn button is enabled within {BUTTON_SECONDS} s",
            enabled and waited <= BUTTON_SECONDS,
            {
                "seconds": waited,
                "steps": took,
                "where": bed.where(*grids.values()),
                "node": bed.row(PILOT).get("Node"),
            },
        )
        if stays:
            end, on = time.monotonic() + stays, []
            while time.monotonic() < end:
                on.append(ready())
                time.sleep(0.2)
            off = round(0.2 * on.count(False), 1)
            # A station that leaves the client's node takes the player along, and the button is off meanwhile: about a
            # second, or up to 4 when the node had summoned the same station less than 5 s before (UnitRespawns.Summon).
            bed.check(
                f"{label}: the respawn button is on after {stays} s, and was off for at most {OFF_SECONDS} s",
                bed.until(ready, OFF_SECONDS, 0.2) and off <= OFF_SECONDS,
                {"off": off},
            )
        screens = [
            s.get("type") for s in _try(api.list_screens) or [] if isinstance(s, dict)
        ]
        if sequences is ROOMS:
            opened = screens.count("MyGuiScreenMedicals")
            bed.check(
                f"{label}: one respawn screen",
                opened == 1 or opened == 0 and done(),
                opened,
            )
        if not done():
            _try(api.control_click, text="Respawn", screen=screen)
        alive = bed.until(done, 60, 0.25)
        seconds = round(time.monotonic() - asked, 1)

        def there():
            carrier = bed.row(PILOT).get("Carrier")
            return carrier and (
                carrier == grids[target]
                if target in grids
                else carrier not in grids.values()
            )

        at_target = bed.until(there, 15)
        row = bed.row(PILOT)
        bed.check(
            f"{label}: alive at the last one selected, {target}",
            alive and at_target,
            {
                "seconds": seconds,
                "alive": alive,
                "carrier": row.get("Carrier"),
                "target": grids.get(target),
                "node": row.get("Node"),
            },
        )
        if not alive:
            bed.snapshot(f"stuck-{label}")
            bench.record(f"stuck-{label}-screen", shown)
            # What a player can do about it: another room, and this one again
            other = next(k for k in ("b", "a") if k != target)
            for key in (other, target):
                _try(api.control_click, text=names[key], screen=screen)
                time.sleep(12)
            helped = bed.until(ready, 30)
            _try(api.control_click, text="Respawn", screen=screen)
            helped = bed.until(done, 60) and helped
            bench.record(
                f"stuck-{label}-selected-again",
                {"helped": bool(helped), "row": bed.row(PILOT)},
            )
            if not bed.bound_body(PILOT):
                raise RuntimeError(f"{label}: the player can't respawn any more")
        time.sleep(2)
        screens = [
            s.get("type") for s in _try(api.list_screens) or [] if isinstance(s, dict)
        ]
        bed.check(
            f"{label}: one body, no respawn screen, no reconnect",
            len(found := bodies()) == 1
            and "MyGuiScreenMedicals" not in screens
            and connected() == before,
            {"bodies": found, "screens": screens, "connected": [before, connected()]},
        )
        homes = [bed.owner(grids["a"]), bed.owner(grids["b"])]
        if sequences[label][0] == "home":
            bench.cluster.post(f"/registry/units/pin?unit={grids['a']}&node=")
        elif label not in ("station-moves", *NODE_DIES):
            bed.check(
                f"{label}: both stations are where they were", homes == home[:2], homes
            )


def case_base(bed: Bed, also: str = "ship") -> None:
    """The dead player selects the home station and then a base in its own region, where another player stands.
    `also`: "ship" seats a third player in a ship docked to the base, "neighbor" puts a grid within
    unit.respawnNeighborMeters of it, "dwell" has the region tier move the base just before, so it would not bring it
    back for RegionMinDwellSeconds, and "retires" has the base's node retire at the click.
    """
    bench, stander, rider = bed.bench, 2, 3
    others = {"stander": stander, **({"rider": rider} if also == "ship" else {})}
    home, far = bed.active(HOME)[0], bed.active(FAR)[0]
    # The player first: a body beside a unit doesn't change the region without it
    bed.play_far()
    pair = bed.node(
        far,
        f"/lifecycle-test-pair?x={STATION_X}&y=15000&z=0&lift=0&medbay=1&name=far-base",
        "POST",
    )
    connect = f"/lifecycle-test-connect?connector={pair['shipConnector']}"
    docked = bed.until(lambda: bed.node(far, connect, "POST")["connected"], 30)

    def one_unit():
        found = [u for u in (pair["station"], pair["ship"]) if u in bed.units()]
        return found[0] if len(found) == 1 else None

    base = bed.until(one_unit, 60)
    bed.check(
        "the base and the ship docked to it are one unit",
        docked and base,
        {"pair": pair, "unit": base},
    )
    units = {"base": base}
    if also == "neighbor":
        path = f"/shadow-test-spawn?x={STATION_X}&y=14960&z=0&owner=0&pb=0&name=far-neighbor"
        units["neighbor"] = bed.node(far, path, "POST")["grid"]
        bench.cluster.post(
            f"/registry/units/create?unit={units['neighbor']}&node={far}"
        )
    station_name, base_name = bed.points(bed.room, pair["medbay"])

    def kill(client):
        here, body = wait_until(
            lambda: bed.bound_body(client),
            60,
            f"client {client}'s body bound on a node",
        )
        bed.node(here, f"/respawn-test-kill?userId={client}", "POST")
        wait_until(
            lambda: bed.row(client).get("Dead") or not bed.character(here, client),
            30,
            "the player is dead",
        )
        return body

    def respawn(client, body, screen, stays=0):
        """Presses Respawn once it is enabled, and has stayed so for `stays` s; the seconds until then and the new body"""
        api, at = bench.apis[client], time.monotonic()

        def ready():
            state = _try(api.get_respawn_state)
            return isinstance(state, dict) and state.get("respawnButtonEnabled") is True

        # The button of the last selection stays enabled until the screen asks for the new one
        time.sleep(0.6)
        bed.until(ready, 60, 0.1)
        waited = round(time.monotonic() - at, 1)
        if stays:
            off = _try(
                wait_until,
                lambda: not ready(),
                stays,
                "the button goes off",
                interval=0.1,
            )
            bed.check(f"the respawn button stays enabled for {stays} s", not off)
        api.control_click(text="Respawn", screen=screen)
        return waited, bed.until(
            lambda: (b := bed.bound_body(client)) and b[1] != body and b, 60, 0.1
        )

    for client in others.values():
        bench.start_client(client, remote_port=24157 + client, gateway=bed.far_relay)
    for client in others.values():
        bench.wait_spawned(client, timeout=420)
        for _ in range(4):
            # The game may respawn it at its nearest room by itself first
            body = kill(client)
            if screen := _try(
                lambda: _medical_click(bench, bench.apis[client], base_name)
            ):
                respawn(client, body, screen)
            if bed.until(lambda: bed.row(client).get("Carrier") == base, 20):
                break
            time.sleep(12)
    if bed.owner(bed.station) != home:
        bed.pin(bed.station, home, "the station at home")
    for unit in units.values():
        if bed.owner(unit) != far:
            bed.pin(unit, far, f"unit {unit} in the far region")
    if also == "ship":
        _, body = wait_until(
            lambda: (b := bed.bound_body(rider)) and b[0] == far and b,
            60,
            "the rider at the base",
        )
        bed.node(
            far, f"/rich-test-act?grid={pair['ship']}&action=seat&target={body}", "POST"
        )

    def seated():
        return (bench.living_character(rider) or {}).get("state") == "sitting"

    def places():
        found = {name: bed.region(bed.owner(unit)) for name, unit in units.items()}
        for name, client in {"player": PILOT, **others}.items():
            row = bed.row(client)
            found[name] = str(bed.region(row.get("Node"))) + (
                "" if row.get("Carrier") == base else ", not aboard"
            )
        return found

    def settled():
        now = places()
        return {now.pop("player")} == {f"{FAR}, not aboard"} and set(now.values()) == {
            FAR
        }

    if also == "dwell":
        moves = rf"Region move: unit {base} "
        time.sleep(35)  # the short dwell of the setup's own moves
        before = len(_lines(bench, "gateway", moves))
        bed.pin(base, home, "the base at home")
        moved = bed.until(lambda: len(_lines(bench, "gateway", moves)) > before, 240)
        bed.check(
            "the region tier has just moved the base",
            moved,
            _lines(bench, "gateway", moves)[-2:],
        )
    ready = bed.until(lambda: settled() and (also != "ship" or seated()), 240)
    bed.check(
        "all are in the far region, the player away from the base", ready, places()
    )
    bench.cluster.post(
        "/balance/cost-model?RegionConfirmSeconds=120&RegionMinDwellSeconds=600"
    )
    bench.cluster.handover_config({"unit.summonSeconds": "90"})
    clients = (PILOT, *others.values())
    sessions = {c: (_session(bench, c) or {}).get("connectedAt") for c in clients}

    api = bench.apis[PILOT]
    body = kill(PILOT)
    screen = _medical_click(bench, api, station_name)
    time.sleep(1.5)
    if also == "retires":
        bench.record(
            "far-off",
            bench.cluster.nodes_stop(
                "remove", far, reason="SE-3098: retires at the click"
            ),
        )
        retires = bed.until(
            lambda: _lines(bench, "gateway", f"retiring node {far}"), 30, 0.1
        )
        bed.check("the base's node retires", retires, retires)
    clicked = time.monotonic()
    api.control_click(text=base_name, screen=screen)
    # A base that comes here can be built twice, and the client had the first copy only for a moment (SE-3098)
    waited, alive = respawn(PILOT, body, screen, stays=12 if also == "retires" else 0)
    seconds = round(time.monotonic() - clicked, 1)
    bed.timings["button.s"], bed.timings["alive.s"] = waited, seconds
    bed.check(
        f"the respawn button is enabled within {BUTTON_SECONDS} s and the player is alive at the base",
        alive
        and waited <= BUTTON_SECONDS
        and bed.until(lambda: "not" not in places()["player"], 10),
        {"button": waited, "alive": alive, "seconds": seconds, "where": places()},
    )
    timeline, limit = [], float(os.environ.get("CLUSTER_TEST_BASE_SECONDS", "60"))
    while (at := time.monotonic() - clicked) < limit:
        now = places()
        if not timeline or timeline[-1][1] != now:
            timeline.append([round(at, 1), now])
        time.sleep(0.5)
    bench.record("base-timeline", timeline)
    print("  timeline", json.dumps(timeline), flush=True)
    if also == "retires":
        together = set(timeline[-1][1].values()) == {HOME}
        bed.check(
            "the base, the player and the one who stood there are together on the other node",
            together,
            timeline,
        )
    else:
        kept = all(
            value == FAR
            for _, now in timeline
            for name, value in now.items()
            if name != "player"
        )
        bed.check(
            "nothing left the far region: " + ", ".join([*units, *others]),
            kept,
            timeline,
        )
        bed.check(
            "the player is there too", timeline[-1][1]["player"] == FAR, timeline[-1]
        )
    after = {c: (_session(bench, c) or {}).get("connectedAt") for c in clients}
    bed.check(
        "nobody reconnected",
        sessions == after and all(after.values()),
        [sessions, after],
    )
    found = [
        _try(bed.node, n, f"/respawn-test-player?userId={PILOT}") or {}
        for n in bed.active(HOME) + bed.active(FAR)
    ]
    bodies = [
        p["character"]
        for p in found
        if p.get("character") and p.get("dead") is not True
    ]
    bed.check("the player has one body", len(bodies) == 1, found)
    if also == "ship":
        bed.check("the rider is still seated", seated(), bed.row(rider))


def case_visit(bed: Bed) -> None:
    """SE-3377: the dead player of the far region selects a base of the home region where a friend stands."""
    bench, friend = bed.bench, 2
    home = bed.active(HOME)[0]
    bed.play_far()
    # An undeclared base: only the friend aboard keeps it.
    spawned = bed.node(
        home,
        f"/shadow-test-spawn?x={STATION_X}&y=15000&z=0&owner=0&pb=0&antenna=1&medbay=1&name=friends-base",
        "POST",
    )
    base, bed.room = spawned["grid"], spawned["medbay"]
    bench.cluster.post(f"/registry/units/create?unit={base}&node={home}")
    bed.station = base
    (name,) = bed.points(bed.room)
    bench.start_client(friend, remote_port=24157 + friend)
    bench.wait_spawned(friend, timeout=420)
    for _ in range(4):
        # The game may respawn it at its nearest room by itself first
        here, _ = wait_until(lambda: bed.bound_body(friend), 60, "the friend's body")
        bed.node(here, f"/respawn-test-kill?userId={friend}", "POST")
        screen = _try(lambda: _medical_click(bench, bench.apis[friend], name))
        if screen:
            time.sleep(3)
            bench.apis[friend].control_click(text="Respawn", screen=screen)
        if bed.until(lambda: bed.row(friend).get("Carrier") == base, 30):
            break
    aboard = lambda: (  # noqa: E731
        bed.row(friend).get("Carrier") == base
        and bed.region(bed.row(friend).get("Node")) == HOME
    )
    bed.check("the friend stands on the base at home", aboard(), bed.row(friend))
    time.sleep(12)  # past the summons of the friend's own respawn
    since = (_session(bench, friend) or {}).get("connectedAt")
    grants = lambda: _lines(bench, "gateway", rf"unit {base} granted to")  # noqa: E731
    before = len(grants())
    bed.respawn("the player selects the friend's base", HOME)
    bed.stays("the base stays with both", HOME, base, seconds=20)
    bed.check(
        "the base was never granted to another node",
        len(grants()) == before,
        grants()[-3:],
    )
    bed.check("the friend is still aboard", aboard(), bed.row(friend))
    bed.check(
        "the friend didn't reconnect",
        since and since == (_session(bench, friend) or {}).get("connectedAt"),
    )


def case_neighbor(bed: Bed) -> None:
    case_base(bed, "neighbor")


def case_dwell(bed: Bed) -> None:
    case_base(bed, "dwell")


def case_retires(bed: Bed) -> None:
    case_base(bed, "retires")


def case_dock(bed: Bed) -> None:
    bench = bed.bench
    bed.join_far()
    api = bench.apis[PILOT]
    _enter_nearest_cockpit(bench, api)
    api.set_dampeners(False)  # they would brake the pushed ship
    row = wait_until(
        lambda: (r := bed.row(PILOT)).get("Carrier") and not r.get("Transit") and r,
        120,
        "the ship",
    )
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
        bed.node(
            bed.owner(unit),
            f"/ghost-hit-test-velocity?grid={unit}&vx={vx}&vy={vy}&vz={vz}",
            "POST",
        )

    def distance(unit: int) -> float:
        return math.dist(motion(unit)["position"], motion(bed.station)["position"])

    at = motion(bed.station)["position"]
    dx, dy, dz = (a - b for a, b in zip(motion(ship)["position"], at))
    bed.node(
        bed.owner(ship),
        f"/lifecycle-test-move?grid={ship}&dx={-1200 - dx}&dy={-dy}&dz={-dz}",
        "POST",
    )
    time.sleep(3)
    before = distance(ship)
    push(ship, 50)
    together = bed.until(lambda: bed.all_in(HOME, ship, bed.station), 60, 0.1)
    push(ship, 0)
    bed.check(
        "the ship flying at the station comes to the station's node, with its pilot",
        together and 40 < distance(ship) < before,
        {
            "where": bed.where(ship, bed.station),
            "from": round(before),
            "distance": round(distance(ship)),
        },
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
    pair = bed.node(
        node,
        f"/lifecycle-test-pair?x={at[0]}&y={at[1] + 80}&z={at[2]}&lift=0&name=stay-home-pad",
        "POST",
    )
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
        lambda: len(
            rows := [bed.units().get(pair[k]) or {} for k in ("station", "ship")]
        )
        == 2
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
    bed.check(
        "400 m away the ship goes to its pilot's region",
        gone,
        [round(distance(ship)), bed.where(ship)],
    )
    bed.stays("the ship stays there", FAR, ship, seconds=45)
    bed.check(
        "the station stays home",
        bed.region(bed.owner(bed.station)) == HOME,
        bed.where(bed.station),
    )
    seated = (bench.living_character(PILOT) or {}).get("state")
    bed.check("the pilot is still seated at home", seated == "sitting", seated)


def case_swap(bed: Bed) -> None:
    bed.play_far()
    bed.respawn("respawn", HOME)
    old = bed.owner(bed.station)
    bed.bench.record(
        "recycle",
        bed.bench.cluster.nodes_stop("recycle", old, reason="SE-3063: a server swap"),
    )
    regions: list = []

    def moved():
        place = bed.region(bed.owner(bed.station))
        if place and place not in regions:
            regions.append(place)
        now = bed.owner(bed.station)
        return now and now != old and bed.row(PILOT).get("Node") == now and now

    new = bed.until(moved, 600)
    bed.check(
        "the station and the player are on another node",
        new,
        [old, new, bed.where(bed.station)],
    )
    bed.check("they were never out of the home region", regions == [HOME], regions)
    bed.stays("both stay on the new node", HOME, bed.station, every=bed.walk)
    bed.check(
        "the client is still in the game",
        bed.bench.living_character(PILOT),
        bed.row(PILOT),
    )


def case_restart(bed: Bed) -> None:
    cluster = bed.bench.cluster
    bed.stay_home(False)
    bed.pin(bed.station, bed.active(FAR)[0], "the station on node-2")
    time.sleep(8)
    bed.check(
        "the station is simulated and saved in the far region",
        bed.region(bed.owner(bed.station)) == FAR,
    )
    bed.check("the cluster stops cleanly", cluster.stop(grace=240))
    cluster.start()
    cluster.wait_ready(serving=True)
    multiregion.start_remote_nodes(cluster, bed.bench.regular_nodes)
    cluster.config.nodes = multiregion.node_specs(cluster, bed.bench.run_root)
    multiregion.install_node_token(cluster)
    bed.bench.record(
        "after-restart", {"row": bed.units().get(bed.station), "hosts": bed.hosts()}
    )
    bed.tune()
    bed.play_far()
    bed.respawn("respawn after the restart", HOME)
    bed.stays("the station and the player stay home", HOME, bed.station, every=bed.walk)


def case_nohome(bed: Bed) -> None:
    cluster, host = bed.bench.cluster, bed.config.main.name
    bed.play_far()
    # No node of its region takes over from the last one, so its units go offline at the end of the drain
    last = bed.active(HOME)[0]
    bed.bench.record(
        "home-off",
        cluster.nodes_stop("remove", last, timeout=10, reason="SE-3063: no home node"),
    )
    bed.check(
        "no home node serves", bed.until(lambda: not bed.active(HOME), 300), bed.hosts()
    )
    bed.respawn("respawn without a home node", FAR)
    moves = len(bed.moves(bed.station))
    bed.bench.record(
        "home-on",
        cluster.nodes_set(host, serving=1, reason="SE-3063: a home node again"),
    )
    back = bed.until(lambda: bed.all_in(HOME, bed.station), 600)
    bed.check(
        "a home node is back: the station goes home, the player with it",
        back,
        bed.where(bed.station),
    )
    bed.check(
        "it went once",
        len(bed.moves(bed.station)) == moves + 1,
        bed.moves(bed.station)[moves:],
    )
    bed.stays("both stay home", HOME, bed.station, every=bed.walk)
    bed.check(
        "the client is still in the game",
        bed.bench.living_character(PILOT),
        bed.row(PILOT),
    )


def case_off(bed: Bed) -> None:
    bed.stay_home(False)
    bed.play_far()
    bed.respawn("switched off, a respawn takes the station to the far region", FAR)
    bed.stay_home(True)
    back = bed.until(lambda: bed.all_in(HOME, bed.station), 120)
    bed.check(
        "switched on: the station goes home, the player with it",
        back,
        bed.where(bed.station),
    )
    bed.stays("both stay home", HOME, bed.station, every=bed.walk)
    bed.check(
        "the client is still in the game",
        bed.bench.living_character(PILOT),
        bed.row(PILOT),
    )


def scenario(case, spares: int = 0, nodes: int = 2):
    def run(bench) -> None:
        ready = multiregion.regions() and os.environ.get("CLUSTER_MR_DELAYED") == "1"
        bench.check(
            "runs on the two-region rig with the delay on",
            bool(ready),
            str(multiregion.regions()),
        )
        if not ready:
            return
        if case in (case_quick, case_rooms):
            # The respawn screen lists no pods in Creative
            bench.cluster.config.world_template = survival_template(bench)
        bed = Bed(bench)
        # Without a room at the station the player starts in the fixture ship
        bed.start(case is not case_dock, spares + nodes - 2)
        case(bed)
        bed.snapshot("done")
        bench.record("timings", bed.timings)
        bench.exercised(station=bed.station, timings=bed.timings)

    run.__name__ = "p2_stayhome_" + case.__name__.removeprefix("case_")
    run.regular_nodes = nodes
    run.spare_nodes = spares
    return run


SCENARIOS_STAY_HOME = {
    f"P2-STAYHOME-{name}": (
        scenario(case, spares, 3 if case in (case_quick, case_rooms) else 2),
        f"SE-3063: {title}",
        "2",
    )
    for name, case, spares, title in (
        (
            "RESPAWN",
            case_respawn,
            0,
            "a far player respawns at a home station: it stays, the player comes to it",
        ),
        (
            "QUICK",
            case_quick,
            0,
            "a dead far player changes its mind on the respawn screen: alive at its last choice",
        ),
        (
            "ROOMS",
            case_rooms,
            0,
            "the same while a node is slow or dies as the session leaves it",
        ),
        (
            "BASE",
            case_base,
            0,
            "a far player selects a home station, then its own base: nobody there moves",
        ),
        (
            "BASE-NEIGHBOR",
            case_neighbor,
            0,
            "the same with another grid beside the base",
        ),
        (
            "BASE-DWELL",
            case_dwell,
            0,
            "the same with a base that the region tier has just moved",
        ),
        (
            "BASE-RETIRES",
            case_retires,
            0,
            "the same while the base's node retires: the base comes to the player",
        ),
        (
            "VISIT",
            case_visit,
            0,
            "a far player selects a home base where a friend stands: it stays, the player comes to it",
        ),
        (
            "DOCK",
            case_dock,
            0,
            "a far player's ship visits a home station: it stays, the ship comes and goes",
        ),
        (
            "SWAP",
            case_swap,
            1,
            "the node of a home station is recycled: the station stays in the home region",
        ),
        (
            "RESTART",
            case_restart,
            0,
            "a home station saved on a far node loads at home after a restart",
        ),
        (
            "NOHOME",
            case_nohome,
            0,
            "without a home node a home station runs far, and goes home once one is back",
        ),
        ("OFF", case_off, 0, "unit.stayHome switches the rule off and on at run time"),
    )
}
