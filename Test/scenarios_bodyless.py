"""SE-1876: recycle a dead player's node while the player is choosing where to respawn."""

from __future__ import annotations

import json
import time

from scenarios_core import CLIENT_ID, HANDOVER_TIMEOUT, _lines
from scenarios_retire_loading import _node_by_backend
from scenarios_wa_ops import _poll, _require, _session, _try

#: The relogged client's process key: a fresh data directory, as the rejoin lane does.
RELOG = "relog"


def _player(bench, node_id: str) -> dict:
    """The node's player for the client: attached, dead, character (the test plugin's respawn route)."""
    return _try(bench.cluster.node, node_id, f"/respawn-test-player?userId={CLIENT_ID}") or {}


def _forced(bench) -> list[str]:
    return _lines(bench, "gateway", rf"Force reconnect client {CLIENT_ID}:|Client {CLIENT_ID} could not be re-adopted")


def _medicals(bench) -> bool:
    screens = _try(bench.apis[CLIENT_ID].list_screens)
    return isinstance(screens, list) and any(s.get("type") == "MyGuiScreenMedicals" for s in screens)


def _kill(bench, node_id: str) -> None:
    killed = _try(bench.cluster.node, node_id, f"/respawn-test-kill?userId={CLIENT_ID}", method="POST")
    bench.record("kill", {"node": node_id, "answer": killed})
    _require(bench, "SETUP: the node killed the client's character", killed.get("killed") is True, json.dumps(killed))
    _require(
        bench,
        "SETUP: the client is dead on the respawn screen",
        _poll(lambda: _player(bench, node_id).get("dead") is True and _medicals(bench), HANDOVER_TIMEOUT) is not None,
        json.dumps(_player(bench, node_id)),
    )


def _relog(bench) -> dict:
    """Close the client and join again, as the player did; it comes back dead, to the respawn screen."""
    bench.kill_client(CLIENT_ID)
    _require(bench, "SETUP: the closed client's Gateway session cleared",
             _poll(lambda: True if _session(bench) is None else None, 360, 5) is not None)
    bench.launch_client(CLIENT_ID, label=RELOG)
    bench.attach_api(CLIENT_ID, label=RELOG)
    session = _poll(lambda: (lambda s: s if s and s.get("worldReady") else None)(_session(bench)), 420)
    _require(bench, "SETUP: the relogged client is world-ready", session is not None)
    _require(bench, "SETUP: the relogged client is on the respawn screen", _poll(lambda: _medicals(bench), 120) is not None)
    bench.record("relog", session)
    return session


def p2_retire_bodyless(bench) -> None:
    """A node recycled under a dead, relogged client on the respawn screen: the client is never force-reconnected."""
    bench.start_cluster()
    bench.launch_client(CLIENT_ID)
    bench.attach_api(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    spawned = _poll(lambda: (lambda s: s if s and s.get("worldReady") and s.get("backend") else None)(_session(bench)),
                    120)
    _require(bench, "SETUP: the client is world-ready on a node", spawned is not None)
    node = _node_by_backend(bench, spawned["backend"])
    _require(bench, "SETUP: the client's node is known", bool(node), json.dumps(spawned)[:300])
    _kill(bench, node)
    relogged = _relog(bench)
    _require(bench, "SETUP: the relogged client is back on its node", relogged.get("backend") == spawned["backend"],
             json.dumps(relogged)[:300])
    recycled = bench.cluster.nodes_stop("recycle", node, reason="SE-1876: recycle under a dead client")
    bench.record("recycle", {"node": node, "answer": recycled})

    def moved():
        _try(bench.cluster.actualize_step)
        session = _session(bench) or {}
        return session if session.get("worldReady") and session.get("backend") not in (None, spawned["backend"]) else None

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
    bench.check("the client is on another node now", after is not None, json.dumps(_session(bench))[:300])
    bench.check("the client kept its session", after is not None and after.get("connectedAt") == relogged.get("connectedAt"),
                json.dumps(after)[:300])
    bench.check("the client was never force-reconnected", not _forced(bench), json.dumps(_forced(bench))[:600])
    respawned = _try(bench.wait_spawned, CLIENT_ID)
    bench.check("the client respawns", isinstance(respawned, dict) and bench.living_character(CLIENT_ID) is not None,
                json.dumps(respawned)[:300])
    view = _try(bench.cluster.nodes_wait, lambda v: not any(n.get("node") == node for n in v.get("nodes") or []), 300)
    bench.check("the recycle ended: the node left the live list", isinstance(view, dict) and "error" not in view,
                json.dumps(view)[:300])
    bench.exercised(route=f"dead client relogged on {node} -> recycle -> "
                          f"{_node_by_backend(bench, (after or {}).get('backend', ''))} -> respawn")


def _suicide(api) -> float:
    """The vanilla suicide (Backspace, then Yes), as a player does it: the request travels the client's own link."""
    for _ in range(3):
        api.set_input_state(keys=["Back"], mode="enqueue")
        deadline = time.time() + 4
        while time.time() < deadline:
            boxes = [b for b in api.list_screens() if "MessageBox" in str(b.get("type"))]
            if boxes:
                api.control_click(text="Yes", screen=boxes[-1]["index"])
                return time.monotonic()
            time.sleep(0.2)
    raise RuntimeError("no suicide confirmation")


p2_retire_bodyless.node_control = True
p2_retire_bodyless.spare_nodes = 1

SCENARIOS_BODYLESS = {
    "P2-RETIRE-BODYLESS": (
        p2_retire_bodyless,
        "SE-1876: a node recycled under a dead, relogged client never force-reconnects it",
        "3",
    ),
}
