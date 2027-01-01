"""SE-2943: a node recycled under an online player standing on a unit (P2-ROTATION-ABOARD).

    python Test/rotation_aboard_scenario.py   (Test/'s venv, host.env)

Node control on, WA + node-1 + node-2 and a hot spare, one client. The client stands (not seated) on the fixture's ship,
a unit of its node A. Then A is recycled, as a rotation does. The 0.3.106 smoke deploy (2026-12-20) switched such a
player to the hot spare without the unit or the body: the row stayed on A's Closed epoch, the spare never connected the
player, and the Gateway force-reconnected the client to the main menu. Expected now: the unit flips to the drain's
receiver with the body aboard, the session follows the flip, and A closes.

Setup: the fixture world starts on units (SE-2946). The client sits in the fixture's ship, its character row names
the ship's unit as the carrier, and it stands up.

Checks: no ``Force reconnect`` of the client and the same session throughout, the session ends on the node that
simulates the ship, the client still stands on the ship and its row names that node, and A closed. Prints a line per
check and PASS or FAIL.

``--case station`` (SE-2947 found it on a restored live backup): the client stands on a static
station with client 2's offline body aboard. After client 1's join, a station is spawned on its
node, client 1 is moved onto it, client 2 joins, is moved beside it and logs off. While A drains, the rig asks for the station on A for remote
use every 30 s (``POST /registry/units/summon``), as a node does for a client using a unit it is not aboard (on live, a
dead player's respawn screen). On 0.3.109 the summons held the station on A for the drain's whole patience, and A
closed with the player's body. Extra checks: no ``summoned to A`` line after the recycle, and client 2's offline body
ends on the receiver too.

``--case station-kill`` (SE-2947 f2 on 0.3.110): as ``station``, but client 2 stays, and the
station's node is SIGKILLed instead of recycled (``station_kill``). Checks: the station is not unloaded, it is back on
a live node no later than the node's other units, both clients join again alive on it, and the forced reconnects
(counted in the check's label) are at most two a client.

``--player rejoin-loading`` and ``--player rejoin-early`` (SE-3019): the client logs off seated in the ship and joins
again aboard it. ``rejoin-loading`` recycles the ship's node once the Gateway has bound the joining client to it and
before the client is world-ready. ``rejoin-early`` recycles it first, waits until placement sends the ship away and
then starts the client. Placement may do either: a player counts for 10 s after its node's last report, and the recycle
comes about 9 s after the logoff, so the ship is granted to the drain's receiver or, a second later, unloaded. On
0.3.148 the ship was unloaded with the connected player aboard: in the first case the node closed before the park ended
and the client lost its link, in the second the ship parked under the player and loaded again on another node. Checks:
the client becomes world-ready and is never force-reconnected,
the ship never goes offline under a connected client (``rejoin-early``: an unload may finish before the client is let
in), it reaches another node with the player seated in it, by a grant or by that unload, and the node closes.

``--player rejoin-granted`` (SE-3436): no node is recycled. The ship is asked for by the other node, which needs some
seconds to get ready for it (the rig drops the owner's announcements), and the client of the player who stood on it joins
again meanwhile. Checks: the grant goes back while the client loads, the client keeps its session, and the ship goes to
the other node with the player once the client is world-ready.

``--player seated`` (SE-3416): the client sits in a base of 3,000 blocks, and the node that takes the base builds it again
after its stop. Its session follows at once.

``--idle-ships N`` (SE-3231, with ``--player standing``): the node also simulates N ships with a refinery and an
assembler 20 km away, and three more within ``unit.wakeMeters`` of the player, all nodes switched to survival first. Extra checks: all of
them went to the player's new node by a grant, none was asked to unload, and the node closed within a minute. Before the
fix the far ones were profiled for up to four minutes on the retiring node first. Prints when the player's ship, the
near ships and the last idle ship had left.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import _field, wait_until
from bench import LEGACY_REMOTE_PORT
from scenarios_core import CLIENT_ID, _character, _enter_nearest_cockpit, _lines
from scenarios_wa_ops import _poll, _try

CONFIG = {
    "unit.placement": "true",
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "30",
    "flip.leadMs": "300",
    # Keep the fixture loaded during setup. The node kill shortens this before the clients leave.
    "unit.idleSeconds": "3600",
    "character.lostNodeSeconds": "45",
}
FORCED = rf"Force reconnect client {CLIENT_ID}:"
IDLE_SHIPS = 0  # --idle-ships
# --case station: the player whose offline body stays aboard the station.
OFFLINE_CLIENT = CLIENT_ID + 1


def session(bench, client: int = CLIENT_ID) -> dict:
    sessions = _try(bench.cluster.get, "/transport/status") or {}
    return next(
        (s for s in sessions.get("sessions") or [] if s.get("client") == client), {}
    )


def nodes(bench) -> list:
    return _field(_try(bench.cluster.get, "/registry/status") or {}, "nodes") or []


def node_at(bench, backend: str | None) -> str | None:
    # A restart reuses the slots' ports: a gone node of the history can share the endpoint, so a serving one wins.
    rows = [r for r in nodes(bench) if backend and _field(r, "endpoint") == backend]
    rows.sort(key=lambda r: str(_field(r, "state")) not in ("Active", "0"))
    return str(_field(rows[0], "node")) if rows else None


def state_of(bench, node: str) -> str | None:
    return next(
        (str(_field(r, "state")) for r in nodes(bench) if _field(r, "node") == node),
        None,
    )


def row(bench, client: int = CLIENT_ID) -> dict:
    units = _try(bench.cluster.get, "/registry/character-units") or {}
    return (units.get("rows") or {}).get(str(client)) or {}


def owner(bench, unit: int) -> str | None:
    found = next(
        (
            r
            for r in _try(bench.cluster.get, "/registry/units") or []
            if isinstance(r, dict) and r.get("Unit") == unit
        ),
        None,
    )
    return (
        None
        if not found or found.get("Offline")
        else (found.get("Owner") or {}).get("Node")
    )


def snapshot(bench, name: str, unit: int) -> None:
    bench.record(
        name,
        {
            "row": row(bench),
            "session": session(bench),
            "owner": owner(bench, unit),
            "nodes": nodes(bench),
            "follows": (_try(bench.cluster.get, "/registry/character-units") or {}).get(
                "recent"
            ),
        },
    )


def stand_up(bench, api, unit: int) -> bool:
    api.character_use()
    wait_until(
        lambda: (_character(api) or {}).get("state") not in (None, "sitting"),
        15,
        "the character stands up",
    )
    standing = _poll(
        lambda: row(bench).get("Carrier") == unit and not row(bench).get("Transit"), 30
    )
    return bench.check(
        "setup: the client stands on the ship, its row names the ship as its carrier",
        bool(standing) and (_character(api) or {}).get("state") != "sitting",
        json.dumps({"row": row(bench), "character": _character(api)})[:400],
    )


def setup(bench):
    bench.start_cluster()
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    _enter_nearest_cockpit(bench, api)
    found = _poll(
        lambda: (r := row(bench)).get("Carrier") and owner(bench, r["Carrier"]) and r,
        120,
    )
    bench.check(
        "setup: the client sits in its ship, a unit",
        bool(found),
        json.dumps(row(bench)),
    )
    return api, (found or {}).get("Carrier") or 0


def setup_station(bench, keep_second: bool = False):
    """Stand both clients on a static station, then log off client 2 unless testing a node kill."""
    api, ship = setup(bench)
    if not api or not ship or not stand_up(bench, api, ship):
        return None, 0
    node = owner(bench, ship)
    x, y, z = (bench.living_character(CLIENT_ID) or {})["position"]
    at = (x + 250.0, y, z + 100.0)
    station = bench.cluster.node(
        node,
        f"/shadow-test-spawn?x={at[0]}&y={at[1]}&z={at[2]}&owner=0&pb=0&gravity=1&name=se2947-station",
        "POST",
    )["grid"]
    if not _poll(lambda: owner(bench, station) == node, 30):
        bench.cluster.post(f"/registry/units/create?unit={station}&node={node}")
    wait_until(
        lambda: owner(bench, station) == node, 60, f"the station is a unit of {node}"
    )
    bench.record("station", {"grid": station, "node": node, "at": at})

    def put(client: int, column: int) -> None:
        # Feet on the armor row (block centers at the grid's y, 2.5 m blocks), in a column with nothing on top.
        body = wait_until(
            lambda: row(bench, client).get("Node") and row(bench, client),
            60,
            f"client {client}'s row",
        )
        px, py, pz = (bench.living_character(client) or {})["position"]
        bench.cluster.node(
            body["Node"],
            f"/test-position?entity={body['Character']}&relativeTo={body['Character']}"
            f"&x={at[0] + 2.5 * column - px}&y={at[1] + 1.3 - py}&z={at[2] - pz}",
            "POST",
        )

    put(CLIENT_ID, 12)
    bench.start_client(OFFLINE_CLIENT, remote_port=24159)
    bench.wait_spawned(OFFLINE_CLIENT)
    put(OFFLINE_CLIENT, 9)

    def aboard(client: int, where: str) -> bool:
        body = row(bench, client)
        return (
            body.get("Carrier") == station
            and body.get("Node") == where
            and not body.get("Transit")
        )

    # A body is aboard only a unit its own node simulates: on two nodes, the station goes to client 2's.
    other = row(bench, OFFLINE_CLIENT).get("Node") or node
    if other != node:
        bench.cluster.post(f"/registry/units/pin?unit={station}&node={other}")
    together = _poll(
        lambda: aboard(CLIENT_ID, other) and aboard(OFFLINE_CLIENT, other), 120
    )
    bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
    bench.check(
        "setup: both clients stand on the station, on one node",
        bool(together),
        json.dumps(
            {
                "station": station,
                "owner": owner(bench, station),
                "rows": [row(bench, c) for c in (CLIENT_ID, OFFLINE_CLIENT)],
            }
        )[:500],
    )
    time.sleep(10)  # the station's save with both bodies aboard
    if keep_second:
        return api, station
    bench.kill_client(OFFLINE_CLIENT)
    time.sleep(20)  # client 2's session ends, its body stays
    bench.check(
        "setup: client 2's offline body stays aboard the station",
        row(bench, OFFLINE_CLIENT).get("Carrier") == station,
        json.dumps(row(bench, OFFLINE_CLIENT)),
    )
    return api, station


def station_kill(bench, unit: int) -> None:
    """--case station-kill (SE-2947 f2 on 0.3.110): SIGKILL of the node with both players standing on the station. The
    hot spare takes the slot, the Registry gives the station to a live node, and both clients join again (restarted
    20 s after the kill, as a reconnecting player). Before the fix placement unloaded the station ("no player within
    4500 m") while the clients reconnected, and both joined dead."""
    node = owner(bench, unit)
    clients = (CLIENT_ID, OFFLINE_CLIENT)
    snapshot(bench, "kill-before", unit)
    others = [
        r.get("Unit")
        for r in _try(bench.cluster.get, "/registry/units") or []
        if isinstance(r, dict)
        and not r.get("Offline")
        and (r.get("Owner") or {}).get("Node") == node
        and r.get("Unit") != unit
    ]
    forced = r"Force reconnect client (" + "|".join(map(str, clients)) + r"):"
    unloaded = rf"unit {unit} unloaded"
    marks = {p: len(_lines(bench, "gateway", p)) for p in (forced, unloaded)}
    stood = {
        c: (_try(bench.apis[c].get_character) or {}).get("position") for c in clients
    }
    pid = bench.cluster._node_pid(node)
    if not bench.check(f"kill: {node} has a process", pid is not None):
        return
    # The idle timeout must expire before the clients restart, so only the reconnect hold keeps the station loaded.
    bench.record(
        "kill-config", bench.cluster.handover_config({"unit.idleSeconds": "3"})
    )
    os.kill(pid, signal.SIGKILL)
    killed = time.monotonic()
    online_at: dict[int, float] = {}

    def watch() -> bool:
        _try(bench.cluster.actualize_step)
        # Compare owners from one Registry snapshot so a sweep between reads cannot reverse the order.
        rows = _try(bench.cluster.get, "/registry/units") or []
        elapsed = round(time.monotonic() - killed, 1)
        for item in rows:
            u = item.get("Unit")
            now = (item.get("Owner") or {}).get("Node")
            if (
                (u == unit or u in others)
                and not item.get("Offline")
                and now
                and now != node
            ):
                online_at.setdefault(u, elapsed)
        return unit in online_at

    _poll(watch, 240, 1)
    for client in clients:
        bench.kill_client(client)
    time.sleep(max(0.0, 20 - (time.monotonic() - killed)))
    for client, port in zip(clients, (LEGACY_REMOTE_PORT, 24159)):
        bench.start_client(client, remote_port=port)

    def back(client: int) -> bool:
        body = row(bench, client)
        return (
            not body.get("Dead")
            and body.get("Carrier") == unit
            and node_at(bench, session(bench, client).get("backend"))
            == body.get("Node")
            and (_try(bench.apis[client].get_character) or {}).get("state")
            not in (None, "dead")
        )

    _poll(lambda: watch() and all(back(client) for client in clients), 420, 2)
    _poll(
        lambda: watch() and False, 30, 2
    )  # the away check would force-reconnect within this
    joined = {client: back(client) for client in clients}
    snapshot(bench, "kill-after", unit)
    late_forced = _lines(bench, "gateway", forced)[marks[forced] :]
    late_unloaded = _lines(bench, "gateway", unloaded)[marks[unloaded] :]
    bench.record(
        "kill",
        {
            "node": node,
            "pid": pid,
            "onlineS": online_at,
            "joined": joined,
            "forced": late_forced,
            "unloaded": late_unloaded,
            "rows": {c: row(bench, c) for c in clients},
            "unitLines": _lines(bench, "gateway", rf"unit {unit}\b")[-20:],
        },
    )
    bench.check(
        "kill: the station is not unloaded",
        not late_unloaded and bool(owner(bench, unit)),
        json.dumps(late_unloaded)[:300],
    )
    bench.check(
        "kill: the station is back on a live node first, no later than the node's other units",
        unit in online_at
        and all(online_at[unit] <= online_at.get(u, 1e9) for u in others),
        json.dumps({"station": unit, "onlineS": online_at})[:400],
    )
    for client in clients:
        after = (_try(bench.apis[client].get_character) or {}).get("position")
        gap = (
            sum((a - b) ** 2 for a, b in zip(stood[client], after)) ** 0.5
            if stood[client] and after
            else None
        )
        # The station has gravity: a body loaded before the station's floor falls (SE-2947, 15 m on ai1).
        bench.check(
            f"kill: client {client} stands where it stood before the kill (within 3 m)",
            gap is not None and gap < 3,
            f"{gap} m",
        )
        bench.check(
            f"kill: client {client} joined again alive, standing on the station",
            bool(joined.get(client)),
            json.dumps(
                {
                    "row": row(bench, client),
                    "character": _try(bench.apis[client].get_character),
                }
            )[:400],
        )
    bench.check(
        f"kill: forced reconnects are bounded ({len(late_forced)}, at most 2 a client)",
        all(
            sum(f"Force reconnect client {client}:" in line for line in late_forced)
            <= 2
            for client in clients
        ),
        json.dumps(late_forced)[:500],
    )
    bench.exercised(
        route=f"two players standing on unit {unit} on {node} -> SIGKILL",
        forced=len(late_forced),
    )


def summoning(bench, unit: int, node: str, stop: threading.Event) -> None:
    """Asks for the unit on node for remote use every 30 s, as the node's OfflineUnitService does, until stopped."""
    while not stop.is_set():
        bench.record(
            f"summon-{int(time.time())}",
            _try(
                bench.cluster.post,
                f"/registry/units/summon?unit={unit}&node={node}",
                body="remote use",
            ),
        )
        stop.wait(30)


class IdleShips:
    """SE-3231: ships with production blocks on the retiring node, three near the player and the others far away."""

    def __init__(self, bench, node: str, at: list[float]):
        self.bench, self.node = bench, node
        # The offline profile of a creative world's unit is complete at once.
        for name in {
            str(_field(r, "node"))
            for r in nodes(bench)
            if str(_field(r, "node")).startswith("node-")
            and str(_field(r, "state")) in ("Active", "0")
        }:
            bench.cluster.node(name, "/hand-drill-test-survival", "POST")
        self.near = [self.spawn(at[0] + 1000 + 300 * i, at[1], at[2]) for i in range(3)]
        self.far = [
            self.spawn(at[0] + 500 * i, at[1] + 20000, at[2]) for i in range(IDLE_SHIPS)
        ]
        self.left: dict[int, float] = {}
        wait_until(
            lambda: all(owner(bench, s) == node for s in self.near + self.far),
            90,
            f"the idle ships are units of {node}",
        )

    def spawn(self, x: float, y: float, z: float) -> int:
        return self.bench.cluster.node(
            self.node, f"/changes-ship?x={x}&y={y}&z={z}&armor=100", "POST"
        )["grid"]

    def poll(self, since: float, ship: int) -> None:
        for r in _try(self.bench.cluster.get, "/registry/units") or []:
            unit = r["Unit"]
            if (
                unit in (ship, *self.near, *self.far)
                and unit not in self.left
                and (r["Offline"] or r["Owner"]["Node"] != self.node)
            ):
                self.left[unit] = round(time.time() - since, 1)

    def check(self, ship: int, receiver: str | None, closed_s: float) -> None:
        ships = self.near + self.far
        owners = {s: owner(self.bench, s) for s in ships}
        unloaded = [
            s for s in ships if _lines(self.bench, "gateway", rf"unit {s} unloaded")
        ]
        times = {
            "playersShip": self.left.get(ship),
            "nearShips": [self.left.get(s) for s in self.near],
            "lastFarShip": max(
                (self.left.get(s, 9999) for s in self.far), default=None
            ),
            "nodeClosed": closed_s,
        }
        self.bench.record("idle-ships", {"owners": owners, "times": times})
        print(f"  idle ships: {json.dumps(times)}", flush=True)
        self.bench.check(
            "every idle ship went to the player's new node, none was asked to unload",
            set(owners.values()) == {receiver} and not unloaded,
            f"{len(unloaded)} of {len(ships)} unloaded, now on {sorted(map(str, set(owners.values())))}",
        )
        self.bench.check(
            f"{self.node} closed within a minute", closed_s < 60, f"{closed_s} s"
        )


def scenario(bench, case: str = "ship") -> None:
    if case == "station-kill":
        api, unit = setup_station(bench, keep_second=True)
        if api and unit:
            station_kill(bench, unit)
        return
    if case == "station":
        api, unit = setup_station(bench)
        if not api or not unit:
            return
    else:
        api, unit = setup(bench)
        if not api or not unit or not stand_up(bench, api, unit):
            return
    thing = "station" if case == "station" else "ship"
    node = owner(bench, unit)
    idle = (
        IdleShips(bench, node, (_character(api) or {})["position"])
        if IDLE_SHIPS
        else None
    )
    time.sleep(10)  # its saves
    start = session(bench)
    bench.check(
        f"setup: the client's session is on the {thing}'s node",
        node_at(bench, start.get("backend")) == node,
        json.dumps({"owner": node, "session": start})[:300],
    )
    snapshot(bench, "before", unit)
    place = (_character(api) or {}).get("position")
    forced_before = len(_lines(bench, "gateway", FORCED))
    summoned = rf"summoned to {node} "
    stop = threading.Event()
    if case == "station":
        # The node's remote use asks before the rotation and keeps asking while A drains.
        threading.Thread(
            target=summoning, args=(bench, unit, node, stop), daemon=True
        ).start()
        time.sleep(5)
    summoned_before = len(_lines(bench, "gateway", summoned))
    asked = time.time()
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", node, reason="SE-2943: a rotation under a standing player"
        ),
    )

    def drained():
        _try(bench.cluster.actualize_step)
        if idle:
            idle.poll(asked, unit)
        now, body, here = (
            owner(bench, unit),
            row(bench),
            node_at(bench, session(bench).get("backend")),
        )
        return (
            now
            and now != node
            and body.get("Node") == now
            and not body.get("Transit")
            and here == now
            and now
        )

    receiver = _poll(drained, 600, 1)
    drained_s = round(time.time() - asked, 1)

    def left():
        _try(bench.cluster.actualize_step)
        if idle:
            idle.poll(asked, unit)
        state = state_of(bench, node)
        return state not in ("Active", "0", None) and state

    closed = _poll(left, 420, 1)
    closed_s = round(time.time() - asked, 1)
    if idle:
        idle.poll(asked, unit)
        idle.check(unit, receiver, closed_s)
    # The recycled node leaves; a session left away from its body is force-reconnected after 30 s.
    _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) is None,
        300,
        2,
    )
    for _ in range(60):
        _try(bench.cluster.actualize_step)
        time.sleep(1)
    stop.set()
    snapshot(bench, "after", unit)
    end, body, character = session(bench), row(bench), _character(api)
    after = (character or {}).get("position")
    moved = (
        sum((a - b) ** 2 for a, b in zip(place, after)) ** 0.5
        if place and after
        else None
    )
    # SE-2947: the body is handed over as it was at T. Live, it fell through the ghost's floor until the release (ai1,
    # North Station on the Moon: 15 m, 45 m on 0.3.108). The ship floats in space, so it measures the handover only;
    # the station has a gravity generator, so a missing floor drops its player.
    bench.check(
        "the client stands where it stood before the rotation (within 3 m)",
        moved is not None and moved < 3,
        f"{moved} m",
    )
    forced = _lines(bench, "gateway", FORCED)[forced_before:]
    lines = _lines(
        bench,
        "gateway",
        rf"client {CLIENT_ID}\b.*(closing node|stays on)|character_follow client={CLIENT_ID}",
    )
    bench.record(
        "rotation",
        {
            "node": node,
            "receiver": receiver,
            "drainedS": drained_s,
            "closed": closed,
            "forced": forced,
            "lines": lines[-20:],
            "unitLines": _lines(bench, "gateway", rf"unit {unit}\b")[-20:],
        },
    )
    bench.check(
        f"the {thing} and the body left {node} for one node, the session with them",
        bool(receiver),
        json.dumps(
            {
                "owner": owner(bench, unit),
                "row": body,
                "session": end,
                "seconds": drained_s,
            }
        )[:500],
    )
    bench.check(
        "no Force reconnect of the client", not forced, json.dumps(forced)[:500]
    )
    bench.check(
        "the client kept its session",
        end.get("connectedAt") == start.get("connectedAt"),
        json.dumps([start.get("connectedAt"), end.get("connectedAt")]),
    )
    simulating = owner(bench, unit)
    bench.check(
        f"the session ends on the node that simulates the {thing}",
        bool(simulating) and node_at(bench, end.get("backend")) == simulating,
        json.dumps(
            {"owner": simulating, "session": node_at(bench, end.get("backend"))}
        ),
    )
    bench.check(
        f"the client still stands on the {thing}",
        body.get("Carrier") == unit
        and (character or {}).get("state") not in (None, "sitting", "dead"),
        json.dumps({"row": body, "character": character})[:400],
    )
    bench.check(
        f"the character row names the {thing}'s node",
        bool(simulating) and body.get("Node") == simulating,
        json.dumps(body),
    )
    bench.check(f"{node} closed", bool(closed), f"state {state_of(bench, node)}")
    if case == "station":
        late = _lines(bench, "gateway", summoned)[summoned_before:]
        bench.check(
            f"no summons of the station to {node} after the recycle",
            not late,
            json.dumps(late[-5:])[:500],
        )
        offline = row(bench, OFFLINE_CLIENT)
        bench.check(
            "client 2's offline body is aboard the station on its node",
            offline.get("Carrier") == unit
            and bool(simulating)
            and offline.get("Node") == simulating,
            json.dumps(offline),
        )
    bench.exercised(
        route=f"standing on unit {unit} on {node} -> recycle -> {receiver}",
        case=case,
    )


def scenario_offline(bench, player: str = "offline") -> None:
    """The client logs off alone in space and its node is recycled. The body is newer than the Registry's save of it:

    - offline: the body changed after its last save. It leaves the node as it is now.
    - offline-gone: the node's copy is closed, the row and the save stay (SE-2947, the stale row of ai1: the Gateway
      tried 166 times in 3.5 min to send such bodies). The save loads on another node.
    - offline-dead: the body dies after its last save. It stays dead.
    """
    api, unit = setup(bench)
    if not api or not unit or not stand_up(bench, api, unit):
        return
    node = owner(bench, unit)
    character = row(bench).get("Character")
    bench.cluster.node(
        node,
        f"/test-position?entity={character}&relativeTo={character}&x=2000",
        "POST",
    )
    alone = _poll(lambda: row(bench).get("Carrier") == 0, 30)
    bench.check(
        "offline: the client floats alone 2 km off the ship",
        bool(alone),
        json.dumps(row(bench)),
    )
    time.sleep(8)  # a save of the body alone (unit.saveSeconds)
    place = (_character(api) or {}).get("position")
    bench.kill_client(CLIENT_ID)
    _poll(lambda: not session(bench), 60)
    time.sleep(8)  # the save at the logoff
    saved = any(
        str(s.get("Client")) == str(CLIENT_ID)
        for s in (_try(bench.cluster.get, "/registry/character-units") or {}).get(
            "saves"
        )
        or []
    )
    bench.check("offline: the Registry holds a save of the body alone", saved)
    # No save of the changes below.
    bench.cluster.handover_config(
        {"unit.saveSeconds": "120", "unit.saveMaxSeconds": "600"}
    )
    time.sleep(3)
    amount = 7.0
    if player == "offline-gone":
        closed_copy = _try(
            bench.cluster.node,
            node,
            f"/character-close?client={CLIENT_ID}&character={character}",
            "POST",
        )
        bench.check(
            f"offline: {node}'s live copy closed, its row stays (the stale row of ai1)",
            (closed_copy or {}).get("closed") is True
            and row(bench).get("Node") == node,
            json.dumps({"close": closed_copy, "row": row(bench)})[:300],
        )
    elif player == "offline-dead":
        killed = bench.cluster.node(
            node, f"/body-test?entity={character}&client={CLIENT_ID}&kill=true", "POST"
        )
        bench.check(
            "offline: the body dies after its save", killed["health"] == 0, str(killed)
        )
        time.sleep(3)
    else:
        bench.cluster.node(
            node,
            f"/inv-dupe-test-add?entity={character}&client={CLIENT_ID}&type=Ingot&subtype=Gold&amount={amount}",
            "POST",
        )
    sends = rf"Character of client {CLIENT_ID}: sending its body alone"
    refused = rf"send of client {CLIENT_ID} .*no living body"
    sends_before = len(_lines(bench, "gateway", sends))
    asked = time.time()
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", node, reason="SE-2947: a rotation under an offline player"
        ),
    )

    def moved():
        _try(bench.cluster.actualize_step)
        now = row(bench)
        return (
            now.get("Node") not in (None, node)
            and now.get("Character") == character
            and not now.get("Dead")
            and now
        )

    dead = player == "offline-dead"
    landed = None if dead else _poll(moved, 180, 1)
    moved_s = round(time.time() - asked, 1)
    closed = _poll(
        lambda: _try(bench.cluster.actualize_step) is not None
        and state_of(bench, node) not in ("Active", "0", None)
        and state_of(bench, node),
        420,
        1,
    )
    lines = _lines(bench, "gateway", rf"client {CLIENT_ID}\b.*(body|saved)")[-20:]
    bench.record("rotation", {"node": node, "movedS": moved_s, "lines": lines})
    loaded = _lines(bench, "gateway", r"(loading its save of|moving its saved body)")
    if dead:
        bench.check(
            "offline: the dead body was not brought back from its save",
            not loaded and row(bench).get("Dead") is True,
            json.dumps({"row": row(bench), "lines": lines})[:600],
        )
    else:
        bench.check(
            f"offline: the body left {node} as "
            + ("its save" if player == "offline-gone" else "it is, not as its save"),
            bool(landed) and bool(loaded) == (player == "offline-gone"),
            json.dumps({"row": row(bench), "seconds": moved_s, "lines": lines})[:600],
        )
    tries = len(_lines(bench, "gateway", sends)) - sends_before
    refused_count = len(_lines(bench, "gateway", refused))
    # Gone: once for the node's answer, and again when the save may take the body's place.
    allowed = {"offline": 1, "offline-gone": 2, "offline-dead": 0}[player]
    bench.check(
        f"offline: no retry storm of live sends (at most {allowed})",
        tries <= allowed and refused_count <= 1,
        f"{tries} sends, {refused_count} refused",
    )
    bench.check(
        f"offline: {node} closed", bool(closed), f"state {state_of(bench, node)}"
    )
    if dead:
        names = [str(_field(n, "node")) for n in nodes(bench)]
        left = {
            name: [
                b
                for b in (_try(bench.cluster.node, name, "/character-units") or {}).get(
                    "bodies"
                )
                or []
                if b["entity"] == character and not (b["closing"] or b["dead"])
            ]
            for name in names
            if state_of(bench, name) in ("Active", "0")
        }
        bench.check(
            "offline: no node holds a living copy of the dead body",
            bool(left) and not any(left.values()),
            json.dumps(left)[:400],
        )
        return
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    back = _character(api) or {}
    after = back.get("position")
    gap = (
        sum((a - b) ** 2 for a, b in zip(place, after)) ** 0.5
        if place and after
        else None
    )
    bench.check(
        "offline: the client came back with the same body where it logged off",
        row(bench).get("Character") == character and gap is not None and gap < 10,
        json.dumps({"row": row(bench), "gapM": gap})[:400],
    )
    if player == "offline":
        state = bench.cluster.node(
            row(bench)["Node"],
            f"/inv-dupe-test-state?entity={character}&client={CLIENT_ID}",
        )
        gold = sum(i["amount"] for i in state["items"] if i["subtype"] == "Gold")
        bench.check(
            "offline: what the body got after its last save is still there",
            gold == amount,
            f"gold {gold} of {amount}",
        )
    bench.exercised(
        route=f"offline alone on {node} -> recycle -> {(landed or {}).get('Node')}",
    )


def scenario_rejoin(bench, player: str) -> None:
    """SE-3019: the client rejoins aboard its ship while the ship's node retires (see the module's text)."""
    api, unit = setup(bench)
    if not api or not unit:
        return
    node = owner(bench, unit)
    character = row(bench).get("Character")
    bench.kill_client(CLIENT_ID)
    _poll(lambda: not session(bench), 60)
    time.sleep(8)  # the save at the logoff
    bench.check(
        f"rejoin: the ship stays loaded on {node} with the logged-off body aboard",
        owner(bench, unit) == node and row(bench).get("Carrier") == unit,
        json.dumps(row(bench))[:300],
    )
    unloads = rf"unit {unit} unloaded \(unload \d+\): its node {node} retires"
    granted = rf"unit {unit} granted to "
    offline = rf"Unit {unit}: offline at epoch"

    def recycle():
        bench.record(
            "recycle",
            bench.cluster.nodes_stop(
                "recycle", node, reason="SE-3019: a rotation under a rejoining player"
            ),
        )

    if player == "rejoin-early":
        recycle()
        asked = _poll(
            lambda: _try(bench.cluster.actualize_step) is not None
            and _lines(bench, "gateway", f"{unloads}|{granted}"),
            60,
            1,
        )
        bench.check(
            "rejoin: with nobody connected, the retiring node's ship is granted away or asked to unload",
            bool(asked),
            json.dumps(asked)[:400],
        )
        bench.launch_client(CLIENT_ID)
    else:
        bench.launch_client(CLIENT_ID)
        bound = _poll(
            lambda: (s := session(bench)).get("backend")
            and not s.get("worldReady")
            and s,
            420,
            0.5,
        )
        bench.check(
            f"rejoin: the client is bound to {node} and still loads the world",
            bool(bound) and node_at(bench, (bound or {}).get("backend")) == node,
            json.dumps(bound or {})[:300],
        )
        recycle()
    asked_at = time.time()

    def settled():
        _try(bench.cluster.actualize_step)
        return (
            session(bench).get("worldReady")
            and owner(bench, unit) not in (None, node)
            and row(bench).get("Node") == owner(bench, unit)
        )

    done = _poll(settled, 600, 1)
    snapshot(bench, "settled", unit)
    forced = _lines(bench, "gateway", FORCED)
    grants = _lines(bench, "gateway", granted)
    parks = _lines(bench, "gateway", offline)
    if player == "rejoin-early":
        # A park that ended before the client was let in left nobody without a ship.
        joins = _lines(bench, "gateway", rf"{offline}|Accepted client {CLIENT_ID} ")
        last = max(i for i, line in enumerate(joins) if "Accepted client" in line)
        parks, early = joins[last + 1 :], [x for x in joins if "Accepted" not in x]
    else:
        early = []
    bench.record(
        "rejoin",
        {
            "seconds": round(time.time() - asked_at, 1),
            "grants": grants,
            "unloads": _lines(bench, "gateway", unloads),
            "kept": _lines(bench, "gateway", rf"unit {unit} kept loaded"),
            "waited": _lines(bench, "gateway", rf"unit {unit} stays on {node} while"),
            "forced": forced,
        },
    )
    bench.check(
        "rejoin: the client is world-ready and its ship is on another node",
        bool(done),
        json.dumps({"session": session(bench), "owner": owner(bench, unit)})[:400],
    )
    bench.check(
        "rejoin: the client was never force-reconnected",
        not forced,
        json.dumps(forced)[:400],
    )
    bench.check(
        "rejoin: the ship never went offline under the client",
        not parks,
        json.dumps(parks)[:400],
    )
    bench.check(
        "rejoin: the ship left by a grant"
        + (", or parked before the client was let in" if early else ""),
        bool(grants or early),
        json.dumps(grants or early)[:400],
    )
    if player == "rejoin-loading":
        bench.check(
            "rejoin: no unload was asked of the ship with its client connected",
            not _lines(bench, "gateway", unloads),
            json.dumps(_lines(bench, "gateway", unloads))[:400],
        )
    now = row(bench)
    bench.check(
        "rejoin: the same body is aboard the ship on its new node, alive",
        now.get("Character") == character
        and now.get("Carrier") == unit
        and not now.get("Dead"),
        json.dumps(now)[:300],
    )

    def left():
        # A closed node leaves the list a few seconds later.
        _try(bench.cluster.actualize_step)
        listed = {_field(r, "node"): str(_field(r, "state")) for r in nodes(bench)}
        return listed and listed.get(node, "gone") not in ("Active", "0") and listed

    closed = _poll(left, 420, 1)
    bench.check(f"rejoin: {node} closed", bool(closed), json.dumps(closed)[:300])
    _try(bench.attach_api, CLIENT_ID)
    bench.check(
        "rejoin: the client has its living character",
        isinstance(_try(bench.wait_spawned, CLIENT_ID), dict)
        and bench.living_character(CLIENT_ID) is not None,
    )
    bench.exercised(
        route=f"{player} aboard on {node} -> recycle -> {owner(bench, unit)}"
    )


def scenario_granted(bench) -> None:
    """SE-3436: the ship was granted away just before its player reconnected (see the module's text)."""
    api, unit = setup(bench)
    if not api or not unit:
        return
    bench.check("setup: the client stands on the ship", stand_up(bench, api, unit))
    # The owner announces again right after one that the rig dropped.
    bench.cluster.handover_config(
        CONFIG | {"flip.attempts": "100000", "flip.readyWaitSeconds": "0"}
    )
    node = owner(bench, unit)
    other = next(
        str(_field(r, "node"))
        for r in nodes(bench)
        if _field(r, "node") not in (node, "wa")
        and str(_field(r, "state")) in ("Active", "0")
        and str(_field(r, "role")) in ("Regular", "0")
    )
    character = row(bench).get("Character")
    bench.kill_client(CLIENT_ID)
    _poll(lambda: not session(bench), 60)
    time.sleep(8)  # the save at the logoff

    def summon() -> None:
        bench.cluster.post(
            f"/registry/units/summon?unit={unit}&node={other}", body="a respawn"
        )

    bench.cluster.node(node, "/unit-fault?announce=100000", "POST")
    summon()
    granted = rf"unit {unit} granted to {other} "
    bench.check(
        f"the ship is granted to {other}",
        bool(_poll(lambda: _lines(bench, "gateway", granted), 60)),
    )
    bench.launch_client(CLIENT_ID)
    begun = _poll(
        lambda: (s := session(bench)).get("backend") and not s.get("worldReady") and s,
        420,
        0.2,
    )
    bench.check(
        f"the client is bound to {node} and still loads the world",
        bool(begun) and node_at(bench, (begun or {}).get("backend")) == node,
        json.dumps(begun or {})[:300],
    )
    time.sleep(1.5)
    bench.cluster.node(node, "/unit-fault?announce=0", "POST")
    ready = _poll(lambda: (s := session(bench)).get("worldReady") and s, 420, 0.2)
    withdrawn = _lines(
        bench, "gateway", rf"unit {unit} grant to {other} withdrawn: a client aboard"
    )
    bench.check("the grant went back", bool(withdrawn), str(withdrawn)[:300])
    bench.check(
        "the client finished loading in its first session, with the ship on its node",
        (ready or {}).get("connectedAt") == (begun or {}).get("connectedAt")
        and owner(bench, unit) == node,
        json.dumps({"session": ready, "owner": owner(bench, unit)})[:400],
    )
    summon()
    moved = _poll(
        lambda: owner(bench, unit) == other
        and row(bench).get("Node") == other
        and node_at(bench, session(bench).get("backend")) == other,
        120,
    )
    follow = _lines(bench, "gateway", rf"character_follow client={CLIENT_ID} ")
    bench.check(
        f"the ship then goes to {other} with the player",
        bool(moved) and bool(follow) and "outcome=switched" in follow[-1],
        str(follow)[:600],
    )
    forced = _lines(bench, "gateway", FORCED)
    bench.check("the client was never force-reconnected", not forced, str(forced)[:400])
    now = row(bench)
    bench.check(
        "the same body is aboard the ship, alive",
        now.get("Character") == character
        and now.get("Carrier") == unit
        and not now.get("Dead"),
        json.dumps(now)[:300],
    )
    bench.exercised(route=f"rejoined on {node} while {unit} was granted to {other}")


def scenario_seated(bench) -> None:
    """SE-3416: 5 of 16 clients of a rotated node failed to follow their base, which was built again after its stop."""
    api, ship = setup(bench)
    if not api or not ship or not stand_up(bench, api, ship):
        return
    node = owner(bench, ship)
    x, y, z = bench.living_character(CLIENT_ID)["position"]
    made = bench.cluster.node(
        node,
        f"/keep-view-spawn?x={x + 300}&y={y}&z={z}&name=base&static=true&extra=3000",
        "POST",
    )
    base = made["grid"]
    wait_until(lambda: owner(bench, base) == node, 60, f"the base is a unit of {node}")
    seat = f"/keep-view-seat?client={CLIENT_ID}&block={made['blocks']['seat']}"
    bench.cluster.node(node, seat, "POST")
    aboard = _poll(lambda: row(bench).get("Carrier") == base, 60)
    bench.check("setup: the client sits in the base", bool(aboard), str(row(bench)))
    start, forced = session(bench), len(_lines(bench, "gateway", FORCED))
    # The stop doesn't wait for a build ahead of it.
    bench.cluster.handover_config(CONFIG | {"flip.readyWaitSeconds": "0"})
    left = threading.Event()

    def outdate(other: str) -> None:
        path = f"/first-build-outdate?grid={base}&unit={base}"
        while not left.is_set():
            _try(bench.cluster.node, other, path, "POST")  # no shadow there: refused
            time.sleep(0.01)

    others = [
        str(_field(r, "node"))
        for r in nodes(bench)
        if _field(r, "node") != node and str(_field(r, "state")) in ("Active", "0")
    ]
    for other in others:
        threading.Thread(target=outdate, args=(other,), daemon=True).start()
    bench.cluster.nodes_stop("recycle", node, reason="SE-3416: a seated player")

    def moved():
        _try(bench.cluster.actualize_step)
        now = owner(bench, base)
        return now not in (None, node) and now

    receiver = _poll(moved, 600, 0.5)
    left.set()
    follow = rf"character_follow client={CLIENT_ID} unit={base} "
    lines = _poll(lambda: _lines(bench, "gateway", follow), 60) or []
    built = _lines(bench, receiver, rf"unit {base} simulated here from its shadow")
    blocks = re.findall(r"built again with (\d+) blocks", " ".join(built))
    bench.check(
        "the base was built again after its stop",
        bool(blocks) and int(blocks[-1]) >= 3000,
        str(built)[:400],
    )
    bench.check(
        "the client follows its base at once",
        bool(lines) and all("outcome=switched" in line for line in lines),
        str(lines)[:600],
    )
    there = _poll(
        lambda: row(bench).get("Node") == receiver
        and node_at(bench, session(bench).get("backend")) == receiver,
        60,
    )
    bench.check("the client is on the base's node", bool(there), str(row(bench)))
    bench.check(
        "the client kept its session",
        session(bench).get("connectedAt") == start.get("connectedAt")
        and len(_lines(bench, "gateway", FORCED)) == forced,
        json.dumps([start, session(bench)])[:400],
    )
    bench.check(
        "the client still sits in the base",
        row(bench).get("Carrier") == base
        and (_character(api) or {}).get("state") == "sitting",
        json.dumps({"row": row(bench), "character": _character(api)})[:400],
    )
    bench.exercised(route=f"seated in {base} on {node} -> recycle -> {receiver}")


def main() -> int:
    global IDLE_SHIPS
    parser = argparse.ArgumentParser()
    parser.add_argument("--idle-ships", type=int, default=0)
    parser.add_argument(
        "--case", choices=("ship", "station", "station-kill"), default="ship"
    )
    # offline (SE-2947): an offline player's body alone on the recycled node.
    parser.add_argument(
        "--player",
        choices=(
            "standing",
            "seated",
            "offline",
            "offline-gone",
            "offline-dead",
            "rejoin-loading",
            "rejoin-early",
            "rejoin-granted",
        ),
        default="standing",
    )
    args = parser.parse_args()
    IDLE_SHIPS = args.idle_ships
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-rotation-aboard-{args.case}-{args.player}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def run(bench):
        if args.player == "rejoin-granted":
            scenario_granted(bench)
        elif args.player.startswith("rejoin"):
            scenario_rejoin(bench, args.player)
        elif args.player == "seated":
            scenario_seated(bench)
        elif args.player.startswith("offline"):
            scenario_offline(bench, args.player)
        else:
            scenario(bench, args.case)

    run.node_control = True
    run.spare_nodes = 1
    outcome = bench_module.run_scenario(
        run,
        "P2-ROTATION-ABOARD",
        f"SE-2943: rotation under a standing player ({args.case})",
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
