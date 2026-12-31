"""SE-2940: a player's character is a unit of its own, and the client follows its body.

    python Test/character_units_scenario.py [--cases seated,standing,alone,logoff,respawn]   (Test/'s venv, host.env)

WA + node-1 + node-2 and one client, which joins on node-1 next to the fixture's ship. The ship becomes a unit of
node-1, and the cases move it between the nodes with a placement pin (a flip at T, Docs/GhostGrids.md):

  seated    the client sits in the ship's cockpit; the ship flips to node-2. The client's session must follow to
            node-2 without a reconnect, still seated (SE-2861: the flip used to wait for the pilot to leave, and the
            seated player stayed in partition 0, invisible to placement)
  pilotkill     run alone. Board after the first save, then lose the node before the next periodic save.
  boardkill     run alone. The player takes the ship's seat and the node is killed 1.5 s later, before the ship was saved
                with it (its saves are off meanwhile). It comes back alive with its items, not in the seat
  boardkill3    run alone. The same 3 s later
  diesflip      run alone. The pilot dies and its ship flips within the 5 s before the game tells the client it is dead (SE-2250)
  diesrollback  run alone. The same, but the target never gets the end marker: the ship freezes at T and resumes on the source
  diesinflight  run alone. The player stands aboard and kills itself (Backspace, Yes) after T, its body already sent with
                the ship and the target not started yet (SE-2199 D2); what it carried is there once.
  diesseated    run alone. The same for a pilot in its seat, killed by the server
  diesresume    run alone. As diesinflight, but the ship resumes on the source.
                In all of these the client gets one medical screen within 30 s, never
                reconnects, and respawns in a body that takes its input
  lostpilot     run alone. Remove the target pilot before a failed adoption.
  diesstranded  run alone. As diesinflight, but the target fails every character-arrive for a while: the follow fails, and
                the source asks for it again.
  failedfollow  run alone. Hold adoption on the return flip and verify the source stops reporting transit.
  standing  the client stands up in the ship; the ship flips back to node-1 and the session follows again
  alone     the client stands 500 m away from the ship; the ship flips to node-2 and the session stays on node-1
  logoff    the client quits while its body stands alone on node-1, and joins again: the Gateway routes the join to
            node-1 by the body's row and the client gets the same body back
  respawn   a station with a medical room is a unit of node-2; the client dies on node-1 and picks the room on the
            respawn screen. The preview summons the unit to node-1 and the client respawns there without a reconnect
            (SE-2936: the preview switched by the unit id as a partition, and the Gateway answered "Partition N has
            no registered owner"). Neither node runs the partition era's remote execution or preview switch
            (SE-2946 gap 8): the summons is the only way
  respawnoffline  the same with the station's unit offline (unloaded) when the client picks its room
  respawnhome  the same with a station that stays in the home region (SE-3083): it stays on its node, and the client goes
            there at the preview, without a reconnect
  items     run with parkitems at most (a Survival world: a Creative one refills the gas of a body it loads). The
            target's start of the ship is held 6 s: the client stands on the source in the meantime, puts its gold into
            a station there and changes its health, gas and helmet. The body that arrives has all of that, the gold
            exists once, and the ship's ghost takes nothing
  itemspilot run alone. As items, but the client sits in the cockpit at T, leaves the ghost's seat before the release and
            tries to put its gold into the station: the pilot arrives as it was at T, so that is refused
  parkitems as items. The ship is unloaded under the standing client, which puts its gold into the station and logs off.
            The ship loads on the other node without a copy of the body, and the gold exists once
  saveburst run alone. The client boards and leaves the ship every 1.5 s: unit.passengerSaveSeconds bounds its saves
  keepbody  run alone. SE-3032: 10 changes of node each way in flight, 5 each way over the ship and 5 standing in 1 g, a drill in hand.
            The client never loses its body, its jetpack or its look, and its inventory goes on following the node. A
            last change with the ids refused shows the old way: the body goes and comes back, and still takes its input.
            CLUSTER_TEST_KEEP_BODY=false leaves the key at its default, off, and turns it on for the last change
  wake      run alone. SE-3032: a body alone goes to an empty node three times. The node is dormant before each, wakes
            before the source lets the body go, and is dormant again afterwards. Records how long the client had no body
  waiting   run alone. SE-2849: the client logs off in the cockpit, the ship's node dies and the ship can't be built on
            the other one for a while, as next to an asteroid whose base is broken. The client joins meanwhile. The
            ghost of the ship still shows the pilot: that puppet must not become the client's body. The client gets the
            respawn screen, stays on it until the ship is there, then clicks Respawn: it is in its old body, with its
            gold. CLUSTER_TEST_WAITING=rejoin leaves and joins again instead of the click; =early respawns before the
            ship is there: the old body is removed and its gold lies in a bag. =split does that with the new body on
            another node than the ship, then loses the ship's node: one bag, no old body. In all of these the ship
            comes after character.joinBuildSeconds (60 s), which a join waits for it. =held brings it before that: the
            join is held, no respawn screen shows, and the client is in its old body in the cockpit, with its gold
  underway  run alone. SE-3032: the player stands on a ship under way that changes nodes: at rest, at 30 and 100 m/s, turning,
            at 5 m/s2 along the deck and with the deck dropping, in a closed room, on a rotor's top, and when the source
            takes the ship back. It keeps its place on the ship as the server sees it. A player on a station or a second
            ship beside a slow ship stays there, and one on the slow ship goes, though the second ship's box holds it too.
            Then the second ship takes its player along. A player on a loose block on the deck goes with the ship.
            Without a change the accelerating ship shows what the game does alone.
            CLUSTER_TEST_UNDERWAY_RED=true also runs each with character.keepPlaceOnGrid off
            CLUSTER_TEST_UNDERWAY_PART picks parts: 1 = 30 m/s, 2 = beside another unit, 3 = 100 m/s, room and rest,
            4 = rotor, taken back, accelerating, 5 = on a loose block, 6 = the deck dropping, character.keepBody on,
            7 = taken back and built again 3 s later, 8 = the same with the player offline
  beside    run alone. SE-3372: a station changes nodes while the player flies back and forth over its deck at 10 m/s, too
            fast to go along on it and with nothing under its feet. The station stops once and is on the other node at
            once; before, it stood still for 7 s and came back, again and again. Then the same with one part of taking a
            body along failing (/stop-fault): its place on the station, then all of it
  pilotfault run alone. The same with a pilot failing: the ship doesn't stop, and goes once the fault is gone
  hungaboard run alone. The game thread of the node with the pilot, its ship and a station hangs for good (the process and
            its heartbeats go on). The Registry must notice, the other node takes both units and the player over, each
            once and with what was saved, and the hung process ends by itself. The client is left alone meanwhile: the
            evidence says when it plays again, or that it had to be started again
  hungwakes run alone. The same, but the game thread wakes up 20 s after its node was declared dead: what it still holds
            must not come back beside the units and the body the other node runs by then
  cleanstop run alone. The cluster stops cleanly right after an online player's body changed, alone in space and then
            aboard the ship: the body is back with the change after each start

Prints a line per check and PASS or FAIL; the Registry's character rows go to the evidence folder at each step.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import signal
import threading
import time
import urllib.request
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_core import (
    CLIENT_ID,
    HANDOVER_TIMEOUT,
    _character,
    _enter_nearest_cockpit,
    _join,
    _lines,
    _nodes,
    _wait_line,
)
from scenarios_corpse import GOLD, _carry_gold, _gold
from scenarios_wa import _session as _session_of
from scenarios_wa_ops import _medical_click, _poll, _points, _try

N1, N2, WA = "node-1", "node-2", "wa-1"
CASES = [
    "seated",
    "standing",
    "helmet",
    "seatedunload",
    "duplicate",
    "standingunload",
    "alone",
    "logoff",
    "respawn",
    "respawnoffline",
    "respawnhome",
    "parked",
    "hop",
    "nodekillaboard",
    "nodeloss",
]
# Cases that end their node or cluster, or need a configuration of their own: one per run.
ALONE = (
    "failedfollow",
    "lostpilot",
    "pilotkill",
    "boardkill",
    "boardkill3",
    "diesflip",
    "diesrollback",
    "diesinflight",
    "diesstranded",
    "diesseated",
    "diesresume",
    "items",
    "itemspilot",
    "parkitems",
    "saveburst",
    "cleanstop",
    "hops",
    "keepbody",
    "underway",
    "beside",
    "pilotfault",
    "wake",
    "hungaboard",
    "hungwakes",
    "waiting",
)
HOPS = 12
CONFIG = {
    "shadow.intervalMs": "500",
    "ghost.leaseSeconds": "5",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "flip.leadMs": "300",
    # The station of the respawn case has no player near: keep placement from unloading it while the run goes on.
    "unit.idleSeconds": "3600",
    "unit.summonSeconds": "60",
    "character.lostNodeSeconds": "10",
}
FOLLOW_SECONDS = 30


def node_of(bench) -> str | None:
    backend = (_session_of(bench, CLIENT_ID) or {}).get("backend")
    return next(
        (node_id for node_id, node in _nodes(bench).items() if node.backend == backend),
        None,
    )


def character_units(bench) -> dict:
    status = _try(bench.cluster.get, "/registry/character-units")
    return status if isinstance(status, dict) else {}


def body_row(bench) -> dict:
    return (character_units(bench).get("rows") or {}).get(str(CLIENT_ID)) or {}


def unit_owner(bench, grid: int) -> str | None:
    row = next(
        (
            r
            for r in _try(bench.cluster.get, "/registry/units") or []
            if isinstance(r, dict) and r.get("Unit") == grid
        ),
        None,
    )
    return (row or {}).get("Owner", {}).get("Node")


def make_unit(bench, grid: int, node: str) -> None:
    """Makes the grid a unit of NODE. A fresh world's grids are units from the start (SE-2946) and the nodes' unit
    pass makes a new grid one within a second, so a grid that has a row is pinned to NODE until NODE owns it.
    """
    units = _try(bench.cluster.get, "/registry/units")
    if not any(
        isinstance(r, dict) and r.get("Unit") == grid
        for r in (units if isinstance(units, list) else [])
    ):
        bench.cluster.post(f"/registry/units/create?unit={grid}&node={node}")
        return
    if unit_owner(bench, grid) == node:
        return
    bench.cluster.post(f"/registry/units/pin?unit={grid}&node={node}")
    try:
        wait_until(
            lambda: unit_owner(bench, grid) == node, 60, f"unit {grid} moves to {node}"
        )
    finally:
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node=")


TOAST = r"traversal (join|leave) toast suppressed client=" + str(CLIENT_ID)


def toasts(bench) -> dict:
    """SE-2946 gap 10: the "joined"/"left" toasts each node held back for the client's moves (T-0179)."""
    return {
        node: [
            "join" if " join " in line else "leave"
            for line in _lines(bench, node, TOAST)
        ]
        for node in (N1, N2)
    }


def connected_at(bench):
    return (_session_of(bench, CLIENT_ID) or {}).get("connectedAt")


class Run:
    def __init__(self, bench):
        self.bench = bench
        self.api = None
        self.grid = 0
        self.cockpit: dict = {}
        self.toasts: dict = {}

    def check(self, label: str, ok: bool, detail: str = "") -> bool:
        return self.bench.check(label, bool(ok), detail)

    def snapshot(self, name: str) -> None:
        self.bench.record(
            f"{name}-character-units",
            {
                "units": character_units(self.bench),
                "node": node_of(self.bench),
                "session": _session_of(self.bench, CLIENT_ID),
            },
        )

    def flip(self, label: str, target: str) -> float:
        """Pin the ship to TARGET and wait for the flip; returns when it was asked."""
        self.toasts = toasts(self.bench)
        asked = time.monotonic()
        self.bench.cluster.post(f"/registry/units/pin?unit={self.grid}&node={target}")
        try:
            wait_until(
                lambda: unit_owner(self.bench, self.grid) == target,
                60,
                f"{label}: the ship flips to {target}",
            )
        finally:
            self.bench.cluster.post(f"/registry/units/pin?unit={self.grid}&node=")
        return asked

    def check_left_behind(self, label: str, target: str, character, identity) -> None:
        """SE-2955: the source keeps no copy of the body once the follow is done, seated in a ghost seat or not."""
        source = N1 if target == N2 else N2
        stale: list = []
        # The source's ghost of the ship is rebuilt from the target's full snapshot, as it is when a player comes
        # near it again or its owner changes: the rebuilt seat must not bring the body back.
        rebuilt = _try(
            self.bench.cluster.node,
            source,
            f"/ghost-watch?source={target}&grid={self.grid}&detail=full",
            "POST",
        )

        def gone():
            bodies = (
                _try(self.bench.cluster.node, source, "/character-units") or {}
            ).get("bodies") or []
            stale[:] = [
                b
                for b in bodies
                if not b.get("closing")
                and (
                    b.get("entity") == character
                    or b.get("ghost")
                    and b.get("identity") == identity
                    # SE-3032: the picture of the pilot in the ghost's seat is no copy of the body.
                    and not b.get("puppet")
                )
            ]
            return not stale

        ok = _poll(gone, 10, interval=0.5)
        self.check(
            f"{label}: {source} keeps no copy of the body after the follow (SE-2955)",
            bool(character) and ok,
            json.dumps({"character": character, "left": stale, "rebuilt": rebuilt})[
                :400
            ],
        )

    def check_toasts(self, label: str, target: str) -> None:
        """The session's move shows no "left" toast on the source and no "joined" one on the target (SE-2946 gap 10)."""
        source = N1 if target == N2 else N2
        now: dict = {}
        _poll(
            lambda: (now.update(toasts(self.bench)) or True)
            and "join" in now[target][len(self.toasts.get(target, [])) :]
            and "leave" in now[source][len(self.toasts.get(source, [])) :],
            10,
            interval=0.5,
        )
        new = {n: now[n][len(self.toasts.get(n, [])) :] for n in (N1, N2)}
        self.check(
            f"{label}: no join toast on {target} and no leave toast on {source} for the move",
            "join" in new[target] and "leave" in new[source],
            json.dumps(new),
        )

    def follows(self, label: str, target: str, asked: float, before) -> None:
        moved = _poll(
            lambda: node_of(self.bench) == target, FOLLOW_SECONDS, interval=0.2
        )
        seconds = time.monotonic() - asked
        self.snapshot(label)
        self.check(
            f"{label}: the client's session followed its body to {target}",
            moved,
            f"{seconds:.1f} s after the pin, session on {node_of(self.bench)}",
        )
        self.check(
            f"{label}: the client never reconnected",
            connected_at(self.bench) == before,
            json.dumps([before, connected_at(self.bench)]),
        )
        # The source reports the body in transit until the Gateway lets it drop it, right after the switch.
        _poll(
            lambda: (r := body_row(self.bench)).get("Node") == target
            and not r.get("Transit"),
            5,
            interval=0.2,
        )
        row = body_row(self.bench)
        self.check(
            f"{label}: the Registry's row puts the body on {target}",
            row.get("Node") == target and not row.get("Transit"),
            json.dumps(row),
        )
        recent = [
            r
            for r in character_units(self.bench).get("recent") or []
            if r.get("Client") == CLIENT_ID
        ]
        self.bench.record(f"{label}-follow", recent[-1:] or {})
        self.check_toasts(label, target)
        self.check_left_behind(label, target, row.get("Character"), row.get("Identity"))
        # The client's view alone can't tell: it keeps showing its seat even when the node lost the binding.
        player = _poll(
            lambda: (
                p := _try(
                    self.bench.cluster.node,
                    target,
                    f"/respawn-test-player?userId={CLIENT_ID}",
                )
            )
            and isinstance(p, dict)
            and p.get("character")
            and p.get("character") == body_row(self.bench).get("Character")
            and p,
            10,
        )
        self.check(
            f"{label}: {target} binds the player to its body",
            player is not None,
            json.dumps(
                _try(
                    self.bench.cluster.node,
                    target,
                    f"/respawn-test-player?userId={CLIENT_ID}",
                )
            )[:300],
        )


def case_seated(run: Run) -> None:
    run.cockpit = _enter_nearest_cockpit(run.bench, run.api)
    run.grid = run.cockpit["gridId"]
    make_unit(run.bench, run.grid, N1)
    wait_until(
        lambda: unit_owner(run.bench, run.grid) == N1,
        30,
        "the ship is a unit of node-1",
    )
    _poll(lambda: body_row(run.bench).get("Carrier") == run.grid, 30)
    run.snapshot("seated-before")
    before = connected_at(run.bench)
    run.follows("seated", N2, run.flip("seated", N2), before)
    result = _try(run.bench.cluster.node, N1, "/self-test?section=ghost-seats")
    run.check(
        "seated: node self-test section `ghost-seats` passes (SE-2955)",
        bool(result.get("ok")) and "ghost-seats" in (result.get("ran") or []),
        json.dumps(result)[:300],
    )
    run.check(
        "seated: the client still sits in the cockpit",
        (_character(run.api) or {}).get("state") == "sitting",
        json.dumps(_character(run.api) or {})[:300],
    )


def case_lostpilot(run: Run) -> None:
    case_failedfollow(run, lost=True)


def case_failedfollow(run: Run, lost: bool = False) -> None:
    case_seated(run)
    bench = run.bench
    character = body_row(bench)["Character"]
    before = connected_at(bench)
    hold = "/debug/hold-adopt?on="
    bench.cluster.node(N1, hold + "true", "POST")
    try:
        run.flip("failedfollow", N1)
        # The Gateway asks for some 20 s. Without the pin placement may take the ship back meanwhile, and the client
        # goes back with it.
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={N1}")
        if lost:
            closed = bench.cluster.node(
                N1, f"/character-close?client={CLIENT_ID}&character={character}", "POST"
            )
            run.check(
                "the target copy was removed before adoption",
                bool(closed.get("closed")),
                str(closed),
            )
        failed = _poll(
            lambda: _lines(
                bench,
                "gateway",
                rf"Character follow of client {CLIENT_ID} .*held by the test seam",
            ),
            FOLLOW_SECONDS,
        )
        run.check("the target refused adoption", bool(failed), str(failed))
    finally:
        bench.cluster.node(N1, hold + "false", "POST")

    def settled():
        sent = bench.cluster.node(N2, "/character-units")["sent"]
        row = body_row(bench)
        return (
            not any(x["Client"] == CLIENT_ID for x in sent)
            and row.get("Node") == N1
            and (lost or row.get("Character") == character)
            and not row.get("Transit")
        )

    recovered = _poll(settled, 10)
    run.snapshot("failedfollow")
    run.check(
        "the source stopped reporting transit and the row names the target",
        bool(recovered),
        json.dumps(body_row(bench)),
    )

    rejoined = _poll(
        lambda: node_of(bench) == N1
        and connected_at(bench)
        and connected_at(bench) != before,
        FOLLOW_SECONDS,
    )
    run.check(
        "the client rejoined the target after adoption failed",
        bool(rejoined),
        str(rejoined),
    )
    bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")


def case_standing(run: Run) -> None:
    if not run.grid:
        case_seated(run)
    run.api.character_use()
    wait_until(
        lambda: (_character(run.api) or {}).get("state") not in (None, "sitting"),
        15,
        "the character stands up",
    )
    time.sleep(3)
    here = node_of(run.bench)
    target = N1 if here == N2 else N2
    _poll(lambda: body_row(run.bench).get("Carrier") == run.grid, 30)
    before = connected_at(run.bench)
    run.follows("standing", target, run.flip("standing", target), before)
    run.check("standing: the client is alive", _character(run.api) is not None)


def case_helmet(run: Run) -> None:
    """A body a flip carries keeps the helmet it had on the source, not the Registry's record of it (SE-1976 on
    units): the record is a report or more behind, and an open helmet of record in vacuum killed the player.
    """
    if not run.grid:
        case_seated(run)
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    _poll(lambda: body_row(run.bench).get("Carrier") == run.grid, 30)
    here = node_of(run.bench)
    target = N1 if here == N2 else N2
    character = body_row(run.bench).get("Character")

    def helmet(node: str) -> bool | None:
        row = _try(
            run.bench.cluster.node, node, f"/helmet-test-state?client={CLIENT_ID}"
        )
        return (
            row.get("helmet") if isinstance(row, dict) and row.get("present") else None
        )

    before = helmet(here)
    settled = rf"character_settled entity={character} .*helmet=(\S+)"
    seen = len(_lines(run.bench, target, settled))
    run.flip("helmet", target)
    _poll(lambda: node_of(run.bench) == target, FOLLOW_SECONDS)
    _poll(lambda: len(_lines(run.bench, target, settled)) > seen, 30)
    lines = _lines(run.bench, target, settled)[seen:]
    run.check(
        f"helmet: {target} kept the helmet the body brought, not the record's",
        bool(lines) and all("helmet=kept" in line for line in lines),
        json.dumps(lines[-2:])[:400],
    )
    after = helmet(target)
    run.check(
        "helmet: the helmet is as it was on the source",
        before is not None and after == before,
        f"{here} {before} -> {target} {after}",
    )


def unload_during_report(run: Run, here: str, label: str) -> str:
    """Hold the grids live for one heartbeat after the owner has changed its role to parked."""
    bench = run.bench
    bench.cluster.node(here, "/unit-fault?parkDelayMs=5000", "POST")
    try:
        number = bench.cluster.post(f"/registry/units/unload?unit={run.grid}")["unload"]

        def parked_at():
            for unit in bench.cluster.node(here, "/units"):
                if unit["unit"] == run.grid and unit["role"] == "parked":
                    return unit["history"][-1]["wallMs"]
            return None

        start = wait_until(parked_at, 60, "the owner starts parking", interval=0.2)
        row = wait_until(
            lambda: (report := body_row(bench)).get("At", 0) > start and report,
            5,
            "a body report while parking",
            interval=0.2,
        )
        run.check(
            f"{label}: while parking, the body stays aboard with no new lone save",
            row.get("Carrier") == run.grid and body_save(bench).get("At", 0) < start,
            json.dumps({"parkedAt": start, "row": row, "save": body_save(bench)})[:450],
        )
    finally:
        bench.cluster.node(here, "/unit-fault?parkDelayMs=0", "POST")
    return wait_unloaded(bench, run.grid, here, number)


def wait_unloaded(bench, unit: int, owner: str, number: int) -> str:
    # Placement can reload in the same heartbeat. The request counter alone also counts refused unloads.
    return _wait_line(
        bench,
        "gateway",
        rf"Unit {unit}: offline at epoch \d+ from save stamp \d+ \(unload {number} from {owner}\)",
        60,
    )


def case_seatedunload(run: Run) -> None:
    """A player logs off seated in a ship, the ship unloads, the player comes back (SE-2940, the 0.3.108 flapping).

    Before the fix the cockpit's close at the park ejected the seated body into the world: the save had it seated and
    the node kept a lone copy, and the two took turns in the Registry's row once the ship loaded again.
    """
    if not run.grid:
        case_seated(run)
    if (_character(run.api) or {}).get("state") != "sitting":
        wait_until(
            lambda: any(
                block["gridId"] == run.grid
                for block in run.api.find_nearby_blocks(
                    block_type="Cockpit", max_distance=10
                )
            ),
            15,
            "the ship's cockpit to replicate after the move",
        )
        _enter_nearest_cockpit(run.bench, run.api)
    wait_until(
        lambda: body_row(run.bench).get("Carrier") == run.grid,
        30,
        "the seated pilot to be aboard before logout",
    )
    character = body_row(run.bench).get("Character")
    run.bench.kill_client(CLIENT_ID)
    wait_until(
        lambda: _session_of(run.bench, CLIENT_ID) is None,
        60,
        "the Gateway ends the session",
    )

    # A previous summon can move the ship during logout. Arm the delay on its settled owner.
    def settled_owner():
        unit = unit_row(run.bench, run.grid)
        owner = (unit.get("Owner") or {}).get("Node")
        if not owner or unit.get("Grant") or unit.get("Offline"):
            return None
        row = body_row(run.bench)
        if (
            row.get("Node") == owner
            and row.get("Carrier") == run.grid
            and row.get("Character") == character
        ):
            return owner
        return None

    here = wait_until(settled_owner, 60, "the owner and pilot to agree after logout")
    unloaded = unload_during_report(run, here, "seatedunload")
    run.check(
        "seatedunload: the ship unloaded with its pilot logged off in it",
        bool(unloaded),
        unloaded,
    )
    time.sleep(5)
    lines = r"Character unit of client " + str(CLIENT_ID)
    rows_before = len(_lines(run.bench, "gateway", lines))
    left = {}
    for node in (N1, N2):
        bodies = (_try(run.bench.cluster.node, node, "/character-units") or {}).get(
            "bodies"
        ) or []
        left[node] = [
            b for b in bodies if b.get("entity") == character and not b.get("closing")
        ]
    # The defect left an ejected copy alone; a seated one is the ship's own if it loaded again meanwhile.
    copies = [b for found in left.values() for b in found]
    offline = unit_row(run.bench, run.grid).get("Offline") is True
    run.check(
        f"seatedunload: no node keeps an ejected copy of the pilot's body (was on {here})",
        not any(not b.get("seated") for b in copies)
        and len(copies) <= (0 if offline else 1),
        json.dumps({"offline": offline, "left": left})[:300],
    )
    time.sleep(10)
    row = body_row(run.bench)
    run.check(
        "seatedunload: the Registry's row stays aboard the same ship, unchanged",
        row.get("Carrier") == run.grid
        and row.get("Character") == character
        and len(_lines(run.bench, "gateway", lines)) == rows_before,
        json.dumps(row),
    )
    run.api = run.bench.start_client(CLIENT_ID)
    run.bench.wait_spawned(CLIENT_ID)
    seated = _poll(lambda: (_character(run.api) or {}).get("state") == "sitting", 30)
    run.snapshot("seatedunload-back")
    run.check(
        "seatedunload: the client came back seated in its ship with the same body",
        bool(seated)
        and body_row(run.bench).get("Character") == character
        and body_row(run.bench).get("Carrier") == run.grid,
        json.dumps(body_row(run.bench)),
    )
    time.sleep(10)
    rows_after = _lines(run.bench, "gateway", lines)
    run.check(
        "seatedunload: the row does not flap after the load (at most 3 changes)",
        len(rows_after) - rows_before <= 3,
        json.dumps(rows_after[rows_before:])[:400],
    )


def case_duplicate(run: Run) -> None:
    """A second living copy of the client's body on the other node is closed there within seconds (the Registry's
    duplicate guard, after the 0.3.108 flapping): the row stays on the body the session is on, one WARNING names both.
    """
    here = node_of(run.bench)
    other = N1 if here == N2 else N2
    character = body_row(run.bench).get("Character")
    built = run.bench.cluster.node(here, f"/character-test-builder?entity={character}")
    control = next(
        n.control for n in run.bench.cluster.config.nodes if n.node_id == other
    )
    warnings_before = len(_lines(run.bench, "gateway", r"WARNING: two living copies"))
    rows_before = len(
        _lines(run.bench, "gateway", r"Character unit of client " + str(CLIENT_ID))
    )
    before = connected_at(run.bench)
    request = urllib.request.Request(
        f"http://{control}/cluster/character-arrive?client={CLIENT_ID}",
        data=built["body"].encode(),
        method="POST",
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        planted = json.loads(response.read().decode())
    run.check(
        f"duplicate: a copy of the body was planted on {other}",
        planted.get("entity") == character,
        json.dumps(planted),
    )
    planted_at = time.monotonic()

    def copies():
        bodies = (_try(run.bench.cluster.node, other, "/character-units") or {}).get(
            "bodies"
        ) or []
        return [
            b for b in bodies if b.get("entity") == character and not b.get("closing")
        ]

    closed = _poll(lambda: not copies(), 30, interval=0.5)
    seconds = time.monotonic() - planted_at
    run.check(
        f"duplicate: {other} closed the copy within 30 s",
        bool(closed),
        f"{seconds:.1f} s, left {json.dumps(copies())[:200]}",
    )
    warnings = _lines(run.bench, "gateway", r"WARNING: two living copies")[
        warnings_before:
    ]
    run.check(
        "duplicate: one WARNING line names both copies",
        len(warnings) == 1 and here in warnings[0] and other in warnings[0],
        json.dumps(warnings)[:400],
    )
    time.sleep(5)
    rows = _lines(run.bench, "gateway", r"Character unit of client " + str(CLIENT_ID))[
        rows_before:
    ]
    run.check(
        f"duplicate: the row stays on {here}, where the session is (at most 2 changes)",
        body_row(run.bench).get("Node") == here
        and body_row(run.bench).get("Character") == character
        and len(rows) <= 2,
        json.dumps({"lines": rows, "row": body_row(run.bench)})[:900],
    )
    run.check(
        "duplicate: the client never reconnected and is alive",
        connected_at(run.bench) == before and _character(run.api) is not None,
    )


def case_standingunload(run: Run) -> None:
    """An online player stands on a ship that unloads and loads again (SE-2947): the ship's save holds the body now,
    but the live body wins. It stays live through the park, and the copy the load builds gives way to it.
    """
    if not run.grid:
        case_seated(run)
    if (_character(run.api) or {}).get("state") != "sitting":
        _enter_nearest_cockpit(run.bench, run.api)
    _poll(lambda: body_row(run.bench).get("Carrier") == run.grid, 30)
    run.api.character_use()
    wait_until(
        lambda: (_character(run.api) or {}).get("state") not in (None, "sitting"),
        15,
        "the character stands up",
    )
    time.sleep(6)  # a unit save with the body standing in it
    here = node_of(run.bench)
    character = body_row(run.bench).get("Character")
    before = connected_at(run.bench)
    warnings_before = len(_lines(run.bench, "gateway", r"WARNING: two living copies"))
    unloaded = unload_during_report(run, here, "standingunload")

    def copies() -> dict:
        found = {}
        for node in (N1, N2):
            bodies = (_try(run.bench.cluster.node, node, "/character-units") or {}).get(
                "bodies"
            ) or []
            found[node] = [
                b
                for b in bodies
                if b.get("entity") == character and not b.get("closing")
            ]
        return found

    parked = copies()
    run.check(
        "standingunload: the ship unloaded, the player's live body stayed",
        bool(unloaded) and len(parked.get(here) or []) == 1,
        json.dumps({"here": here, "copies": parked})[:300],
    )
    # The player is near: placement loads the ship again, with the copy of the body in its save.
    loaded = _poll(lambda: unit_row(run.bench, run.grid).get("Offline") is False, 150)
    time.sleep(15)
    after = copies()
    run.check(
        "standingunload: the ship loaded again",
        bool(loaded),
        json.dumps(unit_row(run.bench, run.grid))[:300],
    )
    run.check(
        "standingunload: one living body of the player in the cluster",
        sum(len(found) for found in after.values()) == 1,
        json.dumps(after)[:400],
    )
    row = body_row(run.bench)
    run.check(
        "standingunload: the session kept the same body",
        row.get("Character") == character
        and connected_at(run.bench) == before
        and (_character(run.api) or {}).get("state") not in (None, "sitting"),
        json.dumps({"row": row, "session": node_of(run.bench)})[:300],
    )
    run.bench.record(
        "standingunload-warnings",
        _lines(run.bench, "gateway", r"WARNING: two living copies")[warnings_before:],
    )


def case_alone(run: Run) -> None:
    if not run.grid:
        case_seated(run)
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    here = node_of(run.bench)
    character = (
        _try(run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    ).get("character") or 0
    run.bench.cluster.node(
        here, f"/test-position?entity={character}&relativeTo={run.grid}&x=500", "POST"
    )
    _poll(lambda: body_row(run.bench).get("Carrier") == 0, 30)
    target = N2 if unit_owner(run.bench, run.grid) == N1 else N1
    before = connected_at(run.bench)
    run.flip("alone", target)
    time.sleep(5)
    run.snapshot("alone")
    run.check(
        "alone: the client's session stayed with its body",
        node_of(run.bench) == here,
        f"session on {node_of(run.bench)}, body on {here}, ship on {target}",
    )
    run.check("alone: the client never reconnected", connected_at(run.bench) == before)


def case_logoff(run: Run) -> None:
    here = node_of(run.bench)
    character = (
        _try(run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    ).get("character") or 0
    run.bench.kill_client(CLIENT_ID)
    wait_until(
        lambda: _session_of(run.bench, CLIENT_ID) is None,
        60,
        "the Gateway ends the session",
    )
    time.sleep(5)
    run.snapshot("logoff-away")
    run.check(
        "logoff: the body stays on its node",
        body_row(run.bench).get("Node") == here
        and body_row(run.bench).get("Character") == character,
        json.dumps(body_row(run.bench)),
    )
    run.api = run.bench.start_client(CLIENT_ID)
    run.bench.wait_spawned(CLIENT_ID)
    run.snapshot("logoff-back")
    run.check(
        "logoff: the join went to the body's node",
        node_of(run.bench) == here,
        f"{node_of(run.bench)} vs {here}",
    )
    player = _try(
        run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}"
    )
    run.check(
        "logoff: the client got the same body back",
        isinstance(player, dict) and player.get("character") == character,
        json.dumps(player)[:300],
    )


REMOTE_RESPAWN = r"spawn preview switch operation=|respawn execute operation="


def case_respawn(run: Run, offline: bool = False, home: bool = False) -> None:
    label = "respawnoffline" if offline else "respawnhome" if home else "respawn"
    remote_before = {n: len(_lines(run.bench, n, REMOTE_RESPAWN)) for n in (N1, N2)}
    # The player is on one node and the medbay's unit on the other (loaded there, or offline).
    here = node_of(run.bench)
    other = N1 if here == N2 else N2
    spawned = run.bench.cluster.node(
        other,
        f"/shadow-test-spawn?x=0&y={20000 if offline else 40000 if home else 0}&z=60000&owner=0&medbay=1"
        f"&name={'stay-home-' if home else ''}{label}-station",
        "POST",
    )
    station, room = spawned["grid"], spawned["medbay"]
    make_unit(run.bench, station, other)
    wait_until(
        lambda: unit_owner(run.bench, station) == other,
        30,
        f"the station is a unit of {other}",
    )
    point = wait_until(
        lambda: next(
            (
                p
                for p in _points(run.bench, WA).get("points") or []
                if p.get("RespawnEntityId") == room and p.get("Working")
            ),
            None,
        ),
        60,
        "the World Authority lists the station's room",
    )
    run.bench.record(f"{label}-point", point)
    if home:
        run.check(
            f"{label}: the station is declared to stay home",
            _poll(lambda: unit_row(run.bench, station).get("StayHome") is True, 30),
        )
    if offline:
        # The room's point stays listed while the unit is offline: the World Authority keeps a unit's points.
        run.bench.cluster.post(f"/registry/units/unload?unit={station}")
        wait_until(
            lambda: unit_row(run.bench, station).get("Offline") is True,
            60,
            "the station's unit goes offline",
        )
    run.bench.record(f"{label}-nodes", {"player": here, "station": other})
    run.bench.cluster.node(here, f"/respawn-test-kill?userId={CLIENT_ID}", "POST")
    _poll(lambda: body_row(run.bench).get("Dead") is True, 30)
    before = connected_at(run.bench)
    asked = time.monotonic()
    screen = _medical_click(run.bench, run.api, point["Name"])
    state: dict = {"streak": 0}

    def previewed():
        state["respawn"] = _try(run.api.get_respawn_state)
        grids = _try(run.api.list_grids)
        state["grid"] = isinstance(grids, list) and any(
            g.get("entityId") == station for g in grids
        )
        enabled = (
            isinstance(state["respawn"], dict)
            and state["respawn"].get("respawnButtonEnabled") is True
            # An offline unit has no grid to preview until the respawn loads it.
            and (state["grid"] or offline)
        )
        state["streak"] = state["streak"] + 1 if enabled else 0
        return state["streak"] >= 3

    ok = _poll(previewed, 120)
    seconds = time.monotonic() - asked
    run.bench.record(
        f"{label}-preview",
        {**state, "seconds": seconds, "owner": unit_owner(run.bench, station)},
    )
    run.check(
        f"{label}: the station's room "
        + ("is offered" if offline else "previews")
        + " on the respawn screen",
        ok,
        f"{seconds:.1f} s, {json.dumps(state)[:300]}",
    )
    run.check(
        f"{label}: no switch by the unit id as a partition (SE-2936)",
        not _lines(run.bench, "gateway", r"has no registered owner"),
    )
    if not ok:
        return
    run.api.control_click(text="Respawn", screen=screen)
    alive = _poll(
        lambda: run.bench.living_character(CLIENT_ID) is not None
        and body_row(run.bench).get("Dead") is False
        and body_row(run.bench).get("Carrier") == station,
        HANDOVER_TIMEOUT,
    )
    run.snapshot(label)
    run.check(
        f"{label}: the client respawned at the room",
        alive,
        json.dumps(body_row(run.bench)),
    )
    run.check(
        (
            f"{label}: the station stays on {other}, the client went there"
            if home
            else f"{label}: the station came from {'its save' if offline else other} to the client's node {here}"
        ),
        unit_owner(run.bench, station)
        == node_of(run.bench)
        == (other if home else here),
        f"station on {unit_owner(run.bench, station)}, session on {node_of(run.bench)}",
    )
    run.check(
        f"{label}: the client never reconnected", connected_at(run.bench) == before
    )
    remote = {
        n: _lines(run.bench, n, REMOTE_RESPAWN)[remote_before[n] :] for n in (N1, N2)
    }
    run.check(
        f"{label}: no node ran a remote respawn or a preview switch (SE-2946 gap 8)",
        not any(remote.values()),
        json.dumps(remote)[:300],
    )


def case_respawnoffline(run: Run) -> None:
    case_respawn(run, offline=True)


def case_respawnhome(run: Run) -> None:
    case_respawn(run, home=True)


def medical_screens(bench) -> int:
    screens = _try(bench.apis[CLIENT_ID].list_screens)
    return (
        sum(s.get("type") == "MyGuiScreenMedicals" for s in screens)
        if isinstance(screens, list)
        else 0
    )


def fault(bench, node: str, **values) -> None:
    query = "&".join(f"{key}={value}" for key, value in values.items())
    bench.cluster.node(node, f"/unit-fault?{query}", "POST")


def commit_suicide(api) -> None:
    """Backspace, then Yes, as a player does it: the request travels the client's own link."""
    for _ in range(3):
        api.set_input_state(keys=["Back"], mode="enqueue")
        box = _poll(
            lambda: next(
                (b for b in api.list_screens() if "MessageBox" in str(b.get("type"))),
                None,
            ),
            4,
            interval=0.2,
        )
        if box:
            api.control_click(text="Yes", screen=box["index"])
            return
    raise ClusterError("no suicide confirmation")


def hop_away(run: Run, node: str, ship: list) -> dict:
    """Starts NODE again and has the player's body alone hop to it, to an outpost far from the ship."""
    bench = run.bench
    source = node_of(bench)

    def row() -> dict:
        rows = _try(bench.cluster.get, "/registry/nodes")
        rows = rows if isinstance(rows, list) else []
        return next((r for r in rows if r.get("Node") == node), {})

    # The row of the lost process stays until the new one registers at the next epoch.
    lost = row().get("Epoch")
    bench.cluster.restart_node(node)

    def serving() -> bool:
        now = row()
        return bool(now.get("Serving")) and now.get("Epoch") not in (None, lost)

    wait_until(serving, 300, f"{node} serves again")
    time.sleep(10)  # a grid spawned while its world settles is gone a second later
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    outpost = bench.cluster.node(
        node,
        f"/shadow-test-spawn?x={ship[0] + 1500}&y={ship[1]}&z={ship[2]}&owner=0",
        "POST",
    )["grid"]
    make_unit(bench, outpost, node)
    bench.cluster.post(f"/registry/units/pin?unit={outpost}&node={node}")
    wait_until(lambda: unit_owner(bench, outpost) == node, 30, f"an outpost on {node}")
    character = body_row(bench)["Character"]
    now = _character(run.api)["position"]
    x, y, z = ship[0] + 1470 - now[0], ship[1] - now[1], ship[2] - now[2]
    bench.cluster.node(
        source,
        f"/test-position?entity={character}&relativeTo={character}&x={x}&y={y}&z={z}",
        "POST",
    )
    _poll(lambda: node_of(bench) == node and body_row(bench).get("Node") == node, 60)
    time.sleep(3)
    return {"session": node_of(bench), "row": body_row(bench), "outpost": outpost}


def gold_around(bench, at: list) -> dict:
    """The gold on the client's living body and in the backpacks around the place, over both nodes."""
    body = (bench.living_character(CLIENT_ID) or {}).get("entityId")
    found = {}
    for name in (N1, N2):
        if body and (carried := _gold(bench, name, body)):
            found[str(body)] = carried
        near = "/bag-test-near?x={}&y={}&z={}&radius=50".format(*at)
        for bag in bench.cluster.node(name, near)["bags"]:
            for item in bag.get("items") or []:
                if item.get("subtype") == "Gold":
                    found[f"{bag['entityId']} on {name}"] = item["amount"]
    return found


def input_reaches_body(bench) -> list:
    """The client holds W, S, A, D in turn; the keys whose input the server applied to the client's body."""
    applied = []
    for key in "WSAD":
        bench.apis[CLIENT_ID].set_input_state(keys=[key], mode="override")
        time.sleep(0.8)
        body = body_row(bench)
        rows = (_try(bench.cluster.node, body.get("Node"), "/characters") or {}).get(
            "characters"
        ) or []
        bench.apis[CLIENT_ID].clear_input_state()
        if any(
            r.get("entityId") == body.get("Character") and any(r["moveIndicator"] or [])
            for r in rows
        ):
            applied.append(key)
        time.sleep(0.3)
    return applied


def die_in_flip(
    run: Run,
    label: str,
    commits: bool = True,
    sent: bool = False,
    seated: bool = False,
    stranded: bool = False,
) -> None:
    """The player aboard its ship dies around T of the ship's flip. The flip is held before T (no announcement) or, for
    a body already sent, after T (no end marker), so that the death lands on the side the case names.
    """
    bench, api = run.bench, run.api
    run.cockpit = _enter_nearest_cockpit(bench, api)
    run.grid = run.cockpit["gridId"]
    source = node_of(bench)
    target = N1 if source == N2 else N2
    if sent and not seated:
        # Backspace does nothing in a cockpit: this player stands beside its seat, aboard all the same.
        run.api.character_use()
        time.sleep(2)
    if sent:
        _carry_gold(bench, source, bench.living_character(CLIENT_ID)["entityId"])
        place = _character(api)["position"]
    make_unit(bench, run.grid, source)
    aboard = _poll(
        lambda: (r := body_row(bench)).get("Carrier") == run.grid
        and r.get("Node") == source
        and not r.get("Transit")
        and r,
        30,
    )
    if not run.check(f"{label}: setup: the player is aboard on {source}", aboard):
        return
    before = connected_at(bench)
    stop_line = rf"unit {run.grid} stopped at T for {target} "
    stops = len(_lines(bench, source, stop_line))
    starts = len(_lines(bench, target, rf"unit {run.grid} started"))
    # Attempts to spare: the announcements dropped while the shadow syncs must not use the grant up.
    bench.cluster.handover_config({"flip.attempts": "1000", "flip.queryMs": "3000"})
    drop_end = 1000000 if sent or not commits else 0
    fault(bench, source, announce=0 if sent else 1000000, end=drop_end)
    stopped = lambda: len(_lines(bench, source, stop_line)) > stops  # noqa: E731
    try:
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={target}")
        if sent:
            # Frozen until the end marker goes out: no query may resolve the flip meanwhile.
            bench.cluster.handover_config({"flip.queryMs": "60000"})
            wait_until(stopped, 60, f"{label}: the ship stops at T", interval=0.1)
            died = time.monotonic()
            if seated:
                bench.cluster.node(
                    source, f"/respawn-test-kill?userId={CLIENT_ID}", "POST"
                )
            else:
                commit_suicide(api)
            time.sleep(1)
            run.check(
                f"{label}: the ship was still in flight after the suicide",
                not len(_lines(bench, target, rf"unit {run.grid} started")) > starts,
            )
            if stranded:
                bench.cluster.handover_config({"character.followRetrySeconds": "3"})
                bench.cluster.node(target, "/debug/hold-arrive?on=true", "POST")
            if commits:
                fault(bench, source, end=0)
            else:
                bench.cluster.handover_config({"flip.queryMs": "3000"})
            if stranded:
                failed = _poll(
                    lambda: _lines(
                        bench,
                        "gateway",
                        rf"Character follow of client {CLIENT_ID} .*hold-arrive",
                    ),
                    FOLLOW_SECONDS,
                )
                run.check(f"{label}: the follow failed", bool(failed), str(failed))
                bench.cluster.node(target, "/debug/hold-arrive?on=false", "POST")
        else:
            wait_until(
                lambda: bench.node_units(target).get(run.grid, {}).get("role")
                == "shadow",
                60,
                f"{label}: {target} shadows the ship",
            )
            time.sleep(1.5)  # the stream's first acknowledged state
            died = time.monotonic()
            killed = bench.cluster.node(
                source, f"/respawn-test-kill?userId={CLIENT_ID}", "POST"
            )
            fault(bench, source, announce=0)
            _poll(stopped, 10, interval=0.1)
            took = time.monotonic() - died
            run.check(
                f"{label}: the ship reached T inside the dead body's 5 s countdown",
                killed.get("killed") is True and stopped() and took < 5,
                f"{took:.1f} s, {json.dumps(killed)}",
            )
        limit = 150 if stranded else 30  # stranded: the client reconnects first
        shown = _poll(
            lambda: medical_screens(bench) > 0,
            max(1.0, limit - (time.monotonic() - died)),
            interval=0.2,
        )
        took = time.monotonic() - died
        run.check(
            f"{label}: the medical screen opened within {limit} s of the death",
            shown,
            f"{took:.1f} s",
        )
        ends_on = target if commits else source

        def settled():
            unit = bench.node_units(ends_on).get(run.grid, {})
            return unit.get("role") == "sim" and unit_owner(bench, run.grid) == ends_on

        run.check(
            f"{label}: the ship ends on {ends_on}, simulated",
            _poll(settled, 60),
            f"owner {unit_owner(bench, run.grid)}",
        )
    finally:
        fault(bench, source, announce=0, end=0)
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")
        bench.cluster.handover_config({"flip.attempts": None, "flip.queryMs": None})
        if stranded:
            bench.cluster.node(target, "/debug/hold-arrive?on=false", "POST")
            bench.cluster.handover_config({"character.followRetrySeconds": None})
    if stranded:
        run.check(
            f"{label}: the source let go of the body",
            _poll(
                lambda: not any(
                    x["Client"] == CLIENT_ID
                    for x in bench.cluster.node(source, "/character-units")["sent"]
                ),
                30,
            ),
        )
    time.sleep(3)  # a second screen would come with a late follow
    run.snapshot(label)
    run.check(
        f"{label}: one medical screen, not two",
        medical_screens(bench) == 1,
        str(medical_screens(bench)),
    )
    if sent:
        gold = gold_around(bench, place)
        run.check(
            f"{label}: the death neither copied nor lost what the player carried",
            sum(gold.values()) == GOLD,
            json.dumps(gold),
        )
    run.check(
        f"{label}: the Registry knows the player is dead",
        body_row(bench).get("Dead") is True,
        json.dumps(body_row(bench)),
    )
    respawned = _try(bench.wait_spawned, CLIENT_ID)
    run.check(
        f"{label}: the client respawns",
        isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
        json.dumps(respawned)[:300],
    )
    _poll(lambda: body_row(bench).get("Dead") is False, 30)
    applied = input_reaches_body(bench)
    run.check(
        f"{label}: the new body takes the client's input",
        len(applied) == 4,
        str(applied),
    )
    if stranded:
        return
    run.check(
        f"{label}: the client never reconnected",
        connected_at(bench) == before
        and not _lines(bench, "gateway", rf"Force reconnect client {CLIENT_ID}:"),
        json.dumps([before, connected_at(bench)]),
    )


def case_diesflip(run: Run) -> None:
    die_in_flip(run, "diesflip")


def case_diesrollback(run: Run) -> None:
    die_in_flip(run, "diesrollback", commits=False)


def case_diesinflight(run: Run) -> None:
    die_in_flip(run, "diesinflight", sent=True)


def case_diesstranded(run: Run) -> None:
    die_in_flip(run, "diesstranded", sent=True, stranded=True)


def case_diesseated(run: Run) -> None:
    die_in_flip(run, "diesseated", sent=True, seated=True)


def case_diesresume(run: Run) -> None:
    die_in_flip(run, "diesresume", commits=False, sent=True)


def body_save(bench) -> dict:
    saves = character_units(bench).get("saves") or []
    return next((x for x in saves if x.get("Client") == CLIENT_ID), {})


def unit_row(bench, grid: int) -> dict:
    return next(
        (
            r
            for r in _try(bench.cluster.get, "/registry/units") or []
            if isinstance(r, dict) and r.get("Unit") == grid
        ),
        {},
    )


def case_parked(run: Run) -> None:
    """Log off 20 m from a base, the base unloads, rejoin: the body is a body alone (only a seat or a grid's box + 3 m
    make a carrier), so it stays in its node's world and the join gets it back (cross-ticket review finding 3).
    """
    here = node_of(run.bench)
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    at = (_character(run.api) or {}).get("position")
    spawned = run.bench.cluster.node(
        here,
        f"/shadow-test-spawn?x={at[0] + 200}&y={at[1]}&z={at[2]}&owner=0",
        "POST",
    )
    base = spawned["grid"]
    make_unit(run.bench, base, here)
    wait_until(
        lambda: unit_owner(run.bench, base) == here, 30, f"the base is a unit of {here}"
    )
    character = (
        _try(run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    ).get("character") or 0
    # The base's centre is 200 m out; 170 m along puts the body some 20 m off its blocks.
    run.bench.cluster.node(
        here,
        f"/test-position?entity={character}&relativeTo={character}&x=170",
        "POST",
    )
    _poll(lambda: body_row(run.bench).get("Carrier") == 0, 15)
    run.bench.kill_client(CLIENT_ID)
    wait_until(
        lambda: _session_of(run.bench, CLIENT_ID) is None,
        60,
        "the Gateway ends the session",
    )
    number = run.bench.cluster.post(f"/registry/units/unload?unit={base}")["unload"]
    unloaded = wait_unloaded(run.bench, base, here, number)
    run.snapshot("parked-away")
    run.check(
        "parked: the base unloaded with its player logged off 20 m away",
        bool(unloaded),
        unloaded,
    )
    run.check(
        "parked: the row keeps the body alone on its node",
        body_row(run.bench).get("Node") == here
        and body_row(run.bench).get("Carrier") == 0
        and body_row(run.bench).get("Character") == character,
        json.dumps(body_row(run.bench)),
    )
    run.api = run.bench.start_client(CLIENT_ID)
    run.bench.wait_spawned(CLIENT_ID)
    run.snapshot("parked-back")
    player = _try(
        run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}"
    )
    run.check(
        "parked: the rejoin got the same body back, alive, on its node",
        node_of(run.bench) == here
        and isinstance(player, dict)
        and player.get("character") == character
        and player.get("dead") is False,
        f"session on {node_of(run.bench)}, {json.dumps(player)[:300]}",
    )


def case_hop(run: Run) -> None:
    """A body alone flies to a unit pinned to the other node: the body and the session move there (SE-2940)."""
    here = node_of(run.bench)
    other = N2 if here == N1 else N1
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    at = (_character(run.api) or {}).get("position")
    # The outpost 400 m along x from the body, so the body's node has its ghost in view.
    spawned = run.bench.cluster.node(
        other,
        f"/shadow-test-spawn?x={at[0] + 400}&y={at[1]}&z={at[2]}&owner=0",
        "POST",
    )
    station = spawned["grid"]
    make_unit(run.bench, station, other)
    run.bench.cluster.post(f"/registry/units/pin?unit={station}&node={other}")
    wait_until(
        lambda: unit_owner(run.bench, station) == other,
        30,
        f"the outpost is a unit of {other}",
    )
    try:

        def visible():
            status = _try(run.bench.cluster.node, here, "/ghosts") or {}
            return next(
                (
                    g
                    for g in status.get("ghosts", [])
                    if g["grid"] == station
                    and g["source"] == other
                    and g["ghost"] == station
                    and g["poseAgeMs"] >= 0
                ),
                None,
            )

        view = _poll(visible, 20)
        run.check(
            "hop: before approach, the viewer receives the remote outpost and its pose automatically",
            bool(view),
            json.dumps(view)[:200],
        )
        character = (
            _try(
                run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}"
            )
            or {}
        ).get("character") or 0
        before = connected_at(run.bench)
        run.toasts = toasts(run.bench)
        # The flight: the body comes in from 400 m, a step a second (the test can't steer a jetpack).
        asked = None
        for x in (100, 100, 100, 60):
            if asked is None and node_of(run.bench) == other:
                break
            # The body may hop before it reaches 30 m: then it is no more on this node.
            _try(
                lambda: run.bench.cluster.node(
                    here,
                    f"/test-position?entity={character}&relativeTo={character}&x={x}",
                    "POST",
                )
            )
            time.sleep(1)
        asked = time.monotonic()
        moved = _poll(lambda: node_of(run.bench) == other, 30)
        run.snapshot("hop")
        run.check(
            f"hop: the session followed the body to {other}",
            bool(moved),
            f"session on {node_of(run.bench)}, {time.monotonic() - asked:.1f} s after the flight ended",
        )
        run.check(
            "hop: the client never reconnected", connected_at(run.bench) == before
        )
        run.check_toasts("hop", other)
        player = _try(
            run.bench.cluster.node, other, f"/respawn-test-player?userId={CLIENT_ID}"
        )
        run.check(
            f"hop: {other} binds the player to the same body",
            isinstance(player, dict) and player.get("character") == character,
            json.dumps(player)[:300],
        )
        run.check(
            "hop: the outpost stayed on its node",
            unit_owner(run.bench, station) == other,
        )
        run.check("hop: the client is alive", _character(run.api) is not None)

        def gone():
            status = _try(run.bench.cluster.node, here, "/ghosts")
            return status is not None and all(
                g["grid"] != station for g in status["ghosts"]
            )

        run.check(
            "hop: the former viewer drops the outpost after its last player leaves",
            bool(_poll(gone, 20)),
        )
    finally:
        run.bench.cluster.post(f"/registry/units/pin?unit={station}&node=")


def case_hops(run: Run) -> None:
    """SE-2974: hops in a row between a unit pinned to each node. The Registry's row names the old node until the new
    one's first report; the Gateway started a second hop from it, was refused and reconnected the player.
    """
    bench = run.bench
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    home = _character(run.api)["position"]
    # Away from the ship: a unit of the body's own node near it keeps it there.
    places = {
        node: [home[0] + x, home[1] + 600, home[2]]
        for node, x in ((N1, -150), (N2, 150))
    }
    stations = {}
    for node, at in places.items():
        stations[node] = bench.cluster.node(
            node,
            f"/shadow-test-spawn?x={at[0]}&y={at[1]}&z={at[2]}&owner=0",
            "POST",
        )["grid"]
        make_unit(bench, stations[node], node)
        bench.cluster.post(f"/registry/units/pin?unit={stations[node]}&node={node}")
    character = body_row(bench)["Character"]
    before = connected_at(bench)

    def fly(node: str, to: list) -> None:
        """In steps of 150 m; ends early when the body hops on the way."""
        while node_of(bench) == node:
            gap = [b - a for a, b in zip(_character(run.api)["position"], to)]
            length = sum(g * g for g in gap) ** 0.5
            if length < 5:
                return
            x, y, z = (g * min(1, 150 / length) for g in gap)
            _try(
                bench.cluster.node,
                node,
                f"/test-position?entity={character}&relativeTo={character}&x={x}&y={y}&z={z}",
                "POST",
            )
            time.sleep(0.5)

    done = 0
    try:
        for _ in range(HOPS):
            here = node_of(bench)
            other = N1 if here == N2 else N2
            x, y, z = places[other]
            fly(here, [x, y + 30, z])
            if not _poll(lambda: node_of(bench) == other, 30, interval=0.2):
                break
            done += 1
            # A repeated hop comes within the next passes of the Gateway's loop.
            time.sleep(3)
            if connected_at(bench) != before:
                break
    finally:
        for station in stations.values():
            _try(bench.cluster.post, f"/registry/units/pin?unit={station}&node=")
    recent = [
        r
        for r in character_units(bench).get("recent") or []
        if str(r.get("Client", r.get("client"))) == str(CLIENT_ID)
    ]
    bench.record("hops-follows", recent)
    outcomes = [r.get("outcome") for r in recent]
    run.check(f"hops: {HOPS} hops in a row", done == HOPS, f"{done} hops")
    run.check(
        "hops: the client never reconnected",
        connected_at(bench) == before,
        f"after {done} hops",
    )
    run.check(
        "hops: each hop ran once",
        outcomes.count("switched") == done and len(outcomes) == done,
        json.dumps(outcomes),
    )


def case_nodeloss(run: Run) -> None:
    """A body alone whose node dies comes back from its save on the other node, the same body (SE-2940)."""
    here = node_of(run.bench)
    other = N2 if here == N1 else N1
    player = (
        _try(run.bench.cluster.node, here, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    )
    character = player.get("character") or 0
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        time.sleep(2)
    run.bench.cluster.node(
        here,
        f"/test-position?entity={character}&relativeTo={character}&x=2000",
        "POST",
    )
    _poll(lambda: body_row(run.bench).get("Carrier") == 0, 30)
    carried = (marked(run.bench, here) or 0) + MARK[2]
    give_mark(run.bench, here)
    time.sleep(5)  # a save of the body alone reaches the Registry (unit.saveSeconds)
    run.bench.record("body-save", body_save(run.bench))
    saves = (
        (_try(run.bench.cluster.node, here, "/character-units") or {}).get("counters")
        or {}
    ).get("saves")
    run.check(
        "nodeloss: the node sent saves of the body alone",
        bool(saves),
        f"saves={saves}",
    )
    pid = node_pid(run.bench, here)
    run.check(f"nodeloss: {here} has a process", pid is not None)
    if pid is None:
        return
    # The loss a node crash costs: what the body did since its last save. It moves 100 m right before the kill.
    run.bench.cluster.node(
        here,
        f"/test-position?entity={character}&relativeTo={character}&x=100",
        "POST",
    )
    at_kill = (_character(run.api) or {}).get("position")
    save = body_save(run.bench)
    os.kill(pid, signal.SIGKILL)
    killed_ms = time.time() * 1000
    run.bench.kill_client(CLIENT_ID)
    started = time.time()
    run.api = run.bench.start_client(CLIENT_ID)
    run.bench.wait_spawned(CLIENT_ID)
    took = time.time() - started
    run.snapshot("nodeloss")
    back = _try(
        run.bench.cluster.node, other, f"/respawn-test-player?userId={CLIENT_ID}"
    )
    run.check(
        f"nodeloss: the join went to {other}",
        node_of(run.bench) == other,
        f"session on {node_of(run.bench)} after {took:.1f} s",
    )
    run.check(
        "nodeloss: the client got the same body back from its save",
        isinstance(back, dict)
        and back.get("character") == character
        and not back.get("dead"),
        json.dumps(back)[:300],
    )
    back_amount = marked(run.bench, other)
    run.check(
        "nodeloss: the body's inventory is as saved",
        back_amount is not None and abs(back_amount - carried) < 0.001,
        f"{MARK[1]} {back_amount} (saved {carried})",
    )
    after = (_character(run.api) or {}).get("position")
    lost_m = (
        sum((a - b) ** 2 for a, b in zip(at_kill, after)) ** 0.5
        if at_kill and after
        else None
    )
    run.bench.record(
        "nodeloss-loss",
        {
            "saveAgeMs": killed_ms - save["At"] if save.get("At") else None,
            "saveBytes": save.get("Bytes"),
            "positionLostMeters": lost_m,
            "atKill": at_kill,
            "after": after,
        },
    )
    run.check(
        "nodeloss: the body lost at most one save interval",
        bool(save.get("At")) and killed_ms - save["At"] <= 3500,
        f"save {killed_ms - save.get('At', 0):.0f} ms old at the kill, {save.get('Bytes')} bytes, body {lost_m} m from where it was at the kill",
    )
    run.check(
        "nodeloss: the Gateway loaded the save",
        bool(_lines(run.bench, "gateway", r"loaded from its save")),
        json.dumps(_lines(run.bench, "gateway", r"character .*(lost node|save)")[-6:])[
            :600
        ],
    )


def case_nodekillaboard(run: Run) -> None:
    """SIGKILL of the node holding a player standing on a ship, its slot back at a new epoch (SE-2947 f2, 0.3.108).

    Before the fix the character row kept the killed epoch: every session was force-reconnected 30 s in ("its
    character unit is on node-N epoch E, gone"), before its world loaded, for good.
    """
    if not run.grid:
        case_seated(run)
    # Standing on the ship: up from its cockpit, or (after other cases) put 3 m above it.
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        wait_until(
            lambda: (_character(run.api) or {}).get("state") not in (None, "sitting"),
            15,
            "the character stands up",
        )
    elif body_row(run.bench).get("Carrier") != run.grid:
        run.bench.cluster.node(
            node_of(run.bench),
            f"/test-position?entity={body_row(run.bench).get('Character')}&relativeTo={run.grid}&y=3",
            "POST",
        )
    _poll(lambda: body_row(run.bench).get("Carrier") == run.grid, 30)
    time.sleep(3)
    here = node_of(run.bench)
    carried = (marked(run.bench, here) or 0) + MARK[2]
    give_mark(run.bench, here)
    # A unit save of the ship with the body and its new stack (unit.saveSeconds).
    time.sleep(6)
    killed = body_row(run.bench)
    run.check(
        "nodekillaboard: the player stands on the ship",
        killed.get("Carrier") == run.grid,
        json.dumps(killed)[:300],
    )
    recover_aboard(run, here, killed, carried, seated=False)


def case_pilotkill(run: Run) -> None:
    bench = run.bench
    cockpit = next(
        iter(run.api.find_nearby_blocks(block_type="Cockpit", max_distance=10, limit=1))
    )
    run.grid = cockpit["gridId"]
    if unit_owner(bench, run.grid) is None:
        bench.cluster.post(f"/registry/units/create?unit={run.grid}&node={N1}")
    wait_until(lambda: unit_owner(bench, run.grid) == N1, 30, "the ship has an owner")

    def stamp():
        units = bench.cluster.get("/admin/v1/units")["data"]
        return next(
            (
                (u.get("save") or {}).get("stamp", 0)
                for u in units
                if u["unit"] == run.grid
            ),
            0,
        )

    wait_until(stamp, 20, "initial ship save")
    before = stamp()
    carried = (marked(bench, N1) or 0) + MARK[2]
    give_mark(bench, N1)
    run.cockpit = _enter_nearest_cockpit(bench, run.api)
    wait_until(lambda: body_row(bench).get("Carrier") == run.grid, 15, "pilot aboard")
    after = _poll(lambda: stamp() > before, 10)
    run.check(
        "pilotkill: boarding triggers a save before the periodic deadline",
        bool(after),
        f"{before} -> {stamp()}",
    )
    if after:
        recover_aboard(run, N1, body_row(bench), carried, seated=True)


def case_boardkill(run: Run, delay: float = 1.5, label: str = "boardkill") -> None:
    bench = run.bench
    here = board(run)

    def stamp():
        units = bench.cluster.get("/admin/v1/units")["data"]
        return next(
            (
                (u.get("save") or {}).get("stamp", 0)
                for u in units
                if u["unit"] == run.grid
            ),
            0,
        )

    wait_until(stamp, 30, "the ship's first save")
    before = stamp()
    place(run, here, x=20, y=20)
    wait_until(lambda: body_row(bench).get("Carrier") == 0, 15, "the player is off")
    wait_until(lambda: stamp() > before, 30, "a save of the ship without the player")
    time.sleep(2)
    bench.cluster.handover_config({"unit.saveSeconds": "0"})
    empty = stamp()
    carried = (marked(bench, here) or 0) + MARK[2]
    give_mark(bench, here)
    time.sleep(3)
    # Beside the seat, then look and use: a walk to it can fly past.
    seat = run.cockpit["worldPosition"]

    def sit(offset: dict) -> bool:
        place(run, here, **offset)
        wait_until(
            lambda: math.dist(_character(run.api)["position"], seat) < 5,
            30,
            "the client is back at the ship",
        )
        time.sleep(0.5)
        run.api.character_look_at(*seat)
        run.api.character_use()
        return _poll(
            lambda: (_character(run.api) or {}).get("state") == "sitting",
            3,
            interval=0.2,
        )

    seated = any(
        sit(offset)
        for offset in [{"y": 2}, {"x": 2}, {"z": 2}, {"x": -2}, {"z": -2}] * 3
    )
    run.check(f"{label}: the player sits", bool(seated))
    time.sleep(delay)
    killed = body_row(bench)
    run.check(
        f"{label}: the ship has no save with the player aboard",
        stamp() == empty and killed.get("Carrier") == run.grid,
        json.dumps({"stamps": [empty, stamp()], "row": killed}),
    )
    recover_aboard(run, here, killed, carried, seated=None, label=label)
    run.check(
        f"{label}: nobody has a second copy of the body",
        sum(map(len, living(bench, killed["Character"]).values())) == 1,
        json.dumps(living(bench, killed["Character"])),
    )


def case_boardkill3(run: Run) -> None:
    case_boardkill(run, 3, "boardkill3")


def recover_aboard(
    run: Run,
    here: str,
    killed: dict,
    carried: float,
    seated: bool | None,
    label: str = "",
) -> None:
    label = label or ("pilotkill" if seated else "nodekillaboard")
    pid = node_pid(run.bench, here)
    run.check(f"{label}: {here} has a process", pid is not None)
    if pid is None:
        return
    own = [
        x["At"]
        for x in run.bench.cluster.get("/registry/character-units")["saves"]
        if x["Client"] == CLIENT_ID
    ]
    run.check(
        f"{label}: the body has a save of its own only while the ship has none with it",
        len(own) == (1 if seated is None else 0),
        json.dumps(own),
    )
    # The away check's reconnects (the kill's own node-link-lost is expected). On live a world loads in 80-100 s, past
    # the 30 s grace; run with CLUSTER_SESSION_AWAY_GRACE_SECONDS below this bench's load time to see the loop here.
    reconnects = r"Force reconnect client " + str(CLIENT_ID) + r": session on"
    before = len(_lines(run.bench, "gateway", reconnects))
    os.kill(pid, signal.SIGKILL)
    if seated is None:
        run.bench.cluster.handover_config(
            {"unit.saveSeconds": CONFIG["unit.saveSeconds"]}
        )
    run.bench.kill_client(CLIENT_ID)
    run.bench.cluster.restart_node(here)

    def up():
        return _try(run.bench.cluster.node, here, "/character-units") is not None

    wait_until(up, 300, f"{here} answers again after the restart")
    started = time.time()
    run.api = run.bench.start_client(CLIENT_ID)
    try:
        run.bench.wait_spawned(CLIENT_ID, timeout=420)
        spawned = True
    except Exception as error:
        spawned = False
        run.bench.record(f"{label}-spawn", str(error)[:300])
    took = time.time() - started
    run.check(
        f"{label}: the client plays again (its body back, or a respawn)",
        spawned and _character(run.api) is not None,
        f"{took:.0f} s, row {json.dumps(body_row(run.bench))[:300]}",
    )
    connected = connected_at(run.bench)
    time.sleep(60)
    row = body_row(run.bench)
    run.check(
        f"{label}: the session stays for 60 s, no reconnect by the away check",
        connected is not None
        and connected_at(run.bench) == connected
        and len(_lines(run.bench, "gateway", reconnects)) == before,
        json.dumps(_lines(run.bench, "gateway", reconnects)[before:][-4:])[:600],
    )
    run.check(
        f"{label}: the row left the killed epoch for the session's node",
        row.get("Node") == node_of(run.bench)
        and (row.get("Node"), row.get("NodeEpoch"))
        != (killed.get("Node"), killed.get("NodeEpoch")),
        json.dumps({"killed": killed, "row": row})[:600],
    )
    run.check(
        f"{label}: the client got the same body back from the ship's save",
        row.get("Character") == killed.get("Character") and not row.get("Dead"),
        json.dumps({"killed": killed.get("Character"), "row": row})[:400],
    )
    if seated is None:
        # The ship's save has no pilot: the player stands by the ship.
        run.bench.record(
            f"{label}-place", {"row": row, "character": _character(run.api)}
        )
    else:
        run.check(
            f"{label}: the body returns to its position aboard",
            row.get("Carrier") == run.grid
            and (_character(run.api) or {}).get("state") is not None
            and ((_character(run.api) or {}).get("state") == "sitting") == seated,
            json.dumps({"row": row, "state": (_character(run.api) or {}).get("state")})[
                :400
            ],
        )
    back = marked(run.bench, node_of(run.bench))
    run.check(
        f"{label}: the body's inventory is as saved",
        back is not None and abs(back - carried) < 0.001,
        f"{MARK[1]} {back} (saved {carried})",
    )
    # The sweep's line, or none when the unit's new owner reported the body (or the player without one) first.
    run.bench.record(
        f"{label}-sweep",
        _lines(run.bench, "gateway", r"Character unit of client .*gone")[-3:],
    )


# A stack the body carries into a node kill: its save must bring it back (SE-2947).
MARK = ("Ingot", "Gold", 7.0)


def give_mark(bench, node: str) -> dict:
    kind, subtype, amount = MARK
    entity = body_row(bench).get("Character")
    return bench.cluster.node(
        node,
        f"/inv-dupe-test-add?entity={entity}&client={CLIENT_ID}&type={kind}&subtype={subtype}&amount={amount}",
        "POST",
    )


def marked(bench, node: str | None) -> float | None:
    """The body's amount of the mark on node, None when node has no body of the client."""
    entity = body_row(bench).get("Character")
    state = (
        node
        and entity
        and _try(
            bench.cluster.node,
            node,
            f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}",
        )
    )
    if not isinstance(state, dict):
        return None
    return sum(
        item.get("amount", 0)
        for item in state.get("items") or []
        if item.get("subtype") == MARK[1] and MARK[0] in str(item.get("type"))
    )


def case_waiting(run: Run) -> None:
    case_seated(run)
    bench = run.bench
    # Placement would take the ship back to node-1 once its pin is gone.
    bench.cluster.handover_config({"unit.placement": "false"})
    time.sleep(3)
    here = unit_owner(bench, run.grid)
    there = N1 if here == N2 else N2
    wait_until(lambda: node_of(bench) == here, 30, "the client is on the ship's node")
    give_mark(bench, here)
    time.sleep(6)  # a unit save with the body and its gold
    body, gold = body_row(bench)["Character"], marked(bench, here)
    at = _character(run.api)["position"]
    bench.kill_client(CLIENT_ID)
    wait_until(
        lambda: _session_of(bench, CLIENT_ID) is None, 60, "the session has ended"
    )
    time.sleep(6)
    variant = os.environ.get("CLUSTER_TEST_WAITING", "stay")
    # The client asks to join 20 to 40 s after the kill and waits 60 s for the ship. held: it comes within these 60 s.
    holds = {"split": 480000, "held": 60000}
    fault(bench, there, resumeHoldMs=holds.get(variant, 210000))

    def loads() -> int:
        return len(_lines(bench, there, rf"unit {run.grid} simulated here from "))

    before = loads()  # the ship's first load is in the log already

    def puppets() -> list:
        """The pilots the ghosts on the other node show in their seats."""
        seats = bench.cluster.node(there, "/ghost-characters")["pilots"]["seats"]
        return [seat for seat in seats if seat["character"] == body and seat["seated"]]

    # By hand, so that the puppet outlasts its node for sure. Listed by the Registry only, it goes up to 20 s later.
    bench.cluster.node(
        there, f"/ghost-character-watch?source={here}&character={body}", "POST"
    )
    wait_until(puppets, 60, "the ghost shows the pilot")
    bench.cluster.kill(slot=here)

    def taken():
        bench.cluster.post("/registry/leases/expire")
        return unit_owner(bench, run.grid) == there

    wait_until(taken, 60, f"{there} owns the ship")

    def seen() -> dict:
        player = _try(
            bench.cluster.node, there, f"/respawn-test-player?userId={CLIENT_ID}"
        )
        return {
            "session": node_of(bench),
            "screens": medical_screens(bench),
            "character": (player or {}).get("character"),
            "gold": marked(bench, there),
            "row": body_row(bench),
            "puppets": len(puppets()),
            # The body the player's own game has: the server's view alone hid that it had none.
            "client": (_character(run.api) or {}).get("entityId"),
        }

    legs = {"body": body, "gold": gold, "puppets": puppets()}
    run.check(
        "waiting: the ship's ghost shows the pilot when the player joins",
        legs["puppets"],
    )
    run.api = bench.start_client(CLIENT_ID)
    if variant == "held":
        held_join(run, there, body, gold, legs, lambda: loads() > before, seen)
        return
    screen = _poll(lambda: medical_screens(bench) > 0, 120)
    legs["waiting"] = seen()
    legs["thrownOut"] = _lines(bench, there, "ALARM control_liveness_failed")
    bench.record("waiting", legs)
    run.check(
        "waiting: the player gets the respawn screen and stays connected",
        screen and not legs["thrownOut"],
        json.dumps(legs),
    )
    if not screen:
        return
    run.check(
        "waiting: the puppet still sits in the ghost at the respawn screen",
        legs["waiting"]["puppets"],
    )
    if variant in ("early", "split"):
        bench.wait_spawned(CLIENT_ID)
        time.sleep(5)
        legs["early"] = seen()
    if variant == "split":
        legs["apart"] = hop_away(run, here, at)
        run.check(
            "waiting: the player's new body is on another node than the ship",
            node_of(bench) == here and body_row(bench).get("Node") == here,
            json.dumps(legs["apart"]),
        )
    run.check(
        "waiting: the ship was still waiting when the player was looked at",
        loads() == before,
    )
    wait_until(lambda: loads() > before, 500 if variant == "split" else 260, "the ship")
    time.sleep(15)
    legs["loaded"] = seen()
    if variant == "rejoin":
        bench.kill_client(CLIENT_ID)
        wait_until(
            lambda: _session_of(bench, CLIENT_ID) is None, 60, "the session has ended"
        )
        time.sleep(3)
        run.api = bench.start_client(CLIENT_ID)
        _poll(lambda: (_character(run.api) or {}).get("state") == "sitting", 90)
    elif variant == "stay":
        bench.wait_spawned(CLIENT_ID)
        time.sleep(5)

    def bags() -> dict:
        """The gold in the bags near the seat the old body sat in, by node."""
        x, y, z = at
        found = {}
        for node in (N1, N2):
            near = f"/bag-test-near?x={x}&y={y}&z={z}&radius=500"
            # None for a node that is down: it answers {"error": ...}.
            near_bags = (_try(bench.cluster.node, node, near) or {}).get("bags")
            found[node] = near_bags and [
                item["amount"]
                for bag in near_bags
                for item in bag.get("items") or []
                if item.get("subtype") == MARK[1]
            ]
        return found

    def total() -> float:
        """All the gold: in the bags and on the living bodies of both nodes."""
        bodies = [
            held(bench, node, entity)
            for entity in {body, body_row(bench).get("Character")}
            for node, copies in living(bench, entity).items()
            if copies
        ]
        return sum(bodies) + sum(sum(x or []) for x in bags().values())

    legs["end"] = seen()
    legs["endClient"] = _character(run.api)
    legs["copies"] = {
        name: living(bench, entity)
        for name, entity in (("old", body), ("end", legs["end"]["character"]))
        if entity
    }
    legs["bags"], legs["total"] = bags(), total()
    legs["despawned"] = {
        name: _lines(bench, name, "duplicate_character_despawned")[-3:]
        for name in (here, there, "wa-1")
    }
    legs["thrownOut"] = _lines(bench, there, "ALARM control_liveness_failed")
    bench.record("waiting", legs)
    detail = json.dumps(legs)
    print("  [INFO] waiting: " + detail, flush=True)
    run.check(
        "waiting: no body while the ship waits, and no death",
        not legs["waiting"]["character"]
        and legs["waiting"]["row"].get("Dead") is False,
    )
    run.check("waiting: the player was never thrown out", not legs["thrownOut"])
    if variant in ("early", "split"):
        new = legs["early"]["character"]
        run.check(
            "waiting: one body is left, the new one",
            new not in (None, 0, body)
            and body_row(bench).get("Character") == new
            and not any(living(bench, body).values()),
        )
        # Known red from 0.4.30 on, until the hotfix: e6af8a3c is reverted there, because its patch left players
        # without a character after a node change. The old body that loads with the ship takes over the player's
        # game, which has no body once that one is removed; a rejoin helps. The items are not affected.
        run.check(
            "waiting: the player's game has the new body before and after the ship loads",
            legs["early"]["client"] == new and legs["end"]["client"] == new,
            f"{legs['early']['client']}, then {legs['end']['client']}",
        )
        run.check(
            "waiting: one bag near the old seat holds the old body's gold",
            legs["bags"][there] == [gold] and not legs["bags"][here],
            json.dumps(legs["bags"]),
        )
        run.check(
            "waiting: the gold is neither lost nor doubled",
            legs["total"] == gold,
            f"{legs['total']} of {gold}",
        )
    if variant == "split":
        # The ship's node is lost: its save has the bag and no old body.
        time.sleep(6)
        bench.cluster.kill(slot=there)

        def back():
            bench.cluster.post("/registry/leases/expire")
            return unit_owner(bench, run.grid) == here

        wait_until(back, 60, f"{here} owns the ship")
        _poll(lambda: (bags()[here] or []) == [gold], 60)
        time.sleep(15)  # an old body from the save would be found and closed by now
        legs["crash"] = {
            "bags": bags(),
            "old": living(bench, body),
            "total": total(),
        }
        bench.record("waiting", legs)
        run.check(
            "waiting: after a crash of the ship's node there is one bag and no old body",
            legs["crash"]["bags"][here] == [gold]
            and legs["crash"]["total"] == gold
            and not any(legs["crash"]["old"].values())
            and body_row(bench).get("Character") == new,
            json.dumps(legs["crash"]),
        )
    if variant in ("early", "split"):
        return
    run.check(
        "waiting: the player is in the old body with its gold",
        legs["end"]["character"] == body and legs["end"]["gold"] == gold,
    )
    run.check(
        "waiting: it sits in the cockpit",
        (legs["endClient"] or {}).get("state") == "sitting",
    )


def held_join(run: Run, there: str, body: int, gold: float, legs, loaded, seen) -> None:
    """The join waits for the ship: looked at from the client's start until it sits in its old body."""
    bench = run.bench
    screens = []

    def sitting() -> bool:
        screens.append(medical_screens(bench))
        return (_character(run.api) or {}).get("state") == "sitting"

    _poll(sitting, 180)
    # The screen would come with the world, a moment before the body.
    until = time.monotonic() + 15
    while time.monotonic() < until:
        screens.append(medical_screens(bench))
        time.sleep(1)
    legs["end"], legs["endClient"] = seen(), _character(run.api)
    legs["held"] = [
        line
        for line in _lines(bench, "gateway", "Client|Holding join|Route lookup")
        if str(CLIENT_ID) in line and "to build it" in line
    ][-3:]
    legs["screens"] = [len(screens), max(screens)]
    bench.record("waiting", legs)
    detail = json.dumps(legs)
    print("  [INFO] waiting: " + detail, flush=True)
    run.check("held: the join waited for the ship to be built", legs["held"], detail)
    run.check("held: the ship came", loaded())
    run.check("held: no respawn screen at any time", max(screens) == 0)
    run.check(
        "held: the player is in the old body with its gold",
        legs["end"]["character"] == body
        and legs["end"]["client"] == body
        and legs["end"]["gold"] == gold,
    )
    run.check(
        "held: it sits in the cockpit",
        (legs["endClient"] or {}).get("state") == "sitting",
    )


def held(bench, node: str, entity: int) -> float:
    """The gold in the first inventory of a grid (or in an entity) on NODE."""
    state = bench.cluster.node(
        node, f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}"
    )
    return sum(i["amount"] for i in state["items"] if i["subtype"] == MARK[1])


def living(bench, character: int) -> dict:
    """The copies of the body on each node, closing ones left out."""
    return {
        node: [
            b
            for b in (_try(bench.cluster.node, node, "/character-units") or {}).get(
                "bodies"
            )
            or []
            if b.get("entity") == character and not b.get("closing")
        ]
        for node in (N1, N2)
    }


def board(run: Run) -> str:
    """The client stands on the ship, a unit of its node; answers that node."""
    if not run.grid:
        run.cockpit = run.api.find_nearby_blocks(
            block_type="Cockpit", max_distance=10, limit=1
        )[0]
        run.grid = run.cockpit["gridId"]
        make_unit(run.bench, run.grid, node_of(run.bench))
    if (_character(run.api) or {}).get("state") == "sitting":
        run.api.character_use()
        wait_until(
            lambda: (_character(run.api) or {}).get("state") not in (None, "sitting"),
            15,
            "the character stands up",
        )
    here = node_of(run.bench)
    if unit_owner(run.bench, run.grid) != here:
        run.flip("board", here)
    if body_row(run.bench).get("Carrier") != run.grid:
        place(run, here, y=3)
    wait_until(
        lambda: body_row(run.bench).get("Carrier") == run.grid,
        30,
        "the client stands on the ship",
    )
    return here


def place(run: Run, node: str, **offset) -> None:
    """Puts the client's body at OFFSET from the ship's position."""
    run.bench.cluster.node(
        node,
        f"/test-position?entity={body_row(run.bench)['Character']}&relativeTo={run.grid}"
        + "".join(f"&{axis}={value}" for axis, value in offset.items()),
        "POST",
    )


def container(run: Run, node: str, label: str, up: int = 400) -> int:
    """A station with a cargo container, a unit of NODE, away from everything else."""
    x, y, z = _character(run.api)["position"]
    grid = run.bench.cluster.node(
        node,
        f"/shadow-test-spawn?x={x}&y={y + up}&z={z}&owner=0&pb=0&name={label}-station",
        "POST",
    )["grid"]
    run.bench.cluster.post(f"/registry/units/create?unit={grid}&node={node}")
    wait_until(
        lambda: unit_owner(run.bench, grid) == node, 30, f"the station is on {node}"
    )
    return grid


def move(bench, node: str, to: int, subtype: str = MARK[1], entity: int = 0) -> dict:
    """The client's body puts its stack of SUBTYPE into TO, as the player's drag does."""
    return bench.cluster.node(
        node,
        f"/inv-dupe-test-move?entity={entity}&client={CLIENT_ID}&to={to}&subtype={subtype}",
        "POST",
    )


def suit(bench, node: str, **changes) -> dict:
    query = "".join(f"&{name}={value}" for name, value in changes.items())
    return bench.cluster.node(
        node, f"/body-test?client={CLIENT_ID}{query}", "POST" if changes else "GET"
    )


def case_items(run: Run) -> None:
    """The body a flip hands over is the live one of the release, at its place at T."""
    bench = run.bench
    here = board(run)
    target = N1 if here == N2 else N2
    station = container(run, here, "items")

    def silver(state: dict) -> float:
        return sum(i["amount"] for i in state["items"] if i["subtype"] == "Silver")

    give_mark(bench, here)
    bench.cluster.node(
        here,
        f"/inv-dupe-test-add?entity={body_row(bench)['Character']}&client={CLIENT_ID}&type=Ingot&subtype=Silver&amount=5",
        "POST",
    )
    carried = marked(bench, here)
    helmet = suit(bench, here)["helmet"]
    before = connected_at(bench)
    offset = _character(run.api)["position"]
    bench.cluster.node(target, "/unit-fault?resumeHoldMs=6000", "POST")
    try:
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={target}")
        wait_until(
            lambda: any(
                x["Client"] == CLIENT_ID
                for x in bench.cluster.node(here, "/character-units")["sent"]
            ),
            60,
            f"{here} stops the ship at T",
            interval=0.1,
        )
        ghosted = move(bench, here, run.grid, "Silver")
        moved = move(bench, here, station)
        changed = suit(
            bench, here, health=60, hydrogen=0.4, helmet=str(not helmet).lower()
        )
        released = not any(
            x["Client"] == CLIENT_ID
            for x in bench.cluster.node(here, "/character-units")["sent"]
        )
        bench.record(
            "items-window",
            {"ghost": ghosted, "moved": moved, "suit": changed, "released": released},
        )
        run.check("items: all of it happened before the release", not released)
        _poll(lambda: node_of(bench) == target, FOLLOW_SECONDS, interval=0.2)
    finally:
        bench.cluster.node(target, "/unit-fault?resumeHoldMs=0", "POST")
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")
    run.check(
        "items: the ship's ghost took nothing from the player",
        silver(ghosted["from"]) == 5 and silver(ghosted["to"]) == 0,
        f"{silver(ghosted['from'])} of 5 silver left in the body, {silver(ghosted['to'])} in the ghost",
    )
    _poll(lambda: marked(bench, target) is not None, 15)
    arrived = suit(bench, target)
    body, store = marked(bench, target), held(bench, here, station)
    run.check(
        "items: the gold moved after T exists once",
        body == 0 and store == carried,
        f"before {carried} in the body and 0 in the station, after {body} and {store}",
    )
    run.check(
        "items: health, gas and helmet are as they were at the release",
        # The open helmet costs some health in the vacuum; the body at T had 100.
        40 < arrived["health"] <= changed["health"] + 1
        and abs(arrived["hydrogen"] - changed["hydrogen"]) < 0.05
        and arrived["helmet"] == changed["helmet"],
        json.dumps({"release": changed, "arrived": arrived}),
    )
    after = _character(run.api)["position"]
    gap = sum((a - b) ** 2 for a, b in zip(offset, after)) ** 0.5
    run.check("items: the body stands where it stood at T", gap < 0.5, f"{gap} m")
    run.check(
        "items: the client never reconnected and is alive",
        connected_at(bench) == before and _character(run.api) is not None,
    )
    suit(bench, target, health=100, hydrogen=1, helmet=str(helmet).lower())


def case_itemspilot(run: Run) -> None:
    """A pilot is built by the target as its seat held it at T, also when it left the ghost's seat since."""
    bench, api = run.bench, run.api
    run.cockpit = _enter_nearest_cockpit(bench, api)
    run.grid = run.cockpit["gridId"]
    here = node_of(bench)
    target = N1 if here == N2 else N2
    make_unit(bench, run.grid, here)
    station = container(run, here, "itemspilot")
    give_mark(bench, here)
    carried = marked(bench, here)
    character = body_row(bench)["Character"]
    # The target starts at the end marker, which is held back; no query resolves the flip meanwhile.
    bench.cluster.handover_config({"flip.queryMs": "60000", "flip.attempts": "1000"})
    fault(bench, here, announce=0, end=1000000)
    sent = lambda: any(  # noqa: E731
        x["Client"] == CLIENT_ID
        for x in bench.cluster.node(here, "/character-units")["sent"]
    )
    try:
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={target}")
        wait_until(sent, 60, f"{here} stops the ship at T", interval=0.1)
        api.character_use()
        left = _poll(
            lambda: (_character(api) or {}).get("state") not in (None, "sitting"),
            3,
            interval=0.2,
        )
        bodies = living(bench, character)[here]
        moved = move(bench, here, station, entity=character)
        bodies.append({"client left the seat": bool(left)})
        run.check("itemspilot: all of it happened before the release", sent())
        bench.record("itemspilot-window", {"bodies": bodies, "moved": moved})
    finally:
        fault(bench, here, announce=0, end=0)
        bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")
    wait_until(
        lambda: (row := body_row(bench)).get("Node") == target
        and row.get("Character") == character
        and not row.get("Transit"),
        FOLLOW_SECONDS,
        f"{target} reports the pilot",
    )
    bench.cluster.handover_config({"flip.queryMs": None, "flip.attempts": None})
    body, store = marked(bench, target), held(bench, here, station)
    run.check(
        "itemspilot: the pilot's gold exists once",
        body == carried and store == 0,
        f"before {carried} in the body, after {body} in the body and {store} in the station; {json.dumps(bodies)}",
    )


def case_parkitems(run: Run) -> None:
    """A park leaves the body its player controls out of the unit's state: it stays live, with a save of its own."""
    bench = run.bench
    here = board(run)
    other = N1 if here == N2 else N2
    station = container(run, here, "parkitems", up=-400)
    give_mark(bench, here)
    carried = marked(bench, here)
    character = body_row(bench)["Character"]
    # No placement and no hop: one would load the ship again next to the player, the other takes the body to the node of
    # a unit nearby.
    bench.cluster.handover_config(
        {
            "unit.placement": "false",
            "character.hopSeconds": "600",
            "character.hopAtMeters": "0",
        }
    )
    try:
        _poll(lambda: not unit_row(bench, run.grid).get("Grant"), 30)
        bench.cluster.post(f"/registry/units/unload?unit={run.grid}")
        wait_until(
            lambda: unit_row(bench, run.grid).get("Offline") is True,
            60,
            "the ship is offline",
        )
        bench.record("parkitems-moved", move(bench, here, station))
        _poll(lambda: body_row(bench).get("Carrier") == 0, 15)
        moved_ms = time.time() * 1000
        _poll(lambda: body_save(bench).get("At", 0) > moved_ms, 15)
        bench.kill_client(CLIENT_ID)
        wait_until(
            lambda: _session_of(bench, CLIENT_ID) is None, 60, "the session ends"
        )
        bench.cluster.post(f"/registry/units/load?unit={run.grid}&node={other}")
        copies: list = []

        def loaded():
            copies.extend(living(bench, character)[other])
            return (
                unit_owner(bench, run.grid) == other
                and unit_row(bench, run.grid).get("Offline") is False
            )

        run.check(f"parkitems: the ship loads on {other}", bool(_poll(loaded, 90)))
        _poll(lambda: loaded() and False, 15, interval=0.3)
        run.check(
            "parkitems: the ship's state has no copy of the body",
            not copies,
            json.dumps(copies[:2])[:300],
        )
        left = living(bench, character)
        run.check(
            f"parkitems: the one living body is the live one, on {here}",
            len(left[here]) == 1 and not left[other],
            json.dumps(left)[:400],
        )
    finally:
        bench.cluster.handover_config(
            {
                "unit.placement": "true",
                "character.hopSeconds": None,
                "character.hopAtMeters": None,
            }
        )
    run.api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    _poll(lambda: marked(bench, node_of(bench)) is not None, 30)
    body = marked(bench, node_of(bench))
    wait_until(lambda: unit_owner(bench, station), 60, "the station is loaded")
    store = held(bench, unit_owner(bench, station), station)
    run.check(
        "parkitems: the client is back in the same body and the gold exists once",
        body_row(bench).get("Character") == character
        and body == 0
        and store == carried,
        f"before {carried} in the body and 0 in the station, after {body} and {store}",
    )


def case_saveburst(run: Run) -> None:
    bench = run.bench
    here = board(run)

    def stamp():
        for unit in bench.cluster.get("/admin/v1/units")["data"]:
            if unit["unit"] == run.grid:
                return (unit.get("save") or {}).get("stamp", 0)
        return 0

    wait_until(stamp, 30, "initial ship save")
    time.sleep(6)
    stamps, changes, aboard = {stamp()}, 0, True
    started = time.monotonic()
    while (now := time.monotonic() - started) < 30:
        if now >= changes * 1.5:
            changes += 1
            aboard = not aboard
            place(run, here, **({"y": 3} if aboard else {"x": 150}))
        stamps.add(stamp())
        time.sleep(0.2)
    saves = len(stamps) - 1
    run.check(
        "saveburst: a passenger who comes and goes saves the ship at most every 5 s",
        2 <= saves <= 7,
        f"{saves} saves for {changes} changes in {now:.0f} s",
    )


def case_cleanstop(run: Run) -> None:
    """Every body ends up in exactly one save of a clean stop, as it was at the stop."""
    bench = run.bench
    here = board(run)
    for where, offset in (("alone", {"x": 500}), ("aboard", {"y": 3})):
        label = f"cleanstop {where}"
        if where == "alone":
            place(run, here, **offset)
            wait_until(
                lambda: body_row(bench).get("Carrier") == 0, 30, "the body is alone"
            )
        else:
            place(run, here, x=500)
        time.sleep(6)  # a save of the body as it is now
        bench.cluster.handover_config(
            {"unit.saveSeconds": "120", "unit.saveMaxSeconds": "600"}
        )
        time.sleep(3)
        if where == "aboard":
            # Boarded since the last heartbeat, too.
            place(run, here, **offset)
        give_mark(bench, here)
        carried = marked(bench, here)
        character = body_row(bench)["Character"]
        stopped = bench.cluster.stop(grace=240)
        bench.kill_client(CLIENT_ID)
        run.check(f"{label}: the cluster stops cleanly", bool(stopped))
        bench.cluster.start()
        bench.cluster.wait_ready(serving=True)
        bench.cluster.handover_config(CONFIG)
        run.api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID, timeout=420)
        here = node_of(bench)
        _poll(lambda: marked(bench, here) is not None, 30)
        time.sleep(5)
        # Placement may have taken the ship to the other node by now; a ghost of the body has no items.
        here = node_of(bench)
        row, body = body_row(bench), marked(bench, here)
        copies = living(bench, character)
        run.snapshot(label.replace(" ", "-"))
        run.check(
            f"{label}: the same body is back with what it held at the stop",
            row.get("Character") == character and body == carried,
            f"{carried} at the stop, {body} after the start, row {json.dumps(row)[:200]}",
        )
        run.check(
            f"{label}: it exists once"
            + (" and stands on the ship" if where == "aboard" else ""),
            sum(map(len, copies.values())) == 1
            and row.get("Carrier") == (run.grid if where == "aboard" else 0),
            json.dumps({"copies": copies, "carrier": row.get("Carrier")})[:300],
        )


class BodyWatch:
    """What the client shows of its own body, sampled as fast as it answers. A 503 (no character) is a sample too: the
    API's own call repeats it after a pause and would hide the gap."""

    def __init__(self, api, ship: int = 0):
        self.api, self.ship, self.samples, self.ships = api, ship, [], []
        self._stop = threading.Event()

    def __enter__(self):
        self._threads = [threading.Thread(target=self._body, daemon=True)]
        if self.ship:
            self._threads.append(threading.Thread(target=self._grid, daemon=True))
        for thread in self._threads:
            thread.start()
        return self

    def __exit__(self, *_):
        self._stop.set()
        for thread in self._threads:
            thread.join(10)

    def _body(self) -> None:
        while not self._stop.is_set():
            try:
                answer = self.api._client.request(
                    "GET", f"{self.api.base_url}/v1/character", timeout=20
                )
                body = answer.json() if answer.status_code == 200 else {}
                body = body.get("Data") or body.get("data") or body
            except Exception:  # noqa: BLE001 - no character is what is measured
                body = {}
            self.samples.append(
                (time.monotonic(), body if body.get("position") else None)
            )

    def _grid(self) -> None:
        while not self._stop.is_set():
            try:
                answer = self.api._client.request(
                    "POST",
                    f"{self.api.base_url}/v1/grids/ops",
                    json={"gets": [{"type": "grid_list"}]},
                    timeout=20,
                )
                there = answer.status_code == 200 and str(self.ship) in answer.text
            except Exception:  # noqa: BLE001 - as for the body
                there = False
            self.ships.append((time.monotonic(), there))

    @staticmethod
    def _gap(samples: list) -> int:
        """The longest time without the thing, in ms."""
        longest, last = 0.0, samples[0][0]
        missing = False
        for at, there in samples:
            if there:
                if missing:
                    longest = max(longest, at - last)
                last, missing = at, False
            else:
                missing = True
        return round(1000 * max(longest, samples[-1][0] - last if missing else 0))

    def summary(self, asked: float) -> dict:
        bodies = [body for _, body in self.samples if body]
        before = [b for at, b in self.samples if b and at < asked][-1]
        steps = [
            math.dist(a["position"], b["position"]) for a, b in zip(bodies, bodies[1:])
        ]
        turn = max(
            math.degrees(
                math.acos(
                    max(
                        -1.0,
                        min(
                            1.0,
                            sum(x * y for x, y in zip(before["forward"], b["forward"])),
                        ),
                    )
                )
            )
            for b in bodies
        )
        return {
            "samples": len(self.samples),
            "goneMs": self._gap(self.samples),
            "shipGoneMs": self._gap(self.ships) if self.ships else None,
            "entities": sorted({b.get("entityId") for b in bodies}),
            "jetpack": sorted({str(b.get("jetpack")) for b in bodies}),
            "states": sorted({str(b.get("state")) for b in bodies}),
            "weapons": sorted(
                {str((b.get("weapon") or {}).get("type")) for b in bodies}
            ),
            "healthMin": min(b.get("health") or 0 for b in bodies),
            "turnDeg": round(turn, 1),
            "largestStepM": round(max(steps, default=0), 2),
            "farthestM": round(
                max(math.dist(before["position"], b["position"]) for b in bodies), 2
            ),
            "endsOffM": round(math.dist(before["position"], bodies[-1]["position"]), 2),
        }


def case_keepbody(run: Run) -> None:
    bench, api = run.bench, run.api
    keep = os.environ.get("CLUSTER_TEST_KEEP_BODY") != "false"
    if keep:
        bench.cluster.handover_config({"character.keepBody": "true"})
    result = _try(bench.cluster.node, N1, "/self-test?section=carried-body-ids") or {}
    run.check(
        "keepbody: node self-test section `carried-body-ids` passes",
        result.get("ok") is True and result.get("ran") == ["carried-body-ids"],
        json.dumps(result)[:300],
    )
    here = board(run)
    api.character_equip("HandDrillItem")
    time.sleep(2)
    before = connected_at(bench)

    def gold_seen() -> float:
        """The gold in the client's own copy of its inventory."""
        items = (_try(api.get_character_inventory) or {}).get("items") or []
        return sum(i["amountRaw"] / 1e6 for i in items if i["subtypeId"] == MARK[1])

    def steers(node: str) -> bool:
        rows = (_try(bench.cluster.node, node, "/characters") or {}).get(
            "characters"
        ) or []
        return any(
            r.get("controllingSteamId") == CLIENT_ID
            and "gate=applied" in str(r.get("clientGate"))
            for r in rows
        )

    def change(kind: str, move_it, ship: int = 0) -> dict:
        source = node_of(bench)
        target = N1 if source == N2 else N2
        with BodyWatch(api, ship) as watch:
            time.sleep(1)
            asked = time.monotonic()
            move_it(source, target)
            moved = _poll(lambda: node_of(bench) == target, 30, interval=0.1)
            time.sleep(3)
        leg = {"kind": kind, "to": target, "moved": bool(moved)}
        leg |= watch.summary(asked)
        leg["steers"] = bool(_poll(lambda: steers(target), 15))
        # The next change of the inventory has to reach the client: its delta continues the source's count.
        _try(give_mark, bench, target)
        leg["inventoryFollows"] = bool(
            _poll(
                lambda: (m := marked(bench, target)) is not None
                and abs(gold_seen() - m) < 0.01,
                15,
            )
        )
        if not leg["inventoryFollows"]:
            leg["gold"] = [gold_seen(), marked(bench, target)]
        print("CHANGE " + json.dumps(leg), flush=True)
        return leg

    def hop(source: str, target: str) -> None:
        """The Gateway's own move of a body alone, without a unit to go to."""
        bench.cluster.post(
            f"/registry/character-units/follow?client={CLIENT_ID}&source={source}&target={target}&unit=0&grant=-1"
        )

    legs = []
    for _ in range(10):
        legs.append(change("aboard", lambda _, to: run.flip("aboard", to), run.grid))

    # On a station's floor in 1 g, jetpack off.
    ship, here = run.grid, node_of(bench)
    x, y, z = _character(api)["position"]
    station = bench.cluster.node(
        here,
        f"/shadow-test-spawn?x={x + 250}&y={y}&z={z + 100}&owner=0&pb=0&gravity=1&name=keepbody-station",
        "POST",
    )["grid"]
    make_unit(bench, station, here)
    # Feet on the armor row, in a column with nothing on top.
    body = body_row(bench)["Character"]
    bench.cluster.node(
        here,
        f"/test-position?entity={body}&relativeTo={body}&x=280&y=1.3&z=100",
        "POST",
    )
    for _ in range(4):
        if not (_character(api) or {}).get("jetpack"):
            break
        api.set_input_state(keys=["X"], mode="enqueue")
        time.sleep(2)
    run.grid = station
    stands = _poll(
        lambda: body_row(bench).get("Carrier") == station
        and (_character(api) or {}).get("state") == "standing",
        30,
    )
    run.check(
        "keepbody: the client stands on the station",
        bool(stands),
        json.dumps([body_row(bench).get("Carrier"), _character(api)])[:400],
    )
    for _ in range(10):
        legs.append(change("standing", lambda _, to: run.flip("standing", to), station))
    run.grid = ship

    # 2 km off the ship on the jetpack, W held on every second hop.
    bench.cluster.node(
        node_of(bench),
        f"/test-position?entity={body}&relativeTo={body}&y=2000",
        "POST",
    )
    time.sleep(3)
    if not (_character(api) or {}).get("jetpack"):
        api.set_input_state(keys=["X"], mode="enqueue")
        time.sleep(2)
    for number in range(20):
        if number % 2:
            api.set_input_state(keys=["W"], mode="override")
            time.sleep(3)
        legs.append(change("flying" if number % 2 else "hovering", hop))
        _try(api.clear_input_state)
        time.sleep(2)
    bench.record("keepbody", legs)
    run.check(
        "keepbody: every change happened, without a reconnect",
        all(leg["moved"] for leg in legs) and connected_at(bench) == before,
        str([leg["kind"] for leg in legs if not leg["moved"]]),
    )
    for label, bad in (
        ("the client never loses its body", lambda leg: leg["goneMs"] > 0),
        ("the body stays one entity", lambda leg: len(leg["entities"]) != 1),
        (
            "the drill stays in its hand",
            lambda leg: len(leg["weapons"]) != 1 or "None" in leg["weapons"],
        ),
        (
            "the jetpack stays on in flight",
            lambda leg: leg["kind"] != "standing" and leg["jetpack"] != ["True"],
        ),
        (
            "the standing body stays on the floor",
            lambda leg: leg["kind"] == "standing"
            and (leg["states"] != ["standing"] or leg["endsOffM"] > 0.1),
        ),
        ("nobody is hurt", lambda leg: leg["healthMin"] < 100),
        ("the view doesn't turn", lambda leg: leg["turnDeg"] > 2),
        ("the body takes its input", lambda leg: not leg["steers"]),
        ("its inventory follows", lambda leg: not leg["inventoryFollows"]),
    ):
        failed = [leg for leg in legs if bad(leg)]
        run.check(
            f"keepbody: {label}",
            not failed,
            f"{len(failed)} of {len(legs)}: {json.dumps(failed[:2])}"[:600],
        )

    if not keep:
        # The key needs no restart: the source of the next change reads it.
        bench.cluster.handover_config({"character.keepBody": "true"})
        time.sleep(5)
        leg = change("switched on", hop)
        run.check(
            "keepbody: switched on while the cluster runs, the next change keeps the body",
            leg["moved"] and leg["goneMs"] == 0,
            json.dumps(leg)[:400],
        )
        return

    # The way back: the target refuses the ids, and the client gets a new body as before.
    for node in (N1, N2):
        bench.cluster.node(node, "/debug/refuse-body-ids?on=true", "POST")
    try:
        leg = change("refused", hop)
    finally:
        for node in (N1, N2):
            bench.cluster.node(node, "/debug/refuse-body-ids?on=false", "POST")
    run.check(
        "keepbody: with the ids refused the client gets its body again",
        leg["moved"]
        and leg["entities"] == legs[0]["entities"]
        and leg["steers"]
        and leg["inventoryFollows"]
        and _character(api) is not None,
        json.dumps(leg)[:600],
    )


class DeckWatch:
    """Where the client shows its body on the ship: its place in the ship's own axes, None while either is missing."""

    def __init__(self, api, ship: int):
        self.api, self.ship, self.samples = api, ship, []
        self._stop = threading.Event()
        cells = ([0, 0, 0], [1, 0, 0], [0, 1, 0], [0, 0, 1])
        self._ops = [
            {
                "target": "grid",
                "entityId": ship,
                "method": "GridIntegerToWorld",
                "args": {"pos": cell},
            }
            for cell in cells
        ]

    def __enter__(self):
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        return self

    def __exit__(self, *_):
        self._stop.set()
        self._thread.join(10)

    def frame(self) -> list | None:
        """The ship's origin and its three axes, a block long each."""
        try:
            result = self.api.call(self._ops)
            points = [result.call(i)["world"] for i in range(4)]
        except Exception:  # noqa: BLE001 - no ship is what is measured
            return None
        return [points[0]] + [[a - b for a, b in zip(p, points[0])] for p in points[1:]]

    def _run(self) -> None:
        after = self.frame()
        while not self._stop.is_set():
            before = after
            try:
                answer = self.api._client.request(
                    "GET", f"{self.api.base_url}/v1/character", timeout=20
                )
                body = answer.json() if answer.status_code == 200 else {}
                body = body.get("Data") or body.get("data") or body
            except Exception:  # noqa: BLE001 - as for the ship
                body = {}
            at = time.monotonic()
            after = self.frame()
            place = None
            if before and after and body.get("position"):
                # Both move: the ship as it was halfway between the calls before and after the body's.
                origin = [(a + b) / 2 for a, b in zip(before[0], after[0])]
                offset = [a - b for a, b in zip(body["position"], origin)]
                place = [
                    sum(a * b for a, b in zip(offset, axis)) / 2.5 for axis in after[1:]
                ]
            self.samples.append((at, body if body.get("position") else None, place))

    def summary(self, asked: float) -> dict:
        start = [p for at, _, p in self.samples if p and at < asked][-1]
        later = [s for s in self.samples if s[0] >= asked]
        placed = [(at, math.dist(start, p), p) for at, _, p in later if p]
        off = [at for at, meters, _ in placed if meters > 0.5]
        worst = max(placed, key=lambda row: row[1])
        bodies = [b for _, b, _ in later if b]
        return {
            "samples": len(later),
            "bodyGoneMs": BodyWatch._gap([(at, b) for at, b, _ in later]),
            "placeGoneMs": BodyWatch._gap([(at, p) for at, _, p in later]),
            "worstOffM": round(worst[1], 2),
            "worstMove": [round(a - b, 2) for a, b in zip(worst[2], start)],
            "offForMs": round(1000 * (off[-1] - off[0])) if off else 0,
            "endsOffM": round(placed[-1][1], 2),
            "states": sorted({str(b.get("state")) for b in bodies}),
            "healthMin": min(b.get("health") or 0 for b in bodies),
        }


def case_underway(run: Run) -> None:
    bench, api = run.bench, run.api
    board(run)
    body = body_row(bench)["Character"]
    x, y, z = _character(api)["position"]
    legs, ships, spawned_ships = [], {}, []
    pair_layouts = ("beside", "hangar", "inside", "crate")
    red = os.environ.get("CLUSTER_TEST_UNDERWAY_RED") == "true"

    def place(name: str, carrier: int) -> dict:
        """The body's place on the grid as this node has both, in one frame."""
        return bench.cluster.node(
            name, f"/fast-test-velocity?entity={body}&relativeTo={carrier}"
        )

    def ship_for(layout: str, axis: str) -> dict:
        """layout: deck (one open row), room (a closed one on it), rotor (the player stands on its turning top), crate
        (on a loose block on the deck), beside and hangar (right next to the ship on a station or on a second ship, which
        stay) or inside (on the ship, within the box of the second ship, which stays).
        """
        # The two ships of a pair fly apart, so each leg gets a new pair.
        key = (layout, axis, len(ships) if layout in pair_layouts else 0)
        # The NPC sweep removes a ship nobody was near for 5 minutes.
        if key in ships and unit_owner(bench, ships[key]["grid"]):
            return ships[key]
        here = node_of(bench)
        spawned = bench.cluster.node(
            here,
            f"/shadow-test-spawn?x={x}&y={y + 4000 * (1 + len(spawned_ships))}&z={z}&owner=0&pb=0&static=0&gravity=1"
            f"&thrust={axis}&room={int(layout == 'room')}&rotor={int(layout == 'rotor')}&name=underway-{layout}-{axis}",
            "POST",
        )
        ship = {
            "grid": spawned["grid"],
            "carrier": spawned["grid"],
            "at": (27.5, 1.3, 0),
        }
        if layout == "rotor":
            ship |= {"carrier": spawned["top"], "at": (0, 1.6, 0)}
        if layout == "crate":
            # It comes under the player in flight: at rest within a meter it would join the ship's unit.
            ship["flying_at"] = (27.5, 3.9, 0)
            crate = bench.cluster.node(
                here,
                f"/trash-test-spawn?x={x + 27.5}&y={y + 4000 * (1 + len(spawned_ships)) + 40}&z={z}&batteries=1&charge=1",
                "POST",
            )["grid"]
            ship |= {"loose": crate, "other": crate}
            # The wreckage cleaner takes a grid without power. This route builds the grid in the background.
            _poll(lambda: place(here, crate).get("found"), 10, interval=0.1)
            make_unit(bench, crate, here)
        elif layout in pair_layouts:
            # At 2.7 m each ship is inside the other's box, which is 3 m larger.
            gap = 2.7 if layout == "inside" else 4
            other = bench.cluster.node(
                here,
                f"/shadow-test-spawn?x={x}&y={y + 4000 * (1 + len(spawned_ships))}&z={z + gap}&owner=0&pb=0&gravity=1"
                f"&static={int(layout == 'beside')}&name=underway-other-{layout}-{axis}",
                "POST",
            )["grid"]
            ship["other"] = other
            if layout != "inside":
                ship["carrier"] = other
            make_unit(bench, other, here)
        make_unit(bench, ship["grid"], here)
        ships[key] = ship
        spawned_ships.append(ship)
        return ship

    def take_back(grid: int, here: str, target: str, hold: float) -> bool:
        """The target never gets the end marker: the source stops, then takes the ship back and goes on. HOLD: it builds
        the ship that many seconds after it owns it again."""
        bench.cluster.handover_config({"flip.attempts": "1000", "flip.queryMs": "3000"})
        # In either order: a body that stays before its ship is built is what the held legs look for.
        waited = {
            text: len(_lines(bench, here, text))
            for text in (
                rf"character of client {CLIENT_ID} stays: unit {grid} resumed",
                rf"unit {grid} simulated here from",
            )
        }
        fault(bench, here, end=1000000, resumeHoldMs=int(1000 * hold))
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node={target}")
        back = _poll(
            lambda: all(
                len(_lines(bench, here, text)) > times for text, times in waited.items()
            ),
            40 + hold,
            interval=0.1,
        )
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node=")
        return bool(back)

    def leg(
        layout: str, axis: str, motion: str, change: bool, turn: int, hold: float = 0
    ) -> dict:
        """motion: rest, 3, 30 or 100 (m/s), turning (30 m/s and 0.3 rad/s), accelerating (5 m/s2) or resumes (30 m/s,
        and the source takes the ship back)."""
        ship = ship_for(layout, axis)
        grid, carrier = ship["grid"], ship["carrier"]
        run.grid = grid
        for _ in range(3):
            here = node_of(bench)
            if unit_owner(bench, grid) == here:
                break
            # A player left behind on the way before, or on the station, can be on the other node.
            run.flip("underway: the ship comes back", here)
            time.sleep(2)
        if other := ship.get("other"):
            make_unit(bench, other, here)
            _poll(
                lambda: place(here, other).get("found")
                and not place(here, other)["ghostShip"],
                30,
            )
        # The player stands on what stays here. It is followed in the world, which both nodes have.
        stays = layout in ("beside", "hangar")
        # Where two boxes hold the player the row can name either unit.
        on = {carrier} if stays else {grid, ship.get("other", grid)}
        base = -1 if stays else carrier
        target = N1 if here == N2 else N2
        aboard = f"/fast-test-aboard?ship={grid}&carrier={carrier}&entity={body}"
        drive = f"/ghost-test-drive?grid={grid}&period=0"
        mass = bench.cluster.node(
            here, drive + "&yaw=0.000001&thrust=0.000001", "POST"
        )["mass"]
        spot = "&x={}&y={}&z={}".format(*ship["at"])
        flying = "&x={}&y={}&z={}".format(*ship.get("flying_at", ship["at"]))
        # The ship stops some frames after the body does, so the body is put down once it stands.
        for at in ("", spot):
            bench.cluster.node(here, f"{aboard}{at}&vx=0&vy=0&vz=0", "POST")
            time.sleep(0.5)
        for _ in range(4):
            if not (_character(api) or {}).get("jetpack"):
                break
            api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)
        for _ in range(3):
            stands = _poll(
                lambda: body_row(bench).get("Carrier") in on
                and (_character(api) or {}).get("state") == "standing"
                and math.dist(place(here, carrier)["place"], ship["at"]) < 1,
                8,
            )
            if stands:
                break
            # The client can walk it a few meters on after a long way.
            bench.cluster.node(here, f"{aboard}{spot}&vx=0&vy=0&vz=0", "POST")
        time.sleep(1.5)
        speed = {"3": 3, "100": 100, "rest": 0, "accelerating": 0}.get(motion, 30)
        if speed:
            # Back and forth, so the ships stay in their places.
            if "loose" in ship:
                aboard += f"&loose={ship['loose']}"
            for at in ("", flying):
                if at and stays:
                    break
                bench.cluster.node(
                    here, f"{aboard}{at}&vx={speed * (-1) ** turn}&vy=0&vz=0", "POST"
                )
                time.sleep(0.5)
        if motion == "turning":
            bench.cluster.node(here, f"{drive}&yaw=0.3&thrust=0.000001", "POST")
        if motion == "accelerating":
            bench.cluster.node(
                here, f"{drive}&yaw=0.000001&thrust={5 * mass / 345600:.4f}", "POST"
            )
        time.sleep(1.5)
        server, stop = [], threading.Event()

        def follow() -> None:
            while not stop.is_set():
                for name in (here, target):
                    seen = _try(place, name, base) or {}
                    if seen.get("found"):
                        server.append((time.monotonic(), name, seen))
                time.sleep(0.03)

        with DeckWatch(api, carrier) as watch:
            thread = threading.Thread(target=follow, daemon=True)
            thread.start()
            time.sleep(1.2)
            asked = time.monotonic()
            if motion == "resumes":
                moved = take_back(grid, here, target, hold)
                target = here
            elif stays:
                run.flip("underway", target)
                time.sleep(2)
                # Placement brings the second ship after the first within seconds, its player with it.
                moved, target = body_row(bench).get("Carrier") == carrier, here
            elif change:
                run.flip("underway", target)
                moved = _poll(lambda: node_of(bench) == target, 30, interval=0.1)
            else:
                target, moved = here, True
                time.sleep(3.5)
            switched = time.monotonic()
            time.sleep(3)
            stop.set()
            thread.join(10)
        along = True
        if layout == "hangar":
            # Now the second ship goes, and its player with it.
            run.grid = carrier
            other_node = N1 if here == N2 else N2
            run.flip("underway: the second ship", other_node)
            _poll(lambda: node_of(bench) == other_node, 30)
            time.sleep(2)
            seen = place(other_node, carrier)
            along = (
                body_row(bench).get("Carrier") == carrier
                and seen.get("found", False)
                and math.dist(seen["place"], ship["at"]) < 5
            )
        if motion == "resumes":
            fault(bench, here, end=0, resumeHoldMs=0)
            _poll(lambda: node_of(bench) == unit_owner(bench, grid), 30)
            target = node_of(bench)
        bench.cluster.node(
            unit_owner(bench, grid), f"{drive}&yaw=0.000001&thrust=0.000001", "POST"
        )
        if motion == "resumes":
            target = here
        # The body itself, not another node's picture of it.
        real = [(at, name, s) for at, name, s in server if not s["ghostBody"]]
        start = [s for at, _, s in real if at < asked][-1]
        there = [(at, s) for at, name, s in real if name == target and at >= asked]
        client = [(at, p) for at, _, p in watch.samples if p]
        client_start = [p for at, p in client if at < asked][-1]

        def off(rows, first, at):
            """How far from its first place, in the first sample from AT on."""
            return next(
                (round(math.dist(first, p), 2) for t, p in rows if t >= at), None
            )

        on_target = [(at, s["place"]) for at, s in there]
        row = {
            "layout": layout,
            "axis": axis,
            "motion": motion,
            "change": change,
            "to": target,
            "moved": bool(moved),
            "stood": bool(stands),
            "secondShip": along,
            "speed": [
                round(math.hypot(*s["shipSpeed"]), 1)
                for s in (start, there[-1][1] if there else start)
            ],
            # On the node that has it: its first moment there, 1 s after the change, at the end.
            "serverOffM": [
                off(on_target, start["place"], asked),
                off(on_target, start["place"], switched + 1),
                (
                    round(math.dist(start["place"], on_target[-1][1]), 2)
                    if on_target
                    else None
                ),
            ],
            "clientOffM": [
                off(client, client_start, switched + 1),
                round(math.dist(client_start, client[-1][1]), 2),
            ],
            "health": [start["health"], there[-1][1]["health"] if there else 0],
            "serverMove": (
                [round(a - b, 2) for a, b in zip(on_target[-1][1], start["place"])]
                if on_target
                else None
            ),
            "first": there[0][1] if there else None,
        }
        seen = watch.summary(asked)
        row |= {
            k: seen[k] for k in ("bodyGoneMs", "placeGoneMs", "worstOffM", "states")
        }
        row["aboard"] = body_row(bench).get("Carrier") in on
        print("UNDERWAY " + json.dumps(row), flush=True)
        row["trace"] = [
            [round(at - asked, 3), name, s["ghostBody"], s["ghostShip"], s["place"]]
            for at, name, s in server
        ]
        return row

    def rows(
        layout,
        axis,
        motion,
        times,
        change=True,
        keep_place=True,
        keep_body=False,
        hold=0,
    ):
        bench.cluster.handover_config(
            {
                "character.keepPlaceOnGrid": str(keep_place).lower(),
                "character.keepBody": str(keep_body).lower(),
            }
        )
        time.sleep(5)
        mine = [leg(layout, axis, motion, change, turn, hold) for turn in range(times)]
        for row in mine:
            row |= {"keepPlace": keep_place, "keepBody": keep_body}
        legs.extend(mine)
        bench.record("underway", legs)
        failed = [
            row
            for row in mine
            if not (row["moved"] and row["stood"] and row["secondShip"])
            or not row["aboard"]
            or row["serverOffM"][-1] is None
            # From the crate, which stays behind, down to the deck.
            or row["serverOffM"][-1] > (4 if layout == "crate" else 1)
            or row["health"][1] < row["health"][0]
        ]
        label = (
            f"{layout}, {motion}{' against ' + axis if motion == 'accelerating' else ''}, "
            f"{'change' if change else 'NO change'}, keepPlaceOnGrid={str(keep_place).lower()}"
            f"{', keepBody=true' if keep_body else ''}{f', built {hold} s late' if hold else ''}"
        )
        detail = (
            f"{len(failed)} of {len(mine)} off; server first/1 s/end {[row['serverOffM'] for row in mine]} m; "
            f"client 1 s/end {[row['clientOffM'] for row in mine]} m; aboard {[row['aboard'] for row in mine]}; "
            f"health {[row['health'][1] for row in mine]}"
        )
        if keep_place:
            run.check(
                f"underway: {label}: the player keeps its place", not failed, detail
            )
        else:
            print(f"RED {label}: {detail}", flush=True)

    def offline_leg(hold: float) -> None:
        """The player is gone while its body stands on the deck: the source took the body out of the world at T."""
        ship = ship_for("deck", "x")
        grid = run.grid = ship["grid"]
        here = node_of(bench)
        if unit_owner(bench, grid) != here:
            run.flip("underway: the ship comes back", here)
            time.sleep(2)
        aboard = f"/fast-test-aboard?ship={grid}&carrier={grid}&entity={body}"
        spot = "&x={}&y={}&z={}".format(*ship["at"])
        for at in ("", spot):
            bench.cluster.node(here, f"{aboard}{at}&vx=0&vy=0&vz=0", "POST")
            time.sleep(0.5)
        for _ in range(4):
            if not (_character(run.api) or {}).get("jetpack"):
                break
            run.api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)
        stood = _poll(lambda: body_row(bench).get("Carrier") == grid, 15)
        bench.kill_client(CLIENT_ID)
        wait_until(
            lambda: _session_of(bench, CLIENT_ID) is None,
            60,
            "the Gateway ends the session",
        )
        time.sleep(3)
        for at in ("", spot):
            bench.cluster.node(here, f"{aboard}{at}&vx=30&vy=0&vz=0", "POST")
            time.sleep(0.5)
        time.sleep(1.5)
        start = place(here, grid)
        sent = rf"standing on unit {grid} sent to .*player offline"
        times = len(_lines(bench, here, sent))
        back = take_back(grid, here, N1 if here == N2 else N2, hold)
        time.sleep(3)
        fault(bench, here, end=0, resumeHoldMs=0)
        taken = len(_lines(bench, here, sent)) > times
        end = _try(place, here, grid) or {}
        found = bool(end.get("found"))
        off = round(math.dist(start["place"], end["place"]), 2) if found else None
        row = {
            "stood": bool(stood),
            "taken": taken,
            "back": back,
            "offM": off,
            "start": start,
            "end": end,
            "row": body_row(bench),
        }
        bench.record("underway-offline", row)
        run.check(
            f"underway: deck, resumes with the player offline, built {hold} s late: its body keeps its place",
            stood
            and taken
            and back
            and found
            and off <= 1
            and end["health"] >= start["health"],
            f"{off} m off; " + json.dumps(row)[:600],
        )
        run.api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
        there = _poll(
            lambda: body_row(bench).get("Character") == body
            and body_row(bench).get("Carrier") == grid,
            15,
        )
        run.check(
            "underway: deck, resumes with the player offline: it joins again in that body, on the ship",
            bool(there),
            json.dumps(body_row(bench)),
        )

    both = (False, True) if red else (True,)

    def pairs(*plan, times=4):
        for layout, axis, motion in plan:
            for keep_place in both:
                rows(layout, axis, motion, times, keep_place=keep_place)

    part = os.environ.get("CLUSTER_TEST_UNDERWAY_PART", "12345678")
    if "5" in part:
        pairs(("crate", "x", "30"), times=2)
    if "1" in part:
        pairs(("deck", "x", "30"))
    if "2" in part:
        # Within the ship's box and 3 m, but on another unit: the player stays when the ship goes alone.
        pairs(("beside", "x", "3"), ("hangar", "x", "3"), ("inside", "x", "3"), times=2)
    if "3" in part:
        pairs(
            ("deck", "x", "100"),
            ("room", "x", "30"),
            ("room", "x", "turning"),
            ("deck", "x", "rest"),
        )
    if "4" in part:
        pairs(("rotor", "x", "30"))
        rows("deck", "x", "resumes", 2)
        # What the ship alone does to its player, without a change of node.
        rows("deck", "x", "accelerating", 4, change=False)
        rows("deck", "y", "accelerating", 4, change=False)
        pairs(
            ("room", "x", "accelerating"),
            ("room", "y", "accelerating"),
            ("deck", "x", "accelerating"),
        )
    if "6" in part:
        pairs(("deck", "y", "accelerating"))
        rows("deck", "x", "30", 4, keep_body=True)
        rows("room", "x", "accelerating", 4, keep_body=True)
    if "7" in part:
        rows("deck", "x", "resumes", 4, hold=3)
    # Last: its client starts anew.
    if "8" in part:
        offline_leg(hold=3)


def stops(bench, node: str, unit: int) -> dict:
    """How often UNIT stopped on NODE, how often that led to an end marker, and its longest standstill that ended there."""
    begun = finished = 0
    longest, since = 0.0, None
    # Two log files have each line, the node's own with "Thread".
    for line in _lines(bench, node, rf"Thread.*ghost: unit {unit} "):
        at = re.search(r"\d\d:\d\d:\d\d\.\d+", line)
        at = datetime.strptime(at[0], "%H:%M:%S.%f") if at else None
        if "sim -> stopped" in line:
            begun, since = begun + 1, at
        elif "stopped at T for" in line:
            finished += 1
        elif "stopped -> sim" in line and since and at:
            longest = max(longest, round((at - since).total_seconds(), 1) % 86400)
    return {"begun": begun, "finished": finished, "longestS": longest}


def stop_leg(
    run: Run, label: str, part: str = "", flier_body: int = 0
) -> tuple[str, str]:
    """One change of node, with PART of taking a body along failing: the unit must stop once and go. The source and the
    target. FLIER_BODY flies back and forth meanwhile."""
    bench = run.bench
    source = unit_owner(bench, run.grid)
    target = N1 if source == N2 else N2
    bench.cluster.node(source, f"/stop-fault?part={part}", "POST")
    before = stops(bench, source, run.grid)
    stop = threading.Event()

    def fly() -> None:
        turn = 0
        while not stop.is_set():
            # 5 m each way; written often, as the dampeners brake.
            speed = 10 if turn // 10 % 2 else -10
            _try(
                bench.cluster.node,
                source,
                f"/fast-test-velocity?entity={flier_body}&vx={speed}&vy=0&vz=0",
                "POST",
            )
            turn += 1
            time.sleep(0.05)

    flier = threading.Thread(target=fly, daemon=True)
    if flier_body:
        flier.start()
    bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={target}")
    moved = _poll(lambda: unit_owner(bench, run.grid) == target, 40, interval=0.1)
    bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")
    stop.set()
    if flier_body:
        flier.join(10)
    thrown = bench.cluster.node(source, "/stop-fault", "POST")["thrown"]
    after = stops(bench, source, run.grid)
    begun = after["begun"] - before["begun"]
    finished = after["finished"] - before["finished"]
    run.check(
        f"{label}: the unit stops once and goes",
        moved and begun == finished == 1,
        f"stopped {begun} times, {finished} with an end marker, longest standstill {after['longestS']} s, "
        f"on {unit_owner(bench, run.grid)}, {thrown} faults",
    )
    if part:
        run.check(f"{label}: the fault was there", thrown > 0, str(thrown))
    # Until the unit is where it stays: without the fix it may still be on its way.
    time.sleep(3)
    return source, target


def case_beside(run: Run) -> None:
    bench, api = run.bench, run.api
    x, y, z = _character(api)["position"]
    here = node_of(bench)
    run.grid = grid = bench.cluster.node(
        here,
        f"/shadow-test-spawn?x={x}&y={y + 4000}&z={z}&owner=0&pb=0&gravity=1&name=beside",
        "POST",
    )["grid"]
    make_unit(bench, grid, here)
    body = body_row(bench)["Character"]

    def hover(node: str) -> None:
        """Over the middle of the deck, on the jetpack."""
        for at in ("", "&x=27.5&y=2.6&z=0"):
            bench.cluster.node(
                node,
                f"/fast-test-aboard?ship={grid}&carrier={grid}&entity={body}{at}&vx=0&vy=0&vz=0",
                "POST",
            )
            time.sleep(0.5)
        for _ in range(4):
            if (_character(api) or {}).get("jetpack"):
                break
            api.set_input_state(keys=["X"], mode="enqueue")
            time.sleep(2)

    def one_body(label: str, node: str) -> None:
        there = _poll(
            lambda: node_of(bench) == node and body_row(bench).get("Node") == node, 30
        )
        time.sleep(2)
        found = {name: living(bench, body).get(name) for name in (N1, N2)}
        run.check(
            f"beside: {label}: the player is on {node}, alive in the same body",
            there
            and body_row(bench).get("Character") == body
            and ((_character(api) or {}).get("health") or 0) > 0,
            json.dumps(
                {"session": node_of(bench), "row": body_row(bench), "bodies": found}
            )[:400],
        )

    connected = connected_at(bench)
    hover(here)
    _, target = stop_leg(run, "beside: the player flies by", flier_body=body)
    one_body("the player flies by", target)
    if unit_owner(bench, grid) == here:
        # What follows needs a unit that can move.
        return
    hover(target)
    _, target = stop_leg(run, "beside: its place fails", part="place")
    one_body("its place fails", target)
    hover(target)
    # It isn't taken along, and follows as a body alone.
    _, target = stop_leg(run, "beside: its body fails", part="body")
    one_body("its body fails", target)
    run.check(
        "beside: the client never reconnected",
        connected_at(bench) == connected,
        json.dumps([connected, connected_at(bench)]),
    )


def case_pilotfault(run: Run) -> None:
    bench, api = run.bench, run.api
    run.cockpit = _enter_nearest_cockpit(bench, api)
    run.grid = run.cockpit["gridId"]
    make_unit(bench, run.grid, N1)
    _poll(lambda: body_row(bench).get("Carrier") == run.grid, 30)
    connected = connected_at(bench)
    bench.cluster.node(N1, "/stop-fault?part=pilot", "POST")
    before = stops(bench, N1, run.grid)
    bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node={N2}")
    time.sleep(20)
    during = stops(bench, N1, run.grid)
    thrown = bench.cluster.node(N1, "/stop-fault", "POST")["thrown"]
    run.check(
        "pilotfault: the ship never stops while its pilot can't be read",
        during == before and unit_owner(bench, run.grid) == N1 and thrown > 0,
        json.dumps([before, during, unit_owner(bench, run.grid), thrown]),
    )
    # The pin is still there: with the fault gone it goes.
    moved = _poll(lambda: unit_owner(bench, run.grid) == N2, 60, interval=0.2)
    bench.cluster.post(f"/registry/units/pin?unit={run.grid}&node=")
    follows = _poll(
        lambda: node_of(bench) == N2 and body_row(bench).get("Node") == N2, 30
    )
    run.check(
        "pilotfault: afterwards the ship goes with its pilot in the seat",
        moved
        and follows
        and (_character(api) or {}).get("state") == "sitting"
        and connected_at(bench) == connected,
        json.dumps([node_of(bench), body_row(bench), _character(api)])[:400],
    )


def bodyless_ms(api, stop: threading.Event, gaps: list) -> None:
    """Adds the longest time the client showed no body of its own. Asks without the API's own call, which repeats a 503
    (no character) after a pause and would hide the gap."""
    longest, seen = 0.0, time.monotonic()
    while not stop.is_set():
        try:
            answer = api._client.request(
                "GET", f"{api.base_url}/v1/character", timeout=20
            )
            there = answer.status_code == 200
        except Exception:  # noqa: BLE001 - no character is what is measured
            there = False
        now = time.monotonic()
        longest = max(longest, now - seen)
        if there:
            seen = now
    gaps.append(round(1000 * longest))


def case_wake(run: Run) -> None:
    bench, api = run.bench, run.api
    here = board(run)
    other = N2 if here == N1 else N1
    # Off the ship, so nothing but the hop moves the body.
    place(run, here, y=2000)
    time.sleep(3)
    before = connected_at(bench)

    def dormant() -> bool:
        diag = _try(bench.cluster.node, other, "/diag") or {}
        return bool((diag.get("health") or {}).get("dormant"))

    def hop(target: str) -> int:
        source, stop, gaps = node_of(bench), threading.Event(), []
        watch = threading.Thread(target=bodyless_ms, args=(api, stop, gaps))
        watch.start()
        time.sleep(1)
        bench.cluster.post(
            f"/registry/character-units/follow?client={CLIENT_ID}&source={source}&target={target}&unit=0&grant=-1"
        )
        moved = _poll(lambda: node_of(bench) == target, 30, interval=0.1)
        time.sleep(3)
        stop.set()
        watch.join()
        return gaps[0] if moved else -1

    legs = []
    for _ in range(3):
        slept = bool(_poll(dormant, 90))
        legs.append({"slept": slept, "goneMs": hop(other), "backMs": hop(here)})
        print("HOP " + json.dumps(legs[-1]), flush=True)
    bench.record("wake", legs)
    run.check(
        "wake: every hop happened, without a reconnect",
        all(leg["goneMs"] >= 0 and leg["backMs"] >= 0 for leg in legs)
        and connected_at(bench) == before,
        json.dumps(legs),
    )
    run.check(
        "wake: the empty node was dormant before each hop",
        all(leg["slept"] for leg in legs),
        json.dumps(legs),
    )
    run.check(
        "wake: the empty node is dormant again after the last hop",
        bool(_poll(dormant, 90)),
    )
    # The console log alone: the game log repeats each line under another time stamp.
    text = (bench.run_root / f"{other}.log").read_text(errors="replace")
    woken = re.findall(r"dormant=false \(woken by the control plane\)", text)
    arrived = re.findall(r"client \d+ arrived: entity", text)
    run.check(
        "wake: the move woke it each time",
        len(woken) >= len(arrived) == 3,
        f"{len(woken)} wakes, {len(arrived)} arrivals",
    )
    # The first one also pays for code that runs for the first time.
    run.check(
        "wake: the client waits for its body about as long as on the way to a busy node",
        max(leg["goneMs"] for leg in legs[1:])
        <= max(leg["backMs"] for leg in legs[1:]) + 300,
        json.dumps(legs),
    )


def case_hungaboard(run: Run, wakes: bool = False) -> None:
    """A node that stops making frames while it owns units and a player (P2-HANG-01 hangs one that owns nothing)."""
    bench, label = run.bench, "hungwakes" if wakes else "hungaboard"
    here = board(run)
    other = N1 if here == N2 else N2
    station = container(run, here, label)
    entity = body_row(bench)["Character"]
    bench.cluster.node(
        here,
        f"/inv-dupe-test-add?entity={station}&client={CLIENT_ID}&type=Ingot&subtype={MARK[1]}&amount=11",
        "POST",
    )
    give_mark(bench, here)
    _enter_nearest_cockpit(bench, run.api)
    wait_until(
        lambda: body_row(bench).get("Carrier") == run.grid, 15, "the pilot is aboard"
    )
    time.sleep(6)  # a save of each unit with its gold (unit.saveSeconds)
    carried, stored = marked(bench, here), held(bench, here, station)
    before = {
        r["Unit"]: r
        for r in bench.cluster.get("/registry/units")
        if (r.get("Owner") or {}).get("Node") == here and not r.get("Offline")
    }
    process = bench.cluster.processes[here]
    epoch = next(
        r["Epoch"] for r in bench.cluster.get("/registry/nodes") if r["Node"] == here
    )
    run.check(
        f"{label}: {here} owns the ship and the station and carries the pilot",
        {run.grid, station} <= set(before)
        and node_of(bench) == here
        and carried == MARK[2]
        and stored == 11,
        json.dumps({"units": sorted(before), "body": carried, "station": stored}),
    )
    # Declared dead 90 s after the last frame (Registry), ended by its exit watchdog 60 s after that.
    stall = 110 if wakes else 600
    bench.cluster.node(here, f"/game-thread-stall?ms={stall * 1000}")
    started = time.time()
    timeline: list = []
    marks: dict = {}

    def reach(name: str, ok) -> None:
        if ok and name not in marks:
            marks[name] = round(time.time() - started, 1)

    # The client is not touched: a player whose node hangs waits and gets back in by itself, or doesn't.
    while time.time() < started + 300 and len(marks) < 5:
        time.sleep(1)
        nodes = _try(bench.cluster.get, "/registry/nodes")
        units = _try(bench.cluster.get, "/registry/units")
        if not isinstance(nodes, list) or not isinstance(units, list):
            continue  # no answer says nothing about the node
        state = next(
            (r["State"] for r in nodes if r["Node"] == here and r["Epoch"] == epoch),
            None,
        )
        own = {
            r["Unit"]: (r.get("Owner") or {}).get("Node")
            for r in units
            if not r.get("Offline")
        }
        session = node_of(bench)
        row = (state, own.get(run.grid), own.get(station), session)
        if not timeline or timeline[-1][1:] != row:
            timeline.append((round(time.time() - started, 1), *row))
        reach("noticed", timeline[0][1] != state)
        reach("ship", own.get(run.grid) == other)
        # The station has no player near: offline with its save is as good as owned.
        reach("station", own.get(station) != here)
        reach("exited", process.poll() is not None)
        reach("player", session == other and marked(bench, other) is not None)
    bench.record(f"{label}-timeline", {"reached": marks, "changes": timeline})
    run.check(
        f"{label}: the Registry noticed the hang within 60 s",
        marks.get("noticed", 999) <= 60,
        json.dumps(timeline)[:600],
    )
    run.check(
        f"{label}: {here} lost both units within 120 s",
        max(marks.get("ship", 999), marks.get("station", 999)) <= 120,
        json.dumps(marks),
    )
    run.check(
        f"{label}: the hung process ended by itself within 200 s",
        marks.get("exited", 999) <= 200,
        json.dumps(marks),
    )
    run.check(
        f"{label}: the player got back in without a restart of the game",
        "player" in marks and _character(run.api) is not None,
        json.dumps({"reached": marks, "character": _character(run.api)})[:500],
    )
    if "player" not in marks:
        bench.screenshot(CLIENT_ID, f"{label}-stuck")
        bench.kill_client(CLIENT_ID)
        run.api = bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
    connected = connected_at(bench)
    # A late second copy, or an away check that throws the session out again, shows up by then.
    time.sleep(60)
    run.snapshot(label)
    row, copies = body_row(bench), living(bench, entity)
    run.check(
        f"{label}: the same body, alive, once in the cluster",
        row.get("Character") == entity
        and not row.get("Dead")
        and sum(map(len, copies.values())) == 1,
        json.dumps({"entity": entity, "row": row, "copies": copies})[:600],
    )
    run.check(
        f"{label}: the pilot is back in its ship",
        row.get("Carrier") == run.grid
        and (_character(run.api) or {}).get("state") == "sitting",
        json.dumps({"row": row, "state": (_character(run.api) or {}).get("state")})[
            :400
        ],
    )
    run.check(
        f"{label}: the session stays for 60 s",
        connected is not None and connected_at(bench) == connected,
        json.dumps([connected, connected_at(bench)]),
    )
    rows = {r["Unit"]: r for r in bench.cluster.get("/registry/units")}
    lost = sorted(set(before) - set(rows))
    stuck = [
        unit
        for unit in before
        if unit in rows
        and not rows[unit].get("Offline")
        and (rows[unit].get("Owner") or {}).get("Node") != other
    ]
    run.check(
        f"{label}: every unit of {here} is on {other} or offline",
        not lost and not stuck,
        json.dumps({"units": len(before), "lost": lost, "stuck": stuck})[:400],
    )
    # The station is summoned where the player is, to look into it.
    bench.cluster.post(f"/registry/units/pin?unit={station}&node={other}")
    try:
        loaded = _poll(
            lambda: "error" not in _try(held_state, bench, other, station), 60
        )
    finally:
        bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
    body = marked(bench, other)
    store = held(bench, other, station) if loaded else None
    run.check(
        f"{label}: the gold in the suit and in the station is there once",
        body == carried and store == stored,
        json.dumps({"suit": [carried, body], "station": [stored, store]}),
    )
    for unit in (run.grid, station):
        roles = {n: bench.node_units(n).get(unit, {}).get("role") for n in (N1, N2)}
        run.check(
            f"{label}: unit {unit} is simulated by {other} alone",
            [n for n, role in roles.items() if role == "sim"] == [other],
            json.dumps(roles),
        )
    bench.record(
        f"{label}-hung-node",
        _lines(bench, here, r"exit watchdog|fenc|409|not a member")[-12:],
    )


def case_hungwakes(run: Run) -> None:
    case_hungaboard(run, wakes=True)


def held_state(bench, node: str, entity: int) -> dict:
    return bench.cluster.node(
        node, f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}"
    )


def node_pid(bench, name: str) -> int | None:
    marker = str(bench.run_root / f"{name}-magnetar")
    for proc in os.listdir("/proc"):
        if not proc.isdigit():
            continue
        try:
            with open(f"/proc/{proc}/cmdline", "rb") as handle:
                cmdline = handle.read().replace(b"\0", b" ").decode(errors="replace")
        except OSError:
            continue
        if "MagnetarInterim.bin" in cmdline.split(" ")[0] and marker in cmdline:
            return int(proc)
    return None


def run(bench, selected: list[str]) -> None:
    state = Run(bench)
    if {"items", "parkitems"} & set(selected):
        bench.cluster.config.world_template = bench_module.survival_template(bench)
    # The respawn preview summons the starter ship. Its default 90 s hold can pull the ship
    # back during the first unload, even if we shorten the setting after joining.
    state.api = _join(bench, initial_config={"unit.summonSeconds": "10"})
    config = CONFIG.copy()
    if {"pilotkill", "saveburst"} & set(selected):
        config.update({"unit.saveSeconds": "120", "unit.saveMaxSeconds": "600"})
    bench.record("config", bench.cluster.handover_config(config))
    _poll(lambda: body_row(bench).get("Node") == N1, 30)
    state.snapshot("joined")
    route = _try(bench.cluster.get, f"/registry/client-routes?client={CLIENT_ID}")
    bench.check(
        "the client's route is its body's node",
        isinstance(route, dict) and route.get("Node") == N1,
        json.dumps(route),
    )
    for name in selected:
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](state)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            state.snapshot(f"{name}-failed")
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}"[:400],
            )
    bench.record("gateway-follows", _lines(bench, "gateway", r"character_follow")[-20:])


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES and name not in ALONE]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-character-units")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-CHAR-UNITS",
        "SE-2940: characters as units, the client follows its body",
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
    for c in outcome.checks:
        print(
            ("PASS " if c.passed else "FAIL ")
            + c.label
            + (f"  [{c.detail[:200]}]" if c.detail else "")
        )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
