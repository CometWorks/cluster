"""SE-1156: a player a node still lists as a member after their session ended can join again.

* ``P2-STALE-MEMBER`` - two legs on the node that served the client:

  1. takeover: the client leaves, the node is given the leaked member list entry (the test plugin's
     ``/stale-member-inject``), and the client's next join opens a new session there. The node clears the entry
     (``stale_member_cleared``) and the client spawns. Before the fix vanilla answered JOIN_RESULT AlreadyJoined,
     "User already connected to server", on every join until the node restarted.
  2. race: the leave runs on the game thread right before the client's queued CLIENT_CONNECTED
     (``/stale-member-race``), which is what the client's own relayed Disconnected message did live
     (octahedron-test node-0, 2026-11-06 04:11:33Z). The node drops that CLIENT_CONNECTED
     (``client_connected_dropped``) instead of listing the client with no session, and the next join spawns.

* ``P2-STALE-MEMBER-FIRST-LOGIN`` (SE-1444): a client's first login whose SessionRequest reaches the game thread
  after its CLIENT_CONNECTED (``/session-request-late``), which a 725 ms hitch did live while 14 bots joined at once.
  The listed member is the new login's own, so the node keeps it (``session_request_after_login``) and the client
  spawns. Before the fix the takeover ran the leave on it ("User left") and its OnNewPlayerRequest was never answered.

* ``P2-LOGIN-AGAIN`` and ``P2-LOGIN-AGAIN-HANDOVER`` (SE-3167): the leave of a client that sits in a ship never reaches
  the cluster, and the client logs in again on the connection that is still open (LoginAgainProbe). It plays again within
  150 s, in the same body, seat and ship, and there is no second body. In the second one its ship is changing its node
  when the login comes. Before the fix the node answered "Already joined"; over Steam that went on until the Gateway ended
  the silent session after 180 s. The clients here use Direct Transport, where the Gateway ends the connection and the
  client joins again by itself. In ``P2-REJOIN-HANDOVER`` the cluster hears of the leave, which comes during the change
  of the node. The Gateway's follow of the old session must not have the target adopt the new one: the target would
  take the ship and the body as sent already, and the player would stay without a character. Over Steam it opens the new session with that login: GatewayRs/gateway-rs/src/steam/tests.rs.

No timers: the legs wait only for the Gateway to time out the killed client (Direct Transport, 120 s).
"""

from __future__ import annotations

import json
import time
from pathlib import Path

import httpx

from bench import REMOTE_PASSWORD, REMOTE_USER
from scenarios_core import (
    CLIENT_ID,
    _character_rows,
    _enter_nearest_cockpit,
    _join,
    _lines,
    _nodes,
)
from scenarios_wa_ops import _poll, _require, _session, _try


def _node_of(bench) -> str:
    backend = (_session(bench) or {}).get("backend")
    return next(
        (name for name, node in _nodes(bench).items() if node.backend == backend), ""
    )


def _members(bench, node: str) -> list[int]:
    return bench.cluster.node(node, "/members")["members"]


def _leave(bench, label: str) -> None:
    bench.kill_client(label)
    gone = _poll(lambda: True if _session(bench) is None else None, 360, 5)
    _require(bench, f"SETUP: the Gateway session of {label} cleared", gone is not None)


def _rejoin(bench, label: str) -> bool:
    bench.start_client(CLIENT_ID, label=label)
    return (
        isinstance(_try(bench.wait_spawned, CLIENT_ID), dict)
        and bench.living_character(CLIENT_ID) is not None
    )


def p2_stale_member(bench) -> None:
    """A member left behind with no session is cleared by the next join, and the leave-before-login race leaves none."""
    _join(bench)
    bench.cluster.post(
        "/automatic/pause"
    )  # the character's partition stays on its node between the legs
    node = _node_of(bench)
    _require(
        bench,
        "SETUP: the client's serving node is known",
        bool(node),
        json.dumps(_session(bench))[:300],
    )

    # -- leg 1: takeover of the leaked entry --
    _leave(bench, CLIENT_ID)
    injected = bench.cluster.node(
        node, f"/stale-member-inject?client={CLIENT_ID}", method="POST"
    )
    _require(
        bench,
        "SETUP: the node lists the client with no session",
        CLIENT_ID in injected["members"],
        json.dumps(injected),
    )
    takeover = f"{CLIENT_ID}-takeover"
    spawned = _rejoin(bench, takeover)
    rejoined_on = _node_of(bench)
    cleared = _lines(bench, node, rf"stale_member_cleared client={CLIENT_ID}\b")
    bench.record(
        "takeover",
        {
            "node": node,
            "rejoinedOn": rejoined_on,
            "cleared": cleared,
            "alreadyJoined": _lines(bench, node, r"Already joined"),
            "members": _members(bench, node),
        },
    )
    bench.check("a client its node still listed joins again and spawns", spawned)
    bench.check(
        "the node cleared the stale member when the new session opened",
        bool(cleared),
        node,
    )
    bench.check(
        "the node lists the client exactly once",
        _members(bench, node).count(CLIENT_ID) == 1,
        json.dumps(_members(bench, node)),
    )

    # -- leg 2: the leave runs before the queued CLIENT_CONNECTED --
    _leave(bench, takeover)
    armed = bench.cluster.node(
        node, f"/stale-member-race?client={CLIENT_ID}", method="POST"
    )
    _require(
        bench,
        "SETUP: the leave-before-login race armed",
        armed.get("armed") == CLIENT_ID,
        json.dumps(armed),
    )
    raced = f"{CLIENT_ID}-race"
    bench.launch_client(CLIENT_ID, label=raced)
    fired = _poll(
        lambda: _lines(
            bench,
            node,
            rf"stale-member-race leave before CLIENT_CONNECTED client={CLIENT_ID}\b",
        )
        or None,
        420,
        2,
    )
    _require(bench, "SETUP: the race fired on the serving node", bool(fired))
    dropped = _poll(
        lambda: _lines(bench, node, rf"client_connected_dropped client={CLIENT_ID}\b")
        or None,
        30,
        1,
    )
    # The Gateway saw the node close the session; once it has, nothing else can add the member back.
    _poll(lambda: True if _session(bench) is None else None, 60, 1)
    members = _members(bench, node)
    bench.record(
        "race", {"node": node, "fired": fired, "dropped": dropped, "members": members}
    )
    bench.check(
        "the node dropped the CLIENT_CONNECTED of the session it had closed",
        bool(dropped),
    )
    bench.check(
        "the race left the client off the node's member list",
        CLIENT_ID not in members,
        json.dumps(members),
    )
    _leave(bench, raced)
    bench.check(
        "the client joins again after the race and spawns",
        _rejoin(bench, f"{CLIENT_ID}-after-race"),
    )
    bench.exercised(
        route=f"{node}: injected stale member -> takeover; leave before CLIENT_CONNECTED -> rejoin"
    )


def p2_stale_member_first_login(bench) -> None:
    """A first login whose CLIENT_CONNECTED runs before its SessionRequest keeps its member and spawns."""
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    for node in ("node-1", "node-2"):
        armed = bench.cluster.node(
            node, f"/session-request-late?client={CLIENT_ID}", method="POST"
        )
        _require(
            bench,
            f"SETUP: late SessionRequest armed on {node}",
            armed.get("armed") == CLIENT_ID,
            json.dumps(armed),
        )
    bench.start_client(CLIENT_ID)
    spawned = (
        isinstance(_try(bench.wait_spawned, CLIENT_ID), dict)
        and bench.living_character(CLIENT_ID) is not None
    )
    node = _node_of(bench)
    late = {
        name: _lines(
            bench,
            name,
            rf"session-request-late released after CLIENT_CONNECTED client={CLIENT_ID}\b",
        )
        for name in ("node-1", "node-2")
    }
    served = next((name for name, lines in late.items() if lines), node)
    kept = _lines(bench, served, rf"session_request_after_login client={CLIENT_ID}\b")
    cleared = _lines(bench, served, rf"stale_member_cleared client={CLIENT_ID}\b")
    members = _members(bench, served) if served else []
    # Before the fix the first connection got no world and the client gave up after 40 s; the headless Pulsar client
    # then reconnects on its own and spawns, sebot bots and players did not.
    connections = [
        line
        for name in ("node-1", "node-2")
        for line in _lines(
            bench, name, rf"Accepted client {CLIENT_ID} through cluster node link"
        )
    ]
    bench.record(
        "first-login",
        {
            "node": node,
            "served": served,
            "late": late,
            "kept": kept,
            "cleared": cleared,
            "userLeft": _lines(bench, served, r"User left"),
            "connections": connections,
            "members": members,
        },
    )
    _require(
        bench,
        "SETUP: the SessionRequest reached the game thread after CLIENT_CONNECTED",
        any(late.values()),
    )
    bench.check(
        "the node kept the member of the login whose SessionRequest came late",
        bool(kept),
        served,
    )
    bench.check(
        "no stale member was cleared on the first login",
        not cleared,
        "\n".join(cleared),
    )
    bench.check("the client spawned", spawned)
    bench.check(
        "the client spawned on its first connection",
        len(connections) == 1,
        "\n".join(connections),
    )
    bench.check(
        "the node lists the client exactly once",
        members.count(CLIENT_ID) == 1,
        json.dumps(members),
    )
    bench.exercised(
        route=f"{served}: CLIENT_CONNECTED before SessionRequest on a first login -> spawn"
    )


PROBE = Path(__file__).parent / "LoginAgainProbe/LoginAgainProbe.xml"
AGAIN_SECONDS = 150


def _character_now(bench) -> dict:
    """The client's own character. RemoteAPI waits a minute for one while the client has no world."""
    try:
        answer = httpx.get(
            f"{bench.clients[CLIENT_ID].url}/v1/character",
            auth=(REMOTE_USER, REMOTE_PASSWORD),
            timeout=5,
        )
        return (
            (answer.json().get("Data") or answer.json().get("data") or {})
            if answer.status_code == 200
            else {}
        )
    except (httpx.HTTPError, ValueError):
        return {}


def _loose_bodies(bench) -> dict[str, list[dict]]:
    """The living characters outside of a seat, per node."""
    return {
        node: [
            body
            for body in bench.cluster.node(node, "/characters")["characters"]
            if not body["dead"]
        ]
        for node in ("node-1", "node-2")
    }


def _place(bench) -> dict:
    row = _character_rows(bench).get(CLIENT_ID) or {}
    return {key: row.get(key) for key in ("Character", "Carrier", "Dead")}


def _login_again(bench, handover: bool, seen: bool = False) -> None:
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    api = bench.start_client(CLIENT_ID, dev_plugins=(PROBE,))
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    ship = _enter_nearest_cockpit(bench, api)["gridId"]
    seated = _poll(lambda: _place(bench) if _place(bench)["Carrier"] else None, 60, 1)
    _require(
        bench,
        "SETUP: the ship carries the client's body",
        seated is not None,
        json.dumps(_place(bench)),
    )
    body = _character_now(bench)
    source = _node_of(bench)
    target = "node-2" if source == "node-1" else "node-1"
    session = _session(bench)
    files = bench.clients[CLIENT_ID].data / "tmp"

    def leave() -> None:
        (files / ("leave" if seen else "leave-unseen")).touch()
        at_menu = _poll(
            lambda: _lines(bench, f"client-{CLIENT_ID}", "LoginAgainProbe. left")
            or None,
            60,
            0.2,
        )
        _require(bench, "SETUP: the client left", bool(at_menu))
        _poll(lambda: None if _character_now(bench) else True, 30, 0.2)

    if not seen:
        leave()
        still = _session(bench) or {}
        _require(
            bench,
            "SETUP: its session is still open",
            still.get("connectedAt") == session["connectedAt"],
            json.dumps(still)[:300],
        )
    if handover:
        bench.cluster.node(target, "/debug/hold-adopt?on=true", "POST")
        bench.cluster.post(
            f"/registry/units/pin?unit={seated['Carrier']}&node={target}"
        )
        # From this line on the Gateway waits up to 20 s for the target to be ready.
        moving = rf"Character unit of client {CLIENT_ID}: on {target} aboard unit {seated['Carrier']}\b"
        _require(
            bench,
            "SETUP: the client's node is changing",
            bool(_poll(lambda: _lines(bench, "gateway", moving), 60, 0.2)),
        )
    if seen:
        leave()

    asked = time.time()
    (files / "login-again").touch()
    how = (
        "logging in again"
        if seen
        else "the next login goes through the open connection"
    )
    sent = _poll(
        lambda: _lines(bench, f"client-{CLIENT_ID}", f"LoginAgainProbe. {how}") or None,
        60,
        0.2,
    )
    _require(bench, f"SETUP: the client joins again ({how})", bool(sent))
    if handover:
        time.sleep(2)
        bench.cluster.node(target, "/debug/hold-adopt?on=false", "POST")
    back = seconds = None
    while time.time() - asked < AGAIN_SECONDS:
        back = _character_now(bench)
        if back.get("state") == "sitting":
            seconds = round(time.time() - asked, 1)
            break
        time.sleep(0.5)
    refused = {node: _lines(bench, node, "Already joined") for node in (source, target)}
    after, loose = _place(bench), _loose_bodies(bench)
    members = {
        node: _members(bench, node).count(CLIENT_ID) for node in (source, target)
    }
    accepted = _lines(bench, "gateway", rf"Accepted client {CLIENT_ID}\b")
    bench.record(
        "login-again",
        {
            "seconds": seconds,
            "source": source,
            "target": target,
            "servedBy": _node_of(bench),
            "ship": ship,
            "before": seated,
            "after": after,
            "bodyBefore": body,
            "bodyAfter": back,
            "loose": loose,
            "refused": refused,
            "members": members,
            "accepted": accepted,
        },
    )
    print(
        f"LOGIN-AGAIN handover={handover} seen={seen} seconds={seconds} refused={sum(map(len, refused.values()))}",
        flush=True,
    )
    bench.check(
        f"the client plays again within {AGAIN_SECONDS} s of its second login",
        seconds is not None,
        str(seconds),
    )
    bench.check(
        "no node refused the login with Already joined",
        not any(refused.values()),
        json.dumps(refused)[:300],
    )
    bench.check(
        "the client has the same body, in its seat",
        back.get("entityId") == body.get("entityId") is not None,
        f"{body.get('entityId')} -> {back.get('entityId')} {back.get('state')}",
    )
    bench.check("its ship still carries it", after == seated, f"{seated} -> {after}")
    bench.check(
        "there is no second body", not any(loose.values()), json.dumps(loose)[:300]
    )
    bench.check(
        "one node lists the client, once",
        sum(members.values()) == 1,
        json.dumps(members),
    )
    bench.check(
        "the Gateway opened one more session, not a series",
        len(accepted) == 2,
        "\n".join(accepted)[:400],
    )
    if handover:
        bench.check(
            "the client is on the node its ship went to",
            _node_of(bench) == target,
            _node_of(bench),
        )
    bench.exercised(route=f"{source}: leave, seen={seen} -> login, handover={handover}")


def p2_login_again(bench) -> None:
    """SE-3167: a second login on an open session ends the old session, and the client plays again in its seat."""
    _login_again(bench, handover=False)


def p2_login_again_handover(bench) -> None:
    """SE-3167: the same while the client's ship changes its node."""
    _login_again(bench, handover=True)


def p2_rejoin_handover(bench) -> None:
    """SE-3167: a player leaves as usual while the ship changes its node, and joins again at once."""
    _login_again(bench, handover=True, seen=True)


SCENARIOS_STALE_MEMBER = {
    "P2-LOGIN-AGAIN": (
        p2_login_again,
        "SE-3167: a second login on an open session starts a new one",
        "3",
    ),
    "P2-LOGIN-AGAIN-HANDOVER": (
        p2_login_again_handover,
        "SE-3167: the same while the ship changes its node",
        "3",
    ),
    "P2-REJOIN-HANDOVER": (
        p2_rejoin_handover,
        "SE-3167: a usual leave and rejoin while the ship changes its node",
        "3",
    ),
    "P2-STALE-MEMBER": (
        p2_stale_member,
        "SE-1156: a member left with no session clears itself, and the leave-before-login race leaves none",
        "3",
    ),
    "P2-STALE-MEMBER-FIRST-LOGIN": (
        p2_stale_member_first_login,
        "SE-1444: a first login whose SessionRequest comes after its CLIENT_CONNECTED keeps its member and spawns",
        "3",
    ),
}
