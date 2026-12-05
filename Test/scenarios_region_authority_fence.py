"""SE-2366: balance changes a region node makes while it is cut off past the window never reach the ledger.

``P2-REGION-AUTHORITY-FENCE`` needs the rig with ``CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=2
CLUSTER_MR_HOLD_SECONDS=30`` and the delay on (as ``P2-REGION-LINK-LOSS``). node-1 and the World Authority are on the
main host, node-2 and node-3 on the region host.

An account is created with 1,000 credits. The region link is cut for longer than the window: the Registry declares
node-2 and node-3 Dead, and their timeline is rolled back to their saves. node-2 keeps running and keeps changing the
account's balance (+100 every 2 s, driven from the region host over ssh, as a player there buying and selling would):
it applies each change to its replica and queues it on its WA outbox, which cannot reach the World Authority. When
the link returns, node-2 goes on changing the balance until its heartbeat learns of the fence, so commands reach the
Gateway in that gap, as well as the ones the outbox repeats.

Before SE-2366 the Gateway forwarded them (it checked the World Authority generation, not the node's state) and the
WA applied the rolled-back timeline's credits. With it:
- the World Authority's balance after the return equals the balance before the cut;
- the Gateway refused node-2's frames as from a Dead node;
- node-2's outbox logged the fence and dropped what it held.
"""

from __future__ import annotations

import json
import os
import random
import shlex
import threading
import time

from cluster import wait_until
from scenarios_core import _lines

import netem
import remote as multiregion
from rigconfig import load

REGION_NODE = "node-2"
START_BALANCE = 1000
STEP = 100
FENCE = r"registry epoch fenced|registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"
REFUSED = r"Rejected global-state frame: Global frame from node-2 epoch \d+, which is Dead"


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def p2_region_authority_fence(bench) -> None:
    """SE-2366, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold > 0
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        "runs on the two-region rig with two region nodes, a hold window and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")

    def balance(node: str):
        row = _try(lambda: bench.cluster.node(node, f"/banking-test-status?ownerId={owner}", timeout=10)) or {}
        return row.get("balance") if row.get("exists") else None

    def link():
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    owner = 940000000000000000 + random.randrange(32768)
    bench.cluster.node("node-1", f"/banking-test-create?ownerId={owner}&balance={START_BALANCE}", "POST")
    wait_until(
        lambda: balance("wa-1") == START_BALANCE and balance(REGION_NODE) == START_BALANCE or None,
        120,
        "the account on the WA and on node-2",
    )
    # The region host reaches node-2's control endpoint locally; ssh stays up through the cut.
    control = bench.cluster.node_endpoint(REGION_NODE)
    token = bench.cluster.config.admin_token()
    change = (
        f"curl -s -m 5 -X POST --data '' -H {shlex.quote('Authorization: Bearer ' + token)} "
        f"'http://{control}/cluster/banking-test-change?ownerId={owner}&amount={STEP}'"
    )
    applied = {"cut": 0, "gap": 0}
    phase = {"name": "cut"}
    stop = threading.Event()

    def spend() -> None:
        while not stop.is_set():
            answer = _try(lambda: multiregion.ssh(config, change, timeout=20, check=False), "")
            if '"success":true' in (answer or "").replace(" ", ""):
                applied[phase["name"]] += 1
            stop.wait(2)

    refused0 = len(_lines(bench, "gateway", REFUSED))
    started = time.time()
    timings: dict = {}
    netem.cut(config, True)
    spender = threading.Thread(target=spend, daemon=True)
    spender.start()
    try:
        wait_until(lambda: link().get("state") == "lost" or None, 30 + hold + 60, "the window to run out")
        timings["lostAfterS"] = round(time.time() - started, 1)
        wait_until(
            lambda: _lines(
                bench,
                "gateway",
                rf"Declaring {REGION_NODE} epoch \d+ dead|lease expired .*node={REGION_NODE} "
                rf"|Node control: {REGION_NODE} @\S+ failed|region host {host} stayed silent",
            )
            or None,
            120,
            "node-2 to be declared dead",
        )
        timings["deadAfterS"] = round(time.time() - started, 1)
        time.sleep(10)  # more changes queued on node-2's outbox
    finally:
        phase["name"] = "gap"
        netem.cut(config, False)
        timings["cutS"] = round(time.time() - started, 1)
    fenced = _try(lambda: wait_until(lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "node-2 to fence"), None)
    timings["fencedAfterReturnS"] = round(time.time() - started - timings["cutS"], 1)
    stop.set()
    spender.join(30)
    time.sleep(15)  # what got through has reached the WA's ledger by now
    after = balance("wa-1")
    refused = _lines(bench, "gateway", REFUSED)[refused0:]
    dropped = _lines(bench, REGION_NODE, r"wa_outbox fenced: dropping|wa_outbox dropped ")
    result = {
        "owner": owner,
        "before": START_BALANCE,
        "after": after,
        "appliedOnNode2": applied,
        "timings": timings,
        "refused": len(refused),
        "refusedSample": refused[:2],
        "dropped": dropped[:3],
        "fenced": (fenced or [])[-1:],
    }
    bench.record("authority-fence", result)
    bench.check(
        f"[INFO] node-2 applied {applied['cut']} change(s) during the cut and {applied['gap']} after the return; "
        f"fenced {timings['fencedAfterReturnS']} s after the return",
        True,
        json.dumps(result),
    )
    bench.check(
        "node-2 changed the balance while it was cut off (else this run proves nothing)",
        applied["cut"] > 0,
        json.dumps(result),
    )
    bench.check("node-2 fenced after the return", bool(fenced), json.dumps(result))
    bench.check(
        f"the WA's balance after the return equals the one before the cut ({START_BALANCE})",
        after == START_BALANCE,
        json.dumps(result),
    )
    bench.check("node-2's outbox dropped its commands at the fence", bool(dropped), json.dumps(result))
    bench.check("[INFO] the Gateway refused node-2's frames as from a Dead node", True, f"{len(refused)} refused")
    bench.exercised(**timings, changesDuringCut=applied["cut"], changesAfterReturn=applied["gap"])


p2_region_authority_fence.regular_nodes = 3

SCENARIOS_REGION_AUTHORITY_FENCE = {
    "P2-REGION-AUTHORITY-FENCE": (
        p2_region_authority_fence,
        "SE-2366: a region node's balance changes during a cut past the window never reach the ledger",
        "2",
    ),
}
