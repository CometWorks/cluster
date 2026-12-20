"""SE-1876: a handover of the partition that holds a dead player's home, while the player waits on the respawn screen.

The player has no character, so the target node had no player to adopt the client into and refused it ("Target player
is not ready"); the source could not take the client back either, so the Gateway ended its session with
``handover-abort-source-readopt-failed``. On octahedron 2026-11-22 07:08Z a scale-in drain did that to a player who had
died, relogged and was still choosing a medbay, and the forced reconnect put him back on the node being retired.

* ``P2-HND-BODYLESS`` - node-1, node-2 and the WA. The client spawns on node-1 and is killed. Its partition is handed
  to node-2 while the dead client stays connected, then the client relogs (the Gateway routes it to its home
  partition, now on node-2) and the partition is handed back to node-1. Each move commits, the client keeps its
  session and its respawn screen, the adopting node has its (dead) player, and the client finally respawns.

* ``P2-RETIRE-BODYLESS`` - node control on, two serving nodes and a hot spare. The client spawns, is killed and
  relogs, then its node is recycled. The drain moves the client's home partition off the node; the client is never
  force-reconnected, ends on another node, respawns there, and the recycle ends.

* ``P2-HND-DIES-MOVING`` / ``P2-HND-DIES-ROLLBACK`` - SE-2250: the player dies and its partition moves inside the 5 s
  the dead body counts down before the game tells the client it is dead. The first handover commits; in the second
  the target's game thread is stalled, so its import times out and the handover rolls back to the source. The client
  gets exactly one medical screen, within 30 s of the death, on the node it ends on, and respawns.

No timers to shorten: the moves are requested directly, and the recycled node drains in seconds.
"""

from __future__ import annotations

import json
import threading
import time

from scenarios_core import (
    CLIENT_ID,
    HANDOVER_TIMEOUT,
    _client_partition,
    _handover_url,
    _join,
    _lines,
    _nodes,
    _partitions,
)
from scenarios_retire_loading import _node_by_backend
from scenarios_wa_ops import _owned_by, _poll, _require, _session, _try

#: The relogged client's process key: a fresh data directory, as the rejoin lane does.
RELOG = "relog"


def _player(bench, node_id: str) -> dict:
    """The node's player for the client: attached, dead, character (the test plugin's respawn route)."""
    return (
        _try(bench.cluster.node, node_id, f"/respawn-test-player?userId={CLIENT_ID}")
        or {}
    )


def _routed(bench) -> int | None:
    """The partition the Gateway routes the client to (its placement, else its character home)."""
    route = _try(bench.cluster.get, f"/registry/client-routes?client={CLIENT_ID}")
    return route.get("Partition") if isinstance(route, dict) else None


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


def _move(bench, partition: int, source: str, target: str, leg: str) -> None:
    before = _session(bench) or {}
    forced_before = len(_forced(bench))
    answer = _try(
        bench.cluster.post,
        _handover_url(bench, partition, source=source, target=target, client=CLIENT_ID),
        timeout=300,
    )
    backend = _nodes(bench)[target].backend
    after = _poll(
        lambda: (
            lambda s: (
                s if s and s.get("worldReady") and s.get("backend") == backend else None
            )
        )(_session(bench)),
        HANDOVER_TIMEOUT,
    )
    player = _player(bench, target)
    forced = _forced(bench)[forced_before:]
    bench.record(
        f"{leg}-handover",
        {"answer": answer, "before": before, "after": after, "player": player},
    )
    bench.check(
        f"{leg}: the handover of {partition} {source} -> {target} committed",
        _owned_by(bench, partition, target),
        json.dumps(answer)[:400],
    )
    bench.check(
        f"{leg}: the client moved to {target} with its session",
        after is not None and after.get("connectedAt") == before.get("connectedAt"),
        json.dumps(_session(bench))[:300],
    )
    bench.check(
        f"{leg}: {target} has the client's player, still dead",
        player.get("attached") is True and player.get("dead") is True,
        json.dumps(player),
    )
    bench.check(f"{leg}: the client is still on the respawn screen", _medicals(bench))
    bench.check(
        f"{leg}: the Gateway did not end the client's session",
        not forced,
        json.dumps(forced)[:600],
    )


def p2_hnd_bodyless(bench) -> None:
    """A dead client on the respawn screen moves with its partition, twice, and then respawns."""
    _join(bench)
    _require(
        bench,
        "SETUP: the client's partition is on node-1",
        _client_partition(_partitions(bench, "node-1")) is not None,
    )
    _kill(bench, "node-1")
    # A dead body is in no partition, so no node reports the client; the Gateway still routes it to its partition.
    partition = _routed(bench)
    _require(
        bench,
        "SETUP: the Gateway routes the dead client to a partition",
        partition is not None,
    )
    _move(bench, partition, "node-1", "node-2", "dead")
    _relog(bench)
    landed = _node_by_backend(bench, (_session(bench) or {}).get("backend", ""))
    _require(
        bench,
        "SETUP: the relogged client was routed to its home partition on node-2",
        landed == "node-2",
        landed,
    )
    _require(
        bench,
        "SETUP: its route still names the moved partition",
        _routed(bench) == partition,
        str(_routed(bench)),
    )
    _move(bench, partition, "node-2", "node-1", "relogged")
    respawned = _try(bench.wait_spawned, CLIENT_ID)
    bench.check(
        "the client respawns",
        isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
        json.dumps(respawned)[:300],
    )
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    bench.exercised(
        route="dead on node-1 -> node-2 -> relog -> node-1 -> respawn",
        partition=partition,
    )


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
                bench, "gateway", r"Handover of partition \d+ carries|state=adopted"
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


def _medical_count(bench) -> int:
    screens = _try(bench.apis[CLIENT_ID].list_screens)
    return (
        sum(1 for s in screens if s.get("type") == "MyGuiScreenMedicals")
        if isinstance(screens, list)
        else 0
    )


def _client_node(bench) -> tuple[str, int] | tuple[None, None]:
    for node_id in ("node-1", "node-2"):
        partition = _client_partition(_partitions(bench, node_id))
        if partition is not None:
            return node_id, partition
    return None, None


# SE-2512: how long the target's game thread is stopped before the death in the rolled-back leg.
STALL_LEAD_S = 2.0


def _dies_then_moves(bench, leg: str, stop_target: bool) -> None:
    source, partition = _client_node(bench)
    _require(
        bench,
        f"{leg}: SETUP: the living client is on a node's partition",
        source is not None,
    )
    target = "node-2" if source == "node-1" else "node-1"
    finished_before = len(_lines(bench, source, r"finished a pending death"))
    if stop_target:
        # The target's game thread stops while its control endpoint keeps answering: the handover captures at once and
        # its import times out (10 s), so it rolls back to the source as 0.3.48 case 2/eu did. SE-2512: the stall starts
        # STALL_LEAD_S before the death, so an automatic pass (one a second) is already waiting on the target's partition
        # report when the forced handover asks for the rotation. 0.3.66/0.3.67 hit that by chance (rotation_wait
        # source=forced ms=9851/9844); this makes it the rule, and the capture must still come inside the 5 s.
        _try(bench.cluster.node, target, "/game-thread-stall?ms=22000")
        time.sleep(STALL_LEAD_S)
    killed = _try(
        bench.cluster.node,
        source,
        f"/respawn-test-kill?userId={CLIENT_ID}",
        method="POST",
    )
    died = time.monotonic()
    _require(
        bench,
        f"{leg}: SETUP: {source} killed the client's character",
        killed.get("killed") is True,
        json.dumps(killed),
    )
    answer = _try(
        bench.cluster.post,
        _handover_url(bench, partition, source=source, target=target, client=CLIENT_ID),
        timeout=120,
    )
    captured = _lines(bench, "gateway", rf"partition={partition} state=captured")
    moved = time.monotonic() - died
    ends_on = source if stop_target else target
    shown = _poll(
        lambda: _medical_count(bench) > 0 or None,
        max(1.0, 30 - (time.monotonic() - died)),
        0.5,
    )
    after = time.monotonic() - died
    session = _session(bench) or {}
    bench.record(
        f"{leg}-handover",
        {
            "answer": answer,
            "movedAfterS": moved,
            "shownAfterS": after,
            "session": session,
            "player": _player(bench, ends_on),
            "rotationWait": _lines(
                bench, "gateway", rf"rotation_wait source=forced partition={partition} "
            ),
        },
    )
    bench.check(
        f"{leg}: {source} captured the client inside the body's 5 s countdown and ended it there",
        bool(captured)
        and len(_lines(bench, source, r"finished a pending death")) > finished_before,
        f"{moved:.1f} s to the handover's answer",
    )
    if stop_target:
        bench.check(
            f"{leg}: the partition stayed on {source}",
            _owned_by(bench, partition, source),
            json.dumps(answer)[:400],
        )
    else:
        bench.check(
            f"{leg}: the handover {source} -> {target} committed",
            _owned_by(bench, partition, target),
            json.dumps(answer)[:400],
        )
    bench.check(
        f"{leg}: the client ends on {ends_on}",
        _node_by_backend(bench, session.get("backend", "")) == ends_on,
        json.dumps(session)[:300],
    )
    bench.check(
        f"{leg}: the medical screen opened within 30 s of the death",
        shown is not None,
        f"{after:.1f} s",
    )
    bench.check(
        f"{leg}: one medical screen, not two",
        _medical_count(bench) == 1,
        str(_medical_count(bench)),
    )
    respawned = _try(bench.wait_spawned, CLIENT_ID)
    bench.check(
        f"{leg}: the client respawns",
        isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
        json.dumps(respawned)[:300],
    )


def p2_hnd_dies_moving(bench) -> None:
    """SE-2250: a player who dies just before a committed handover gets the medical screen on the target."""
    _join(bench)
    _dies_then_moves(bench, "committed", stop_target=False)
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    bench.exercised(
        route="dies -> moves within 5 s -> medical screen on the target -> respawn"
    )


def p2_hnd_dies_rollback(bench) -> None:
    """SE-2250: a player who dies just before a handover that rolls back gets the medical screen on the source."""
    _join(bench)
    _dies_then_moves(bench, "rolled-back", stop_target=True)
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    bench.exercised(
        route="dies -> captured within 5 s -> import times out -> re-adopted -> medical screen -> respawn"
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


# SE-2341: the bench respawns the player in a medical room, about 1.5 m in front of a wall, so W alone moves a working
# character 1.55 m and then nothing (the old probe and its 1 m bar). The probe holds each direction in turn and asks
# the server whether the input reached the body; the body must also cover some distance over all of them.
PROBE_KEYS = ("W", "S", "A", "D", "Space")
MIN_TOTAL_MOVED_M = 2.0


def _distance(a: dict, b: dict) -> float:
    return (
        sum(
            (x - y) ** 2
            for x, y in zip(a.get("position", [0] * 3), b.get("position", [0] * 3))
        )
        ** 0.5
    )


def _acts(api, during=None) -> dict:
    """Whether the client drives its character: jetpack on (X), then each of PROBE_KEYS held 1.5 s. Per key the distance
    moved and, from ``during`` (called while the key is held), the server's census of the body: a moveIndicator that is
    not zero means the client's input reached the server and was applied to the body."""
    start = api.get_character()
    if not start.get("jetpack"):
        api.set_input_state(keys=["X"], mode="enqueue")
        time.sleep(1.5)
        start = api.get_character()
    keys = {}
    for key in PROBE_KEYS:
        before = api.get_character()
        api.set_input_state(keys=[key], mode="override")
        time.sleep(0.8)
        held = _try(during) if during else None
        time.sleep(0.7)
        api.clear_input_state()
        time.sleep(0.7)
        after = api.get_character()
        rows = [
            r
            for rows in ((held or {}).get("census") or {}).values()
            for r in rows
            if r.get("entityId") == after.get("entityId")
        ]
        keys[key] = {
            "movedMeters": round(_distance(after, before), 2),
            "moveIndicator": rows[0].get("moveIndicator") if rows else None,
            "whileHeld": held,
        }
    end = api.get_character()
    applied = [k for k, v in keys.items() if any(v["moveIndicator"] or [])]
    return {
        "movedMeters": round(sum(v["movedMeters"] for v in keys.values()), 2),
        "netMeters": round(_distance(end, start), 2),
        "inputApplied": applied,
        "jetpack": end.get("jetpack"),
        "entityId": end.get("entityId"),
        "state": end.get("state"),
        "keys": keys,
    }


def _control_snapshot(bench) -> dict:
    """SE-2341: which body the client steers (its own view, with the local physics) and what every node's character
    census says about the player's bodies (alive, control, physics), to tell a stuck body from a lost control.
    """
    api = bench.apis[CLIENT_ID]
    view = _try(api.get_view) or {}
    census = {}
    for node in bench.cluster.config.nodes:
        rows = (_try(bench.cluster.node, node.node_id, "/characters") or {}).get(
            "characters"
        ) or []
        rows = [r for r in rows if "7890" in json.dumps(r)]
        if rows:
            census[node.node_id] = rows
    return {"view": view, "census": census}


def _respawn_states(api, stop: threading.Event, out: list) -> None:
    """The client's respawn state each 0.5 s while the respawn loop runs, kept only when it changes."""
    keys = (
        "screenPresent",
        "identityPresent",
        "localPlayerId",
        "localHumanPlayer",
        "identityCount",
        "onlinePlayers",
        "localCharacter",
        "rowsCount",
        "respawnButtonEnabled",
        "respawning",
        "haveSelection",
    )
    started, last = time.monotonic(), None
    while not stop.is_set():
        try:
            state = api.get_respawn_state() or {}
            now = {k: state.get(k) for k in keys}
        except Exception as error:  # noqa: BLE001 - recorded, the loop goes on
            now = {"error": str(error)[:120]}
        if now != last:
            out.append({"t": round(time.monotonic() - started, 1), **now})
            last = now
        time.sleep(0.5)


def _respawn_and_act(bench, leg: str) -> float:
    stop, states = threading.Event(), []
    recorder = threading.Thread(
        target=_respawn_states, args=(bench.apis[CLIENT_ID], stop, states), daemon=True
    )
    recorder.start()
    try:
        respawned = _try(bench.wait_spawned, CLIENT_ID)
    finally:
        stop.set()
        recorder.join(5)
        bench.record(f"{leg}-respawn-states", {"states": states})
    bench.check(
        f"{leg}: the client respawns",
        isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
        json.dumps(respawned)[:300],
    )
    before = _control_snapshot(bench)
    probe = _acts(bench.apis[CLIENT_ID], lambda: _control_snapshot(bench))
    bench.record(f"{leg}-acts", {"before": before, "probe": probe})
    brief = {
        k: probe.get(k)
        for k in ("movedMeters", "netMeters", "inputApplied", "entityId", "state")
    }
    brief["perKey"] = {k: v["movedMeters"] for k, v in probe["keys"].items()}
    bench.check(
        f"{leg}: the respawned character moves under the client's input (the server applies every probe key,"
        f" > {MIN_TOTAL_MOVED_M:.0f} m over all)",
        len(probe["inputApplied"]) == len(PROBE_KEYS)
        and probe["movedMeters"] > MIN_TOTAL_MOVED_M,
        json.dumps(brief),
    )
    return probe["movedMeters"]


def p2_hnd_suicide_moving(bench) -> None:
    """SE-2199 D1 on one host: the player's own suicide, its partition moved 2 s later; the medical screen on the
    target, a respawn that works within the medical screen's normal time, and a character that moves.
    """
    _join(bench)
    source, partition = _client_node(bench)
    _require(
        bench, "SETUP: the living client is on a node's partition", source is not None
    )
    target = "node-2" if source == "node-1" else "node-1"
    died = _suicide(bench.apis[CLIENT_ID])
    time.sleep(2)
    answer = _try(
        bench.cluster.post,
        _handover_url(bench, partition, source=source, target=target, client=CLIENT_ID),
        timeout=120,
    )
    shown = _poll(
        lambda: _medical_count(bench) > 0 or None,
        max(1.0, 30 - (time.monotonic() - died)),
        0.5,
    )
    bench.record(
        "d1-handover", {"answer": answer, "shownAfterS": time.monotonic() - died}
    )
    bench.check(
        f"the handover {source} -> {target} committed",
        _owned_by(bench, partition, target),
        json.dumps(answer)[:400],
    )
    bench.check("the medical screen opened within 30 s of the death", shown is not None)
    started = time.monotonic()
    _respawn_and_act(bench, "d1")
    bench.check(
        "the respawn took under 30 s of clicking",
        time.monotonic() - started < 30 + 15,
        f"{time.monotonic() - started:.1f} s including the probes",
    )
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )


def p2_hnd_suicide_in_flight(bench) -> None:
    """SE-2199 D2 on one host: the player's suicide 1.2 s after the capture while the target's import is held ~5 s.
    The open switch holds the request until the commit, so the target kills the imported character; the respawned
    character must take the client's input."""
    _join(bench)
    source, partition = _client_node(bench)
    _require(
        bench, "SETUP: the living client is on a node's partition", source is not None
    )
    target = "node-2" if source == "node-1" else "node-1"
    captured_before = len(
        _lines(bench, "gateway", rf"partition={partition} state=captured")
    )
    result: dict = {}

    def handover():
        result["answer"] = _try(
            bench.cluster.post,
            _handover_url(
                bench, partition, source=source, target=target, client=CLIENT_ID
            ),
            timeout=120,
        )

    _try(bench.cluster.node, target, "/game-thread-stall?ms=5000")
    worker = threading.Thread(target=handover, daemon=True)
    worker.start()
    captured = _poll(
        lambda: len(_lines(bench, "gateway", rf"partition={partition} state=captured"))
        > captured_before
        or None,
        10,
        0.1,
    )
    _require(bench, "SETUP: the handover captured", captured is not None)
    time.sleep(1.2)
    died = _suicide(bench.apis[CLIENT_ID])
    worker.join(120)
    shown = _poll(
        lambda: _medical_count(bench) > 0 or None,
        max(1.0, 30 - (time.monotonic() - died)),
        0.5,
    )
    bench.record("d2-handover", {**result, "shownAfterS": time.monotonic() - died})
    bench.check(
        f"the handover {source} -> {target} committed",
        _owned_by(bench, partition, target),
        json.dumps(result)[:400],
    )
    bench.check("the medical screen opened within 30 s of the death", shown is not None)
    moved = _respawn_and_act(bench, "d2")
    bench.check(
        "the client was never force-reconnected",
        not _forced(bench),
        json.dumps(_forced(bench))[:600],
    )
    if moved <= MIN_TOTAL_MOVED_M:
        # SE-2341: what gets a stuck player out of it. Evidence only: a second death, no handover this time.
        _try(_suicide, bench.apis[CLIENT_ID])
        respawned = _try(bench.wait_spawned, CLIENT_ID)
        probe = (
            _acts(bench.apis[CLIENT_ID], lambda: _control_snapshot(bench))
            if respawned
            else None
        )
        bench.record(
            "d2-recovery-by-second-death",
            {"respawned": respawned is not None, "probe": probe},
        )


p2_retire_bodyless.node_control = True
p2_retire_bodyless.spare_nodes = 1

SCENARIOS_BODYLESS = {
    "P2-HND-BODYLESS": (
        p2_hnd_bodyless,
        "SE-1876: a dead client on the respawn screen moves with its partition and respawns",
        "3",
    ),
    "P2-HND-DIES-MOVING": (
        p2_hnd_dies_moving,
        "SE-2250: a player who dies just before a committed handover gets its medical screen",
        "3",
    ),
    "P2-HND-DIES-ROLLBACK": (
        p2_hnd_dies_rollback,
        "SE-2250: a player who dies just before a handover that rolls back gets its medical screen",
        "3",
    ),
    "P2-HND-SUICIDE-MOVING": (
        p2_hnd_suicide_moving,
        "SE-2199 D1: the player's suicide, its partition moved 2 s later; respawn and the new character moves",
        "3",
    ),
    "P2-HND-SUICIDE-IN-FLIGHT": (
        p2_hnd_suicide_in_flight,
        "SE-2199 D2: the player's suicide while the target's import is held; the respawned character moves",
        "3",
    ),
    "P2-RETIRE-BODYLESS": (
        p2_retire_bodyless,
        "SE-1876: a node recycled under a dead, relogged client never force-reconnects it",
        "3",
    ),
}
