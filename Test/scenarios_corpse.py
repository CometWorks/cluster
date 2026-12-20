"""SE-2341: a dead player's corpse stays after the respawn, and its items wait in the backpack.

The World Authority's character registry elects one body per identity and orders every other body of that identity
despawned as a duplicate. It counted corpses too, so a corpse on the node the player respawned on was closed a second
after the respawn. SE-2199 D2 found it: the player died while its partition's handover was frozen, the target applied
the death, and the corpse was gone after the respawn. Where the corpse stayed on another node as that node's current
body for the identity, the registry ordered the LIVING body despawned instead (refused only while the player
controlled it). The items are not in the corpse: vanilla moves them into a backpack at the body when the character
dies (MyInventorySpawnComponent.SpawnBackpack), and the registry does not touch backpacks.

* ``P2-CHR-CORPSE-KEPT`` - no handover: the player carries 7 gold ingots, dies and respawns on the same node. The
  corpse is there 8 s after the respawn, the gold is in the backpack at the body, and the registry orders neither
  body despawned and elects the living one.
* ``P2-HND-SUICIDE-IN-FLIGHT-CORPSE`` - SE-2199 D2 on one host: the gold, then the player's own suicide 1.2 s after
  the capture of its partition while the target's import is held about 5 s. The target applies the held suicide, the
  client respawns there, and the checks above hold on the target.

No timers to shorten: the registry reports once a second, and 8 s covers several of its passes.
"""

from __future__ import annotations

import json
import threading
import time

from scenarios_core import (
    CLIENT_ID,
    _client_partition,
    _handover_url,
    _join,
    _lines,
    _partitions,
)
from scenarios_wa_ops import _owned_by, _poll, _require, _try

NODES = ("node-1", "node-2")
#: Registry passes the corpse must survive: it reports once a second, and a despawn order closed the corpse within
#: two seconds of the respawn. Vanilla itself closes a corpse 30 s after the death (LootingTime), so the watch ends
#: well before that.
WATCH_SECONDS = 8
GOLD = 7


def _client_node(bench) -> tuple[str, int] | tuple[None, None]:
    for node_id in NODES:
        partition = _client_partition(_partitions(bench, node_id))
        if partition is not None:
            return node_id, partition
    return None, None


def _body(bench) -> int | None:
    return (bench.living_character(CLIENT_ID) or {}).get("entityId")


def _rows(bench) -> dict[str, list[dict]]:
    return {
        node: (_try(bench.cluster.node, node, "/characters") or {}).get("characters")
        or []
        for node in NODES
    }


def _corpse(bench, entity: int) -> tuple[str, dict] | tuple[None, None]:
    for node, rows in _rows(bench).items():
        for row in rows:
            if row.get("entityId") == entity and row.get("dead"):
                return node, row
    return None, None


def _gold(bench, node: str, entity: int) -> float:
    state = (
        _try(
            bench.cluster.node,
            node,
            f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}",
        )
        or {}
    )
    return sum(
        float(item.get("amount") or 0)
        for item in state.get("items") or []
        if "Gold" in json.dumps(item)
    )


def _carry_gold(bench, node: str, body: int) -> None:
    added = (
        _try(
            bench.cluster.node,
            node,
            f"/inv-dupe-test-add?entity={body}&client={CLIENT_ID}&type=Ingot&subtype=Gold&amount={GOLD}",
            method="POST",
        )
        or {}
    )
    bench.record("gold", added)
    _require(
        bench,
        f"SETUP: the player carries {GOLD} gold ingots",
        _gold(bench, node, body) == GOLD,
        json.dumps(added)[:300],
    )


def _medicals(bench) -> bool:
    screens = _try(bench.apis[CLIENT_ID].list_screens)
    return isinstance(screens, list) and any(
        s.get("type") == "MyGuiScreenMedicals" for s in screens
    )


def _corpse_kept(bench, corpse: int, leg: str) -> None:
    """The corpse stays while the registry runs WATCH_SECONDS passes over both bodies; the gold is in the backpack."""
    # The client learns of the death a moment after the node; respawning before that reads the old body back.
    _require(
        bench,
        f"{leg}: SETUP: the client is on the medical screen",
        _poll(lambda: _medicals(bench) or None, 30, 0.5) is not None,
    )
    died_on, died_row = _corpse(bench, corpse)
    respawned = bench.wait_spawned(CLIENT_ID)
    body = _body(bench)
    bench.record(f"{leg}-respawned", respawned)
    _require(
        bench,
        f"{leg}: SETUP: the client respawned in a new body",
        body not in (None, corpse),
        str(body),
    )
    seen, missing_at = [], None
    started = time.monotonic()
    while time.monotonic() - started < WATCH_SECONDS:
        node, row = _corpse(bench, corpse)
        seen.append({"t": round(time.monotonic() - started, 1), "node": node})
        if node is None:
            missing_at = seen[-1]["t"]
            break
        time.sleep(1)
    node, row = _corpse(bench, corpse)
    registry = _try(bench.cluster.node, "wa-1", "/character-registry") or {}
    orders = [
        o
        for o in registry.get("pendingDespawn") or []
        if o.get("EntityId") in (corpse, body)
    ]
    bench.record(
        f"{leg}-corpse",
        {
            "corpse": corpse,
            "body": body,
            "seen": seen,
            "row": row,
            "orders": orders,
            "instances": registry.get("instances"),
            "alarms": registry.get("alarms"),
        },
    )
    bench.check(
        f"{leg}: the corpse is still there {WATCH_SECONDS} s after the respawn",
        missing_at is None and node is not None,
        (
            f"gone after {missing_at} s"
            if missing_at is not None
            else json.dumps(row)[:300]
        ),
    )
    # Vanilla moves a dead character's items into a backpack at the body (MyInventorySpawnComponent.SpawnBackpack).
    bags = (
        _try(
            bench.cluster.node,
            died_on,
            "/bag-test-near?x={}&y={}&z={}&radius=10".format(*died_row["position"]),
        )
        if died_row
        else {}
    ) or {}
    gold = sum(
        i.get("amount") or 0
        for b in bags.get("bags") or []
        for i in b.get("items") or []
        if i.get("subtype") == "Gold"
    )
    bench.record(f"{leg}-backpack", {"node": died_on, "bags": bags})
    bench.check(
        f"{leg}: the {GOLD} gold ingots are in the backpack at the body",
        gold == GOLD,
        json.dumps(bags)[:300],
    )
    bench.check(
        f"{leg}: the registry orders neither the corpse nor the new body despawned",
        not orders,
        json.dumps(orders)[:400],
    )
    bench.check(
        f"{leg}: the registry elects the living body",
        any(
            i.get("CharacterEntityId") == body for i in registry.get("instances") or []
        ),
        json.dumps(registry.get("instances"))[:400],
    )


def p2_chr_corpse_kept(bench) -> None:
    """SE-2341: die and respawn on the same node; the corpse and its gold stay."""
    _join(bench)
    node, _ = _client_node(bench)
    _require(
        bench, "SETUP: the living client is on a node's partition", node is not None
    )
    body = _body(bench)
    _carry_gold(bench, node, body)
    killed = (
        _try(
            bench.cluster.node,
            node,
            f"/respawn-test-kill?userId={CLIENT_ID}",
            method="POST",
        )
        or {}
    )
    _require(
        bench,
        f"SETUP: {node} killed the client's character",
        killed.get("killed") is True,
        json.dumps(killed),
    )
    _corpse_kept(bench, body, "same-node")
    bench.exercised(
        route=f"gold -> dies on {node} -> respawns on {node} -> corpse kept"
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


def p2_hnd_suicide_in_flight_corpse(bench) -> None:
    """SE-2341 (SE-2199 D2): suicide 1.2 s after the capture while the target's import is held; the target applies
    the death, and the corpse and its gold stay after the respawn."""
    _join(bench)
    source, partition = _client_node(bench)
    _require(
        bench, "SETUP: the living client is on a node's partition", source is not None
    )
    target = "node-2" if source == "node-1" else "node-1"
    body = _body(bench)
    _carry_gold(bench, source, body)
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
    _suicide(bench.apis[CLIENT_ID])
    worker.join(120)
    bench.record("d2-handover", result)
    bench.check(
        f"the handover {source} -> {target} committed",
        _owned_by(bench, partition, target),
        json.dumps(result)[:400],
    )
    node, row = (
        _corpse(bench, body)
        if _poll(lambda: _corpse(bench, body)[0], 30, 0.5)
        else (None, None)
    )
    bench.check(
        f"{target} applied the death: the body it imported is dead there",
        node == target,
        json.dumps({"node": node, "row": row})[:300],
    )
    _corpse_kept(bench, body, "in-flight")
    bench.exercised(
        route=f"gold -> capture {source} -> suicide in the freeze -> dies on {target} -> respawns -> "
        "corpse kept"
    )


SCENARIOS_CORPSE = {
    "P2-CHR-CORPSE-KEPT": (
        p2_chr_corpse_kept,
        "SE-2341: a corpse and what it carries stay after the respawn on the same node",
        "3",
    ),
    "P2-HND-SUICIDE-IN-FLIGHT-CORPSE": (
        p2_hnd_suicide_in_flight_corpse,
        "SE-2341: a suicide during a handover freeze leaves its corpse and items on the target",
        "3",
    ),
}
