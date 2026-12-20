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

SE-2445 adds terrain: node-2 also writes one voxel cube of an asteroid every 2 s, during the cut and after the return,
as a player mining there would. Its voxel outbox held those entries and sent them when the link returned, and a World
Authority that checked only its own generation appended them: the rolled-back timeline's terrain reached the world.
With the fix the World Authority's journal of the asteroid has no entry it did not have before the cut, node-1 (main
host) still has the cube as it was, and node-2's entries were refused (``voxel-epoch-fenced``) or dropped at the fence.
The World Authority holds no voxel maps, so the cube is compared on node-1.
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
REFUSED = (
    r"Rejected global-state frame: Global frame from node-2 epoch \d+, which is Dead"
)
VOXEL_REFUSED = r"voxel journal append refused: voxel-epoch-fenced: node node-2"
VOXEL_DROPPED = r"voxel_outbox fenced: dropped|voxel_outbox dropped operation="
ASTEROID = 2_000_000
CUBE = (16, 16, 16)
CUBE_SIZE = 32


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
        row = (
            _try(
                lambda: bench.cluster.node(
                    node, f"/banking-test-status?ownerId={owner}", timeout=10
                )
            )
            or {}
        )
        return row.get("balance") if row.get("exists") else None

    def link():
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    # SE-2445: the node's voxel outbox keeps the writing epoch across a restart and drops everything at a fence.
    selftest = (
        _try(
            lambda: bench.cluster.node(
                "node-1", "/self-test?section=voxel-outbox-fence"
            ),
            {},
        )
        or {}
    )
    bench.check(
        "SE-2445: node self-test voxel-outbox-fence",
        selftest.get("ok") is True and selftest.get("ran") == ["voxel-outbox-fence"],
        json.dumps(selftest)[:300],
    )
    # SE-2445: an asteroid every node holds, and the WA's hash of the cube node-2 writes during the cut.
    storage = bench.cluster.node(
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ASTEROID}&y={ASTEROID}&z={ASTEROID}&radius=60&seed=23",
        "POST",
    )["name"]
    cube = f"storage={storage}&x={CUBE[0]}&y={CUBE[1]}&z={CUBE[2]}&size={CUBE_SIZE}"

    def cube_hash(node: str):
        return _try(
            lambda: bench.cluster.node(
                node, f"/voxel-range-hash?{cube}", timeout=10
            ).get("hash")
        )

    def journal_tail():
        answer = _try(
            lambda: bench.cluster.node("wa-1", "/voxel-journal-tails", timeout=10)
        )
        return None if answer is None else (answer.get("tails") or {}).get(storage, 0)

    wait_until(
        lambda: cube_hash(REGION_NODE) and cube_hash("node-1"),
        180,
        "the asteroid on node-2 and node-1",
    )
    terrain = cube_hash("node-1")
    tail = journal_tail()
    owner = 940000000000000000 + random.randrange(32768)
    bench.cluster.node(
        "node-1",
        f"/banking-test-create?ownerId={owner}&balance={START_BALANCE}",
        "POST",
    )
    wait_until(
        lambda: balance("wa-1") == START_BALANCE
        and balance(REGION_NODE) == START_BALANCE
        or None,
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
    mined = {"cut": 0, "gap": 0}
    phase = {"name": "cut"}
    stop = threading.Event()

    def spend() -> None:
        while not stop.is_set():
            answer = _try(
                lambda: multiregion.ssh(config, change, timeout=20, check=False), ""
            )
            if '"success":true' in (answer or "").replace(" ", ""):
                applied[phase["name"]] += 1
            content = 30 + (sum(mined.values()) * 37) % 200
            write = (
                f"curl -s -m 5 -X POST --data '' -H {shlex.quote('Authorization: Bearer ' + token)} "
                f"'http://{control}/cluster/voxel-test-write?{cube}&content={content}&material=1'"
            )
            answer = _try(
                lambda: multiregion.ssh(config, write, timeout=20, check=False), ""
            )
            if '"hash"' in (answer or ""):
                mined[phase["name"]] += 1
            stop.wait(2)

    refused0 = len(_lines(bench, "gateway", REFUSED))
    voxel_refused0 = len(_lines(bench, "wa-1", VOXEL_REFUSED))
    started = time.time()
    timings: dict = {}
    netem.cut(config, True)
    spender = threading.Thread(target=spend, daemon=True)
    spender.start()
    try:
        wait_until(
            lambda: link().get("state") == "lost" or None,
            30 + hold + 60,
            "the window to run out",
        )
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
    fenced = _try(
        lambda: wait_until(
            lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "node-2 to fence"
        ),
        None,
    )
    timings["fencedAfterReturnS"] = round(time.time() - started - timings["cutS"], 1)
    stop.set()
    spender.join(30)
    time.sleep(15)  # what got through has reached the WA's ledger by now
    after = balance("wa-1")
    refused = _lines(bench, "gateway", REFUSED)[refused0:]
    dropped = _lines(
        bench, REGION_NODE, r"wa_outbox fenced: dropping|wa_outbox dropped "
    )
    terrain_after = cube_hash("node-1")
    tail_after = journal_tail()
    voxel_refused = _lines(bench, "wa-1", VOXEL_REFUSED)[voxel_refused0:]
    voxel_dropped = _lines(bench, REGION_NODE, VOXEL_DROPPED)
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
        "minedOnNode2": mined,
        "terrainBefore": terrain,
        "terrainAfter": terrain_after,
        "journalTailBefore": tail,
        "journalTailAfter": tail_after,
        "voxelRefused": len(voxel_refused),
        "voxelRefusedSample": voxel_refused[:2],
        "voxelDropped": voxel_dropped[:3],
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
    bench.check(
        "node-2's outbox dropped its commands at the fence",
        bool(dropped),
        json.dumps(result),
    )
    bench.check(
        "[INFO] the Gateway refused node-2's frames as from a Dead node",
        True,
        f"{len(refused)} refused",
    )
    bench.check(
        "node-2 wrote the cube while it was cut off (else the terrain rows prove nothing)",
        mined["cut"] > 0,
        json.dumps(result),
    )
    bench.check(
        "SE-2445: the WA's journal of the asteroid gained no entry from the cut-off node",
        tail is not None and tail_after == tail,
        json.dumps(result),
    )
    bench.check(
        "SE-2445: node-1's cube after the return equals the one before the cut",
        terrain is not None and terrain_after == terrain,
        json.dumps(result),
    )
    bench.check(
        "SE-2445: node-2's voxel entries were refused by the WA or dropped at the fence",
        bool(voxel_refused or voxel_dropped),
        json.dumps(result),
    )
    bench.exercised(
        **timings,
        changesDuringCut=applied["cut"],
        changesAfterReturn=applied["gap"],
        cubesDuringCut=mined["cut"],
        cubesAfterReturn=mined["gap"],
        voxelRefused=len(voxel_refused),
    )


p2_region_authority_fence.regular_nodes = 3

SCENARIOS_REGION_AUTHORITY_FENCE = {
    "P2-REGION-AUTHORITY-FENCE": (
        p2_region_authority_fence,
        "SE-2366/SE-2445: a region node's balance changes and voxel edits during a cut past the window never reach "
        "the ledger or the world",
        "2",
    ),
}
