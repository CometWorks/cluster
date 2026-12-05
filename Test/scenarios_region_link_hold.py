"""SE-2330: region relay players across link cuts longer than the Gateway's 45 s dead-session grace, inside the hold.

``P2-REGION-LINK-HOLD`` needs the two-region rig with the delay on and the live hold (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=180``). Client 1 joins through the main relay, clients 2 and 3
through the region relay; client 2 plays on node-2 (region host), client 3 on node-1 (across the link). The cut is the
same netem loss on every rig port as in P2-REGION-LINK-LOSS: the region relay's link to the Gateway is down, its clients
stay connected to it.

For a 60 s and a 150 s cut, each followed by the link's return:
- during the cut, past 45 s, the Gateway still lists both region relay sessions (relay ``held``);
- no "Removed the session ... not connected" and no "unknown after reconnect" for them;
- the relay's reconcile keeps both sessions (none ended on the relay, none removed);
- afterwards clients 2 and 3 are in the game and move again, and the counts stay right: 1 client on the main relay,
  2 on the region relay, one session per player (SE-2310).

Before SE-2330 the 60 s cut ended both region sessions at 45 s and the relay dropped them on its return.
Knob: ``SE2330_CUTS`` (default ``60,150``).
"""

from __future__ import annotations

import json
import os
import threading
import time

from cluster import wait_until
from scenarios_core import _handover_url, _lines
from scenarios_region_link_loss import in_game

import netem
import remote as multiregion
from rigconfig import load

CUTS = [int(s) for s in os.environ.get("SE2330_CUTS", "60,150").split(",") if s]
GRACE_S = 45
REGION_CLIENTS = (2, 3)
REMOVED = r"Removed the session of client (\d+): its client connection is gone"
UNKNOWN = r"unknown after reconnect|no longer serves it"
RECONCILED = r"Region relay \S+ reconciled: (\d+) session\(s\) kept, (\d+) ended on the relay, (\d+) removed"


def _quietly(function):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a timeout is a failed check below, not a crash
        return None


def p2_region_link_hold(bench) -> None:
    """SE-2330, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold >= max(CUTS) + 20
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with two region nodes, a hold of at least {max(CUTS) + 20} s and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    bench.start_cluster()
    bench.quiesce(timeout=120)
    region_gateway = multiregion.region_listen()
    for client_id in (1, *REGION_CLIENTS):
        bench.start_client(
            client_id, remote_port=24157 + client_id, gateway=region_gateway if client_id in REGION_CLIENTS else None
        )
    for client_id in (1, *REGION_CLIENTS):
        bench.check(f"client {client_id} spawned", bool(bench.wait_spawned(client_id)))

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity)
        return rows[0] if len(rows) == 1 else None

    def character_place(client_id):
        entity = bench._server_character(client_id)
        return place(entity) if entity else None

    # Client 2 plays on the region host, client 3 across the link on node-1.
    bench.cluster.post("/automatic/pause")
    for client_id, node in ((2, "node-2"), (3, "node-1")):
        where = wait_until(lambda: character_place(client_id), 120, f"client {client_id}'s character owner")
        if where[0] != node:
            bench.cluster.post(
                _handover_url(bench, where[1], source=where[0], target=node, client=client_id), timeout=300
            )
            wait_until(
                lambda: (character_place(client_id) or ("",))[0] == node or None,
                300,
                f"client {client_id}'s character on {node}",
            )
    bench.quiesce(timeout=120)
    bench.record("characters", {c: character_place(c) for c in (1, *REGION_CLIENTS)})

    def relays() -> dict:
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("regions") or []
        main = next((r["relay"] for r in rows if r.get("relay") and r["relay"].get("main")), {})
        region = next((r["relay"] for r in rows if r.get("relay") and not r["relay"].get("main")), {})
        return {
            "main": main.get("clients"),
            "region": region.get("clients"),
            "regionIpc": region.get("ipc"),
            "online": {r["name"]: r.get("playersOnline") for r in rows},
        }

    def counts_right(view: dict) -> bool:
        return view["main"] == 1 and view["region"] == len(REGION_CLIENTS) and sum(view["online"].values()) == 3

    start = relays()
    bench.check(
        "before the cuts: 1 client on the main relay, 2 on the region relay", counts_right(start), json.dumps(start)
    )
    for client_id in (1, *REGION_CLIENTS):
        bench.assert_move_probe(client_id, f"client {client_id} before the cuts")

    results: dict = {}
    for cut_s in CUTS:
        label = f"{cut_s} s cut"
        removed0 = len(_lines(bench, "gateway", REMOVED))
        unknown0 = len(_lines(bench, "gateway", UNKNOWN))
        reconciled0 = len(_lines(bench, "gateway", RECONCILED))
        netem.cut(config, True)
        restore = threading.Timer(cut_s, netem.cut, args=(config, False))
        started = time.time()
        restore.start()
        try:
            time.sleep(GRACE_S + 5)
            during = relays()
        finally:
            restore.join()
            netem.cut(config, False)
        returned = time.time()
        _quietly(
            lambda: wait_until(
                lambda: len(_lines(bench, "gateway", RECONCILED)) > reconciled0 or None, 120, f"{label}: the reconcile"
            )
        )
        reconcile = _lines(bench, "gateway", RECONCILED)[reconciled0:]
        playing = {
            c: bool(_quietly(lambda c=c: wait_until(lambda: in_game(bench, c) or None, 120, f"client {c} in the game")))
            for c in REGION_CLIENTS
        }
        after = relays()
        removed = _lines(bench, "gateway", REMOVED)[removed0:]
        unknown = _lines(bench, "gateway", UNKNOWN)[unknown0:]
        results[label] = {
            "during": during,
            "after": after,
            "reconcile": reconcile,
            "removed": removed[:5],
            "unknown": unknown[:5],
            "backInS": round(time.time() - returned, 1),
            "cutS": round(returned - started, 1),
        }
        detail = json.dumps(results[label])
        bench.check(
            f"{label}: {GRACE_S + 5} s in, the Gateway still holds both region relay sessions",
            during["region"] == len(REGION_CLIENTS),
            detail,
        )
        bench.check(f"{label}: no region session was removed as not connected", not removed, detail)
        bench.check(f"{label}: the relay ended no session as unknown on its return", not unknown, detail)
        bench.check(
            f"{label}: the reconcile kept both sessions, ended none, removed none",
            any(
                f"reconciled: {len(REGION_CLIENTS)} session(s) kept, 0 ended on the relay, 0 removed" in line
                for line in reconcile
            ),
            detail,
        )
        bench.check(f"{label}: clients 2 and 3 are in the game after the return", all(playing.values()), detail)
        for client_id in REGION_CLIENTS:
            bench.assert_move_probe(client_id, f"client {client_id} after the {label}")
        bench.check(
            f"{label}: afterwards 1 client on the main relay, 2 on the region relay, one session each",
            counts_right(after),
            detail,
        )
        time.sleep(20)
    bench.record("link-hold", results)
    bench.exercised(holdSeconds=hold, cuts=CUTS)


p2_region_link_hold.regular_nodes = 3

SCENARIOS_REGION_LINK_HOLD = {
    "P2-REGION-LINK-HOLD": (
        p2_region_link_hold,
        "SE-2330: region relay players keep their sessions through 60 s and 150 s cuts inside the hold",
        "2",
    ),
}
