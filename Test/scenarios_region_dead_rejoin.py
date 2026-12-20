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

``P2-REGION-DEAD-HANDOVER`` is the real-client case's exact shape: the freeze comes in a handover of the client's partition from
node-2 to node-1, after node-1 adopted the client and before node-2's tee is durable (``/debug/hold-tee`` leaves its
tee-status unanswered until the freeze). The rollback cannot re-adopt the client on the frozen source and ends its
session; the recovery loads the partition on node-1, the node that had adopted the client.

On package t the rig's region client came back with no character, its respawn at a pod on the region's next node
timed out, and the character it got afterwards never moved.
"""

from __future__ import annotations

import json
import os
import signal
import threading
import time

import remote as multiregion

from cluster import ClusterError, wait_until
from scenarios_core import _character, _enter_nearest_cockpit, _handover_url, _lines

HOLD_SECONDS = 30
CLIENT = 1
REGION_NODE = "node-2"
FENCE = r"registry epoch fenced|registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"
THAW = r"handover_phase transferId=\S+ partition=\d+ phase=thaw "


def p2_region_dead_rejoin(bench) -> None:
    """SE-2199, see the module docstring."""
    _dead_rejoin(bench, in_flight=False)


def p2_region_dead_handover(bench) -> None:
    """SE-2199, see the module docstring."""
    _dead_rejoin(bench, in_flight=True)


def p2_region_dead_seated(bench) -> None:
    """SE-2199, see the module docstring."""
    _dead_rejoin(bench, in_flight=False, seated=True)


def _dead_rejoin(bench, in_flight: bool, seated: bool = False) -> None:
    bench.cluster.config.gateway_env["CLUSTER_REGION_LINK_HOSTS"] = (
        f"eu1={HOLD_SECONDS}"
    )
    bench.cluster.config.node_env_by_id[REGION_NODE] = {
        **bench.cluster.config.node_env_by_id.get(REGION_NODE, {}),
        "CLUSTER_NODE_HOST": "eu1",
    }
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

    source, partition = wait_until(place, 120, "the client's character owner")
    if source != REGION_NODE:
        bench.cluster.post(
            _handover_url(
                bench, partition, source=source, target=REGION_NODE, client=CLIENT
            ),
            timeout=300,
        )
        source, partition = wait_until(
            lambda: (lambda p: p if p and p[0] == REGION_NODE else None)(place()),
            120,
            "the character on the region node",
        )
    cockpit = None
    if seated:
        cockpit = _enter_nearest_cockpit(bench, bench.apis[CLIENT])
        tracked["grid"] = cockpit["gridId"]
        time.sleep(5)
        placed = wait_until(place, 60, "the seated character's owner")
        if placed[0] != REGION_NODE:
            bench.cluster.post(
                _handover_url(
                    bench,
                    placed[1],
                    source=placed[0],
                    target=REGION_NODE,
                    client=CLIENT,
                ),
                timeout=300,
            )
            placed = wait_until(
                lambda: (lambda p: p if p and p[0] == REGION_NODE else None)(place()),
                120,
                "the seated character on the region node",
            )
        source, partition = placed
    else:
        bench.assert_move_probe(CLIENT, "before")
    character_before = bench._server_character(CLIENT)

    # The recovery needs a save of the partition with the character in it.
    bench.cluster.node(
        REGION_NODE, f"/save-capture?partition={partition}", method="POST"
    )
    wait_until(
        lambda: bench.cluster.get(f"/registry/saves/newest?partition={partition}")
        or None,
        120,
        "a save of the client's partition",
    )
    time.sleep(5)

    gateway = lambda pattern: _lines(bench, "gateway", pattern)  # noqa: E731
    ended_before = len(
        gateway(
            rf"Client {CLIENT} disconnected|Ending client {CLIENT}\b|Force reconnect client {CLIENT}\b"
        )
    )
    handover: dict = {}
    if in_flight:
        # The handover node-2 -> node-1 with the client, node-2's tee-status unanswered: node-1 imports and adopts the
        # client, and the Gateway waits for the tee. node-2 freezes there.
        bench.cluster.node(REGION_NODE, "/cluster/debug/hold-tee?on=true", "POST")
        adopted_before = len(gateway(rf"partition={partition} state=adopted"))

        def hand():
            try:
                handover["answer"] = bench.cluster.post(
                    _handover_url(
                        bench,
                        partition,
                        source=REGION_NODE,
                        target="node-1",
                        client=CLIENT,
                    ),
                    timeout=600,
                )
            except Exception as error:  # noqa: BLE001 - the rollback is expected
                handover["error"] = str(error)[:300]

        worker = threading.Thread(target=hand, daemon=True)
        worker.start()
        wait_until(
            lambda: len(gateway(rf"partition={partition} state=adopted"))
            > adopted_before
            or None,
            120,
            "node-1 to adopt the client",
        )
    thaws_before = len(_lines(bench, REGION_NODE, THAW))
    print(
        "[scenario] SIGSTOP",
        multiregion.signal_node(bench, REGION_NODE, signal.SIGSTOP),
    )
    frozen_at = time.time()
    try:
        # The window runs out, or (with the held-source cap) the Gateway declares node-2 dead first.
        wait_until(
            lambda: gateway(
                r"link-loss: region host eu1 stayed silent for the whole|Declaring node-2 epoch"
            )
            or None,
            30 + HOLD_SECONDS + 60,
            "node-2 to be declared dead",
        )
        lost_s = round(time.time() - frozen_at, 1)
        wait_until(
            lambda: len(
                gateway(
                    rf"Client {CLIENT} disconnected|Ending client {CLIENT}\b"
                    rf"|Force reconnect client {CLIENT}\b"
                )
            )
            > ended_before
            or None,
            180,
            "the client's session to end",
        )
        ended_s = round(time.time() - frozen_at, 1)
        wait_until(
            lambda: gateway(rf"lease expired partition={partition} ") or None,
            120,
            "node-2's lease of the partition to expire",
        )

        def owner_off_region():
            rows = bench.entity_owner(
                bench.diag("entities"), tracked.get("grid") or character_before
            )
            return rows[0] if len(rows) == 1 and rows[0][0] != REGION_NODE else None

        recovered = wait_until(
            owner_off_region, 240, "the main host to recover the character's partition"
        )
        recovered_s = round(time.time() - frozen_at, 1)
    finally:
        multiregion.signal_node(bench, REGION_NODE, signal.SIGCONT)
    if in_flight:
        worker.join(120)
    fenced = wait_until(
        lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "node-2 to fence"
    )
    # SE-2362: the frozen source of the uncommitted handover is released, not thawed, once its lease expired and the
    # main host recovered the partition (before, reconciliation thawed it: two live copies until node-2 fenced).
    late_thaws = _lines(bench, REGION_NODE, THAW)[thaws_before:]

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
            if any(
                s.get("type") == "MyGuiScreenMedicals"
                for s in bench.apis[CLIENT].list_screens()
            ):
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
            seat = wait_until(
                lambda: (lambda c: c if c and c.get("state") == "sitting" else None)(
                    _character(bench.apis[CLIENT])
                ),
                60,
                "the rejoined character in its seat",
            )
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
            "handover": handover,
            "transfer": gateway(rf"partition={partition} state=")[-14:],
            "readopt": gateway(rf"Client {CLIENT} could not be re-adopted")[-2:],
            "cockpit": cockpit,
            "seat": seat,
            "lateThaws": late_thaws[:3],
        },
    )
    bench.check(
        "the window ran out and the main host recovered the character's partition",
        recovered is not None,
        json.dumps(recovered),
    )
    bench.check("the region node fenced after SIGCONT", bool(fenced))
    if in_flight:
        bench.check(
            "the dead source was not thawed after the recovery (SE-2362)",
            not late_thaws,
            json.dumps(late_thaws[:3]),
        )
    bench.check("the rejoin kept the character (no respawn screen)", not respawn_screen)
    bench.check(
        "the rejoined character is the one from the save",
        server_character == character_before,
        f"{server_character} vs {character_before}",
    )
    bench.check(
        "the character is on a main-host node",
        owner is not None and owner[0] != REGION_NODE,
        str(owner),
    )
    if seated:
        bench.check(
            "the rejoined character sits in its cockpit",
            seat.get("state") == "sitting",
            json.dumps(seat)[:300],
        )
        bench.check(
            "the client controls that cockpit",
            (seat.get("controlledEntity") or {}).get("entityId") == cockpit["entityId"],
            json.dumps(seat.get("controlledEntity"))[:300],
        )
    else:
        bench.check(
            "the client moves after the rejoin",
            bool(probe.get("ran"))
            and all(leg["moved"] for leg in probe.get("legs", {}).values()),
            json.dumps(probe)[:300],
        )
        bench.check(
            "the client moved within a normal join time (90 s)",
            moved_s < 90,
            f"{moved_s} s",
        )
    bench.exercised(
        frozenSeconds=round(time.time() - frozen_at, 1),
        restarted=restarted,
        respawnScreen=respawn_screen,
    )


p2_region_dead_rejoin.regular_nodes = 2

p2_region_dead_handover.regular_nodes = 2

p2_region_dead_seated.regular_nodes = 2

SCENARIOS_REGION_DEAD_REJOIN = {
    "P2-REGION-DEAD-REJOIN": (
        p2_region_dead_rejoin,
        "SE-2199: a region host's only node dead past the window, then the player's rejoin",
        "2",
    ),
    "P2-REGION-DEAD-HANDOVER": (
        p2_region_dead_handover,
        "SE-2199: the same, frozen in a handover after the target adopted the client",
        "2",
    ),
    "P2-REGION-DEAD-SEATED": (
        p2_region_dead_seated,
        "SE-2199: the same with the player seated in a cockpit: the rejoin keeps the seat",
        "2",
    ),
}
