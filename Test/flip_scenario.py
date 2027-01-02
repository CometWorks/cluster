"""SE-2852: the flip of a unit at wall time T and the recovery of a frozen unit, one case per GhostFlip scenario.

    python Test/flip_scenario.py [--cases clean,lost-announce,...] [--credentials]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, timeouts in seconds (shadow.intervalMs 500, unit.saveSeconds 2, flip.leadMs 300,
flip.attempts 2, flip.queryMs 3000, a 6 s Registry lease). Every case spawns a station of its own (ShadowTestHarness:
a programmable block counts its runs in Storage every 10 ticks), makes it a unit of node-1, grants it to node-2 and
flips it with a fault injected through the test plugin's /unit-fault (messages dropped, an ack held back, the link
between the nodes cut, the Registry's answers delayed) or a node killed. Each case asserts:

- at most one simulating node: the role histories of both nodes (GET /cluster/units, wall-time stamped) never show
  two nodes in role sim at once, and at the end one node holds the station as a simulated grid;
- no rollback past a surviving state: the run count the station resumes with is not below the newest state that
  survived the fault (named per case);
- the unit is simulated again once the fault ends, by the node the Registry names.

The cases (Models/GhostFlip README, "Findings"; ticket SE-2852):

  clean            the flip itself
  lost-announce    the first announcement is lost: the second one flips
  lost-ack         the first ack is lost: the second announcement flips
  late-ack         every ack arrives after T, with flip.readyWaitSeconds 0: the owner gives the grant back and
                   simulates on
  late-ack-lead    every ack takes 1.5 s: the owner announces T further ahead, and the unit flips
  late-ack-silent  every ack takes 2.5 s: the owner simulates on and gives the grant back after flip.readyWaitSeconds
  joined-late      a rotor is built on the station between the announcement and T, with no unit pass in between: the
                   owner does not stop the unit without the new head, the unit pass takes the head in, and the next
                   grant takes both to node-2, where a projector finds the head in place
  unload-joined    a rotor is built on the station between the unload order and the park, with no unit pass in between:
                   the unload waits until the unit pass took the head in, and both go offline and are loaded together
  unload-lobby-dock a ship docks to the lobby station and the unit is unloaded before the next unit pass: both go
                   offline and are loaded again together
  unload-outside   a ship docked to a station that the unit pass never takes in (not saved) still unloads
  given-back       SE-3379: flip.auto on, every ack late: the owner gives the grant back while its shadow stream still
                   lives, and the tick of the ghost grids goes on without an exception
  tick-fault       SE-3379: flip.auto on, two stations granted to node-2. One fails in every tick of node-1: the other
                   flips all the same, and the first one once its fault is gone
  save-fault       SE-3379: taking the station's state for its save fails on node-1: another station is saved all the
                   same, and this one again once the fault is gone
  cut-before-t     the link between the nodes is cut before the announcement: the silent shadow asks, the probe ends
                   the grant, the owner keeps the unit at a new epoch
  plugin-move      plugin state arrives once despite a lost started reply
  plugin-save      recover a combat cooldown from the periodic save after a node kill
  plugin-park      the station's combat cooldown and plugin state survive parking and loading on another node
  plugin-stay      a stopped source that resumes gets Stayed, not Left
  cut-after-stop   the end marker never arrives: the Registry probes the target, the owner resumes at a new epoch
  next-grant       SE-3444: the same, and node-1's game thread drops the stopped copy 2 s after the heartbeat thread has
                   made node-1 the owner again. It asks the Registry nothing in between, and the next grant flips the
                   unit at the first try
  shadow-leftover  SE-3446: node-2 asks about a grant that got no state for a while, and hears late that it is over. The
                   next grant, which node-2 shadows by then, goes on and flips the unit at the first try
  cut-before-started  the target started but its answer is lost: the owner learns it from the Registry
  kill-presync     the owner is killed while its shadow is current: the unit resumes on whichever node the Registry
                   names (the shadow's query can beat the lease), from a state no older than before the kill
  kill-after-t     the owner is killed after T, its end marker lost: the unit resumes from the final state
  kill-target      the target is killed right after the flip: the owner before it resumes from the auto-save
  two-flips        node-1 -> node-2 -> node-1 with the Registry's answers to both nodes 2.5 s late (finding 5)
  offline          SE-2880: the unit is unloaded (parked, saved, offered, offline: no node simulates it) and loaded on
                   node-2, which resumes it from the parked save with the offline interval credited
  offline-refused  SE-2880: an unload whose offer meets a pending grant is refused: node-1 thaws and simulates on
  offline-kill-load  SE-2942: node-2 is killed while it loads the offline unit, after the credit and before the build:
                   the next owner credits the offline interval once more (node-2's credit died with it), no node twice
  offline-flip-load  SE-2942: the unit is granted to node-1 while node-2 loads it: the flip waits for the build and
                   node-1 resumes from the flip's state, so only node-2 credits the interval
  kill-parked      SE-2880: node-1 is killed parked, its offer held back: the unit is reassigned and resumes from the
                   parked save, not offline
  placement-pin    SE-2913: a unit pinned (by position) to node-2 moves there and stays while idle; unpinned it unloads;
                   pinned again to node-1 it loads there
  keep-entity      SE-2916: four flips node-1 -> node-2 -> node-1 -> node-2 -> node-1 of a static and of a dynamic
                   station: neither node removes or adds the station's grid (the target adds it once, its first
                   shadow); the same flips with ghost.keepEntity off, the behavior before, for comparison
  shadow-storm     SE-2906: six stations' shadows on node-2 turn back into ghosts at once, three times over, while
                   node-2 runs Havok penetration queries (FindFreePlace, shape probes) and projected-block placement
                   checks next to them. One model the checks use gets a single convex hull without vertices, and
                   grids and asteroids sit at the broadphase corners. node-2 must live through it, and the hull must
                   be left out of the checks (CLUSTER_EMPTY_HULL_FIX=0: queried). No crash came from a model's hull or
                   from the shadows; the live crashes' branch is the last part: an armor block's check, which builds
                   its hull from the cube topology, gets an empty hull once and twice. The fix builds it again, then
                   tests a box instead (CLUSTER_EMPTY_HULL_FIX=0: the empty hull stays in the check)
  lobby-move       SE-2945: an operator makes the station (a medical room on it) the lobby: lobby-set moves it to the
                   previewed site alone in its unit, confirmed by the unit's next save; the lobby reads unit, owner
                   node-1 and the landing at the medical room. Unloaded by hand, the lobby unit is loaded again within
                   seconds; node-1 killed, the lobby goes to node-2 and stays there
  placement-blocked SE-2945: a plugin's offline blocker (PluginSdk RegisterOfflineBlocker) on the owner keeps the idle
                   unit loaded with no player near; released, the unit unloads
  trash-arrival    SE-2961: a station with a rotor and its top (two grids) flips to node-2, then is unloaded and loaded
                   on node-1: the trash can take none of its grids in their first frames after each start (their
                   rotor link holds from the first frame); after the grace the link keeps them
  trash-debris     SE-2961: a station of one grid flips to node-2 in place: the trash can't take it while its arrival
                   grace runs, and can once the grace (unit.arrivalGraceSeconds, 3 s here) ends
  job-state        SE-2944: a projector's blueprint and custom data, where a shipyard plugin keeps its running build, are on
                   node-2 after the flip, with the last change the owner made just before it
  job-state-rotor  the same with a rotor and its top on the station, which the target builds again instead of starting it
                   in place
  drain-parking    SE-2944: node-1 is closed while it parks the unit, before the parked state is saved: it reports Empty
                   only after that save, so node-2 resumes from the state at the unload or newer
  overlap-held     SE-3029: a second station simulated on node-2 sits inside the unit's blocks. node-2 answers every
                   announcement with "overlap", node-1 simulates on, announces again without counting those answers
                   for flip.overlapWaitSeconds (3 s here) and then gives the grant back; neither station loses a
                   block and the pilot stays seated; with the unit moved clear, the next grant flips it. Changed for
                   the uncounted answers and the seat: compiled only, not run
  overlap-refused  SE-3029: the same with node-2 acking blind (/unit-fault blindAnnounce), so the overlap is found at
                   the end marker: node-2 does not start, node-1 asks the Registry at once and resumes the unit at a
                   new epoch in the entity it had, with its pilot still seated, and neither station loses a block.
                   Red arm: --red (flip.resumeInPlace off), the seat checks fail
  overlap-refused-bodies  SE-3064: overlap-refused three times over with a unit that has a connector, a collector and a
                   door, blocks with bodies of their own. On 0.4.39 node-1 stopped at the first resume: the stop took
                   the connector's rigid body away and its queued collision id update threw. After each resume every
                   body is there again, in the world and in the grid's collision group. Pushed off, the bodies stay
                   with the ship, its door opens and closes, and another ship docks at its connector
  overlap-refused-small-bodies  SE-3064: the same with a small ship that also has an ejector
  overlap-refused-locked-bodies  SE-3064: the same once with a ship docked at the unit's connector: the two are built
                   again, every body is there, and the connector is locked afterwards
  start-bodies     SE-3064: the same unit is taken over by node-2 in place: the blocks' bodies are in node-2's world
                   and its collector picks up ore there (SE-3069)
  start-small-bodies  SE-3069: the same with a small ship, whose merge block then merges another ship on node-2
  start-merged-small-bodies  SE-3069: the small ship is merged with another one before the flip: it stays one ship, and
                   its merge blocks let go when they are switched off
  start-off-small-bodies  SE-3069: a collector and a merge block that are switched off stay off after the flip
  connector-callback  SE-3064: a connector's collision id changes and, before its queued update runs, its grid is closed
                   or its body has no rigid body: node-1 lives on
  touching-taken   SE-3029: the second station is one block and 3 cm beside the unit's (landing gear distance): the
                   flip goes through with no hold, and neither station loses a block
  overlap-placed   SE-3230: placement is on and the unit rests inside a static station of node-2. node-2 refuses it, and
                   placement orders that takeover once in two minutes; the idle unit still unloads, and node-1, removed
                   from the cluster, closes without waiting for it. --red (unit.refusedSeconds 0): ordered again and
                   again, no unload, and node-1 waits out its five minutes. Runs by itself, only when named:
                   the removal needs node control, which the other cases can't have
  drain-idle       SE-3231: node-1 is removed while it simulates idle ships with a refinery and an assembler
                   (--idle-ships, 12). They go to node-2, at most unit.maxPendingMoves at a time, node-1 closes within
                   a minute, and they unload on node-2. Before the fix each was profiled for up to four minutes on
                   node-1 first. Runs by itself, only when named, like overlap-placed
  inside-rest      SE-3029, compiled only, not run: the second station's armor row lies 1.5 m deep in the unit's
                   upper row (battery, containers, cockpit), both at rest: no full cube is inside a full cube, and the
                   blocks' shapes decide. node-2 holds the acks, node-1 keeps the unit. Red arm: --red
                   (flip.overlapShapes off), node-2 takes the unit over inside the other station
  shared-cells     SE-3029, compiled only, not run: two rows of catwalks half a cell apart on every axis, one a unit
                   of node-1, one simulated on node-2. They share cells and touch nowhere: the shape test finds them
                   clear and the flip goes through
  inside-fly-out   SE-3029: the soft wall off, as by default. The unit flies into the ghost of a station of node-2 and
                   stops inside, with a pilot seated. node-2 holds every ack until the grant is given back, and
                   refuses the end marker when it acks blind; the unit stays where it is on node-1, whole, with its
                   pilot. Flown out again, it is taken over once it is clear, with every block and the pilot. Red arm:
                   --red (flip.overlapGuard off), node-2 takes the unit over inside the station
  wall-stop        SE-3029, ghost.softWallMps 15, compiled only, not run: the unit drifts at 3 m/s toward a station of node-2 that is 12 m
                   ahead. node-1 stops it at the ghost's surface; taken over there with no hold, it pushes the other
                   station on node-2. Red arm: --red (ghost.softWallMps 0), the unit drifts into the ghost
  wall-eject       SE-3029, ghost.softWallMps 15, compiled only, not run: the unit enters the same station at 16 m/s,
                   too fast for the wall, with a pilot seated. The flip asked for while it is inside is held by node-2; stopped inside, the
                   unit is put back where it entered, the next announcement is acked and node-2 takes it over clear
                   of the station, with every block and the pilot. Red arm: --red, the unit stays inside and node-2
                   never takes it
  placement-idle   SE-2881: with unit.placement on and no player anywhere, the Gateway unloads the unit after
                   unit.idleSeconds (5 s here); run it last, it unloads every unit of the run

--credentials (SE-2891) runs the nodes the way Quasar does: their control endpoints on this host's LAN address, where
the peer routes want the join token, and checks that no node refused a ghost call for a missing credential.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import base64
import json
import math
import os
import re
import sys
import time
import uuid
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from ownership import sim_overlap

N1, N2 = "node-1", "node-2"
CASES = [
    "clean",
    "lost-announce",
    "lost-ack",
    "late-ack",
    "late-ack-lead",
    "late-ack-silent",
    "joined-late",
    "unload-joined",
    "unload-lobby-dock",
    "unload-outside",
    "given-back",
    "tick-fault",
    "save-fault",
    "cut-before-t",
    "plugin-move",
    "plugin-stay",
    "plugin-park",
    "plugin-save",
    "cut-after-stop",
    "next-grant",
    "shadow-leftover",
    "cut-before-started",
    "two-flips",
    "kill-presync",
    "kill-after-t",
    "kill-target",
    "offline",
    "offline-refused",
    "offline-kill-load",
    "offline-flip-load",
    "kill-parked",
    "placement-pin",
    "placement-blocked",
    "lobby-move",
    "keep-entity",
    "trash-arrival",
    "trash-debris",
    "shadow-storm",
    "job-state",
    "job-state-rotor",
    "drain-parking",
    "overlap-held",
    "overlap-refused",
    "overlap-refused-bodies",
    "overlap-refused-small-bodies",
    "overlap-refused-locked-bodies",
    "start-bodies",
    "start-small-bodies",
    "start-merged-small-bodies",
    "start-off-small-bodies",
    "connector-callback",
    "touching-taken",
    "inside-rest",
    "shared-cells",
    "inside-fly-out",
    "wall-stop",
    "wall-eject",
    "placement-idle",
]
# These need node control, under which the other cases can't restart their nodes: one per run.
NODE_CONTROL_CASES = ("overlap-placed", "drain-idle")
# drain-idle: ships with production blocks on the node that retires (--idle-ships).
IDLE_SHIPS = 12
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    # SE-2893: save every pass, changed or not: the checks expect the programmable block's newest state.
    "unit.saveMaxSeconds": "2",
    "flip.leadMs": "300",
    "flip.attempts": "2",
    "flip.queryMs": "3000",
    # SE-2880: an unloaded unit is profiled this long before it parks (Concealment's observation).
    "offline.observeSeconds": "5",
    # The flips and grants are the rig's own: placement would move the units on its own. The placement and lobby cases
    # turn it on for their run.
    "unit.placement": "false",
}
LEASE_SECONDS = "6"
# drain-parking: how long node-1 takes to capture the unit it parks, as when the accounting clock is slow to answer.
PARK_DELAY_MS = 20000
NODE_TIMEOUT = 600


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def check_logs(bench) -> None:
    """No start of a unit threw on a node. A sender repeats a refused end marker, so a flip that threw ends well."""
    found = [
        line[:300]
        for name in (N1, N2)
        for path in sorted(bench.run_root.glob(f"{name}.log*"))
        for line in path.read_text(errors="replace").splitlines()
        if re.search(
            r"control request failed|end marker of unit .*(: 5\d\d |failed: )|\bghost: .*Exception",
            line,
        )
        and "Game is not running" not in line
    ]
    bench.check(
        "no end marker was refused and no start threw", not found, "; ".join(found[:5])
    )


def units(bench, name: str, grid: int) -> dict:
    """This node's state of the unit; a node that never heard of it is a ghost."""
    for row in node(bench, name, "/units"):
        if row["unit"] == grid:
            return row
    return {"unit": grid, "role": "ghost", "epoch": 0, "history": []}


def station(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/shadow-test-state?grid={grid}")


def runs(state: dict) -> int:
    return int(state.get("storage") or 0)


def row(bench, grid: int) -> dict:
    return next(r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid)


def fault(bench, name: str, **values) -> None:
    query = "&".join(f"{key}={value}" for key, value in values.items())
    node(bench, name, f"/unit-fault?{query}", "POST")


def clear_faults(bench) -> None:
    for name in (N1, N2):
        if node_closed(bench, name):  # by a case that removes it
            continue
        fault(
            bench,
            name,
            announce=0,
            ack=0,
            end=0,
            started=0,
            ackDelayMs=0,
            cut=0,
            messageDelayMs=0,
            holdOffer=0,
            resumeHoldMs=0,
            reconcileDelayMs=0,
            parkDelayMs=0,
            blindAnnounce=0,
        )


class Case:
    """One station made a unit of node-1 and granted to node-2."""

    def __init__(
        self,
        bench,
        name: str,
        index: int,
        rotor: bool = False,
        static: bool = True,
        offset: float = 0.0,
        medbay: bool = False,
        job: bool = False,
        bodies: str = "0",
        rotors: int = 0,
    ):
        self.bench = bench
        self.name = name
        self.index = index
        self.x = index * 20000.0 + offset
        self.started_ms = int(time.time() * 1000)
        spawned = node(
            bench,
            N1,
            f"/shadow-test-spawn?x={self.x}&y=0&z=0&owner=0&rotor={int(rotor)}"
            f"&static={int(static)}&medbay={int(medbay)}&job={int(job)}"
            f"&bodies={bodies}&rotors={rotors}",
            "POST",
        )
        self.grid = spawned["grid"]
        self.medbay = spawned.get("medbay", 0)
        grids = 1 + int(rotor) + rotors
        if grids > 1:
            wait_until(
                lambda: station(bench, N1, self.grid).get("groupGrids") == grids,
                30,
                f"{name}: the rotor tops are attached",
            )
        first = station(bench, N1, self.grid)
        wait_until(
            lambda: runs(station(bench, N1, self.grid)) > runs(first),
            60,
            f"{name}: the station runs",
        )
        # SE-2939: the unit pass may have made the station a unit of node-1 already.
        try:
            bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={N1}")
        except (
            Exception
        ) as exception:  # noqa: BLE001 - only an existing row is expected
            if "already has an owner row" not in str(exception):
                raise
        wait_until(
            lambda: units(bench, N1, self.grid)["role"] == "sim",
            30,
            f"{name}: node-1 owns the unit",
        )
        self.grids = [self.grid]
        if grids > 1:
            # A later unit pass that adds the tops gives a grant back.
            self.grids = wait_until(
                lambda: len(
                    held := node(bench, N1, f"/lifecycle-test-state?ids={self.grid}")[
                        "entities"
                    ][0]["unitGrids"]
                )
                == grids
                and held,
                30,
                f"{name}: the unit holds the rotor tops",
            )

    def check(self, label: str, ok: bool, detail: str = "") -> bool:
        self.bench.check(f"{self.name}: {label}", ok, detail)
        return ok

    def grant(self, target: str = N2) -> int:
        grant = self.bench.cluster.post(
            f"/registry/units/grant?unit={self.grid}&target={target}"
        )["grant"]
        wait_until(
            lambda: units(self.bench, target, self.grid)["role"] == "shadow"
            and units(self.bench, target, self.grid)["epoch"] == grant,
            30,
            f"{self.name}: {target} holds the shadow of grant {grant}",
        )
        # The owner's stream has a state acknowledged once the shadow exists; one more interval for a delta.
        time.sleep(1.0)
        return grant

    def flip(self, source: str = N1) -> None:
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")

    def owner_is(self, name: str, timeout: float = 60, epoch_above: int = 0) -> dict:
        """Waits until ``name`` simulates the station (role sim, a real grid that runs) and returns its state."""

        def ready():
            unit = units(self.bench, name, self.grid)
            state = station(self.bench, name, self.grid)
            if (
                unit["role"] == "sim"
                and unit["epoch"] > epoch_above
                and state["present"]
                and not state["ghost"]
            ):
                return state
            return None

        return wait_until(ready, timeout, f"{self.name}: {name} simulates the unit")

    def owner_any(self, timeout: float = 120) -> str:
        """Waits until the Registry's row has no grant and its owner simulates the station; returns the owner. After
        a kill the shadow's query can beat the lease, so either node may end up with the unit.
        """
        owner = wait_until(
            lambda: (r := row(self.bench, self.grid))["Grant"] is None
            and r["Owner"]["Node"] in (N1, N2)
            and units(self.bench, r["Owner"]["Node"], self.grid)["role"] == "sim"
            and r["Owner"]["Node"],
            timeout,
            f"{self.name}: a node owns the unit again",
        )
        self.owner_is(owner, timeout=60)
        return owner

    def runs_on(self, name: str, above: int, timeout: float = 30) -> int:
        return wait_until(
            lambda: runs(station(self.bench, name, self.grid)) > above
            and runs(station(self.bench, name, self.grid)),
            timeout,
            f"{self.name}: the station runs on {name}",
        )

    def finish(self, owner: str, floor: int, floor_name: str) -> None:
        """The three promises of every case."""
        histories = {
            name: units(self.bench, name, self.grid)["history"] or []
            for name in (N1, N2)
        }
        overlap = sim_overlap(histories, self.started_ms)
        self.check(
            "at most one simulating node (role histories)",
            overlap is None,
            json.dumps(overlap or histories),
        )
        states = {name: station(self.bench, name, self.grid) for name in (N1, N2)}
        simulated = [
            name
            for name, state in states.items()
            if state["present"] and not state["ghost"]
        ]
        self.check(
            f"one simulated copy, on {owner}", simulated == [owner], json.dumps(states)
        )
        resumed = self.runs_on(owner, 0)
        self.check(
            f"no rollback past {floor_name}",
            resumed >= floor,
            f"runs {resumed} on {owner}, {floor_name} {floor}",
        )
        later = self.runs_on(owner, resumed)
        self.check("simulated again", later > resumed, f"{resumed} -> {later}")
        self.bench.record(f"{self.name}-histories", histories)


def flips(bench, name: str) -> dict:
    return node(bench, name, "/unit-flips")


def last_runs(bench, name: str, grid: int) -> int:
    return runs(station(bench, name, grid))


# ---------------------------------------------------------------------------- cases


def admin(bench, path: str, method: str = "GET", body=None):
    """The Gateway admin contract (/admin/v1); the answer's data."""
    headers = {"Idempotency-Key": str(uuid.uuid4())} if method != "GET" else None
    answer = bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )
    return answer.get("data", answer) if isinstance(answer, dict) else answer


def admin_unit(bench, unit: int) -> dict:
    return next((u for u in admin(bench, "/units") if int(u["unit"]) == unit), {})


def saved_after(save: dict | None, wall: float) -> bool:
    """The unit's newest save was written after ``wall`` (epoch seconds)."""
    written = (save or {}).get("writtenAt")
    if not written:
        return False
    # .NET writes seven fraction digits; fromisoformat takes six
    written = re.sub(r"(\.\d{6})\d+", r"\1", written.replace("Z", "+00:00"))
    return datetime.fromisoformat(written).timestamp() > wall


# SE-2945 lobby-move: placement on (it pins the lobby unit), no idle unload during the case, a unit save every 5 s (the
# Gateway confirms a moved lobby station once its unit's save is newer than the move).
LOBBY_CONFIG = {
    "unit.placement": "true",
    "unit.idleSeconds": "600",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "5",
}
# The lobby worker looks every 3 s; the load itself takes a few more.
LOBBY_AWAKE_SECONDS = 15


def case_lobby_move(bench, case: Case) -> None:
    bench.cluster.handover_config(LOBBY_CONFIG)
    try:
        lobby_move(bench, case)
    finally:
        bench.cluster.handover_config({key: CONFIG.get(key) for key in LOBBY_CONFIG})


def lobby_move(bench, case: Case) -> None:
    """SE-2945: an operator moves the lobby: the station of a unit of node-1, with a medical room, becomes the lobby."""
    unit = case.grid
    # The site search wants a place measured within 10 s of every online unit; the owners report them once placement is on
    site = wait_until(
        lambda: (s := admin(bench, "/lobby/site")).get("position") and s,
        60,
        "lobby-move: GET /lobby/site previews a site",
    )
    before = admin(bench, "/lobby")
    moved_at = time.time()
    started = admin(
        bench, "/lobby", "PUT", {"expectedRevision": before["revision"], "gridId": unit}
    )
    operation = wait_until(
        lambda: (o := admin(bench, "/operations/" + started["operationId"]))["state"]
        != "Running"
        and o,
        180,
        "lobby-move: the lobby-set operation ends",
    )
    took = time.time() - moved_at
    lobby = admin(bench, "/lobby")
    summary = admin_unit(bench, unit)
    bench.record(
        "lobby-move-set",
        {
            "site": site,
            "before": before,
            "operation": operation,
            "seconds": round(took, 1),
            "lobby": lobby,
            "unit": summary,
        },
    )
    result = operation.get("result") or {}
    case.check(
        f"lobby-set succeeded in {took:.1f} s",
        operation["state"] == "Succeeded",
        json.dumps(operation),
    )
    case.check(
        "the result names the unit",
        result.get("unit") == str(unit),
        json.dumps(result),
    )
    position = site["position"]
    case.check(
        "the station stands at the previewed site",
        all(
            abs(float(result.get(axis, "nan")) - position[axis]) <= 1 for axis in "xyz"
        ),
        json.dumps({"site": position, "result": result}),
    )
    case.check(
        "the guest landing is the station's medical room",
        result.get("spawnSelection") == "only"
        and result.get("spawnBlockId") == str(case.medbay),
        json.dumps({"medbay": case.medbay, "result": result}),
    )
    anchor = lobby.get("anchor") or {}
    case.check(
        "GET /lobby: the dedicated station in the unit, owner node-1, assigned",
        anchor.get("gridId") == unit
        and anchor.get("unit") == unit
        and anchor.get("dedicated") is True
        and lobby.get("owner") == N1
        and lobby.get("state") == "assigned",
        json.dumps(lobby),
    )
    case.check(
        "GET /units: the unit is the lobby",
        summary.get("lobby") is True,
        json.dumps(summary),
    )
    try:
        spawn = wait_until(
            lambda: admin(bench, "/lobby").get("spawn"),
            30,
            "lobby-move: GET /lobby reports the landing",
        )
    except Exception:  # noqa: BLE001 - recorded and checked below
        spawn = None
    bench.record(
        "lobby-move-safezones",
        {name: node(bench, name, "/block-test-safezones") for name in ("wa-1", N1, N2)},
    )
    case.check(
        "GET /lobby: the owner reports the landing at the medical room (spawn)",
        (spawn or {}).get("selection") == "only"
        and ((spawn or {}).get("block") or {}).get("entityId") == case.medbay,
        json.dumps(spawn),
    )
    case.check(
        "GET /units: its newest save was written after the move",
        saved_after(summary.get("save"), moved_at),
        json.dumps({"movedAt": moved_at, "save": summary.get("save")}),
    )
    case.check(
        "GET /units: placement pins the lobby unit to node-1",
        summary.get("pin") == N1,
        json.dumps(summary),
    )

    # An administrator unloads the lobby unit by hand: the lobby worker loads it again on its pin node
    unload_at = time.time()
    epoch = row(bench, unit)["Epoch"]
    number = bench.cluster.post(f"/registry/units/unload?unit={unit}")["unload"]
    states = []

    def back():
        r = row(bench, unit)
        state = "offline" if r["Offline"] else "unloading" if r["Unload"] else "online"
        if not states or states[-1][0] != state:
            states.append((state, round(time.time() - unload_at, 1)))
        return (
            state == "online"
            # The Gateway can take it offline and load it again between two polls: a newer epoch shows the round trip.
            and (any(s == "offline" for s, _ in states) or r["Epoch"] > epoch)
            and units(bench, r["Owner"]["Node"], unit)["role"] == "sim"
            and r
        )

    reloaded = wait_until(
        back, 120, "lobby-move: the lobby unit is online again after the unload", 0.25
    )
    reloaded_at = time.time()
    owner = reloaded["Owner"]["Node"]
    case.owner_is(owner, timeout=60)
    # Offline too briefly to be polled: count from the unload.
    offline_at = next((t for s, t in states if s == "offline"), 0.0)
    online_at = reloaded_at - unload_at
    bench.record("lobby-move-unload", {"unload": number, "states": states})
    case.check(
        f"unloaded by hand ({number}), the lobby unit is loaded again within {LOBBY_AWAKE_SECONDS} s",
        online_at - offline_at <= LOBBY_AWAKE_SECONDS,
        f"offline at {offline_at} s, online on {owner} at {online_at:.2f} s: {json.dumps(states)}",
    )
    # A place measured after the reload, not the one from before the unload
    placed = wait_until(
        lambda: (d := admin(bench, f"/units/{unit}"))["summary"].get("place")
        and d.get("placeAgeSeconds") is not None
        and d["placeAgeSeconds"] < time.time() - reloaded_at
        and d,
        30,
        "lobby-move: the reloaded unit reports its place",
    )["summary"]["place"]
    case.check(
        "the reloaded station stands at the new site (its unit's save holds the move)",
        sum((placed[axis] - position[axis]) ** 2 for axis in "xyz") ** 0.5 < 100,
        json.dumps({"site": position, "place": placed}),
    )
    lobby = wait_until(
        lambda: (l := admin(bench, "/lobby"))["state"] == "assigned" and l,
        30,
        "lobby-move: the lobby is assigned again",
    )
    case.check(
        "GET /lobby after the reload: assigned, on node-1",
        lobby.get("owner") == N1 and (lobby.get("anchor") or {}).get("unit") == unit,
        json.dumps(lobby),
    )

    # node-1 dies and stays down until the lobby unit is on node-2 (restarted at once, it is back within the 6 s lease
    # and takes the lost unit again); node-1 back, the lobby stays on node-2
    killed_at = time.time()
    bench.cluster.kill(slot=N1)
    lobby = wait_until(
        lambda: (l := admin(bench, "/lobby"))["owner"] == N2
        and l["state"] == "assigned"
        and l,
        180,
        "lobby-move: the lobby is assigned on node-2",
    )
    moved = time.time() - killed_at
    case.owner_is(N2, timeout=60)
    case.check(
        f"node-1 killed, the lobby is assigned on node-2 after {moved:.1f} s",
        (lobby.get("anchor") or {}).get("unit") == unit,
        json.dumps(lobby),
    )
    bench.cluster.restart_node(N1)
    wait_up(bench, N1)
    time.sleep(10)
    lobby, summary = admin(bench, "/lobby"), admin_unit(bench, unit)
    bench.record(
        "lobby-move-kill", {"seconds": round(moved, 1), "lobby": lobby, "unit": summary}
    )
    case.check(
        "node-1 back, the lobby stays on node-2 (pinned there)",
        lobby.get("owner") == N2 and summary.get("pin") == N2,
        json.dumps({"lobby": lobby, "unit": summary}),
    )


def plugin_flip(bench, case: Case, move: bool) -> None:
    token = uuid.uuid4().hex
    node(bench, N1, f"/plugin-handover?grid={case.grid}&state={token}")
    node(bench, N2, "/plugin-handover")
    if move:
        case_cut_before_started(bench, case)
    else:
        case_cut_after_stop(bench, case)

    for name, expected in (
        (N1, [("Leaving", token), ("Left" if move else "Stayed", None)]),
        (N2, [("Arrived", token)] if move else []),
    ):
        events = [
            event
            for event in node(bench, name, "/plugin-handover")["events"]
            if event["grid"] == case.grid
        ]
        case.check(
            f"{name} receives each plugin hook once on the game thread",
            [(e["hook"], e.get("state")) for e in events] == expected
            and all(e["gameThread"] for e in events),
            json.dumps(events),
        )


def case_plugin_move(bench, case: Case) -> None:
    plugin_flip(bench, case, True)


def case_plugin_stay(bench, case: Case) -> None:
    plugin_flip(bench, case, False)


def case_plugin_park(bench, case: Case) -> None:
    token = uuid.uuid4().hex
    node(bench, N1, f"/plugin-handover?grid={case.grid}&state={token}")
    node(bench, N2, "/plugin-handover")
    path = f"/block-test-combat?grid={case.grid}&cooldown=600"
    hit = node(bench, N1, path + "&damage=true", "POST")
    case.check("the hit starts a cooldown", hit["remainingMs"] > 0, json.dumps(hit))
    take_offline(bench, case)
    bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={N2}")
    case.owner_is(N2)
    combat = node(bench, N2, path, "POST")
    case.check(
        "the cooldown follows the station through its offline save",
        0 < combat["remainingMs"] <= hit["remainingMs"],
        json.dumps(combat),
    )
    for name, hooks in ((N1, ["Leaving", "Left"]), (N2, ["Arrived"])):
        events = [
            e
            for e in node(bench, name, "/plugin-handover")["events"]
            if e["grid"] == case.grid
        ]
        case.check(
            f"{name} receives each park or load hook once",
            [e["hook"] for e in events] == hooks
            and events[0]["state"] == token
            and all(e["gameThread"] for e in events),
            json.dumps(events),
        )


def case_plugin_save(bench, case: Case) -> None:
    path = f"/block-test-combat?grid={case.grid}&cooldown=600"
    hit = node(bench, N1, path + "&damage=true", "POST")
    case.check("the hit starts a cooldown", hit["remainingMs"] > 0, json.dumps(hit))
    # Two save intervals cover a write already in flight when the hit landed.
    time.sleep(5)
    restart(bench, N1)
    owner = case.owner_any()
    combat = node(bench, owner, path, "POST")
    case.check(
        "the periodic save keeps the cooldown after a node kill",
        0 < combat["remainingMs"] <= hit["remainingMs"],
        json.dumps(combat),
    )


def acts(bench, name: str, grid: int) -> tuple:
    """SE-2996: what a plugin on ``name`` is told about the grid: (the frozen mark, LocateEntity's residence)."""
    views = node(bench, name, f"/plugin-views?entity={grid}")
    return views.get("frozen"), (views.get("placement") or {}).get("residence")


def case_clean(bench, case: Case) -> None:
    told = {"owned": acts(bench, N1, case.grid)}
    grant = case.grant()
    told["granted"] = acts(bench, N1, case.grid)
    told["shadow"] = acts(bench, N2, case.grid)
    case.check(
        "SE-2996: a plugin may act on the unit its node simulates (not frozen, Local)",
        told["owned"] == (False, "Local"),
        json.dumps(told),
    )
    case.check(
        "SE-2996: a unit granted away is frozen on its owner; its shadow is frozen and not Local on the target",
        told["granted"][0] is True
        and told["shadow"][0] is True
        and told["shadow"][1] != "Local",
        json.dumps(told),
    )
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    wait_until(
        lambda: row(bench, case.grid)["Owner"]["Node"] == N2,
        30,
        "clean: the Registry commits the grant",
    )
    r = row(bench, case.grid)
    case.check(
        "the Registry's row moved to node-2 at the grant",
        r["Epoch"] == grant and r["Grant"] is None,
        json.dumps(r),
    )
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "ghost",
        30,
        "clean: node-1 drops its final state",
    )
    case.check("one announcement", flips(bench, N1)["attempts"] >= 1)
    told = {"ghost": acts(bench, N1, case.grid), "owner": acts(bench, N2, case.grid)}
    case.check(
        "SE-2996: after the flip the old owner's ghost is frozen and not Local; the new owner may act",
        told["ghost"][0] is True
        and told["ghost"][1] != "Local"
        and told["owner"] == (False, "Local"),
        json.dumps(told),
    )
    case.finish(N2, before, "the state before the announcement")


def case_lost_announce(bench, case: Case) -> None:
    case.grant()
    attempts = flips(bench, N1)["attempts"]
    fault(bench, N1, announce=1)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    case.check(
        "the second announcement flipped", flips(bench, N1)["attempts"] - attempts == 2
    )
    case.finish(N2, before, "the state before the announcement")


def case_lost_ack(bench, case: Case) -> None:
    case.grant()
    attempts = flips(bench, N1)["attempts"]
    fault(bench, N2, ack=1)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    case.check(
        "the second announcement flipped", flips(bench, N1)["attempts"] - attempts == 2
    )
    case.finish(N2, before, "the state before the announcement")


def case_late_ack(bench, case: Case) -> None:
    bench.cluster.handover_config({"flip.readyWaitSeconds": "0"})
    try:
        time.sleep(2)
        gives_back(bench, case, 1500, 0)
    finally:
        bench.cluster.handover_config({"flip.readyWaitSeconds": None})


def case_late_ack_silent(bench, case: Case) -> None:
    # Longer than the longest lead (2 s), shorter than flip.queryMs, after which the target asks the Registry.
    gives_back(bench, case, 2500, 30)


def case_late_ack_lead(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    case.grant()
    fault(bench, N2, ackDelayMs=1500)
    case.flip()
    case.owner_is(N2)
    fault(bench, N2, ackDelayMs=0)
    case.finish(N2, before, "the state before the flip")


def gives_back(bench, case: Case, ack_ms: int, after_s: int) -> None:
    """No ack comes before T: the grant ends ``after_s`` seconds after the flip was asked for, not earlier."""
    case.grant()
    abandons = flips(bench, N1)["abandons"]
    fault(bench, N2, ackDelayMs=ack_ms)
    asked = time.monotonic()
    case.flip()
    wait_until(
        lambda: flips(bench, N1)["abandons"] > abandons,
        30 + after_s,
        f"{case.name}: the owner gives the grant back",
    )
    took = time.monotonic() - asked
    case.check(
        f"the owner waited {after_s} s for the target", took >= after_s, f"{took:.1f} s"
    )
    wait_until(
        lambda: row(bench, case.grid)["Grant"] is None,
        30,
        f"{case.name}: the Registry clears the grant",
    )
    wait_until(
        lambda: units(bench, N2, case.grid)["role"] == "ghost",
        30,
        f"{case.name}: node-2's shadow ends",
    )
    fault(bench, N2, ackDelayMs=0)
    r = row(bench, case.grid)
    case.check("node-1 keeps the unit", r["Owner"]["Node"] == N1, json.dumps(r))
    case.finish(N1, 0, "nothing (node-1 never stopped)")


def failed_ticks(bench, name: str) -> list[str]:
    """The exceptions out of the node's ghost grid tick; both forms are written once a minute at most."""
    return [
        line[:300]
        for path in sorted(bench.run_root.glob(f"{name}.log*"))
        for line in path.read_text(errors="replace").splitlines()
        if "tick failed at" in line
    ]


def case_given_back(bench, case: Case) -> None:
    before = failed_ticks(bench, N1)
    bench.cluster.handover_config({"flip.auto": "true", "flip.readyWaitSeconds": "0"})
    try:
        # Longer than the longest lead (2 s), shorter than flip.queryMs: a target that asks the Registry first ends the
        # grant another way.
        fault(bench, N2, ackDelayMs=2500)
        abandons = flips(bench, N1)["abandons"]
        bench.cluster.post(f"/registry/units/grant?unit={case.grid}&target={N2}")
        wait_until(
            lambda: flips(bench, N1)["abandons"] > abandons,
            30,
            "given-back: the owner gives the grant back",
        )
        wait_until(
            lambda: row(bench, case.grid)["Grant"] is None,
            30,
            "given-back: the Registry clears the grant",
        )
        # The stream ends with the Registry's next answer.
        time.sleep(2)
    finally:
        bench.cluster.handover_config(
            {"flip.auto": None, "flip.readyWaitSeconds": None}
        )
    found = failed_ticks(bench, N1)[len(before) :]
    case.check("no tick of node-1 failed", not found, "; ".join(found))
    r = row(bench, case.grid)
    case.check("node-1 keeps the unit", r["Owner"]["Node"] == N1, json.dumps(r))
    case.finish(N1, 0, "nothing (node-1 never stopped)")
    for name in (N1, N2):
        result = node(bench, name, "/self-test?section=stale-grant")
        case.check(f"self-test stale-grant on {name}", result.get("ok") is True)


def grid_state(bench, name: str, entity: int) -> dict:
    return node(bench, name, f"/lifecycle-test-state?ids={entity}")["entities"][0]


def projector_finds_head(bench, case: Case, name: str, head: int) -> None:
    """A projector that welds a ship with subgrids builds the head of a rotor that has none, with this same call of the
    game."""
    node(bench, name, f"/rich-test-act?grid={case.grid}&action=top", "POST")
    time.sleep(1)
    other = N1 if name == N2 else N2
    group = grid_state(bench, name, case.grid)["group"]
    case.check(
        f"a projector on {name} finds the head in place",
        group == sorted([case.grid, head]),
        json.dumps({"group": group, other: grid_state(bench, other, head)}),
    )


def case_joined_late(bench, case: Case) -> None:
    def grid(name: str, entity: int) -> dict:
        return grid_state(bench, name, entity)

    # The unit pass that would see the new head before T stays away for the announcement.
    lead = 2.0
    bench.cluster.handover_config(
        {"flip.leadMs": str(int(lead * 1000)), "unit.lifecycleMs": "15000"}
    )
    time.sleep(1.5)
    try:
        before = last_runs(bench, N1, case.grid)
        case.grant()
        attempts = flips(bench, N1)["attempts"]
        case.flip()
        wait_until(
            lambda: flips(bench, N1)["attempts"] > attempts,
            10,
            "joined-late: node-1 announces T",
            interval=0.05,
        )
        announced = time.time()
        top = node(bench, N1, f"/lifecycle-test-weld?grid={case.grid}", "POST")["top"]
        head = grid(N1, top)
        took = time.time() - announced
        case.check(
            "before T the rotor's head is attached and in no unit yet",
            took < lead - 0.5
            and head["unit"] == 0
            and head["group"] == sorted([case.grid, top]),
            f"{took:.2f} s after the announcement, {json.dumps(head)}",
        )
        time.sleep(max(0, announced + lead + 1 - time.time()))
        role = units(bench, N1, case.grid)["role"]
        case.check("node-1 does not stop the unit at T", role == "sim", role)
    finally:
        bench.cluster.handover_config(
            {"flip.leadMs": CONFIG["flip.leadMs"], "unit.lifecycleMs": None}
        )
    wait_until(
        lambda: grid(N1, top)["unit"] and row(bench, case.grid)["Grant"] is None,
        30,
        "joined-late: the head is in a unit and no grant is left",
    )
    if units(bench, N1, case.grid)["role"] == "sim":
        case.grant()
        case.flip()
    case.owner_is(N2)
    there, here = grid(N2, top), grid(N1, top)
    case.check(
        "station and head are one unit on node-2",
        there["unit"] == case.grid
        and there["group"] == sorted([case.grid, top])
        and station(bench, N2, case.grid)["groupGrids"] == 2,
        json.dumps(there),
    )
    case.check(
        "no head stayed behind on node-1 as a unit of its own",
        not any(r["Unit"] == top for r in bench.cluster.get("/registry/units"))
        and here["unit"] in (0, case.grid),
        json.dumps(here),
    )
    projector_finds_head(bench, case, N2, top)
    case.finish(N2, before, "the state before the announcement")


def case_unload_joined(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    bench.cluster.handover_config({"unit.lifecycleMs": "20000"})
    time.sleep(1.5)
    try:
        unload(bench, case)
        time.sleep(1)
        top = node(bench, N1, f"/lifecycle-test-weld?grid={case.grid}", "POST")["top"]
        head, role = grid_state(bench, N1, top), units(bench, N1, case.grid)["role"]
        case.check(
            "before the park the rotor's head is attached and in no unit yet",
            role == "sim"
            and head["unit"] == 0
            and head["group"] == sorted([case.grid, top]),
            f"{role}, {json.dumps(head)}",
        )
        wait_until(
            lambda: row(bench, case.grid)["Offline"],
            90,
            "unload-joined: the Registry takes the unit offline",
        )
        here = grid_state(bench, N1, top)
        case.check("the head is unloaded too", not here["exists"], json.dumps(here))
    finally:
        bench.cluster.handover_config({"unit.lifecycleMs": None})
    bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={N2}")
    case.owner_is(N2)
    there = grid_state(bench, N2, top)
    case.check(
        "station and head are one unit on node-2",
        there["unit"] == case.grid and there["group"] == sorted([case.grid, top]),
        json.dumps(there),
    )
    projector_finds_head(bench, case, N2, top)
    case.finish(N2, before, "the state before the unload")


def docking_pair(bench, case: Case, lift: float, outside: bool = False) -> dict:
    """A station with a medical room and a ship ``lift`` m above its connector, each saved one a unit of node-1."""
    pair = node(
        bench,
        N1,
        f"/lifecycle-test-pair?x={case.x}&y=3000&z=0&medbay=1&lift={lift}&outside={int(outside)}",
        "POST",
    )
    wait_until(
        lambda: all(
            units(bench, N1, pair[key])["role"] == "sim"
            for key in (("ship",) if outside else ("station", "ship"))
        ),
        30,
        f"{case.name}: the pair's units",
    )
    return pair


def dock_pair(bench, case: Case, pair: dict) -> None:
    # The connectors see each other a moment after the move.
    docked = wait_until(
        lambda: (
            d := node(
                bench,
                N1,
                f"/lifecycle-test-connect?connector={pair['shipConnector']}",
                "POST",
            )
        )["connected"]
        and d,
        15,
        f"{case.name}: the connectors lock",
        interval=0.2,
    )
    state = grid_state(bench, N1, pair["ship"])
    case.check(
        "the ship is docked to the station, each still in its own unit or in none",
        state["group"] == sorted([pair["station"], pair["ship"]])
        and state["unit"] == pair["ship"],
        json.dumps({"docked": docked, "ship": state}),
    )


def case_unload_lobby_dock(bench, case: Case) -> None:
    bench.cluster.handover_config(LOBBY_CONFIG)
    try:
        lift = 20.0
        pair = docking_pair(bench, case, lift)
        station_id, ship = pair["station"], pair["ship"]
        wait_until(
            lambda: admin(bench, "/lobby/site").get("position"),
            60,
            "unload-lobby-dock: GET /lobby/site previews a site",
        )
        was = grid_state(bench, N1, station_id)["position"]
        revision = admin(bench, "/lobby")["revision"]
        started = admin(
            bench,
            "/lobby",
            "PUT",
            {"expectedRevision": revision, "gridId": station_id},
        )
        operation = wait_until(
            lambda: (o := admin(bench, "/operations/" + started["operationId"]))[
                "state"
            ]
            != "Running"
            and o,
            180,
            "unload-lobby-dock: the lobby-set operation ends",
        )
        case.check(
            "the station is the lobby",
            operation["state"] == "Succeeded",
            json.dumps(operation),
        )
        now = grid_state(bench, N1, station_id)["position"]
        by = [b - a for a, b in zip(was, now)]
        bench.cluster.handover_config({"unit.lifecycleMs": "20000"})
        time.sleep(1.5)
        node(
            bench,
            N1,
            f"/lifecycle-test-move?grid={ship}&dx={by[0]}&dy={by[1] - lift}&dz={by[2]}",
            "POST",
        )
        dock_pair(bench, case, pair)
        # The unit pass keeps the unit with the lower id.
        unit = min(station_id, ship)
        epoch = row(bench, unit)["Epoch"]
        before = offline(bench, N1, unit)["parks"]
        bench.cluster.post(f"/registry/units/unload?unit={unit}")
        seen = wait_until(
            lambda: (r := row(bench, unit))["Epoch"] > epoch
            and not r["Offline"]
            and units(bench, r["Owner"]["Node"], unit)["role"] == "sim"
            and grid_state(bench, r["Owner"]["Node"], station_id)["exists"]
            and r,
            120,
            "unload-lobby-dock: the lobby unit was offline and is loaded again",
            0.25,
        )
        owner = seen["Owner"]["Node"]
        states = {
            name: [grid_state(bench, name, each) for each in (station_id, ship)]
            for name in (N1, N2)
        }
        case.check(
            "station and ship are loaded again as one unit, still docked",
            all(
                state["exists"]
                and state["unit"] == unit
                and state["group"] == sorted([station_id, ship])
                for state in states[owner]
            ),
            json.dumps({"owner": owner, **states}),
        )
        parks = offline(bench, N1, unit)
        case.check("node-1 parked it", parks["parks"] > before, json.dumps(parks))
    finally:
        bench.cluster.handover_config(
            {
                **{key: CONFIG.get(key) for key in LOBBY_CONFIG},
                "unit.lifecycleMs": None,
            }
        )


def case_unload_outside(bench, case: Case) -> None:
    pair = docking_pair(bench, case, 1.5, outside=True)
    node(
        bench, N1, f"/lifecycle-test-move?grid={pair['ship']}&dx=0&dy=-1.5&dz=0", "POST"
    )
    dock_pair(bench, case, pair)
    # Two unit passes: none takes the station in.
    time.sleep(3)
    outside = grid_state(bench, N1, pair["station"])
    case.check("the station is in no unit", outside["unit"] == 0, json.dumps(outside))
    bench.cluster.post(f"/registry/units/unload?unit={pair['ship']}")
    wait_until(
        lambda: row(bench, pair["ship"])["Offline"],
        90,
        "unload-outside: the Registry takes the ship offline",
    )
    left = [grid_state(bench, N1, pair[key])["exists"] for key in ("station", "ship")]
    case.check(
        "the ship is unloaded, the station stays", left == [True, False], str(left)
    )
    bench.cluster.post(f"/registry/units/load?unit={pair['ship']}&node={N1}")
    wait_until(
        lambda: grid_state(bench, N1, pair["ship"])["exists"],
        60,
        "unload-outside: the ship is loaded again",
    )
    case.check("the ship is loaded again", True)


def case_tick_fault(bench, case: Case) -> None:
    other = Case(bench, "tick-fault-other", case.index, offset=5000)
    bench.cluster.handover_config({"flip.auto": "true"})
    try:
        node(bench, N1, f"/tick-fault?unit={case.grid}", "POST")
        for each in (case, other):
            bench.cluster.post(f"/registry/units/grant?unit={each.grid}&target={N2}")
        try:
            other.owner_is(N2, timeout=30)
            moved = True
        except Exception:  # noqa: BLE001 - the check below says it
            moved = False
        role = units(bench, N1, case.grid)["role"]
        thrown = node(bench, N1, "/tick-fault?unit=1", "POST")["thrown"]
        case.check(
            "the other station flips while this one fails in every tick",
            moved and role == "sim" and thrown > 10,
            f"moved {moved}, this one {role}, {thrown} faults",
        )
        case.owner_is(N2)
        case.check("without the fault it flips, too", True)
        other.owner_is(N2)
    finally:
        node(bench, N1, "/tick-fault?unit=1", "POST")
        bench.cluster.handover_config({"flip.auto": None})
    for each in (case, other):
        each.finish(N2, 0, "nothing")


def case_save_fault(bench, case: Case) -> None:
    other = Case(bench, "save-fault-other", case.index, offset=5000)

    def saved(each: Case, wall: float) -> bool:
        return saved_after(admin_unit(bench, each.grid).get("save"), wall)

    def within(each: Case, wall: float, seconds: float) -> bool:
        return until(lambda: saved(each, wall), seconds)

    start = time.time()
    case.check("saved before the fault", within(case, start, 30))
    node(bench, N1, f"/tick-fault?unit={case.grid}&save=1", "POST")
    # A save may be on its way already.
    time.sleep(3)
    wall = time.time()
    try:
        case.check("the other station is saved", within(other, wall, 15))
        case.check("this one is not", not saved(case, wall))
    finally:
        thrown = node(bench, N1, "/tick-fault?unit=1", "POST")["thrown"]
    case.check("its save failed", thrown > 0, f"{thrown} faults")
    # The next try comes 10 s after the failed one.
    case.check("saved again without the fault", within(case, time.time(), 20))


def case_cut_before_t(bench, case: Case) -> None:
    grant = case.grant()
    fault(bench, N1, cut=1)
    fault(bench, N2, cut=1)
    case.flip()
    # The owner can't announce without a current shadow; the shadow's stream goes silent and it asks the Registry,
    # whose probe binds it to "not started": the owner keeps the unit at a new epoch and the grant ends.
    wait_until(
        lambda: row(bench, case.grid)["Grant"] is None,
        60,
        "cut-before-t: the grant ends",
    )
    wait_until(
        lambda: units(bench, N2, case.grid)["role"] == "ghost",
        30,
        "cut-before-t: node-2's shadow ends",
    )
    clear_faults(bench)
    r = row(bench, case.grid)
    case.check(
        "node-1 keeps the unit at a new epoch",
        r["Owner"]["Node"] == N1 and r["Epoch"] > grant,
        json.dumps(r),
    )
    case.check(
        "node-2 promised not to start", units(bench, N2, case.grid)["refused"] >= grant
    )
    case.finish(N1, 0, "nothing (node-1 never stopped)")


def case_cut_after_stop(bench, case: Case) -> None:
    grant = case.grant()
    fault(bench, N1, end=1000)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "stopped",
        30,
        "cut-after-stop: node-1 stops at T",
    )
    case.owner_is(N1, timeout=60, epoch_above=grant)
    fault(bench, N1, end=0)
    r = row(bench, case.grid)
    case.check(
        "node-1 owns it at a new epoch",
        r["Owner"]["Node"] == N1 and r["Epoch"] > grant,
        json.dumps(r),
    )
    case.check(
        "node-2 promised not to start", units(bench, N2, case.grid)["refused"] >= grant
    )
    case.finish(N1, before, "the state before the announcement")


def case_next_grant(bench, case: Case) -> None:
    grant = case.grant()
    fault(bench, N1, end=1000, reconcileDelayMs=2000)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "stopped",
        30,
        "next-grant: node-1 stops at T",
    )
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "sim",
        60,
        "next-grant: node-1 owns the unit again",
    )
    time.sleep(3)  # the stopped copy is dropped by now
    fault(bench, N1, end=0, reconcileDelayMs=0)
    case.owner_is(N1, epoch_above=grant)
    unit = units(bench, N1, case.grid)
    case.check("the owner asks nothing", not unit["query"], json.dumps(unit))
    second = None
    try:
        second = case.grant()
        case.flip()
        case.owner_is(N2, timeout=30, epoch_above=second - 1)
    except ClusterError as error:
        case.check("the next grant flips the unit", False, str(error))
    r = row(bench, case.grid)
    case.check(
        "at the first try",
        second is not None and r["Owner"]["Node"] == N2 and r["Epoch"] == second,
        json.dumps(r),
    )
    case.finish(r["Owner"]["Node"], before, "the state before the announcement")


def case_shadow_leftover(bench, case: Case) -> None:
    case.grant()
    before = last_runs(bench, N1, case.grid)
    for name in (N1, N2):
        fault(bench, name, cut=1)
    wait_until(
        lambda: units(bench, N2, case.grid)["query"],
        30,
        "shadow-leftover: node-2 asks about the first grant",
        interval=0.05,
    )
    fault(bench, N2, messageDelayMs=3000)
    wait_until(
        lambda: row(bench, case.grid)["Grant"] is None,
        60,
        "shadow-leftover: the first grant ends",
        interval=0.05,
    )
    second = bench.cluster.post(f"/registry/units/grant?unit={case.grid}&target={N2}")[
        "grant"
    ]
    clear_faults(bench)
    fault(bench, N2, messageDelayMs=3000)
    time.sleep(8)
    r = row(bench, case.grid)
    case.check(
        "the second grant goes on",
        (r["Grant"] or {}).get("Epoch") == second and not r["Probing"],
        json.dumps(r),
    )
    clear_faults(bench)
    try:
        case.flip()
        case.owner_is(N2, timeout=30, epoch_above=second - 1)
    except ClusterError as error:
        case.check("the second grant flips the unit", False, str(error))
    r = row(bench, case.grid)
    case.check(
        "at the first try",
        r["Owner"]["Node"] == N2 and r["Epoch"] == second,
        json.dumps(r),
    )
    case.finish(r["Owner"]["Node"], before, "the state before the announcement")


def case_cut_before_started(bench, case: Case) -> None:
    case.grant()
    fault(bench, N2, started=1000)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "ghost",
        60,
        "cut-before-started: node-1 drops its copy",
    )
    fault(bench, N2, started=0)
    case.check(
        "node-1 learned the start from the Registry", not flips(bench, N1)["stopped"]
    )
    case.finish(N2, before, "the state before the announcement")


def case_two_flips(bench, case: Case) -> None:
    case.grant(N2)
    fault(bench, N1, messageDelayMs=2500)
    fault(bench, N2, messageDelayMs=2500)
    before = last_runs(bench, N1, case.grid)
    case.flip(N1)
    case.owner_is(N2)
    wait_until(
        lambda: row(bench, case.grid)["Owner"]["Node"] == N2,
        60,
        "two-flips: the first flip commits",
    )
    second = bench.cluster.post(f"/registry/units/grant?unit={case.grid}&target={N1}")[
        "grant"
    ]
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "shadow"
        and units(bench, N1, case.grid)["epoch"] == second,
        60,
        "two-flips: node-1 holds the shadow of the second grant",
    )
    time.sleep(1.0)
    middle = last_runs(bench, N2, case.grid)
    node(bench, N2, f"/unit-flip?unit={case.grid}", "POST")
    case.owner_is(N1, epoch_above=second - 1)
    clear_faults(bench)
    wait_until(
        lambda: row(bench, case.grid)["Owner"]["Node"] == N1,
        60,
        "two-flips: the second flip commits",
    )
    case.check(
        "the first flip kept the count", middle >= before, f"{before} -> {middle}"
    )
    case.finish(N1, middle, "the state before the second announcement")


def restart(bench, name: str) -> None:
    bench.cluster.restart_node(name)
    wait_up(bench, name)


def wait_up(bench, name: str) -> None:
    # wait_node_log can match "Game ready" in the killed process's game log: the test routes answer only in the new one.
    def up():
        try:
            node(bench, name, "/unit-fault?announce=0", "POST")
            # Until it serves, its startup clean-up drops what a case spawns.
            return node(bench, name, "/node-state")["state"] == "Serving"
        except Exception:
            return False

    wait_until(up, NODE_TIMEOUT, f"{name} answers again after the restart")


def case_kill_presync(bench, case: Case) -> None:
    case.grant()
    before = last_runs(bench, N1, case.grid)
    sampled_at = time.time()
    wait_until(
        lambda: saved_after(admin_unit(bench, case.grid).get("save"), sampled_at),
        30,
        "kill-presync: the Registry holds a save newer than the sampled run count",
        interval=0.25,
    )
    restart(bench, N1)
    # The shadow's query and the lease race: the probe binds node-2 to "not started" while node-1's lease lasts, and
    # the lost owner's unit then goes to the least loaded node; once the lease is over the grant's target takes it.
    owner = case.owner_any()
    case.finish(owner, before, "the state before the kill")


def case_kill_after_t(bench, case: Case) -> None:
    case.grant()
    fault(bench, N1, end=1000)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    wait_until(
        lambda: any(
            s["unit"] == case.grid and s["saved"] for s in flips(bench, N1)["stopped"]
        ),
        30,
        "kill-after-t: node-1 stopped and saved its final state",
    )
    restart(bench, N1)
    owner = case.owner_any()
    case.finish(owner, before, "the final state (saved before the kill)")


def case_kill_target(bench, case: Case) -> None:
    case.grant()
    case.flip()
    flipped = case.owner_is(N2)
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "ghost",
        30,
        "kill-target: node-1 drops its copy",
    )
    final = runs(flipped)
    restart(bench, N2)
    case.owner_is(N1, timeout=120)
    case.finish(N1, final, "the final state of the flip")


def unload(bench, case: Case) -> int:
    return bench.cluster.post(f"/registry/units/unload?unit={case.grid}")["unload"]


def offline(bench, name: str, grid: int) -> dict:
    return flips(bench, name)["offline"]


def case_offline(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    credited = offline(bench, N2, case.grid)["credits"]
    node(bench, N1, "/test-game-thread-waits", "POST")
    number = unload(bench, case)
    wait_until(
        lambda: row(bench, case.grid)["Offline"],
        60,
        "offline: the Registry takes the unit offline",
    )
    waits = node(bench, N1, "/test-game-thread-waits")["kinds"]
    case.check(
        "parking does not wait for the accounting clock on the game thread",
        not waits.get("wa:offline-accounting-clock", {}).get("count", 0),
        json.dumps(waits),
    )
    r = row(bench, case.grid)
    case.check(
        "offline row: no owner, a sphere, no unload pending",
        r["Owner"]["Node"] == "" and r["Sphere"] is not None and r["Unload"] == 0,
        json.dumps(r),
    )
    parked = offline(bench, N1, case.grid)
    case.check(
        f"node-1 parked for unload {number} and dropped its copy",
        parked["parks"] >= 1 and parked["offline"] >= 1 and not parked["parked"],
        json.dumps(parked),
    )
    time.sleep(5)
    states = {name: station(bench, name, case.grid) for name in (N1, N2)}
    case.check(
        "no node simulates the offline unit",
        not any(s["present"] and not s["ghost"] for s in states.values()),
        json.dumps(states),
    )
    bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={N2}")
    case.owner_is(N2, timeout=60)
    loaded = station(bench, N2, case.grid)
    case.check(
        "every grid of the unit is loaded (the station and its rotor top)",
        loaded.get("groupGrids") == 2,
        json.dumps(loaded),
    )
    credits = offline(bench, N2, case.grid)["credits"] - credited
    case.check(
        "node-2 resumes from the parked save's offline profiles and credits the interval once",
        credits == 1,
        f"credits {credits}",
    )
    case.finish(N2, before, "the state before the unload")


def credits(bench) -> dict[str, int]:
    return {name: offline(bench, name, 0)["credits"] for name in (N1, N2)}


def take_offline(bench, case: Case) -> None:
    unload(bench, case)
    wait_until(
        lambda: row(bench, case.grid)["Offline"],
        60,
        f"{case.name}: the Registry takes the unit offline",
    )


def loading(bench, case: Case, name: str) -> None:
    """Loads the offline unit on ``name`` with its resume held, and waits until the node owns it and holds it."""
    fault(bench, name, resumeHoldMs=20000)
    bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={name}")
    wait_until(
        lambda: units(bench, name, case.grid)["role"] == "sim",
        30,
        f"{case.name}: {name} owns the unit and loads it",
    )
    time.sleep(3)
    case.check(
        f"{name} holds the load: the unit has no grids yet",
        not (s := station(bench, name, case.grid))["present"] or s["ghost"],
        json.dumps(s),
    )


def case_offline_kill_load(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    take_offline(bench, case)
    first = credits(bench)
    loading(bench, case, N2)
    restart(bench, N2)
    owner = case.owner_any(timeout=180)
    after = credits(bench)
    # A restarted node-2 counts from zero.
    gained = after[N1] - first[N1] + after[N2]
    case.check(
        f"the owner after the kill ({owner}) credits the interval once, from the parked save",
        gained == 1 and after[owner] >= 1,
        json.dumps({"before": first, "after": after}),
    )
    case.finish(owner, before, "the state before the unload")


def case_offline_flip_load(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    take_offline(bench, case)
    first = credits(bench)
    loading(bench, case, N2)
    grant = bench.cluster.post(f"/registry/units/grant?unit={case.grid}&target={N1}")[
        "grant"
    ]
    case.owner_is(N2, timeout=60)
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "shadow"
        and units(bench, N1, case.grid)["epoch"] == grant,
        60,
        "offline-flip-load: node-1 shadows the loaded unit",
    )
    time.sleep(2)
    case.flip(N2)
    case.owner_is(N1, epoch_above=grant - 1)
    after = credits(bench)
    case.check(
        "node-2 credits the interval once, node-1 resumes from the flip and credits nothing",
        after[N2] - first[N2] == 1 and after[N1] == first[N1],
        json.dumps({"before": first, "after": after}),
    )
    case.finish(N1, before, "the state before the unload")


def case_offline_refused(bench, case: Case) -> None:
    before = last_runs(bench, N1, case.grid)
    fault(bench, N1, holdOffer=1)
    number = unload(bench, case)
    wait_until(
        lambda: offline(bench, N1, case.grid)["parked"],
        30,
        "offline-refused: node-1 parks the unit",
    )
    # The grant comes after the park: the owner cannot take it parked, and its offer is refused.
    grant = bench.cluster.post(f"/registry/units/grant?unit={case.grid}&target={N2}")[
        "grant"
    ]
    fault(bench, N1, holdOffer=0)
    wait_until(
        lambda: offline(bench, N1, case.grid)["thaws"] >= 1,
        30,
        f"offline-refused: node-1 thaws after the refusal of unload {number}",
    )
    r = row(bench, case.grid)
    case.check(
        "the unit is online with its grant",
        not r["Offline"] and r["Grant"] is not None and r["Grant"]["Epoch"] == grant,
        json.dumps(r),
    )
    bench.cluster.post(f"/registry/units/withdraw?unit={case.grid}")
    owner = case.owner_any()
    case.finish(owner, before, "the state before the unload")


def case_kill_parked(bench, case: Case) -> None:
    floor = last_runs(bench, N1, case.grid)
    fault(bench, N1, holdOffer=1)
    unload(bench, case)
    wait_until(
        lambda: (o := offline(bench, N1, case.grid))["parked"]
        and o["parked"][0]["saved"],
        30,
        "kill-parked: node-1 parked and saved",
    )
    parked = offline(bench, N1, case.grid)["parked"][0]
    restart(bench, N1)
    owner = case.owner_any(timeout=180)
    case.check(
        "not offline: a lost parked owner's unit is reassigned",
        not row(bench, case.grid)["Offline"],
        json.dumps(parked),
    )
    case.finish(owner, floor, "the state before the unload")


def churn(bench, name: str, case: Case, reset: bool = False) -> dict:
    """The grids ``name`` added and removed within 1 km of the station since the last reset."""
    return node(
        bench,
        name,
        f"/entity-churn?x={case.x}&y=0&z=0&radius=1000&reset={int(reset)}",
    )


def round_trips(bench, case: Case) -> dict:
    """Four flips node-1 -> node-2 -> node-1 -> node-2 -> node-1, with a viewer at the station on both nodes (as a
    player there keeps its ghosts full); each node's grid adds and removes near the station.
    """
    bench.cluster.handover_config({"ghost.testViewerAt": f"{case.x},0,0"})
    time.sleep(2)
    for name in (N1, N2):
        churn(bench, name, case, reset=True)
    owner, floor = N1, 0
    for target in (N2, N1, N2, N1):
        grant = case.grant(target)
        floor = last_runs(bench, owner, case.grid)
        case.flip(owner)
        case.owner_is(target, epoch_above=grant - 1)
        wait_until(
            lambda: (r := row(bench, case.grid))["Owner"]["Node"] == target
            and r["Grant"] is None,
            60,
            f"{case.name}: the flip to {target} commits",
        )
        source = owner
        wait_until(
            lambda: units(bench, source, case.grid)["role"] == "ghost",
            30,
            f"{case.name}: {source} drops its final state",
        )
        owner = target
    time.sleep(5)  # the last stopped node's ghost and its detail pass
    counts = {name: churn(bench, name, case) for name in (N1, N2)}
    bench.cluster.handover_config({"ghost.testViewerAt": None})
    case.finish(owner, floor, "the state before the last announcement")
    return counts


def ghost_row(bench, name: str, grid: int) -> dict | None:
    for ghost in node(bench, name, "/ghosts")["ghosts"]:
        if ghost["grid"] == grid:
            return ghost
    return None


def detail_approach(bench, case: Case) -> dict:
    """SE-3033: a viewer on node-2 closes in on a plain ghost of the station from beyond the full range to 500 m.
    Returns where the ghost switched from the shell to the full grid, the rebuilds and node-2's grid adds and removes
    after that, and the priority of its movement snapshots right after the switch and later.
    """
    watch = f"/ghost-watch?source={N1}&grid={case.grid}&detail=auto&keepIds=true"
    node(bench, N2, watch, "POST")
    status = node(bench, N2, "/ghosts")
    full, sync = status["fullRangeMeters"], status["syncMeters"]

    def view(meters: float, aside: float = 0.0) -> None:
        bench.cluster.handover_config(
            {"ghost.testViewerAt": f"{case.x},{meters},{aside}"}
        )

    bench.cluster.handover_config({"ghost.shellAfterSeconds": "3"})
    try:
        view(1.3 * full)
        time.sleep(4)  # the detail pass runs once a second
        outside = ghost_row(bench, N2, case.grid)["detail"]
        # 1.2 of the range away, and 0.85 of it along each of two axes: inside a cube of the range, outside a sphere.
        view(0.85 * full, 0.85 * full)
        # The nodes got a new viewer's place after up to 9 s in the rig.
        end = time.monotonic() + 25
        diagonal = "shell"
        while diagonal == "shell" and time.monotonic() < end:
            time.sleep(1)
            diagonal = ghost_row(bench, N2, case.grid)["detail"]
        view(1.3 * full)
        # A new ghost: this ship is too small for its full one to become a shell again (ShellSavesLittle).
        time.sleep(10)
        node(bench, N2, f"/ghost-watch?grid={case.grid}", "DELETE")
        node(bench, N2, watch, "POST")
        wait_until(
            lambda: ghost_row(bench, N2, case.grid)["detail"] == "shell",
            30,
            f"{case.name}: the ghost is a shell again at {1.3 * full:.0f} m",
        )
        view(0.85 * full)
        switched = wait_until(
            lambda: (g := ghost_row(bench, N2, case.grid))["detail"] == "full" and g,
            30,
            f"{case.name}: the ghost is full at {0.85 * full:.0f} m",
        )
        rebuilds = node(bench, N2, "/ghosts")["rebuilds"]
        churn(bench, N2, case, reset=True)
        # In and out again, short of the range where the full grid gives way to the shell.
        for meters in (0.9 * sync, 1800, 500, 1.05 * sync):
            view(meters)
            time.sleep(4)
        last = ghost_row(bench, N2, case.grid)
        return {
            "fullRange": full,
            "sync": sync,
            "outside": outside,
            "diagonal": diagonal,
            "switchedAt": 0.85 * full,
            "boosted": switched["highPriority"],
            "boostedLater": last["highPriority"],
            "detail": last["detail"],
            "churn": churn(bench, N2, case),
            "rebuildsAfter": node(bench, N2, "/ghosts")["rebuilds"] - rebuilds,
        }
    finally:
        bench.cluster.handover_config(
            {"ghost.testViewerAt": None, "ghost.shellAfterSeconds": None}
        )
        node(bench, N2, f"/ghost-watch?grid={case.grid}", "DELETE")


def check_detail_approach(case: Case, results: dict) -> None:
    off, on = results["off"], results["on"]
    case.check(
        "off: the ghost becomes full inside the sync distance (the behavior before)",
        off["outside"] == "shell" and off["switchedAt"] < off["sync"],
        json.dumps(off),
    )
    case.check(
        "off: the range is the straight distance, on: the cube the game replicates by",
        off["diagonal"] == "shell" and on["diagonal"] == "full",
        json.dumps({"off": off["diagonal"], "on": on["diagonal"]}),
    )
    case.check(
        "on: the ghost becomes full beyond the sync distance",
        on["outside"] == "shell" and on["switchedAt"] > on["sync"],
        json.dumps(on),
    )
    case.check(
        "on: no replacement from there to 500 m and back out to the sync distance",
        on["rebuildsAfter"] == 0
        and on["detail"] == "full"
        and on["churn"]["adds"] == 0
        and on["churn"]["removes"] == 0,
        json.dumps(on),
    )
    case.check(
        "on: the new entity's movement is sent at high priority, for a few seconds",
        on["boosted"] and not on["boostedLater"],
        json.dumps(on),
    )


def case_keep_entity(bench, case: Case) -> None:
    """SE-2916: a flip keeps the unit's grid entity on both nodes; ghost.keepEntity off shows the behavior before.
    SE-3033: nor does a detail switch replace it where a client has it."""
    results = {}
    approach = {}
    shell = {"ghost.shellAfterSeconds": "3"}
    bench.cluster.handover_config({"ghost.keepEntity": "false", **shell})
    try:
        time.sleep(2)
        results["off"] = round_trips(bench, case)
        approach["off"] = detail_approach(
            bench, Case(bench, case.name + "-approach-off", case.index, offset=15000.0)
        )
    finally:
        bench.cluster.handover_config({"ghost.keepEntity": None})
    time.sleep(2)
    approach["on"] = detail_approach(
        bench, Case(bench, case.name + "-approach-on", case.index, offset=17000.0)
    )
    bench.record("keep-entity-detail-approach", approach)
    bench.cluster.handover_config({"ghost.shellAfterSeconds": None})
    check_detail_approach(case, approach)
    results["on"] = round_trips(
        bench, Case(bench, case.name + "-on", case.index, offset=5000.0)
    )
    results["dynamic"] = round_trips(
        bench,
        Case(bench, case.name + "-dynamic", case.index, static=False, offset=10000.0),
    )
    bench.record("keep-entity-churn", results)
    for name in (N1, N2):
        status = node(bench, name, "/ghosts")
        bench.record(f"keep-entity-kept-{name}", status["kept"])
        bench.record(
            f"keep-entity-rebuild-causes-{name}", status["shadow"].get("rebuildCauses")
        )
    print(json.dumps(results), flush=True)
    off = results["off"]
    case.check(
        "off: the flips replaced the grid (the behavior before)",
        sum(c["removes"] for c in off.values()) > 0,
        json.dumps(off),
    )
    for label in ("on", "dynamic"):
        for name, counts in results[label].items():
            case.check(
                f"{label}: {name} removed no grid",
                counts["removes"] == 0,
                json.dumps(counts),
            )
            case.check(
                f"{label}: {name} added the grid at most once (its first shadow)",
                counts["adds"] <= (1 if name == N2 else 0),
                json.dumps(counts),
            )


ARRIVAL_FRAMES = 60
ARRIVAL_GRACE = 3


def arrival_grace(bench) -> None:
    """A short unit.arrivalGraceSeconds; a build without the key (before SE-2961) keeps none to shorten."""
    try:
        bench.cluster.handover_config({"unit.arrivalGraceSeconds": str(ARRIVAL_GRACE)})
    except (
        Exception
    ) as exception:  # noqa: BLE001 - the build before the fix rejects the key
        bench.record("arrival-grace-config", str(exception))


def watch_arrival(bench, name: str, unit: int) -> None:
    node(
        bench,
        name,
        f"/trash-test-arrival-watch?units={unit}&frames={ARRIVAL_FRAMES}",
        "POST",
    )


def arrival(bench, case: Case, name: str, grids: int) -> list:
    """The trash's view of each grid of the unit over its first frames on ``name``."""
    return wait_until(
        lambda: len(rows := node(bench, name, "/trash-test-arrival-watch")) >= grids
        and all(r["frames"] >= ARRIVAL_FRAMES for r in rows)
        and rows,
        60,
        f"{case.name}: {name} watched the unit's {grids} grids start",
    )


def check_arrival(case: Case, rows: list, start: str) -> None:
    case.check(
        f"{start}: the trash could take no grid in its first {ARRIVAL_FRAMES} frames",
        all(r["eligible"] == 0 for r in rows),
        json.dumps(rows),
    )
    case.bench.record(f"{case.name}-{start}", rows)


def after_grace(bench, name: str) -> list:
    """The trash's view of the grids once their grace is over, or 15 s later if it never ends. The grace starts at the
    arrival on ``name``, some time after the flip or the load was asked for."""
    deadline = time.monotonic() + ARRIVAL_GRACE + 15
    while True:
        rows = node(bench, name, "/trash-test-arrival-watch")
        if not any(r["graceNow"] for r in rows) or time.monotonic() > deadline:
            return rows
        time.sleep(0.25)


def case_trash_arrival(bench, case: Case) -> None:
    arrival_grace(bench)
    watch_arrival(bench, N2, case.grid)
    case.grant()
    case.flip()
    case.owner_is(N2)
    check_arrival(case, arrival(bench, case, N2, 2), "flip to node-2")
    watch_arrival(bench, N1, case.grid)
    unload(bench, case)
    wait_until(
        lambda: row(bench, case.grid)["Offline"],
        60,
        "trash-arrival: the Registry takes the unit offline",
    )
    bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={N1}")
    case.owner_is(N1, timeout=60)
    check_arrival(case, arrival(bench, case, N1, 2), "load on node-1")
    rows = after_grace(bench, N1)
    case.check(
        "after the grace the rotor link keeps both grids",
        len(rows) == 2 and not any(r["graceNow"] or r["eligibleNow"] for r in rows),
        json.dumps(rows),
    )


def case_trash_debris(bench, case: Case) -> None:
    arrival_grace(bench)
    watch_arrival(bench, N2, case.grid)
    case.grant()
    case.flip()
    case.owner_is(N2)
    check_arrival(case, arrival(bench, case, N2, 1), "flip to node-2")
    rows = after_grace(bench, N2)
    case.check(
        "abandoned debris is the trash's again once the grace ends",
        len(rows) == 1 and rows[0]["eligibleNow"] and not rows[0]["graceNow"],
        json.dumps(rows),
    )


# SE-3029: the unit's station and the one on node-2 are dynamic and at rest. With the default join gap the unit pass
# would merge the two into one unit as soon as they are on one node and touch.
OVERLAP_CONFIG = {"unit.restJoinMeters": "0"}
# --red: the switch that turns each case's fix off. The case then fails at the checks its description names.
RED = False
RED_CONFIG = {
    "overlap-refused": {"flip.resumeInPlace": "false"},
    "overlap-refused-bodies": {"flip.resumeInPlace": "false"},
    "overlap-placed": {"unit.refusedSeconds": "0"},
    "inside-rest": {"flip.overlapShapes": "false"},
    "inside-fly-out": {"flip.overlapGuard": "false"},
    "wall-stop": {"ghost.softWallMps": "0"},
    "wall-eject": {"ghost.softWallMps": "0"},
}
# The unit's armor row is 16 blocks along +x from its origin, and so is the second station's: with the second one
# this far along +x, their end faces are 12 m apart.
AHEAD = 40.0 + 12.0


def obstacle(
    bench, case: Case, dx: float, dy: float, dz: float, static: bool = False
) -> int:
    """A second station, simulated on node-2 and moved by (dx, dy, dz) from the unit's: what the unit arrives at."""
    grid = node(
        bench,
        N2,
        f"/shadow-test-spawn?x={case.x + dx}&y={dy}&z={dz}&owner=0&pb=0"
        f"&static={int(static)}&name=overlap-obstacle",
        "POST",
    )["grid"]
    wait_until(
        lambda: station(bench, N2, grid).get("present"),
        30,
        f"{case.name}: node-2 simulates the second station",
    )
    return grid


def ghosted(bench, case: Case, other: int) -> None:
    """node-1 shows the second station as a full ghost: what its wall stops the unit at."""
    node(
        bench,
        N1,
        f"/ghost-watch?source={N2}&grid={other}&detail=full&keepIds=true",
        "POST",
    )
    wait_until(
        lambda: station(bench, N1, other).get("ghost"),
        30,
        f"{case.name}: node-1 has the ghost of the second station",
    )


def blocks(bench, name: str, grid: int) -> int:
    return station(bench, name, grid).get("blocks", 0)


def entity(bench, name: str, grid: int) -> dict:
    """Position and speed of a grid on a node."""
    return node(bench, name, f"/lifecycle-test-state?ids={grid}")["entities"][0]


def seat(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/overlap-test-seat?grid={grid}")


def take_seat(bench, case: Case) -> int:
    """A cockpit on the unit's station with a body in it; returns the body's id."""
    seated = node(bench, N1, f"/overlap-test-seat?grid={case.grid}", "POST")
    case.check("a pilot sits in the unit", seated["seated"] == 1, json.dumps(seated))
    # The unit's saves and its shadow stream carry the new block and its pilot from the next pass on.
    time.sleep(3)
    return seated["pilots"][0]


def check_seat(bench, case: Case, name: str, pilot: int, when: str) -> None:
    """One body in the seat and none beside it. On the node that had the unit it is the same body; a takeover builds
    the pilot from the seat's builder."""
    now = seat(bench, name, case.grid)
    case.check(
        f"the pilot is in its seat on {name} {when}",
        now["seated"] == 1
        and now["beside"] == 0
        and (name != N1 or now["pilots"] == [pilot]),
        json.dumps(now),
    )


def simulated_on(bench, label: str, name: str, grid: int, timeout: float = 60) -> None:
    """Waits until ``name`` simulates the grid and the other node does not. Once two units rest box to box on one
    node the unit pass makes them one unit, so the unit's own row is no measure there.
    """
    away = N1 if name == N2 else N2

    def ready():
        here, there = station(bench, name, grid), station(bench, away, grid)
        return (
            here.get("present")
            and not here.get("ghost")
            and not (there.get("present") and not there.get("ghost"))
        )

    wait_until(ready, timeout, f"{label}: {name} simulates grid {grid}")


def check_whole(bench, case: Case, full: dict, owner: str, other: int) -> None:
    """Neither station lost a block: the unit's on ``owner``, the second one on node-2."""
    now = {case.grid: blocks(bench, owner, case.grid), other: blocks(bench, N2, other)}
    case.check("no block lost on either station", now == full, json.dumps([full, now]))


def with_overlap_config(bench, case: Case, body, **extra) -> None:
    config = {
        **OVERLAP_CONFIG,
        **extra,
        **(RED_CONFIG.get(case.name, {}) if RED else {}),
    }
    bench.cluster.handover_config(config)
    try:
        time.sleep(2)
        body()
    finally:
        bench.cluster.handover_config({key: CONFIG.get(key) for key in config})


def held_until_given_back(bench, case: Case, holds: int, abandons: int) -> dict:
    """node-2 answers the announcements with "overlap" until node-1 gives the grant back; returns node-2's counters."""
    wait_until(
        lambda: flips(bench, N1)["abandons"] > abandons,
        40,
        f"{case.name}: the owner gives the grant back",
    )
    wait_until(
        lambda: row(bench, case.grid)["Grant"] is None,
        30,
        f"{case.name}: the Registry clears the grant",
    )
    wait_until(
        lambda: units(bench, N2, case.grid)["role"] == "ghost",
        30,
        f"{case.name}: node-2's shadow ends",
    )
    status = flips(bench, N2)
    case.check(
        "node-2 held more acks than flip.attempts: the wait does not count them",
        status["overlapHolds"] - holds > int(CONFIG["flip.attempts"]),
        json.dumps(status),
    )
    r = row(bench, case.grid)
    case.check("node-1 keeps the unit", r["Owner"]["Node"] == N1, json.dumps(r))
    case.check("node-1 never stopped", units(bench, N1, case.grid)["role"] == "sim")
    return status


def case_overlap_held(bench, case: Case) -> None:
    with_overlap_config(
        bench,
        case,
        lambda: overlap_held(bench, case),
        **{"flip.overlapWaitSeconds": "3"},
    )


def overlap_held(bench, case: Case) -> None:
    # The second station's armor row is 1 m, 0.6 m and 0.4 m off the unit's: cube inside cube on every axis.
    other = obstacle(bench, case, 1.0, 0.6, 0.4)
    pilot = take_seat(bench, case)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    case.grant()
    holds = flips(bench, N2)["overlapHolds"]
    counted = flips(bench, N1)
    case.flip()
    held_until_given_back(bench, case, holds, counted["abandons"])
    case.check(
        "node-1 did not count the held announcements",
        flips(bench, N1)["heldAnnouncements"] > counted["heldAnnouncements"],
        json.dumps(flips(bench, N1)),
    )
    check_seat(bench, case, N1, pilot, "after the holds")
    check_whole(bench, case, full, N1, other)
    # Clear of the second station, the unit is taken over. The ghost on node-2 follows the move first.
    node(bench, N1, f"/lifecycle-test-move?grid={case.grid}&dx=0&dy=100&dz=0", "POST")
    time.sleep(3)
    case.grant()
    holds = flips(bench, N2)["overlapHolds"]
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    case.check(
        "moved clear, the flip is not held",
        flips(bench, N2)["overlapHolds"] == holds,
        json.dumps(flips(bench, N2)),
    )
    check_seat(bench, case, N2, pilot, "after the flip")
    check_whole(bench, case, full, N2, other)
    case.finish(N2, before, "the state before the announcement")


PLACED_WATCH_SECONDS = 120


def case_overlap_placed(bench, case: Case) -> None:
    config = {
        "unit.placement": "true",
        "unit.idleSeconds": "3600",
        # Above the 20 s from which the Registry takes a grant given back for a refused one.
        "flip.overlapWaitSeconds": "22",
        **(RED_CONFIG[case.name] if RED else {}),
    }
    bench.cluster.handover_config(config)
    try:
        overlap_placed(bench, case)
    finally:
        bench.cluster.handover_config({key: CONFIG.get(key) for key in config})


def trash_removal_off(bench, label: str) -> None:
    trash = node(bench, N1, "/admin-sync-trash")
    node(
        bench,
        N1,
        f"/admin-sync-trash-upload?enable=false&blockCount={trash['BlockCountThreshold']}"
        f"&voxelAge={trash['VoxelAgeThreshold']}",
        "POST",
    )
    wait_until(
        lambda: not any(
            node(bench, name, "/admin-sync-trash")["TrashRemovalEnabled"]
            for name in (N1, N2)
        ),
        30,
        f"{label}: the trash removal is off",
    )


def node_closed(bench, name: str) -> bool:
    return not any(
        r["Node"] == name and r["State"] in (0, "Active")
        for r in bench.cluster.get("/registry/nodes")
    )


def seconds_until(ready, timeout: float) -> float | None:
    started = time.time()
    while time.time() - started < timeout:
        if ready():
            return round(time.time() - started, 1)
        time.sleep(0.5)
    return None


def overlap_placed(bench, case: Case) -> None:
    def grants() -> list[str]:
        """The Gateway's lines about grants of the unit to node-2."""
        log = (bench.run_root / "gateway.log").read_text(errors="replace")
        return re.findall(rf"Unit placement: unit {case.grid} granted to {N2} .*", log)

    def refused_once(count: int, what: str) -> None:
        wait_until(
            lambda: len(grants()) > count, 60, f"overlap-placed: {what}: a grant"
        )
        # Before the fix the next grant comes within a second of the give-back.
        wait_until(
            lambda: row(bench, case.grid)["Grant"] is None or len(grants()) > count + 1,
            60,
            f"overlap-placed: {what}: the grant goes back",
        )

    # The game's trash removal took the idle unit after six minutes, and node-1 closed early on the red arm.
    trash_removal_off(bench, case.name)
    # Static, so the unit is the one placement moves.
    other = obstacle(bench, case, 1.0, 0.6, 0.4, static=True)
    refused_once(0, "at rest inside the station")
    time.sleep(PLACED_WATCH_SECONDS)
    ordered = grants()
    bench.record("overlap-placed-grants", ordered)
    case.check(
        f"the refused takeover is not ordered again within {PLACED_WATCH_SECONDS} s",
        len(ordered) == 1,
        f"{len(ordered)} grants",
    )
    case.check(
        "node-1 simulates the unit",
        units(bench, N1, case.grid)["role"] == "sim",
    )
    bench.cluster.handover_config({"unit.idleSeconds": "5"})
    unloaded = seconds_until(lambda: row(bench, case.grid)["Offline"], 90)
    bench.record("overlap-placed-unload-seconds", unloaded)
    case.check("the idle unit unloads", unloaded is not None, f"{unloaded} s")
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    # Both back where they were, for the drain.
    for grid, name in ((other, N2), (case.grid, N1)):
        wait_until(
            lambda: not row(bench, grid)["Unload"] or row(bench, grid)["Offline"],
            60,
            "overlap-placed: no unload is under way",
        )
        if row(bench, grid)["Offline"]:
            before = len(grants())
            bench.cluster.post(f"/registry/units/load?unit={grid}&node={name}")
            simulated_on(bench, case.name, name, grid)
            if grid == case.grid:
                refused_once(before, "loaded again")
    bench.cluster.nodes_stop("remove", N1, reason="SE-3230")

    drained = seconds_until(lambda: node_closed(bench, N1), 330)
    bench.record("overlap-placed-drain-seconds", drained)
    bench.record("overlap-placed-grants-all", grants())
    case.check(
        "node-1 closes without waiting for its patience",
        drained is not None and drained < 60,
        f"{drained} s",
    )


def case_drain_idle(bench, case: Case) -> None:
    config = {
        "unit.placement": "true",
        "unit.idleSeconds": "3600",
        "offline.observeSeconds": "180",  # as deployed
    }
    trash_removal_off(bench, case.name)

    def spawn(name: str, y: int) -> list[int]:
        return [
            node(
                bench,
                name,
                f"/changes-ship?x={case.x + 500 * i}&y={y}&z=0&armor=100",
                "POST",
            )["grid"]
            for i in range(IDLE_SHIPS)
        ]

    ships = spawn(N1, 20000)
    # node-2 has as many of its own: an empty node sleeps, and its load says nothing.
    spawn(N2, -20000)
    for grid in ships:
        wait_until(
            lambda: units(bench, N1, grid)["role"] == "sim",
            60,
            f"drain-idle: node-1 owns ship {grid}",
        )
    bench.cluster.handover_config(config)

    def rows() -> list[dict]:
        return [r for r in bench.cluster.get("/registry/units") if r["Unit"] in ships]

    def reset(name: str) -> None:
        node(bench, name, "/ghost-bench-sample?grids=&reset=true")

    def load(name: str) -> dict:
        sample = node(bench, name, "/ghost-bench-sample?grids=")
        return {
            "simSpeed": round(sample["frames"] / sample["seconds"] / 60, 3),
            "busyUsPerFrame": round(sample["busyUs"] / max(1, sample["frames"])),
        }

    def window(name: str) -> dict:
        reset(name)
        time.sleep(20)
        return load(name)

    def placed(what: str) -> set[int]:
        """The ships the Gateway's placement did this to."""
        log = (bench.run_root / "gateway.log").read_text(errors="replace")
        return {
            int(grid)
            for grid in re.findall(rf"Unit placement: unit (\d+) {what}", log)
            if int(grid) in ships
        }

    loads = {"node-1 with the ships": window(N1), "node-2 before": window(N2)}
    in_flight = 0
    left = None
    reset(N2)
    started = time.time()
    bench.cluster.nodes_stop("remove", N1, reason="SE-3231")

    def drained() -> bool:
        nonlocal in_flight, left
        now = rows()
        in_flight = max(in_flight, sum(r["Grant"] is not None for r in now))
        if left is None and all(r["Offline"] or r["Owner"]["Node"] == N2 for r in now):
            left = round(time.time() - started, 1)
        return node_closed(bench, N1)

    closed = seconds_until(drained, 330)
    loads["node-2 during the drain"] = load(N2)
    unloaded = placed("unloaded")
    loads["node-2 with the ships"] = window(N2)
    case.check(
        "node-1 closes within a minute",
        closed is not None and closed < 60,
        f"{closed} s, the last ship left it after {left} s",
    )
    case.check(
        "every ship went to node-2, none was asked to unload on node-1",
        placed(f"granted to {N2}") == set(ships) and not unloaded,
        f"{len(placed(f'granted to {N2}'))} granted, {len(unloaded)} unloaded",
    )
    case.check(
        "at most 8 ships were on their way at once (unit.maxPendingMoves)",
        in_flight <= 8,
        f"{in_flight}",
    )
    bench.cluster.handover_config({"unit.idleSeconds": "5"})
    offline = seconds_until(lambda: all(r["Offline"] for r in rows()), 330)
    case.check(
        "every ship unloads on node-2",
        offline is not None and len(rows()) == len(ships),
        f"{offline} s",
    )
    bench.record(
        "drain-idle",
        {
            "ships": len(ships),
            "closedSeconds": closed,
            "leftSeconds": left,
            "maxInFlight": in_flight,
            "offlineSeconds": offline,
            "loads": loads,
        },
    )
    print(
        f"  closed {closed} s, left {left} s, in flight {in_flight}, offline {offline} s"
    )
    print(f"  {json.dumps(loads)}", flush=True)


def case_overlap_refused(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: overlap_refused(bench, case))


def overlap_refused(bench, case: Case) -> None:
    other = obstacle(bench, case, 1.0, 0.6, 0.4)
    pilot = take_seat(bench, case)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    grant = case.grant()
    refusals = flips(bench, N2)["overlapRefusals"]
    in_place = flips(bench, N1)["resumesInPlace"]
    fault(bench, N2, blindAnnounce=1)
    before = last_runs(bench, N1, case.grid)
    case.flip()
    wait_until(
        lambda: flips(bench, N2)["overlapRefusals"] > refusals,
        30,
        "overlap-refused: node-2 does not start on the end marker",
    )
    refused_at = time.time()
    case.owner_is(N1, timeout=60, epoch_above=grant)
    waited = time.time() - refused_at
    fault(bench, N2, blindAnnounce=0)
    r = row(bench, case.grid)
    case.check(
        "node-1 owns it at a new epoch",
        r["Owner"]["Node"] == N1 and r["Epoch"] > grant,
        json.dumps(r),
    )
    case.check(
        "node-2 promised not to start", units(bench, N2, case.grid)["refused"] >= grant
    )
    case.check(
        "node-2 never simulated the unit",
        not any(
            entry["role"] == "sim" and entry["wallMs"] >= case.started_ms
            for entry in units(bench, N2, case.grid)["history"] or []
        ),
        json.dumps(units(bench, N2, case.grid)["history"]),
    )
    bench.record("overlap-refused-resume-seconds", round(waited, 1))
    case.check(
        "node-1 resumed the unit in the entity it had",
        flips(bench, N1)["resumesInPlace"] == in_place + 1,
        json.dumps(flips(bench, N1)),
    )
    check_seat(bench, case, N1, pilot, "after the resume")
    check_whole(bench, case, full, N1, other)
    case.finish(N1, before, "the state before the announcement")


def block_bodies(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/block-bodies?grid={grid}")


def broken_bodies(state: dict) -> list:
    """The bodies of the grid's blocks that lost their rigid body, are out of the Havok world or, a connector's or a
    door's, are not in the grid's collision group; and any but a door's leaf that left its place.
    """
    return [
        body
        for body in state["bodies"]
        if (
            not (body["body"] and body["inWorld"])
            or not (
                body["gridGroup"] or body["name"] in ("MyCollector", "MyShipMergeBlock")
            )
            or ("Door" not in body["name"] and body["offset"] > 0.5)
        )
    ]


def check_bodies(bench, case: Case, name: str, when: str) -> dict:
    # The connector makes its detector again in the frames after its body entered the world.
    deadline = time.time() + 5
    while broken_bodies(state := block_bodies(bench, name, case.grid)):
        if time.time() > deadline:
            break
        time.sleep(0.2)
    case.check(
        f"the blocks' bodies are whole on {name} {when}",
        len(state["bodies"]) >= 5 and not broken_bodies(state),
        json.dumps(state),
    )
    return state


def move_door(bench, case: Case) -> list:
    """Opens and closes the unit's door on node-1; returns the places of its leaves' bodies, [open, closed]."""
    places = []
    for ratio in (1, 0):
        node(bench, N1, f"/block-bodies-door?grid={case.grid}&open={ratio}", "POST")
        wait_until(
            lambda: node(bench, N1, f"/block-bodies-door?grid={case.grid}")["ratio"]
            == ratio,
            15,
            f"{case.name}: the door moves to {ratio}",
        )
        time.sleep(0.5)
        places.append(node(bench, N1, f"/block-bodies-door?grid={case.grid}")["leaves"])
    return places


def farthest(some: list, others: list) -> float:
    return max(math.dist(one, other) for one, other in zip(some, others, strict=True))


def case_overlap_refused_bodies(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: overlap_refused_bodies(bench, case))


def overlap_refused_bodies(bench, case: Case, pilot: bool = True) -> None:
    # A neighbor keeps the Havok world: alone in it, the unit gets its old collision id back and no update is queued.
    node(bench, N1, f"/overlap-test-row?x={case.x}&y=150&z=0", "POST")
    groups = [check_bodies(bench, case, N1, "before the first stop")["group"]]
    # The small ship has no door.
    door = move_door(bench, case) if pilot else None
    obstacle(bench, case, 1.0, 0.6, 0.4)
    seated = take_seat(bench, case) if pilot else None
    before = last_runs(bench, N1, case.grid)
    fault(bench, N2, blindAnnounce=1)
    for turn in range(1, 4):
        in_place = flips(bench, N1)["resumesInPlace"]
        grant_after_refusal(bench, case)
        grant = units(bench, N2, case.grid)["epoch"]
        case.flip()
        case.owner_is(N1, timeout=60, epoch_above=grant)
        case.check(
            f"resume {turn} is in place",
            flips(bench, N1)["resumesInPlace"] == in_place + 1,
            json.dumps(flips(bench, N1)),
        )
        groups.append(check_bodies(bench, case, N1, f"after resume {turn}")["group"])
        if pilot:
            check_seat(bench, case, N1, seated, f"after resume {turn}")
    fault(bench, N2, blindAnnounce=0)
    case.check(
        "every resume gave the unit a new collision id",
        len(set(groups)) == len(groups),
        json.dumps(groups),
    )
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=5", "POST")
    time.sleep(3)
    check_bodies(bench, case, N1, "after 3 s of flight")
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=0", "POST")
    if door:
        now = move_door(bench, case)
        case.check(
            "the door opens and closes, its leaves where they were before the first stop",
            len(now[0]) == 2
            and farthest(*now) > 0.5
            and farthest(door[0], now[0]) < 0.1
            and farthest(door[1], now[1]) < 0.1,
            json.dumps([door, now]),
        )
    dock(bench, case)
    case.finish(N1, before, "the state before the first announcement")


def case_overlap_refused_small_bodies(bench, case: Case) -> None:
    with_overlap_config(
        bench, case, lambda: overlap_refused_bodies(bench, case, pilot=False)
    )


def dock(bench, case: Case) -> None:
    node(bench, N1, f"/block-bodies-dock?grid={case.grid}", "POST")
    try:
        wait_until(
            lambda: node(bench, N1, f"/block-bodies-connect?grid={case.grid}", "POST")[
                "status"
            ]
            == "Connected",
            15,
            "a ship docks",
        )
    except Exception:  # noqa: BLE001 - the check below reports it
        pass
    state = block_bodies(bench, N1, case.grid)
    case.check(
        "another ship docks at the connector",
        state["status"] == "Connected",
        json.dumps(state),
    )


def case_overlap_refused_locked_bodies(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: overlap_refused_locked_bodies(bench, case))


def overlap_refused_locked_bodies(bench, case: Case) -> None:
    node(bench, N1, f"/overlap-test-row?x={case.x}&y=150&z=0", "POST")
    dock(bench, case)
    wait_until(
        lambda: len(
            node(bench, N1, f"/lifecycle-test-state?ids={case.grid}")["entities"][0][
                "unitGrids"
            ]
        )
        == 2,
        30,
        f"{case.name}: the unit holds the docked ship",
    )
    time.sleep(3)
    obstacle(bench, case, 1.0, 0.6, 0.4)
    before = last_runs(bench, N1, case.grid)
    fault(bench, N2, blindAnnounce=1)
    built = flips(bench, N1)["refusedResumesRebuilt"]
    grant_after_refusal(bench, case)
    grant = units(bench, N2, case.grid)["epoch"]
    case.flip()
    case.owner_is(N1, timeout=60, epoch_above=grant)
    fault(bench, N2, blindAnnounce=0)
    case.check(
        "the unit is built again",
        flips(bench, N1)["refusedResumesRebuilt"] == built + 1,
        json.dumps(flips(bench, N1)),
    )
    state = check_bodies(bench, case, N1, "after the resume")
    case.check(
        "the docked ship is still locked",
        state["status"] == "Connected",
        json.dumps(state),
    )
    case.finish(N1, before, "the state before the announcement")


def sensors(bench, name: str, case: Case, action: str = "", method: str = "POST"):
    return node(
        bench,
        name,
        f"/sensor-blocks{action}{'&' if '?' in action else '?'}grid={case.grid}",
        method if action else "GET",
    )


def until(ready, seconds: float) -> bool:
    end = time.time() + seconds
    while not (done := ready()) and time.time() < end:
        time.sleep(0.2)
    return bool(done)


def check_collects(bench, case: Case, name: str, when: str) -> None:
    before = sensors(bench, name, case)["collector"]["kg"]
    sensors(bench, name, case, "-ore")
    taken = until(lambda: sensors(bench, name, case)["collector"]["kg"] > before, 8)
    case.check(
        f"the collector picks up ore on {name} {when}",
        taken,
        json.dumps(sensors(bench, name, case)),
    )


def check_merges(bench, case: Case, name: str, when: str) -> int:
    """Puts a ship of 2 blocks in front of the merge block; returns the block count of the merged ship."""
    before = sensors(bench, name, case)["blocks"]
    sensors(bench, name, case, "-partner")

    def merged() -> bool:
        now = sensors(bench, name, case)
        return now["blocks"] == before + 2 and all(m["locked"] for m in now["merge"])

    case.check(
        f"the merge block merges another ship on {name} {when}",
        until(merged, 15),
        json.dumps([before, sensors(bench, name, case)]),
    )
    return before + 2


def start_in_place(bench, case: Case) -> None:
    starts = node(bench, N2, "/ghosts")["kept"]["starts"]
    case.grant()
    case.flip()
    case.owner_is(N2)
    kept = node(bench, N2, "/ghosts")["kept"]
    case.check(
        "node-2 started it in place", kept["starts"] == starts + 1, json.dumps(kept)
    )


def case_start_bodies(bench, case: Case) -> None:
    check_bodies(bench, case, N1, "before the flip")
    check_collects(bench, case, N1, "before the flip")
    before = last_runs(bench, N1, case.grid)
    start_in_place(bench, case)
    check_bodies(bench, case, N2, "after the start")
    check_collects(bench, case, N2, "after the start")
    case.finish(N2, before, "the state before the announcement")


def case_start_small_bodies(bench, case: Case) -> None:
    check_bodies(bench, case, N1, "before the flip")
    start_in_place(bench, case)
    check_bodies(bench, case, N2, "after the start")
    node(bench, N2, f"/shadow-test-push?grids={case.grid}&mps=5", "POST")
    time.sleep(3)
    check_bodies(bench, case, N2, "after 3 s of flight")
    node(bench, N2, f"/shadow-test-push?grids={case.grid}&mps=0", "POST")
    check_collects(bench, case, N2, "after the start")
    check_merges(bench, case, N2, "after the start")


def case_start_merged_small_bodies(bench, case: Case) -> None:
    merged = check_merges(bench, case, N1, "before the flip")
    time.sleep(4)  # the unit's shadow stream and saves take the merged ship along
    start_in_place(bench, case)
    time.sleep(3)
    now = sensors(bench, N2, case)
    case.check(
        "the merged ship is still one ship, its merge blocks locked",
        now["blocks"] == merged
        and len(now["merge"]) == 2
        and all(m["locked"] and m["working"] for m in now["merge"]),
        json.dumps([merged, now]),
    )
    sensors(bench, N2, case, "-switch?on=0")
    parted = until(lambda: sensors(bench, N2, case)["blocks"] == merged - 2, 10)
    case.check(
        "switched off, the merge blocks let the other ship go",
        parted,
        json.dumps(sensors(bench, N2, case)),
    )


def case_start_off_small_bodies(bench, case: Case) -> None:
    def idle(state: dict) -> bool:
        # The game gives a collector that is built switched off its body all the same, as after a world load.
        return not any(
            part["on"] or part["working"]
            for part in (state["collector"], *state["merge"])
        ) and not any(merge["inWorld"] for merge in state["merge"])

    sensors(bench, N1, case, "-switch?on=0")
    time.sleep(4)
    before = sensors(bench, N1, case)
    start_in_place(bench, case)
    sensors(bench, N2, case, "-ore")
    time.sleep(3)
    now = sensors(bench, N2, case)
    case.check(
        "a collector and a merge block that are switched off stay off",
        idle(before) and idle(now) and now["collector"]["kg"] == 0,
        json.dumps([before, now]),
    )
    sensors(bench, N2, case, "-switch?on=1")
    time.sleep(1)
    check_collects(bench, case, N2, "once switched on")


def case_connector_callback(bench, case: Case) -> None:
    for arm in ("nobody", "closed"):
        node(bench, N1, f"/block-bodies-callback?grid={case.grid}&arm={arm}", "POST")
        time.sleep(2)
        try:
            alive = "epoch" in units(bench, N1, case.grid)
        except Exception as exception:  # noqa: BLE001 - a stopped node is the finding
            alive = False
            print(f"node-1 after {arm}: {exception}", flush=True)
        case.check(f"node-1 lives on ({arm})", alive)
        if not alive:
            return


def case_touching_taken(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: touching_taken(bench, case))


def touching_taken(bench, case: Case) -> None:
    # One block and 3 cm beside the unit's armor row: the faces of the two rows 3 cm apart.
    other = obstacle(bench, case, 0.0, 0.0, 2.53)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    case.grant()
    counts = {key: flips(bench, N2)[key] for key in ("overlapHolds", "overlapRefusals")}
    attempts = flips(bench, N1)["attempts"]
    before = last_runs(bench, N1, case.grid)
    case.flip()
    case.owner_is(N2)
    status = flips(bench, N2)
    case.check(
        "a unit that touches another is taken over: no hold, no refusal",
        all(status[key] == value for key, value in counts.items()),
        json.dumps(status),
    )
    case.check("one announcement", flips(bench, N1)["attempts"] - attempts == 1)
    time.sleep(2)
    check_whole(bench, case, full, N2, other)
    case.finish(N2, before, "the state before the announcement")


def case_inside_rest(bench, case: Case) -> None:
    with_overlap_config(
        bench,
        case,
        lambda: inside_rest(bench, case),
        **{"flip.overlapWaitSeconds": "3"},
    )


def inside_rest(bench, case: Case) -> None:
    # The second station's armor row is one block up and 1 m further: 1.5 m deep in the unit's upper row, and clear
    # of its armor row. No full cube is inside a full cube.
    other = obstacle(bench, case, 0.6, 3.5, 0.4)
    take_seat(bench, case)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    case.grant()
    counted = flips(bench, N2)
    abandons = flips(bench, N1)["abandons"]
    stops = flips(bench, N1)["stops"]
    before = last_runs(bench, N1, case.grid)
    case.flip()
    status = held_until_given_back(bench, case, counted["overlapHolds"], abandons)
    case.check(
        "node-2 decided by the blocks' shapes",
        status["overlapShapeTests"] > counted["overlapShapeTests"],
        json.dumps(status),
    )
    case.check("node-1 did not stop the unit", flips(bench, N1)["stops"] == stops)
    check_whole(bench, case, full, N1, other)
    case.finish(N1, before, "the state before the announcement")


def case_shared_cells(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: shared_cells(bench, case))


def shared_cells(bench, case: Case) -> None:
    # Two rows of catwalks, the second half a cell from the first on every axis: every cell of one is partly in a
    # cell of the other, and the plates are a meter apart.
    def spawn(name: str, x: float, y: float, z: float) -> int:
        return node(
            bench, name, f"/overlap-test-row?x={x}&y={y}&z={z}&name=overlap-row", "POST"
        )["grid"]

    unit = spawn(N1, case.x, 300.0, 0.0)
    other = spawn(N2, case.x + 1.25, 301.25, 1.25)
    try:
        bench.cluster.post(f"/registry/units/create?unit={unit}&node={N1}")
    except Exception as exception:  # noqa: BLE001 - only an existing row is expected
        if "already has an owner row" not in str(exception):
            raise
    wait_until(
        lambda: units(bench, N1, unit)["role"] == "sim",
        30,
        "shared-cells: node-1 owns the row",
    )
    wait_until(
        lambda: station(bench, N2, other).get("present"),
        30,
        "shared-cells: node-2 simulates the second row",
    )
    full = {unit: blocks(bench, N1, unit), other: blocks(bench, N2, other)}
    row_case = Case.__new__(Case)
    row_case.__dict__.update(case.__dict__)
    row_case.grid = unit
    row_case.grant()
    counted = flips(bench, N2)
    row_case.flip()
    simulated_on(bench, "shared-cells", N2, unit)
    status = flips(bench, N2)
    case.check(
        "the rows share cells: node-2 looked at the blocks' shapes",
        status["overlapShapeTests"] > counted["overlapShapeTests"],
        json.dumps(status),
    )
    case.check(
        "the shapes are clear: no hold, no refusal",
        all(status[key] == counted[key] for key in ("overlapHolds", "overlapRefusals")),
        json.dumps(status),
    )
    time.sleep(2)
    now = {unit: blocks(bench, N2, unit), other: blocks(bench, N2, other)}
    case.check("no block lost on either row", now == full, json.dumps([full, now]))


def grant_after_refusal(bench, case: Case) -> int:
    """Grants the unit to node-2 until its shadow holds the grant; returns how many grants it took. The resumed owner's
    last query can reach the Registry after a new grant: node-2 is asked, has not started, and the owner keeps the
    unit at an epoch that outdates the grant. Placement grants again on its own; here the rig does.
    """
    for tries in range(1, 4):
        grant = bench.cluster.post(
            f"/registry/units/grant?unit={case.grid}&target={N2}"
        )["grant"]

        def settled():
            unit = units(bench, N2, case.grid)
            if unit["role"] == "shadow" and unit["epoch"] == grant:
                return "shadow"
            return row(bench, case.grid)["Epoch"] > grant and "outdated"

        if wait_until(settled, 30, f"{case.name}: grant {grant} settles") == "shadow":
            time.sleep(1.0)
            return tries
    raise AssertionError(f"{case.name}: three grants outdated in a row")


def case_inside_fly_out(bench, case: Case) -> None:
    with_overlap_config(
        bench,
        case,
        lambda: inside_fly_out(bench, case),
        **{"flip.overlapWaitSeconds": "3"},
    )


def inside_fly_out(bench, case: Case) -> None:
    other = obstacle(bench, case, AHEAD, 0.0, 0.0)
    ghosted(bench, case, other)
    pilot = take_seat(bench, case)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    wall = flips(bench, N1)["softWall"]
    # In at 5 m/s, a speed the wall would stop, and stopped there: a zero move.
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=5", "POST")
    wait_until(
        lambda: entity(bench, N1, case.grid)["position"][0] > case.x + 15.0,
        20,
        "inside-fly-out: the unit flies into the ghost",
        0.1,
    )
    node(bench, N1, f"/lifecycle-test-move?grid={case.grid}&dx=0&dy=0&dz=0", "POST")
    stopped = entity(bench, N1, case.grid)["position"][0]
    bench.record("inside-fly-out-meters-inside", round(stopped - case.x - 12.0, 1))

    # The target holds the ack until the owner gives the grant back.
    case.grant()
    holds = flips(bench, N2)["overlapHolds"]
    abandons = flips(bench, N1)["abandons"]
    case.flip()
    held_until_given_back(bench, case, holds, abandons)
    check_seat(bench, case, N1, pilot, "after the holds")
    check_whole(bench, case, full, N1, other)

    # The same with the announcement acked blind: the end marker is refused and node-1 goes on with the unit.
    grant = case.grant()
    refusals = flips(bench, N2)["overlapRefusals"]
    fault(bench, N2, blindAnnounce=1)
    try:
        case.flip()
        wait_until(
            lambda: flips(bench, N2)["overlapRefusals"] > refusals,
            30,
            "inside-fly-out: node-2 does not start on the end marker",
        )
        case.owner_is(N1, timeout=60, epoch_above=grant)
    finally:
        fault(bench, N2, blindAnnounce=0)
    check_seat(bench, case, N1, pilot, "after the refused end marker")
    check_whole(bench, case, full, N1, other)
    at = entity(bench, N1, case.grid)
    case.check(
        "the unit stands where it stopped: nothing moved it",
        at["speed"] < 0.05 and abs(at["position"][0] - stopped) < 0.1,
        json.dumps([stopped, at]),
    )

    # Out again at 5 m/s with the next flip asked for inside: held on the way, taken over once it is clear.
    bench.cluster.handover_config({"flip.overlapWaitSeconds": "30"})
    before = last_runs(bench, N1, case.grid)
    bench.record("inside-fly-out-grants-taken", grant_after_refusal(bench, case))
    holds = flips(bench, N2)["overlapHolds"]
    case.flip()
    wait_until(
        lambda: flips(bench, N2)["overlapHolds"] > holds,
        10,
        "inside-fly-out: node-2 holds the ack while the unit is inside",
        0.1,
    )
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=-5", "POST")
    simulated_on(bench, "inside-fly-out", N2, case.grid, timeout=40)
    at = entity(bench, N2, case.grid)
    case.check(
        "node-2 took the unit over clear of the second station",
        at["position"][0] < case.x + 12.3,
        json.dumps(at),
    )
    time.sleep(2)
    later = entity(bench, N2, case.grid)
    case.check(
        "it keeps its speed on node-2",
        4 < later["speed"] < 6,
        json.dumps([at, later]),
    )
    node(bench, N2, f"/shadow-test-push?grids={case.grid}&mps=-5", "POST")
    time.sleep(2)
    pushed = entity(bench, N2, case.grid)
    case.check(
        "it is not stuck: pushed on, it flies away",
        later["position"][0] - pushed["position"][0] > 5,
        json.dumps([later, pushed]),
    )
    check_seat(bench, case, N2, pilot, "after the takeover")
    check_whole(bench, case, full, N2, other)
    now = flips(bench, N1)["softWall"]
    case.check(
        "the wall is off by default: no pair watched, no test, no stop, no put-back",
        now["pairs"] == 0
        and all(now[key] == wall[key] for key in ("stops", "ejects", "tests")),
        json.dumps(now),
    )
    case.finish(N2, before, "the state before the announcement")


# Off by default: the wall cases turn it on.
WALL_CONFIG = {"ghost.softWallMps": "15"}


def case_wall_stop(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: wall_stop(bench, case), **WALL_CONFIG)


def wall_stop(bench, case: Case) -> None:
    other = obstacle(bench, case, AHEAD, 0.0, 0.0)
    ghosted(bench, case, other)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    stops = flips(bench, N1)["softWall"]["stops"]
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=3", "POST")
    wait_until(
        lambda: flips(bench, N1)["softWall"]["stops"] > stops,
        20,
        "wall-stop: node-1 stops the unit at the ghost",
        0.2,
    )
    time.sleep(2)
    at = entity(bench, N1, case.grid)
    gap = case.x + 12.0 - at["position"][0]
    bench.record("wall-stop-gap-meters", round(gap, 3))
    case.check(
        "the unit stands at the ghost's surface",
        at["speed"] < 0.05 and -0.1 <= gap <= 0.5,
        json.dumps(at),
    )
    check_whole(bench, case, full, N1, other)
    case.grant()
    counts = {key: flips(bench, N2)[key] for key in ("overlapHolds", "overlapRefusals")}
    before = last_runs(bench, N1, case.grid)
    case.flip()
    simulated_on(bench, "wall-stop", N2, case.grid)
    status = flips(bench, N2)
    case.check(
        "taken over at the surface: no hold, no refusal",
        all(status[key] == value for key, value in counts.items()),
        json.dumps(status),
    )
    time.sleep(2)
    check_whole(bench, case, full, N2, other)
    # On one node the two are bodies: pushed on, the unit moves the second station.
    node(bench, N2, f"/shadow-test-push?grids={case.grid}&mps=2", "POST")
    wait_until(
        lambda: entity(bench, N2, other)["speed"] > 0.05,
        15,
        "wall-stop: on node-2 the unit pushes the second station",
        0.2,
    )
    case.runs_on(N2, before)


def case_wall_eject(bench, case: Case) -> None:
    with_overlap_config(bench, case, lambda: wall_eject(bench, case), **WALL_CONFIG)


def wall_eject(bench, case: Case) -> None:
    other = obstacle(bench, case, AHEAD, 0.0, 0.0)
    ghosted(bench, case, other)
    pilot = take_seat(bench, case)
    full = {case.grid: blocks(bench, N1, case.grid), other: blocks(bench, N2, other)}
    case.grant()
    holds = flips(bench, N2)["overlapHolds"]
    ejects = flips(bench, N1)["softWall"]["ejects"]
    before = last_runs(bench, N1, case.grid)
    # Faster than ghost.softWallMps: the unit passes into the ghost. Its hull is inside for 80 m, 5 s.
    node(bench, N1, f"/shadow-test-push?grids={case.grid}&mps=16", "POST")
    wait_until(
        lambda: entity(bench, N1, case.grid)["position"][0] > case.x + 14.0,
        10,
        "wall-eject: the unit is inside the ghost",
        0.1,
    )
    case.flip()
    wait_until(
        lambda: flips(bench, N2)["overlapHolds"] > holds,
        5,
        "wall-eject: node-2 holds the ack while the unit is inside",
        0.1,
    )
    # Read before the stop: node-1 puts the unit back within a frame or two of it.
    inside = entity(bench, N1, case.grid)["position"][0] - case.x - 12.0
    # Stopped where it is: a zero move.
    node(bench, N1, f"/lifecycle-test-move?grid={case.grid}&dx=0&dy=0&dz=0", "POST")
    bench.record("wall-eject-stopped-meters-inside", round(inside, 1))
    case.check("the unit stopped inside the ghost", 0 < inside < 80, f"{inside:.1f} m")
    wait_until(
        lambda: flips(bench, N1)["softWall"]["ejects"] > ejects,
        20,
        "wall-eject: node-1 puts the unit back where it entered",
        0.2,
    )
    simulated_on(bench, "wall-eject", N2, case.grid, timeout=30)
    at = entity(bench, N2, case.grid)
    gap = case.x + 12.0 - at["position"][0]
    bench.record("wall-eject-gap-meters", round(gap, 3))
    case.check(
        "node-2 took the unit over clear of the second station",
        -0.1 <= gap <= 1.0,
        json.dumps(at),
    )
    time.sleep(2)
    check_seat(bench, case, N2, pilot, "after the takeover")
    check_whole(bench, case, full, N2, other)
    case.runs_on(N2, before)


def case_placement_idle(bench, case: Case) -> None:
    bench.cluster.handover_config({"unit.placement": "true", "unit.idleSeconds": "5"})
    try:
        wait_until(
            lambda: (r := row(bench, case.grid))["Offline"] and r,
            120,
            "placement-idle: the Gateway unloads the idle unit",
        )
        states = {name: station(bench, name, case.grid) for name in (N1, N2)}
        case.check(
            "nobody simulates the unloaded unit",
            not any(s["present"] and not s["ghost"] for s in states.values()),
            json.dumps(states),
        )
    finally:
        bench.cluster.handover_config(
            {"unit.placement": CONFIG["unit.placement"], "unit.idleSeconds": None}
        )


def case_placement_blocked(bench, case: Case) -> None:
    """SE-2945: the owner's plugin blocks the station's grid; placement keeps the idle unit loaded until the blocker
    lets go, then unloads it."""
    owner = row(bench, case.grid)["Owner"]["Node"]
    node(bench, owner, f"/plugin-offline?register=1&block={case.grid}")
    bench.cluster.handover_config({"unit.placement": "true", "unit.idleSeconds": "5"})
    try:
        time.sleep(25)
        r = row(bench, case.grid)
        case.check(
            "the blocked unit stays loaded on its owner past unit.idleSeconds",
            not r["Offline"] and r["Owner"]["Node"] == owner and r["Grant"] is None,
            json.dumps(r),
        )
        answer = node(bench, owner, "/plugin-offline")
        case.check(
            "the owner asked its plugin's blocker on the game thread",
            answer["asked"] > 0 and not answer["offThread"],
            json.dumps(answer),
        )
        node(bench, owner, f"/plugin-offline?unblock={case.grid}")
        wait_until(
            lambda: row(bench, case.grid)["Offline"],
            120,
            "placement-blocked: released, the idle unit unloads",
        )
        case.check("released, the idle unit unloads", True)
    finally:
        node(bench, owner, f"/plugin-offline?unblock={case.grid}&unregister=1")
        bench.cluster.handover_config(
            {"unit.placement": None, "unit.idleSeconds": None}
        )


def case_job_state(bench, case: Case) -> None:
    """SE-2944: what a plugin keeps in a projector (its custom data and the projection) arrives with the flip."""

    def write(text: str) -> None:
        node(bench, N1, f"/shadow-test-job?grid={case.grid}&data={text}", "POST")

    write("Build=before-the-grant")
    case.grant()
    before = last_runs(bench, N1, case.grid)
    write("Build=before-the-flip")
    owned = station(bench, N1, case.grid)
    case.flip()
    state = case.owner_is(N2)
    case.check(
        "node-1 held the projection of three blocks",
        owned["job"]["projected"] == 3,
        json.dumps(owned["job"]),
    )
    case.check(
        "the projector's last custom data and its blueprint are on node-2",
        state["job"] == {"data": "Build=before-the-flip", "projected": 3},
        json.dumps(state["job"]),
    )
    case.check(
        "every grid of the unit is there",
        state["groupGrids"] == owned["groupGrids"],
        f"{owned['groupGrids']} -> {state['groupGrids']}",
    )
    case.finish(N2, before, "the state before the announcement")


case_job_state_rotor = case_job_state


def case_drain_parking(bench, case: Case) -> None:
    """SE-2944: a node closed between the unload and the parked save hands the parked state over."""
    fault(bench, N1, parkDelayMs=PARK_DELAY_MS)
    unload(bench, case)
    wait_until(
        lambda: units(bench, N1, case.grid)["role"] == "parked",
        60,
        "drain-parking: node-1 takes the unload",
        interval=0.25,
    )
    at_unload = last_runs(bench, N1, case.grid)
    epoch = next(
        int(r["Epoch"]) for r in bench.cluster.get("/registry/nodes") if r["Node"] == N1
    )
    bench.cluster.post(
        f"/registry/nodes/close?node={N1}&epoch={epoch}&forceAfterSeconds=180"
    )
    # The grids run on until the park captures them: the newest count seen before node-1 closes them.
    newest = at_unload
    deadline = time.time() + 180
    while time.time() < deadline:
        try:
            newest = max(newest, last_runs(bench, N1, case.grid))
        except Exception:  # noqa: BLE001 - node-1 exited
            break
        if row(bench, case.grid)["Owner"]["Node"] != N1:
            break
        time.sleep(0.5)
    if row(bench, case.grid)["Offline"]:
        bench.cluster.post(f"/registry/units/load?unit={case.grid}&node={N2}")
    case.owner_is(N2, timeout=180)
    resumed = last_runs(bench, N2, case.grid)
    case.check(
        "node-2 resumes from the state node-1 parked, not from an older periodic save",
        resumed >= newest > at_unload,
        f"runs {at_unload} at the unload, {newest} when last seen on node-1, {resumed} on node-2",
    )
    # Closed for good at that epoch: the other cases need a node-1 again.
    restart(bench, N1)
    case.finish(N2, newest, "the state node-1 parked")


def case_placement_pin(bench, case: Case) -> None:
    """SE-2913: a pinned unit moves to its pin node and stays there, idle or not; unpinned it unloads when idle; a
    pinned offline unit loads on its pin node. The pin by position picks the nearest unit.
    """
    bench.cluster.handover_config({"unit.placement": "true", "unit.idleSeconds": "5"})
    try:
        # The owners report their units' places once placement is on; the pin by position needs the station's.
        time.sleep(5)
        x = float(case.index * 20000.0)
        pinned = bench.cluster.post(f"/registry/units/pin?x={x}&y=0&z=0&node={N2}")
        case.check(
            "the pin by position picks the station's unit",
            int(pinned["unit"]) == case.grid,
            json.dumps(pinned),
        )
        case.owner_is(N2, timeout=90)
        time.sleep(20)
        r = row(bench, case.grid)
        case.check(
            "the pinned unit stays on its pin node, not unloaded while idle",
            not r["Offline"] and r["Owner"]["Node"] == N2 and r["Grant"] is None,
            json.dumps(r),
        )
        bench.cluster.post(f"/registry/units/pin?unit={case.grid}&node=")
        wait_until(
            lambda: row(bench, case.grid)["Offline"],
            120,
            "placement-pin: the unpinned idle unit unloads",
        )
        bench.cluster.post(f"/registry/units/pin?unit={case.grid}&node={N1}")
        case.owner_is(N1, timeout=120)
        case.check("a pinned offline unit loads on its pin node", True)
    finally:
        bench.cluster.post(f"/registry/units/pin?unit={case.grid}&node=")
        bench.cluster.handover_config(
            {"unit.placement": CONFIG["unit.placement"], "unit.idleSeconds": None}
        )


def credentialed(bench) -> None:
    """SE-2891: node control on the LAN address with a join and an admin token, as a Quasar-managed cluster runs."""
    from scenarios_admin import MANAGE_TOKEN, host_ip

    ip = host_ip()
    networks = f"127.0.0.0/8,{ip}/32"
    join = base64.b64encode(bytes(32)).decode()
    config = bench.cluster.config
    # The harness presents this token on its own calls (the Gateway wants one on loopback too once it has it)
    os.environ["CLUSTER_ADMIN_TOKEN"] = MANAGE_TOKEN
    config.gateway_env.update(
        {
            "CLUSTER_JOIN_TOKEN_CURRENT": join,
            "CLUSTER_ADMIN_TOKEN": MANAGE_TOKEN,
            "CLUSTER_ALLOW_TEST_ACCEPT_ALL": "true",
            "CLUSTER_INTERNAL_NETWORKS": networks,
        }
    )
    config.node_env.update(
        {
            "CLUSTER_JOIN_TOKEN": join,
            "CLUSTER_ADMIN_TOKEN": MANAGE_TOKEN,
            "CLUSTER_INTERNAL_NETWORKS": networks,
            "CLUSTER_CONTROL_BIND": ip,
        }
    )
    for spec in config.nodes:
        port = spec.control.rpartition(":")[2]
        config.node_env_by_id.setdefault(spec.node_id, {})[
            "CLUSTER_NODE_CONTROL_ENDPOINT"
        ] = f"http://{ip}:{port}"


def refused_ghost_calls(bench) -> int:
    return sum(
        log.read_text(errors="replace").count(
            "control credential refused path=/cluster/ghost"
        )
        for log in bench.run_root.glob("node-*.log")
    )


STORM_STATIONS = 6
STORM_CYCLES = 3


def case_shadow_storm(bench, case: Case) -> None:
    """SE-2906: many shadows become ghosts in one frame while penetration queries run next to them."""
    hulls = node(bench, N2, "/model-shapes")
    bench.record("shadow-storm-model-shapes", hulls)
    case.check(
        "every model-intersection block's collision hulls have vertices",
        not hulls["empty"],
        json.dumps(hulls["empty"][:5]) + f" of {hulls['checkedBlocks']} blocks",
    )
    # A single convex hull without vertices in a model the placement checks use: the branch EmptyModelHullPatch guards.
    # The crashed nodes' hulls were like it, but built from an armor block's cube topology (further down)
    injected = node(bench, N2, "/model-shapes-inject", "POST")
    bench.record("shadow-storm-injected-hull", injected)
    stations = [case] + [
        Case(bench, f"{case.name}-{i}", case.index, offset=i * 60.0)
        for i in range(1, STORM_STATIONS)
    ]
    # That hull's bounds are -inf, so the query's AABB is NaN, which Havok's broadphase turns into one of its corners
    # (+-50 km). The crashed node's world had grids and voxels out there, clamped onto the broadphase faces; so does
    # this one
    for corner in (-60000.0, 60000.0):
        node(
            bench,
            N2,
            f"/shadow-test-spawn?x={corner}&y={corner}&z={corner}&owner=0&pb=0",
            "POST",
        )
    for corner in (-49900.0, 49900.0):
        node(
            bench,
            "wa-1",
            f"/voxel-test-spawn-asteroid?x={corner}&y={corner}&z={corner}&radius=60",
            "POST",
        )
    # A real grid of node-2 next to them, for the projected-block placement checks (the crashes' caller)
    local = node(
        bench, N2, f"/shadow-test-spawn?x={case.x - 120.0}&y=0&z=0&owner=0&pb=0", "POST"
    )["grid"]
    probe = node(
        bench,
        N2,
        f"/penetration-probe?x={case.x + 150.0}&y=0&z=0&radius=250&perFrame=40&freeEvery=5"
        f"&placeGrid={local}",
        "POST",
    )
    try:
        for cycle in range(1, STORM_CYCLES + 1):
            for station_case in stations:
                bench.cluster.post(
                    f"/registry/units/grant?unit={station_case.grid}&target={N2}"
                )
            for station_case in stations:
                wait_until(
                    lambda g=station_case.grid: units(bench, N2, g)["role"] == "shadow",
                    60,
                    f"shadow-storm: cycle {cycle}: node-2 holds the shadow of {station_case.grid}",
                )
            time.sleep(2.0)
            # Every grant ends at once: node-2's next heartbeat turns all six shadows back into ghosts
            for station_case in stations:
                bench.cluster.post(f"/registry/units/withdraw?unit={station_case.grid}")
            for station_case in stations:
                wait_until(
                    lambda g=station_case.grid: units(bench, N2, g)["role"] == "ghost",
                    60,
                    f"shadow-storm: cycle {cycle}: {station_case.grid} is a ghost on node-2",
                )
            time.sleep(3.0)
    finally:
        after = node(
            bench, N2, "/penetration-probe?x=0&y=0&z=0&radius=0&perFrame=0", "POST"
        )
    bench.record("shadow-storm-probe", {"start": probe, "end": after})
    case.check(
        "node-2 ran penetration queries and placement checks through every cycle",
        after["queries"] > probe["queries"] + 1000 and after["placements"] > 0,
        json.dumps(after),
    )
    if os.environ.get("CLUSTER_EMPTY_HULL_FIX") == "0":
        case.check(
            "with the fix off, Havok was queried with the empty hull",
            after["hullQueries"] > 0 and after["injectedShapes"] == 1,
            json.dumps(after),
        )
    else:
        case.check(
            "the empty hull was left out of the model's placement checks",
            after["injectedShapes"] == 0,
            json.dumps(after),
        )
    # The live crashes' branch of the placement check: armor has no model shapes, so the check builds the block's
    # hull from its cube topology. The first build gets a crash-like empty hull (the fix builds it again), then the
    # first two builds do (the fix falls back to a box)
    # Beside the grid, and in the cell of one of its blocks, where Havok has a body to test the hull against (a welder
    # checks projected blocks that touch built ones)
    # and inside a 200 m safe zone sphere, the kind of body the live cores show next to the empty hull
    # The live queries' AABB was infinite on every axis and their first transform tilted on all three. Havok
    # rotates the hull's -inf half extents: on a tilted grid every axis sums infinities and the query covers the whole
    # world, on an axis-aligned one 0 * inf gives NaN and the query finds nothing. So first a tilted station with the
    # -inf hull, then the axis-aligned one, then that one with a hull that has no vertices but the cell's bounds
    tilted = node(
        bench,
        N2,
        f"/shadow-test-spawn?x={case.x - 120.0}&y=400&z=0&owner=0&pb=0&tilt=1",
        "POST",
    )["grid"]
    for variant, target, bounds in (
        ("tilted", tilted, "inf"),
        ("aligned", local, "inf"),
        ("valid bounds", local, "valid"),
    ):
        for where, overlap in (("beside", 0), ("inside", 1), ("in a zone", 2)):
            for empty, outcome in ((1, "rebuilt"), (2, "boxed")):
                result = node(
                    bench,
                    N2,
                    f"/placement-hull-test?grid={target}&empty={empty}&overlap={overlap % 2}&zone={200 if overlap == 2 else 0}&bounds={bounds}",
                    "POST",
                )
                bench.record(
                    f"shadow-storm-placement-hull-{variant.replace(' ', '-')}-{where.replace(' ', '-')}-{outcome}",
                    result,
                )
                detail = json.dumps(result)
                if overlap:
                    case.check(
                        f"placement hull {variant} {where}: Havok's query with the block's own hull returns a body, so the "
                        "narrowphase runs there",
                        result["controlHits"] > 0,
                        detail,
                    )
                if os.environ.get("CLUSTER_EMPTY_HULL_FIX") == "0":
                    case.check(
                        f"placement hull {variant} {where}, {empty} empty: with the fix off the empty hull stays in the check",
                        result["seen"] == 0
                        and result["injected"] == 1
                        and result["shapes"][-1]["vertices"] == 0,
                        detail,
                    )
                    continue
                case.check(
                    f"placement hull {variant} {where}, {empty} empty: caught once and {outcome}",
                    result["seen"] == 1
                    and result[outcome] == 1
                    and result["injected"] == empty,
                    detail,
                )
                case.check(
                    f"placement hull {variant} {where}, {empty} empty: the check runs with "
                    + ("the block's hull" if outcome == "rebuilt" else "a box"),
                    [shape["type"] for shape in result["shapes"]]
                    == (
                        [shape["type"] for shape in result["controlShapes"]]
                        if outcome == "rebuilt"
                        else ["Box"]
                    )
                    and all(shape["vertices"] != 0 for shape in result["shapes"]),
                    detail,
                )
                case.check(
                    f"placement hull {variant} {where}, {empty} empty: the same answer as without an empty hull",
                    result["free"] == result["control"],
                    detail,
                )
                case.check(
                    f"placement hull {variant} {where}, {empty} empty: every shape handed on holds its creator's reference alone, and "
                    "each empty hull lost its creator's reference once",
                    all(shape["references"] == 1 for shape in result["shapes"])
                    and result["injectedReferences"] == [1] * empty,
                    detail,
                )
                case.check(
                    f"placement hull {variant} {where}, {empty} empty: the log line names the block",
                    "SE-2906: placement hull" in (result["line"] or "")
                    and result["block"] in (result["line"] or ""),
                    detail,
                )
    for station_case in stations:
        case.check(
            f"{station_case.grid} is still simulated on node-1",
            units(bench, N1, station_case.grid)["role"] == "sim",
        )


def run(bench, selected: list[str], credentials: bool = False) -> None:
    if credentials:
        credentialed(bench)
    if "drain-idle" in selected:
        # The offline profile of a creative world's unit is complete at once.
        bench.cluster.config.world_template = bench_module.survival_template(bench)
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            case = Case(
                bench,
                name,
                index,
                rotor=name in ("offline", "trash-arrival", "job-state-rotor"),
                static=not name.startswith(
                    (
                        "overlap-",
                        "touching-",
                        "inside-",
                        "shared-",
                        "wall-",
                        "start-",
                        "connector-",
                    )
                ),
                medbay=name == "lobby-move",
                job=name.startswith("job-state"),
                bodies=(
                    "small"
                    if name.endswith("-small-bodies")
                    else str(
                        int(name.endswith("-bodies") or name == "connector-callback")
                    )
                ),
            )
            globals()["case_" + name.replace("-", "_")](bench, case)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
        finally:
            clear_faults(bench)
    if credentials:
        refused = refused_ghost_calls(bench)
        bench.check(
            "credentials: no node refused a ghost call for a missing credential",
            refused == 0,
            f"{refused} refusals",
        )


#: SE-3064: a unit whose blocks have bodies of their own is taken back after a refusal.
BODY_CASES = [
    name
    for name in CASES
    if name.startswith("overlap-refused-") or name == "connector-callback"
]
#: SE-3069: such a unit is started in place by the target.
START_CASES = [name for name in CASES if name.startswith("start-")]


def p2_take_back_bodies(bench) -> None:
    run(bench, BODY_CASES)


p2_take_back_bodies.regular_nodes = 2


def p2_start_bodies(bench) -> None:
    run(bench, START_CASES)


p2_start_bodies.regular_nodes = 2

SCENARIOS_TAKE_BACK = {
    "P2-TAKE-BACK-BODIES": (
        p2_take_back_bodies,
        "SE-3064: a ship refused by another node goes on with its blocks' bodies whole and docks",
        "2",
    ),
    "P2-START-BODIES": (
        p2_start_bodies,
        "SE-3069: collectors and merge blocks work after a ship was started in place on another node",
        "2",
    ),
}


def main() -> int:
    global RED, IDLE_SHIPS
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    parser.add_argument("--credentials", action="store_true")
    parser.add_argument(
        "--idle-ships", type=int, default=IDLE_SHIPS, help="ships of drain-idle"
    )
    parser.add_argument(
        "--red",
        action="store_true",
        help="SE-3029 red arms: run the overlap, wall and seat cases with their fix switched off",
    )
    args = parser.parse_args()
    RED = args.red
    IDLE_SHIPS = args.idle_ships
    selected = [name for name in args.cases.split(",") if name]
    node_control = len(selected) == 1 and selected[0] in NODE_CONTROL_CASES
    unknown = [name for name in selected if name not in CASES and not node_control]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-flip")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected, args.credentials)

    scenario.regular_nodes = 2
    scenario.node_control = node_control
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-FLIP",
        "SE-2852: the flip of a unit at T and the recovery of a frozen unit",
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
