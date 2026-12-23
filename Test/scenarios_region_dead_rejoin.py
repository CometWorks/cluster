"""SE-2199: real-client case 4 on package t. A region host's only node freezes past the link-loss window with a player
on it; the main host recovers its partitions from saves, and the player's rejoin must give it its character back and
let it move within a normal join time.

``P2-REGION-DEAD-REJOIN``: node-2 is the only node of region host ``eu1`` (``CLUSTER_NODE_HOST=eu1``, a 30 s window);
node-1 is on the main host. One client plays on node-2.

1. node-2 is SIGSTOPped. The window opens and runs out, node-2 is declared Dead and node-1 recovers its partitions
   from their saves; the client's session ends. Then SIGCONT, and node-2 fences on its next heartbeat.
2. The client rejoins (its own rejoin after the session ended, or a restart). Checks: it reaches a living character
   on the main host, without the respawn screen, the server reports it controlling that character, and it moves
   within a normal join time.

On package t the rig's region client came back with no character, its respawn at a pod on the region's next node
timed out, and the character it got afterwards never moved.
"""

from __future__ import annotations

import json
import signal
import time

import remote as multiregion

from cluster import ClusterError, wait_until
from scenarios_core import (
    _character,
    _enter_nearest_cockpit,
    _put_client_on,
    _lines,
    _character_rows,
)
from scenarios_saves import save_region, recovered_on

HOLD_SECONDS = 30
CLIENT = 1
REGION_NODE = "node-2"
FENCE = r"registry epoch fenced|registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"


def p2_region_dead_rejoin(bench) -> None:
    """SE-2199, see the module docstring."""
    _dead_rejoin(bench)


def p2_region_dead_seated(bench) -> None:
    """SE-2199, see the module docstring."""
    _dead_rejoin(bench, seated=True)


def _dead_rejoin(bench, seated: bool = False) -> None:
    bench.cluster.config.gateway_env["CLUSTER_REGION_LINK_HOSTS"] = f"eu1={HOLD_SECONDS}"
    bench.cluster.config.node_env_by_id[REGION_NODE] = {
        **bench.cluster.config.node_env_by_id.get(REGION_NODE, {}), "CLUSTER_NODE_HOST": "eu1"}
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    bench.start_client(CLIENT, render=False)
    bench.wait_spawned(CLIENT)

    tracked: dict = {}

    def place():
        # A seated character is the cockpit's child, not an entity of its own: its ship places it.
        entity = tracked.get("grid") or bench._server_character(CLIENT)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    cockpit = None
    if seated:
        cockpit = _enter_nearest_cockpit(bench, bench.apis[CLIENT])
        tracked["grid"] = cockpit["gridId"]
        wait_until(
            lambda: _character_rows(bench).get(CLIENT, {}).get("Carrier"),
            60,
            "the cockpit to carry the character",
        )
    else:
        bench.assert_move_probe(CLIENT, "before")
    source = _character_rows(bench).get(CLIENT, {}).get("Node")
    if source == REGION_NODE and not seated:
        _put_client_on(bench, CLIENT, "node-1", timeout=300)
    body = _put_client_on(bench, CLIENT, REGION_NODE, timeout=300)
    partition = body["Carrier"]
    character_before = body["Character"]
    save_region(bench, {REGION_NODE: partition})

    gateway = lambda pattern: _lines(bench, "gateway", pattern)  # noqa: E731
    ended_before = len(gateway(rf"Client {CLIENT} disconnected|Ending client {CLIENT}\b|Force reconnect client {CLIENT}\b"))
    print("[scenario] SIGSTOP", multiregion.signal_node(bench, REGION_NODE, signal.SIGSTOP))
    frozen_at = time.time()
    try:
        # The window runs out, or (with the held-source cap) the Gateway declares node-2 dead first.
        wait_until(lambda: gateway(r"link-loss: region host eu1 stayed silent for the whole|Declaring node-2 epoch")
                   or None, 30 + HOLD_SECONDS + 60, "node-2 to be declared dead")
        lost_s = round(time.time() - frozen_at, 1)
        wait_until(lambda: len(gateway(rf"Client {CLIENT} disconnected|Ending client {CLIENT}\b"
                                       rf"|Force reconnect client {CLIENT}\b")) > ended_before or None, 180,
                   "the client's session to end")
        ended_s = round(time.time() - frozen_at, 1)
        recovered = wait_until(
            lambda: recovered_on(bench, {REGION_NODE: partition}, "node-1"),
            240,
            "the main host to recover the carrier",
        )
        recovered_s = round(time.time() - frozen_at, 1)
    finally:
        multiregion.signal_node(bench, REGION_NODE, signal.SIGCONT)
    fenced = wait_until(lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "node-2 to fence")

    # 2. The rejoin: the client's own (DirectTransport rejoins after its link is lost), else a restart.
    rejoin_at = time.time()
    respawn_screen = False
    character = None
    deadline = rejoin_at + 120
    while time.time() < deadline:
        character = bench.living_character(CLIENT)
        if character:
            break
        try:
            if any(s.get("type") == "MyGuiScreenMedicals" for s in bench.apis[CLIENT].list_screens()):
                respawn_screen = True
                break
        except Exception:  # noqa: BLE001 - the client is between worlds
            pass
        time.sleep(1)
    restarted = False
    if not character and not respawn_screen:
        restarted = True
        bench.kill_client(CLIENT)
        bench.start_client(CLIENT, render=False)
    if not character:
        character = bench.wait_spawned(CLIENT)
    joined_s = round(time.time() - rejoin_at, 1)
    server_character = bench._server_character(CLIENT)
    owner = place()
    seat = None
    if seated:
        # The seat comes back with the ship's stream; give it the time a slow join takes (P1-SEATED-SLOW-JOIN).
        try:
            seat = wait_until(lambda: (lambda c: c if c and c.get("state") == "sitting" else None)(
                _character(bench.apis[CLIENT])), 60, "the rejoined character in its seat")
        except ClusterError:
            seat = None
        seat = seat or _character(bench.apis[CLIENT]) or {}
    probe = {} if seated else bench.assert_move_probe(CLIENT, "after-rejoin")
    moved_s = round(time.time() - rejoin_at, 1)
    bench.record(
        "region-dead-rejoin",
        {
            "partition": partition,
            "lostS": lost_s,
            "recovered": recovered,
            "recoveredS": recovered_s,
            "endedS": ended_s,
            "fenced": fenced[-1:],
            "restarted": restarted,
            "respawnScreen": respawn_screen,
            "joinedS": joined_s,
            "movedS": moved_s,
            "characterBefore": character_before,
            "serverCharacter": server_character,
            "owner": owner,
            "connected": gateway(rf"Connected backend .* as client {CLIENT}")[-8:],
            "respawnSwitch": gateway(r"respawns/switch")[-4:],
            "cockpit": cockpit,
            "seat": seat,
        },
    )
    bench.check("the window ran out and the main host recovered the character's partition", recovered is not None,
                json.dumps(recovered))
    bench.check("the region node fenced after SIGCONT", bool(fenced))
    bench.check("the rejoin kept the character (no respawn screen)", not respawn_screen)
    bench.check("the rejoined character is the one from the save", server_character == character_before,
                f"{server_character} vs {character_before}")
    bench.check("the character is on a main-host node", owner is not None and owner[0] != REGION_NODE, str(owner))
    if seated:
        bench.check("the rejoined character sits in its cockpit", seat.get("state") == "sitting",
                    json.dumps(seat)[:300])
        bench.check("the client controls that cockpit",
                    (seat.get("controlledEntity") or {}).get("entityId") == cockpit["entityId"],
                    json.dumps(seat.get("controlledEntity"))[:300])
    else:
        bench.check("the client moves after the rejoin", bool(probe.get("ran")) and all(
            leg["moved"] for leg in probe.get("legs", {}).values()), json.dumps(probe)[:300])
        bench.check("the client moved within a normal join time (90 s)", moved_s < 90, f"{moved_s} s")
    bench.exercised(frozenSeconds=round(time.time() - frozen_at, 1), restarted=restarted,
                    respawnScreen=respawn_screen)


p2_region_dead_rejoin.regular_nodes = 2


p2_region_dead_seated.regular_nodes = 2

SCENARIOS_REGION_DEAD_REJOIN = {
    "P2-REGION-DEAD-REJOIN": (p2_region_dead_rejoin,
                              "SE-2199: a region host's only node dead past the window, then the player's rejoin", "2"),
    "P2-REGION-DEAD-SEATED": (p2_region_dead_seated,
                              "SE-2199: the same with the player seated in a cockpit: the rejoin keeps the seat", "2"),
}
