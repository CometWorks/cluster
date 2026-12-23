"""SE-1876: recycle a dead player's node while the player is choosing where to respawn.

SE-2947: P2-RETIRE-DEAD, -KILLED, -CLICKED and -CLICKED-HERE do it while the node still simulates a unit that takes
two minutes to leave, as on a real server. A respawn summons its station to the player's node and a retiring node gets
none, so before the fix the player had no way to respawn for the whole drain.
"""

from __future__ import annotations

import json
import os
import re
import time

from character_units_scenario import body_row, fault, make_unit, unit_row
from cluster import _field
from scenarios_core import (
    CLIENT_ID,
    HANDOVER_TIMEOUT,
    _character,
    _enter_nearest_cockpit,
    _join,
    _lines,
)
from scenarios_retire_loading import _node_by_backend
from scenarios_wa_ops import (
    _medical_click,
    _pod_world,
    _points,
    _poll,
    _require,
    _session,
    _try,
)

#: The relogged client's process key: a fresh data directory, as the rejoin lane does.
RELOG = "relog"


def _player(bench, node_id: str) -> dict:
    """The node's player for the client: attached, dead, character (the test plugin's respawn route)."""
    return (
        _try(bench.cluster.node, node_id, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    )


def _forced(bench) -> list[str]:
    return _lines(
        bench,
        "gateway",
        rf"Force reconnect client {CLIENT_ID}:|Client {CLIENT_ID} could not be re-adopted",
    )


def _medicals(bench) -> bool:
    screens = _try(bench.apis[CLIENT_ID].list_screens)
    return isinstance(screens, list) and any(
        s.get("type") == "MyGuiScreenMedicals" for s in screens
    )


def _kill(bench, node_id: str) -> None:
    killed = _try(
        bench.cluster.node,
        node_id,
        f"/respawn-test-kill?userId={CLIENT_ID}",
        method="POST",
    )
    bench.record("kill", {"node": node_id, "answer": killed})
    _require(
        bench,
        "SETUP: the node killed the client's character",
        killed.get("killed") is True,
        json.dumps(killed),
    )
    _require(
        bench,
        "SETUP: the client is dead on the respawn screen",
        _poll(
            lambda: _player(bench, node_id).get("dead") is True and _medicals(bench),
            HANDOVER_TIMEOUT,
        )
        is not None,
        json.dumps(_player(bench, node_id)),
    )


def _relog(bench) -> dict:
    """Close the client and join again, as the player did; it comes back dead, to the respawn screen."""
    bench.kill_client(CLIENT_ID)
    _require(
        bench,
        "SETUP: the closed client's Gateway session cleared",
        _poll(lambda: True if _session(bench) is None else None, 360, 5) is not None,
    )
    bench.launch_client(CLIENT_ID, label=RELOG)
    bench.attach_api(CLIENT_ID, label=RELOG)
    session = _poll(
        lambda: (lambda s: s if s and s.get("worldReady") else None)(_session(bench)),
        420,
    )
    _require(bench, "SETUP: the relogged client is world-ready", session is not None)
    _require(
        bench,
        "SETUP: the relogged client is on the respawn screen",
        _poll(lambda: _medicals(bench), 120) is not None,
    )
    bench.record("relog", session)
    return session


def p2_retire_bodyless(bench) -> None:
    """A node recycled under a dead, relogged client on the respawn screen: the client is never force-reconnected."""
    bench.start_cluster()
    bench.launch_client(CLIENT_ID)
    bench.attach_api(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    spawned = _poll(
        lambda: (
            lambda s: s if s and s.get("worldReady") and s.get("backend") else None
        )(_session(bench)),
        120,
    )
    _require(bench, "SETUP: the client is world-ready on a node", spawned is not None)
    node = _node_by_backend(bench, spawned["backend"])
    _require(
        bench,
        "SETUP: the client's node is known",
        bool(node),
        json.dumps(spawned)[:300],
    )
    _kill(bench, node)
    relogged = _relog(bench)
    _require(
        bench,
        "SETUP: the relogged client is back on its node",
        relogged.get("backend") == spawned["backend"],
        json.dumps(relogged)[:300],
    )
    recycled = bench.cluster.nodes_stop(
        "recycle", node, reason="SE-1876: recycle under a dead client"
    )
    bench.record("recycle", {"node": node, "answer": recycled})

    def moved():
        _try(bench.cluster.actualize_step)
        session = _session(bench) or {}
        return (
            session
            if session.get("worldReady")
            and session.get("backend") not in (None, spawned["backend"])
            else None
        )

    after = _poll(moved, 420, 1)
    bench.record(
        "moved",
        {
            "session": after,
            "forced": _forced(bench),
            "carried": _lines(
                bench, "gateway", rf"character_follow client={CLIENT_ID}\b"
            ),
        },
    )
    bench.check(
        "the client is on another node now",
        after is not None,
        json.dumps(_session(bench))[:300],
    )
    bench.check(
        "the client kept its session",
        after is not None and after.get("connectedAt") == relogged.get("connectedAt"),
        json.dumps(after)[:300],
    )
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    respawned = _try(bench.wait_spawned, CLIENT_ID)
    bench.check(
        "the client respawns",
        isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
        json.dumps(respawned)[:300],
    )
    view = _try(
        bench.cluster.nodes_wait,
        lambda v: not any(n.get("node") == node for n in v.get("nodes") or []),
        300,
    )
    bench.check(
        "the recycle ended: the node left the live list",
        isinstance(view, dict) and "error" not in view,
        json.dumps(view)[:300],
    )
    bench.exercised(
        route=f"dead client relogged on {node} -> recycle -> "
        f"{_node_by_backend(bench, (after or {}).get('backend', ''))} -> respawn"
    )


def _suicide(api) -> float:
    """The vanilla suicide (Backspace, then Yes), as a player does it: the request travels the client's own link."""
    for _ in range(3):
        api.set_input_state(keys=["Back"], mode="enqueue")
        deadline = time.time() + 4
        while time.time() < deadline:
            boxes = [
                b for b in api.list_screens() if "MessageBox" in str(b.get("type"))
            ]
            if boxes:
                api.control_click(text="Yes", screen=boxes[-1]["index"])
                return time.monotonic()
            time.sleep(0.2)
    raise RuntimeError("no suicide confirmation")


#: How long the retiring node keeps simulating its unit after placement asked it to unload.
PARK_SECONDS = 120
#: The session is on the receiver, and a picked station gives a body, within this long.
SWITCH_SECONDS = 30
BODY_SECONDS = 30
#: P2-RETIRE-CLICKED-HERE: the grant of the station to the source is withdrawn before the receiver gets one.
GRANT_SECONDS = 15
STATION = "retire-station"


class Respawner:
    """Samples the client, its session and the retiring node twice a second, and picks the station as a player does.

    ``times`` holds the seconds since the retire began: moved (the session is on another node), clicked (the first
    choice), hung (a sample in which the made choice still blocked the screen, the last one), again (the screen took a
    choice again after that), reclicked and body.
    """

    def __init__(
        self, bench, source: str, backend: str, unit: int, station: int, row: str
    ):
        self.bench, self.source, self.backend, self.unit, self.row = (
            bench,
            source,
            backend,
            unit,
            row,
        )
        self.station = station
        self.api = bench.apis[CLIENT_ID]
        self.began = time.monotonic()
        self.times: dict[str, float] = {}
        self.held: dict = {}
        self.samples: list[dict] = []
        self.selected = 0.0

    def now(self) -> float:
        return time.monotonic() - self.began

    def _pick(self, screen: int, state: dict) -> None:
        """Selects the station's row, then presses Respawn once the screen offers it."""
        if state.get("respawnButtonEnabled") is not True or not self.selected:
            if time.monotonic() - self.selected > 3:
                self.selected = time.monotonic()
                _try(self.api.control_click, text=self.row, screen=screen)
            return
        _try(self.api.control_click, text="Respawn", screen=screen)
        if (_try(self.api.get_respawn_state) or {}).get("respawning") is True:
            self.times.setdefault("clicked", self.now())
            if "again" in self.times:
                self.times.setdefault("reclicked", self.now())
            self.selected = 0.0

    def step(self, pick: bool) -> None:
        session = _session(self.bench) or {}
        if (
            "moved" not in self.times
            and session.get("worldReady")
            and session.get("backend") not in (None, self.backend)
        ):
            self.times["moved"] = self.now()
            self.held = {
                "row": unit_row(self.bench, self.unit),
                "role": (self.bench.node_units(self.source).get(self.unit) or {}).get(
                    "role"
                ),
            }
        screens = _try(self.api.list_screens)
        screen = (
            next(
                (s["index"] for s in screens if s.get("type") == "MyGuiScreenMedicals"),
                None,
            )
            if isinstance(screens, list)
            else None
        )
        state = (_try(self.api.get_respawn_state) or {}) if screen is not None else {}
        body = body_row(self.bench)
        self.samples.append(
            {
                "t": round(self.now(), 1),
                "backend": session.get("backend"),
                "screen": screen,
                "respawning": state.get("respawning"),
                "button": state.get("respawnButtonEnabled"),
                "rows": state.get("rowsCount"),
                "body": body.get("Character"),
                "dead": body.get("Dead"),
                "node": body.get("Node"),
                "station": (unit_row(self.bench, self.station).get("Owner") or {}).get(
                    "Node"
                ),
            }
        )
        if screen is None:
            # Asked only without the respawn screen: a client without a character answers after a minute.
            if (
                isinstance(screens, list)
                and "clicked" in self.times
                and body.get("Dead") is False
                and self.bench.living_character(CLIENT_ID) is not None
            ):
                self.times.setdefault("body", self.now())
            return
        if state.get("respawning") is True:
            self.times["hung"] = self.now()
        elif state.get("respawning") is False:
            if "clicked" in self.times:
                self.times.setdefault("again", self.now())
            if pick:
                self._pick(screen, state)

    def until(self, done, seconds: float, pick: bool = True) -> bool:
        end = time.monotonic() + seconds
        while not done():
            if time.monotonic() > end:
                return False
            self.step(pick)
            time.sleep(0.5)
        return True


def _retire_holding(bench, variant: str) -> None:
    bench.start_cluster()
    # The stations stay loaded without a player near them.
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    bench.launch_client(CLIENT_ID)
    bench.attach_api(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    before = _poll(
        lambda: (
            lambda s: s if s and s.get("worldReady") and s.get("backend") else None
        )(_session(bench)),
        120,
    )
    _require(bench, "SETUP: the client is world-ready on a node", before is not None)
    source = _node_by_backend(bench, before["backend"])
    others = [
        str(_field(r, "node"))
        for r in _field(bench.cluster.get("/registry/status"), "nodes") or []
        if _field(r, "serving")
        and not _field(r, "spare")
        and str(_field(r, "node")).startswith("node-")
        and _field(r, "node") != source
    ]
    _require(
        bench,
        "SETUP: the client's node and another serving one are known",
        bool(source and others),
        json.dumps([source, others]),
    )
    # The unit that holds the retiring node, far from the player, and the station the player picks, on another node.
    unit = bench.cluster.node(
        source, "/shadow-test-spawn?x=20000&y=0&z=0&owner=0", "POST"
    )["grid"]
    make_unit(bench, unit, source)
    # For CLICKED it stands near the player's body and is pinned away: the screen offers its ghost on the source, and the
    # pick stays pending. An unpinned station this small is with the source in a second, and the player alive.
    place = "x=0&y=500&z=0" if variant == "clicked" else "x=0&y=0&z=60000"
    spawned = bench.cluster.node(
        others[0], f"/shadow-test-spawn?{place}&owner=0&medbay=1&name={STATION}", "POST"
    )
    make_unit(bench, spawned["grid"], others[0])
    if variant == "clicked":
        bench.cluster.post(
            f"/registry/units/pin?unit={spawned['grid']}&node={others[0]}"
        )
    point = _poll(
        lambda: next(
            (
                p
                for p in _points(bench, "wa-1").get("points") or []
                if p.get("RespawnEntityId") == spawned["medbay"] and p.get("Working")
            ),
            None,
        ),
        60,
    )
    _require(
        bench, "SETUP: the World Authority lists the station's room", point is not None
    )
    _require(
        bench,
        f"SETUP: {source} simulates the unit",
        _poll(
            lambda: (bench.node_units(source).get(unit) or {}).get("role") == "sim", 30
        )
        is not None,
    )
    station = spawned["grid"]
    # The source acks the station's flip too late, so the station stays granted to it and never arrives.
    fault(
        bench,
        source,
        parkDelayMs=PARK_SECONDS * 1000,
        ackDelayMs=5000 if variant == "clicked-here" else 0,
    )
    # Past the settle time of a new session, in which the Gateway moves none.
    time.sleep(12)
    player = Respawner(bench, source, before["backend"], unit, station, point["Name"])
    if variant != "killed":
        _kill(bench, source)
        # Past the death countdown.
        time.sleep(10)
    if variant == "selected":
        # The player looks at the station's preview and has not pressed Respawn yet.
        def previewed():
            player.step(pick=False)
            if player.samples[-1]["screen"] is None:
                return False
            if time.monotonic() - player.selected > 10:
                player.selected = time.monotonic()
                _try(
                    player.api.control_click,
                    text=player.row,
                    screen=player.samples[-1]["screen"],
                )
                return False
            return (
                time.monotonic() - player.selected > 5
                and player.samples[-1]["button"] is True
            )

        _require(
            bench,
            "SETUP: the screen previews the selected station",
            _poll(previewed, 60, 0.5) is not None,
        )
        player.samples.clear()
    clicked_first = variant.startswith("clicked")
    if clicked_first:
        _require(
            bench,
            "SETUP: the player picked the station",
            player.until(lambda: "clicked" in player.times, 60),
        )
        player.began, clicked = time.monotonic(), player.began + player.times["clicked"]
        if variant == "clicked-here":
            _require(
                bench,
                "SETUP: the station is granted to the source and the player waits for it",
                _poll(lambda: unit_row(bench, station).get("Grant"), 30, 0.2)
                is not None
                and body_row(bench).get("Dead") is True,
                json.dumps(unit_row(bench, station))[:300],
            )
            player.began = time.monotonic()
        player.times = {"clicked": clicked - player.began}
    recycled = bench.cluster.nodes_stop(
        "recycle", source, reason=f"SE-2947: a dead player ({variant})"
    )
    bench.record("recycle", {"node": source, "answer": recycled})
    drains = _poll(
        lambda: _lines(
            bench, "gateway", rf"Node control: {source} @.* drains \(recycle"
        ),
        60,
        0.1,
    )
    _require(bench, "SETUP: the node retires", drains is not None)
    if variant == "clicked":
        bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
    if not clicked_first:
        player.began = time.monotonic()
    if variant == "killed":
        killed = _try(
            bench.cluster.node,
            source,
            f"/respawn-test-kill?userId={CLIENT_ID}",
            method="POST",
        )
        after = player.now()
        bench.record("kill", {"seconds": after, "answer": killed})
        _require(
            bench,
            "SETUP: the player died on the node within a second after the retire began",
            killed.get("killed") is True and after <= 1,
            f"{after:.2f} s, {json.dumps(killed)}",
        )
    if variant in ("dead", "selected"):
        # The player looks at the respawn screen until the session moved.
        player.until(lambda: "moved" in player.times, SWITCH_SECONDS, pick=False)
    if variant == "selected" and not player.until(
        lambda: "clicked" in player.times, BODY_SECONDS
    ):
        # What a player tries next: another row, then the station again.
        bench.check(
            "the screen takes the station that was selected before the switch",
            False,
            f"{BODY_SECONDS} s",
        )
        screen = player.samples[-1]["screen"]
        table = next(
            (
                c["name"]
                for c in _try(player.api.get_controls, screen, depth=10) or []
                if isinstance(c, dict)
                and c.get("type") == "MyGuiControlTable"
                and c.get("properties", {}).get("rowsCount", 0) > 0
            ),
            None,
        )
        for row in range(3):
            _try(player.api.control_set, table, row, screen=screen)
            time.sleep(1)
        player.times["reselected"] = player.now()
        player.selected = 0.0
    player.until(
        lambda: "body" in player.times and "moved" in player.times, PARK_SECONDS + 120
    )
    times, after = player.times, _session(bench) or {}
    bench.record(
        "respawn",
        {
            "times": times,
            "held": player.held,
            "session": after,
            "samples": player.samples,
        },
    )
    seconds = json.dumps({k: round(v, 1) for k, v in times.items()})
    print(f"  {variant}: seconds since the retire began: {seconds}")
    bench.check(
        f"the session is on the receiver within {SWITCH_SECONDS} s",
        times.get("moved", 999) <= SWITCH_SECONDS,
        seconds,
    )
    # parkDelayMs holds the unit's grids after its role changed to parked.
    bench.check(
        "the retiring node still held its unit then",
        player.held.get("role") in ("sim", "parked")
        and (player.held.get("row") or {}).get("Offline") is False
        and ((player.held.get("row") or {}).get("Owner") or {}).get("Node") == source,
        json.dumps(player.held)[:300],
    )
    patience = BODY_SECONDS + (GRANT_SECONDS if variant == "clicked-here" else 0)
    bench.check(
        f"the player has a body within {patience} s after the pick",
        "body" in times and times["body"] - times["clicked"] <= patience,
        seconds,
    )
    if clicked_first:
        bench.check(
            "the player did not have to pick again", "again" not in times, seconds
        )
        left = _lines(bench, source, r"respawn pending leaves with its client")
        receiver = _node_by_backend(bench, after.get("backend", ""))
        came = (
            _lines(bench, receiver, r"respawn pending .*came with its client")
            if receiver
            else []
        )
        bench.check(
            "the pick left the source with its client and came with it to the receiver",
            bool(left and came),
            json.dumps({"left": left[-1:], "came": came[-1:]})[:500],
        )
    row = unit_row(bench, station)
    bench.check(
        "the picked station is on the session's node",
        not row.get("Offline")
        and (row.get("Owner") or {}).get("Node")
        == _node_by_backend(bench, after.get("backend", "")),
        json.dumps(row)[:300],
    )
    body = body_row(bench)
    bench.check(
        "the body is alive on the session's node, and the client has it",
        body.get("Dead") is False
        and body.get("Node") == _node_by_backend(bench, after.get("backend", ""))
        and bench.living_character(CLIENT_ID) is not None,
        json.dumps(body),
    )
    bench.check(
        "the client kept its session",
        after.get("connectedAt") == before.get("connectedAt"),
        json.dumps(after)[:300],
    )
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    view = _try(
        bench.cluster.nodes_wait,
        lambda v: not any(n.get("node") == source for n in v.get("nodes") or []),
        300,
    )
    bench.check(
        "the node closed afterwards",
        isinstance(view, dict) and "error" not in view,
        json.dumps(view)[:300],
    )
    bench.exercised(
        route=f"dead client on {source} ({variant}), which retires with a unit -> "
        f"{_node_by_backend(bench, after.get('backend', ''))} -> respawn at {STATION}"
    )


def p2_retire_dead(bench) -> None:
    """Dead on the respawn screen before the node retires; the player picks a station once the session moved."""
    _retire_holding(bench, "dead")


def p2_retire_killed(bench) -> None:
    """Killed within a second after the retire began; the player picks a station as soon as the screen offers it."""
    _retire_holding(bench, "killed")


def p2_retire_clicked(bench) -> None:
    """The player picked a station just before the retire began, so the choice is under way when the session moves."""
    _retire_holding(bench, "clicked")


def p2_retire_clicked_here(bench) -> None:
    """As P2-RETIRE-CLICKED, but the station is already granted to the source when it retires."""
    _retire_holding(bench, "clicked-here")


#: P2-RETIRE-RISING: how long before the recycle request the player presses Respawn, one retire each. The unload of the
#: station and the player's new body on it then fall into the same second.
RISE_LEADS = (0.5, 0.2, 0.0, 0.8)
#: How long the player may not see the station it stands on: a flip takes a second or two.
STATION_GAP_SECONDS = 3


def _node_of_session(bench) -> str:
    return _node_by_backend(bench, (_session(bench) or {}).get("backend") or "")


def p2_retire_rising(bench) -> None:
    """The player comes alive on a station in the second in which its node retires and the station is asked to unload."""
    bench.start_cluster()
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    bench.launch_client(CLIENT_ID)
    bench.attach_api(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    api = bench.apis[CLIENT_ID]
    _require(
        bench,
        "SETUP: the client is world-ready",
        _poll(lambda: (_session(bench) or {}).get("worldReady"), 120) is not None,
    )
    connected = (_session(bench) or {}).get("connectedAt")
    source = _node_of_session(bench)
    spawned = bench.cluster.node(
        source,
        f"/shadow-test-spawn?x=0&y=0&z=60000&owner=0&medbay=1&name={STATION}",
        "POST",
    )
    station = spawned["grid"]
    make_unit(bench, station, source)
    point = _poll(
        lambda: next(
            (
                p
                for p in _points(bench, "wa-1").get("points") or []
                if p.get("RespawnEntityId") == spawned["medbay"] and p.get("Working")
            ),
            None,
        ),
        60,
    )
    _require(
        bench, "SETUP: the World Authority lists the station's room", point is not None
    )
    time.sleep(12)
    for number, lead in enumerate(RISE_LEADS, 1):
        source = _node_of_session(bench)
        _require(
            bench,
            f"{number}: SETUP: the station is on the player's node {source}",
            _poll(
                lambda: (unit_row(bench, station).get("Owner") or {}).get("Node")
                == source,
                60,
            )
            is not None,
        )
        _kill(bench, source)
        time.sleep(10)
        state: dict = {}

        def offered():
            screen = next(
                (
                    s["index"]
                    for s in api.list_screens()
                    if s.get("type") == "MyGuiScreenMedicals"
                ),
                None,
            )
            if screen is None:
                return None
            api.control_click(text=point["Name"], screen=screen)
            time.sleep(2)
            state.update(screen=screen, respawn=api.get_respawn_state())
            return state["respawn"].get("respawnButtonEnabled") is True

        _require(
            bench,
            f"{number}: SETUP: the screen offers the station",
            _poll(offered, 60) is not None,
            json.dumps(state)[:300],
        )
        api.control_click(text="Respawn", screen=state["screen"])
        time.sleep(lead)
        bench.cluster.nodes_stop(
            "recycle",
            source,
            reason=f"SE-2947: a player comes alive meanwhile ({lead} s)",
        )
        began = time.monotonic()
        samples = []
        while time.monotonic() - began < 60:
            grids = _try(api.list_grids)
            body = body_row(bench)
            row = unit_row(bench, station)
            samples.append(
                {
                    "t": round(time.monotonic() - began, 1),
                    "seen": isinstance(grids, list)
                    and any(g.get("entityId") == station for g in grids),
                    "body": body.get("Character"),
                    "dead": body.get("Dead"),
                    "node": body.get("Node"),
                    "aboard": body.get("Carrier"),
                    "owner": (row.get("Owner") or {}).get("Node"),
                    "offline": row.get("Offline"),
                    "unload": row.get("Unload"),
                    "grant": row.get("Grant"),
                    "session": _node_of_session(bench),
                    "role": (bench.node_units(source).get(station) or {}).get("role"),
                }
            )
            time.sleep(0.3)
        gap, last = 0.0, None
        for sample in samples:
            if sample["seen"]:
                last = None
            elif last is None:
                last = sample["t"]
            else:
                gap = max(gap, sample["t"] - last)
        character = _try(api.get_character)
        parked = _lines(bench, source, rf"unit {station} parked for unload")
        asked = _lines(bench, "gateway", rf"unit {station} unloaded .*{source} retires")
        bench.record(
            f"rising-{number}",
            {
                "lead": lead,
                "source": source,
                "samples": samples,
                "character": character,
                "parked": parked,
                "asked": asked,
            },
        )
        print(
            f"  {number}: lead {lead} s, asked to unload {bool(asked)}, parked {bool(parked)}, station unseen {gap:.1f} s, "
            f"on {samples[-1]['session']} after "
            f"{next((s['t'] for s in samples if s['session'] not in ('', source)), None)} s"
        )
        bench.check(
            f"{number}: the player is alive aboard the station on another node",
            samples[-1]["dead"] is False
            and samples[-1]["aboard"] == station
            and samples[-1]["session"] == samples[-1]["owner"] != source,
            json.dumps(samples[-1]),
        )
        bench.check(
            f"{number}: the client sees the station all the time but {STATION_GAP_SECONDS} s",
            gap <= STATION_GAP_SECONDS,
            f"{gap:.1f} s",
        )
        bench.check(
            f"{number}: the client kept its session",
            (_session(bench) or {}).get("connectedAt") == connected,
        )
        _require(
            bench,
            f"{number}: the node closed and a spare is warm again",
            isinstance(
                _try(
                    bench.cluster.nodes_wait,
                    lambda v: not any(
                        n.get("node") == source for n in v.get("nodes") or []
                    )
                    and all(
                        ((h.get("spares") or {}).get("actual") or 0) >= 1
                        for h in v.get("hosts") or []
                    ),
                    420,
                ),
                dict,
            ),
        )
    bench.exercised(
        route=f"{len(RISE_LEADS)} retires of the node of a player who comes alive on its station"
    )


def p2_retire_selected(bench) -> None:
    """The player looks at the station's preview when the node retires, and presses Respawn once the session moved."""
    _retire_holding(bench, "selected")


#: P2-RETIRE-SHIP and P2-POD-SHIP: a round of the source's network thread takes this long while the client leaves, so the
#: removals of the client's view wait in the queue. CLUSTER_TEST_NETWORK_MS=0 leaves the thread alone.
NETWORK_MS = int(os.environ.get("CLUSTER_TEST_NETWORK_MS", "200"))
#: How long the retiring node keeps the ship.
SHIP_PARK_SECONDS = 15
#: "P2P packet not sent" lines of any detach, whose client is gone: its leave messages.
LEAVE_PACKETS = 3


def _seconds(line: str) -> float:
    hours, minutes, seconds = re.search(r" (\d+):(\d+):([\d.]+)", line).groups()
    return int(hours) * 3600 + int(minutes) * 60 + float(seconds)


def _detach(bench, source: str) -> dict:
    """The client's first detach from SOURCE: the grids and other roots it had to drop, and the packets the node could not
    send within 10 ms and within a second after it. ``detaches`` above 1: the client was on SOURCE again meanwhile.
    """
    lines = _lines(
        bench, source, rf"client_view_prune client={CLIENT_ID} |P2P packet not sent"
    )
    detaches = [
        i
        for i, line in enumerate(lines)
        if "client_view_prune" in line and " - Thread" in line
    ]
    if not detaches:
        return {}
    first = detaches[0]
    began = _seconds(lines[first])
    late = [_seconds(line) - began for line in lines[first + 1 :] if "not sent" in line]
    return {
        "detaches": len(detaches),
        "roots": int(re.search(r"destroyedRoots=(\d+)", lines[first])[1]),
        "unsent10ms": sum(t <= 0.01 for t in late),
        "unsent1s": sum(t <= 1 for t in late),
    }


def _client_marks(bench) -> dict:
    """What the client logs about blocks without a link to the server."""
    text = "\n".join(
        p.read_text(errors="replace")
        for p in bench.clients[CLIENT_ID].user_data.glob("SpaceEngineers_*.log")
    )
    return {
        "notRecognized": text.count("not recognized by replication"),
        "alreadyExists": text.count("Replicated object already exists"),
    }


def _near(bench, position: list) -> dict:
    """The ship's cockpit as the client sees it, when the client is within 30 m of POSITION."""
    api = bench.apis[CLIENT_ID]
    blocks = _try(
        api.find_nearby_blocks, block_type="Cockpit", max_distance=40, limit=10
    )
    return (
        next(
            (
                b
                for b in blocks
                if sum((a - c) ** 2 for a, c in zip(b["worldPosition"], position)) < 25
            ),
            {},
        )
        if isinstance(blocks, list)
        else {}
    )


def _grid_position(api, grid: int) -> list | None:
    at = (_try(api.get_grid, grid) or {}).get("position")
    return [at[axis] for axis in "xyz"] if isinstance(at, dict) else at


def _sits(bench, node: str, cockpit: dict) -> tuple[bool, int]:
    """Puts the player beside the cockpit and uses it, from five sides, twice. Whether it sits, and the tries."""
    api = bench.apis[CLIENT_ID]
    seat = (
        _near(bench, cockpit["worldPosition"]).get("worldPosition")
        or cockpit["worldPosition"]
    )
    tries = 0
    for offset in [(0, 2, 0), (2, 0, 0), (0, 0, 2), (-2, 0, 0), (0, 0, -2)] * 2:
        # The route places by the grid's position; the cockpit's own is known from the client.
        base = _grid_position(api, cockpit["gridId"]) or seat
        x, y, z = (s - b + o for s, b, o in zip(seat, base, offset))
        _try(
            bench.cluster.node,
            node,
            f"/test-position?entity={body_row(bench).get('Character')}"
            f"&relativeTo={cockpit['gridId']}&x={x}&y={y}&z={z}",
            "POST",
        )
        time.sleep(1.5)
        tries += 1
        _try(api.character_look_at, *seat)
        _try(api.character_use)
        if _poll(lambda: (_character(api) or {}).get("state") == "sitting", 3, 0.2):
            return True, tries
    return False, tries


def _use_ship(bench, source: str, cockpit: dict, before: dict) -> None:
    """The player is back at the ship, now with another node: the client dropped the old copy, and the seat works."""
    node = _node_of_session(bench)
    _require(
        bench,
        "SETUP: the client sees the ship's cockpit again",
        _poll(lambda: _near(bench, cockpit["worldPosition"]), 90) is not None,
    )
    # The blocks' links follow the grid.
    time.sleep(8)
    detach = _detach(bench, source)
    sits, tries = _sits(bench, node, cockpit)
    player = _player(bench, node)
    marks = {k: v - before[k] for k, v in _client_marks(bench).items()}
    result = {
        "networkMs": NETWORK_MS,
        **detach,
        "seat works": sits,
        "tries": tries,
        **marks,
    }
    bench.record(
        "ship",
        {
            **result,
            "player": player,
            "unit": unit_row(bench, cockpit["gridId"]),
            "view": _try(
                bench.cluster.node,
                node,
                f"/client-view?client={CLIENT_ID}&entityId={cockpit['gridId']}",
            ),
        },
    )
    print(f"  ship: {json.dumps(result)}")
    bench.check(
        "the node sent the removals of the client's view before the client left",
        detach.get("roots", 0) > 0 and detach["unsent1s"] <= LEAVE_PACKETS,
        json.dumps(detach),
    )
    bench.check("the client sits in the ship's cockpit", sits, json.dumps(result))
    bench.check(
        "the player controls the ship on its node",
        player.get("controlled") == cockpit["entityId"],
        json.dumps(player),
    )
    bench.check(
        "the client knows every block it used",
        marks["notRecognized"] == 0,
        json.dumps(marks),
    )


def _ship(bench, source: str) -> dict:
    """The start ship, a unit of SOURCE; the player has sat in it and stands beside its cockpit."""
    api = bench.apis[CLIENT_ID]
    cockpit = _enter_nearest_cockpit(bench, api)
    make_unit(bench, cockpit["gridId"], source)
    api.character_use()
    _require(
        bench,
        "SETUP: the player stands up",
        _poll(lambda: (_character(api) or {}).get("state") not in (None, "sitting"), 15)
        is not None,
    )
    _require(
        bench,
        f"SETUP: the ship is on {source}",
        _poll(
            lambda: (unit_row(bench, cockpit["gridId"]).get("Owner") or {}).get("Node")
            == source,
            30,
        )
        is not None,
    )
    return cockpit


def p2_retire_ship(bench) -> None:
    """The player dies beside its ship, the node retires, the session leaves before the ship. The ship loads later on the
    receiver with the same ids beside the respawned player, who sits down in it."""
    bench.start_cluster()
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    before = _poll(
        lambda: (
            lambda s: s if s and s.get("worldReady") and s.get("backend") else None
        )(_session(bench)),
        120,
    )
    _require(bench, "SETUP: the client is world-ready on a node", before is not None)
    source = _node_by_backend(bench, before["backend"])
    other = next(
        str(_field(r, "node"))
        for r in _field(bench.cluster.get("/registry/status"), "nodes") or []
        if _field(r, "serving")
        and not _field(r, "spare")
        and str(_field(r, "node")).startswith("node-")
        and _field(r, "node") != source
    )
    cockpit = _ship(bench, source)
    spawned = bench.cluster.node(
        other,
        f"/shadow-test-spawn?x=0&y=0&z=60000&owner=0&medbay=1&name={STATION}",
        "POST",
    )
    station = spawned["grid"]
    make_unit(bench, station, other)
    point = _poll(
        lambda: next(
            (
                p
                for p in _points(bench, "wa-1").get("points") or []
                if p.get("RespawnEntityId") == spawned["medbay"] and p.get("Working")
            ),
            None,
        ),
        60,
    )
    _require(
        bench, "SETUP: the World Authority lists the station's room", point is not None
    )
    fault(bench, source, parkDelayMs=SHIP_PARK_SECONDS * 1000)
    time.sleep(12)
    _kill(bench, source)
    time.sleep(10)
    marks = _client_marks(bench)
    player = Respawner(
        bench, source, before["backend"], cockpit["gridId"], station, point["Name"]
    )
    bench.cluster.node(source, f"/test-network-load?ms={NETWORK_MS}", "POST")
    bench.cluster.nodes_stop(
        "recycle", source, reason="SE-2947: a player who died beside its ship"
    )
    _require(
        bench,
        "SETUP: the session is on the receiver",
        player.until(lambda: "moved" in player.times, 60, pick=False),
    )
    _try(bench.cluster.node, source, "/test-network-load?ms=0", "POST")
    grids = [
        g.get("entityId") for g in _try(api.list_grids) or [] if isinstance(g, dict)
    ]
    bench.record(
        "after-switch",
        {
            "times": player.times,
            "held": player.held,
            "clientHasShip": cockpit["gridId"] in grids,
            "grids": grids,
        },
    )
    print(
        f"  switched after {player.times['moved']:.1f} s, the client still has the ship: {cockpit['gridId'] in grids}"
    )
    _require(
        bench,
        "SETUP: the player respawns at the station",
        player.until(lambda: "body" in player.times, 60),
    )
    receiver = _node_of_session(bench)
    # Not earlier: next to a ship its old node still holds, the player goes back to that node.
    _require(
        bench,
        "SETUP: the ship is offline",
        _poll(
            lambda: unit_row(bench, cockpit["gridId"]).get("Offline") is True,
            SHIP_PARK_SECONDS + 60,
        )
        is not None,
        json.dumps(unit_row(bench, cockpit["gridId"]))[:300],
    )
    x, y, z = cockpit["worldPosition"]
    bench.cluster.node(
        receiver,
        f"/test-position?entity={body_row(bench)['Character']}&relativeTo={station}"
        f"&x={x}&y={y + 8}&z={z - 60000}",
        "POST",
    )
    _require(
        bench,
        "SETUP: the ship loads on the receiver",
        _poll(
            lambda: (
                lambda r: r.get("Offline") is False
                and (r.get("Owner") or {}).get("Node") == receiver
            )(unit_row(bench, cockpit["gridId"])),
            120,
        )
        is not None,
        json.dumps(unit_row(bench, cockpit["gridId"]))[:300],
    )
    _use_ship(bench, source, cockpit, marks)
    bench.check(
        "the client kept its session",
        (_session(bench) or {}).get("connectedAt") == before.get("connectedAt"),
    )
    bench.exercised(
        route=f"dead beside its ship on {source}, which retires -> {receiver} -> the ship loads there -> its seat"
    )


def p2_pod_ship(bench) -> None:
    """The player dies beside its ship and respawns in a Space Pod on another node, comes back and sits down in the ship."""
    bench.cluster.config.world_template = _pod_world(bench)
    api = _join(bench)
    source = _node_of_session(bench)
    cockpit = _ship(bench, source)
    target = bench.cluster.get("/registry/pod-placement").get("node")
    _require(
        bench,
        "SETUP: the pod goes to another node",
        target not in (None, source),
        json.dumps([source, target]),
    )
    known = {
        g.get("entityId") for g in _try(api.list_grids) or [] if isinstance(g, dict)
    }
    time.sleep(12)
    _kill(bench, source)
    time.sleep(10)
    marks = _client_marks(bench)
    screen = _medical_click(bench, api, "Space Pod")
    bench.cluster.node(source, f"/test-network-load?ms={NETWORK_MS}", "POST")
    api.control_click(text="Respawn", screen=screen)
    _require(
        bench,
        f"SETUP: the player is alive in a pod on {target}",
        _poll(
            lambda: (
                lambda b: b.get("Dead") is False
                and b.get("Node") == target
                and b.get("Carrier")
            )(body_row(bench)),
            90,
        )
        is not None,
        json.dumps(body_row(bench)),
    )
    _try(bench.cluster.node, source, "/test-network-load?ms=0", "POST")
    _require(
        bench,
        "SETUP: the client has its body",
        _poll(lambda: bench.living_character(CLIENT_ID), 60) is not None,
    )
    time.sleep(5)
    if (_character(api) or {}).get("state") == "sitting":
        api.character_use()
        _require(
            bench,
            "SETUP: the player left the pod's seat",
            _poll(
                lambda: (_character(api) or {}).get("state") not in (None, "sitting"),
                15,
            )
            is not None,
        )
    grids = [g for g in _try(api.list_grids) or [] if isinstance(g, dict)]
    bench.record("after-switch", {"known": sorted(known), "grids": grids})
    pod = body_row(bench).get("Carrier") or next(
        g["entityId"] for g in grids if g.get("entityId") not in known
    )
    at = _grid_position(api, pod)
    _require(
        bench, "SETUP: the client sees its pod", at is not None, json.dumps(grids)[:300]
    )
    x, y, z = (a - b for a, b in zip(cockpit["worldPosition"], at))
    bench.cluster.node(
        target,
        f"/test-position?entity={body_row(bench)['Character']}&relativeTo={pod}&x={x}&y={y + 8}&z={z}",
        "POST",
    )
    _use_ship(bench, source, cockpit, marks)
    bench.exercised(
        route=f"dead beside its ship on {source} -> Space Pod on {target} -> back at the ship -> its seat"
    )


for _scenario in (
    p2_retire_ship,
    p2_retire_rising,
    p2_retire_selected,
    p2_retire_dead,
    p2_retire_killed,
    p2_retire_clicked,
    p2_retire_clicked_here,
):
    _scenario.node_control = True
    _scenario.spare_nodes = 1
p2_retire_bodyless.node_control = True
p2_retire_bodyless.spare_nodes = 1

SCENARIOS_BODYLESS = {
    "P2-RETIRE-BODYLESS": (
        p2_retire_bodyless,
        "SE-1876: a node recycled under a dead, relogged client never force-reconnects it",
        "3",
    ),
    "P2-RETIRE-DEAD": (
        p2_retire_dead,
        "SE-2947: a dead client leaves a node that retires with a unit still on it, and respawns",
        "3",
    ),
    "P2-RETIRE-KILLED": (
        p2_retire_killed,
        "SE-2947: the same for a client killed just after the retire began",
        "3",
    ),
    "P2-RETIRE-CLICKED": (
        p2_retire_clicked,
        "SE-2947: the same for a client who picked a station just before",
        "3",
    ),
    "P2-RETIRE-CLICKED-HERE": (
        p2_retire_clicked_here,
        "SE-2947: the same when the picked station is already granted to the retiring node",
        "3",
    ),
    "P2-RETIRE-RISING": (
        p2_retire_rising,
        "SE-2947: a player comes alive on a station in the second in which its node retires",
        "3",
    ),
    "P2-RETIRE-SELECTED": (
        p2_retire_selected,
        "SE-2947: as P2-RETIRE-DEAD for a client who looks at the station's preview meanwhile",
        "3",
    ),
    "P2-RETIRE-SHIP": (
        p2_retire_ship,
        "SE-2947: a dead client leaves a retiring node before its ship, and can use the ship on the next node",
        "3",
    ),
    "P2-POD-SHIP": (
        p2_pod_ship,
        "SE-2947: a client who respawned in a pod on another node can use the ship it died beside",
        "3",
    ),
}
