"""SE-2445: a region node the Registry declared Dead, which does not hear of the fence for 40 s after the link returns,
gets none of its voxel edits into the world and drops them when it fences.

``P2-REGION-VOXEL-GAP`` needs the rig of ``P2-REGION-AUTHORITY-FENCE`` (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=30``, delay on) in plain mode (no ``CLUSTER_MR_TUNNEL``): the
row filters one port, and in tunnel mode all traffic between the hosts is WireGuard's.

1. The region link is cut. node-2 writes one voxel cube of an asteroid every 2 s; its voxel outbox holds the entries.
2. The window runs out and the Registry declares node-2's epoch Dead.
3. The link returns except the Gateway's control port from the region host, for 40 s. node-2's heartbeat cannot get
   its 409, so it does not fence, and it goes on writing the cube.
4. The Gateway's port returns and node-2 fences. Then node-1 writes the cube, as a live node may.

Checks: the World Authority's journal of the asteroid and node-1's copy of the cube stay as they were, node-2 drops its
voxel outbox at the fence (0.3.60 kept it for a restart to replay), and node-1's own edit is appended afterwards.
The entries do not reach the World Authority on the bed: each outbox pass asks the Registry for the World Authority's
endpoint first, so the held port holds them too, and the race between a pass and the heartbeat's 409 after the
return is too narrow to hit. The World Authority's refusal of a Dead epoch is covered by the Registry self-test
``voxel-epoch-fence``.

A node restarted on the Dead epoch's data root would replay the same entries, but a managed cluster never restarts a
failed node id (the Registry answers ``node_id_retired``; a new id starts on a new data root), so that route is covered
by the Registry self-test ``voxel-epoch-fence`` only.
"""

from __future__ import annotations

import json
import os
import shlex
import threading
import time

from cluster import wait_until
from scenarios_core import _lines

import netem
import remote as multiregion
from rigconfig import load
from scenarios_region_authority_fence import CUBE, CUBE_SIZE, FENCE, VOXEL_REFUSED, _try

REGION_NODE = "node-2"
ASTEROID = 2_100_000
VOXEL_DROPPED = r"voxel_outbox dropped operation=|voxel_outbox fenced: dropped"
GAP_SECONDS = 40


def _hold_registry(config, port: int, on: bool) -> None:
    """Drop (or stop dropping) what the region host sends to the Gateway's control port."""
    sudo = "" if netem.namespaced(config.remote) else "sudo -n "
    rule = f"OUTPUT -p tcp --dport {port} -j DROP"
    netem.run(config.remote, f"{sudo}iptables {'-I' if on else '-D'} {rule}", check=on)


def p2_region_voxel_gap(bench) -> None:
    """SE-2445, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold > 0
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
        and not netem.tunnel()
    )
    bench.check(
        "runs on the two-region rig in plain mode with two region nodes, a hold window and the delay on",
        ready,
        json.dumps(
            {"regions": multiregion.regions(), "hold": hold, "tunnel": netem.tunnel()}
        ),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    bench.start_cluster()
    bench.quiesce(timeout=120)
    bench.cluster.post("/automatic/pause")

    def link():
        answer = bench.cluster.get("/admin/v1/regions")
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    def dead() -> bool:
        rows = _try(lambda: bench.cluster.get("/registry/nodes"), []) or []
        rows = rows.get("data", rows) if isinstance(rows, dict) else rows
        return any(
            row.get("Node") == REGION_NODE and row.get("State") in (2, "Dead")
            for row in rows
        )

    storage = bench.cluster.node(
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ASTEROID}&y={ASTEROID}&z={ASTEROID}&radius=60&seed=29",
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

    control = bench.cluster.node_endpoint(REGION_NODE)
    token = bench.cluster.config.admin_token()
    mined = {"cut": 0, "gap": 0}
    phase = {"name": "cut"}
    stop = threading.Event()

    def mine() -> None:
        # From the region host over ssh: it reaches node-2's control endpoint locally, and ssh stays up through the cut.
        while not stop.is_set():
            content = 30 + (sum(mined.values()) * 37) % 200
            command = (
                f"curl -s -m 5 -X POST --data '' -H {shlex.quote('Authorization: Bearer ' + token)} "
                f"'http://{control}/cluster/voxel-test-write?{cube}&content={content}&material=1'"
            )
            if '"hash"' in (
                _try(
                    lambda: multiregion.ssh(config, command, timeout=20, check=False),
                    "",
                )
                or ""
            ):
                mined[phase["name"]] += 1
            stop.wait(2)

    wait_until(
        lambda: cube_hash(REGION_NODE) and cube_hash("node-1"),
        180,
        "the asteroid on node-2 and node-1",
    )
    terrain = cube_hash("node-1")
    tail = journal_tail()
    refused0 = len(_lines(bench, "wa-1", VOXEL_REFUSED))
    port = int(bench.cluster.config.gateway_control.rpartition(":")[2])
    result: dict = {
        "terrainBefore": terrain,
        "journalTailBefore": tail,
        "gatewayControlPort": port,
    }
    started = time.time()
    held = False
    netem.cut(config, True)
    miner = threading.Thread(target=mine, daemon=True)
    miner.start()
    try:
        wait_until(
            lambda: link().get("state") == "lost" or None,
            30 + hold + 60,
            "the window to run out",
        )
        wait_until(lambda: dead() or None, 120, "node-2 to be Dead")
        result["deadAfterS"] = round(time.time() - started, 1)
        _hold_registry(config, port, True)
        held = True
    finally:
        phase["name"] = "gap"
        netem.cut(config, False)
        result["cutS"] = round(time.time() - started, 1)
    try:
        # The gap: node-2 reaches the World Authority but hears nothing from the Registry.
        time.sleep(GAP_SECONDS)
        result["fencedDuringGap"] = bool(_lines(bench, REGION_NODE, FENCE))
        result["journalTailAfterGap"] = journal_tail()
        result["terrainAfterGap"] = cube_hash("node-1")
    finally:
        if held:
            _hold_registry(config, port, False)
        stop.set()
        miner.join(30)
    result["mined"] = mined
    result["fenced"] = bool(
        _try(
            lambda: wait_until(
                lambda: _lines(bench, REGION_NODE, FENCE) or None, 120, "fence"
            )
        )
    )
    refused = _lines(bench, "wa-1", VOXEL_REFUSED)[refused0:]
    dropped = _lines(bench, REGION_NODE, VOXEL_DROPPED)
    result.update(
        voxelRefused=len(refused),
        voxelRefusedSample=refused[:2],
        voxelDropped=dropped[:3],
    )
    # A live node's edit is still appended.
    before_live = journal_tail()
    live = _try(
        lambda: bench.cluster.node(
            "node-1", f"/voxel-test-write?{cube}&content=99&material=1", "POST"
        ),
        {},
    )
    result["liveWrite"] = bool(live and live.get("hash"))
    result["journalTailAfterLiveWrite"] = _try(
        lambda: wait_until(
            lambda: (lambda t: t if t is not None and t > (before_live or 0) else None)(
                journal_tail()
            ),
            60,
            "node-1's edit on the WA",
        )
    )
    bench.record("voxel-gap", result)
    evidence = json.dumps(result)
    bench.check(
        "node-2 wrote the cube during the cut and the gap (else this run proves nothing)",
        mined["cut"] > 0 and mined["gap"] > 0,
        evidence,
    )
    # Each outbox pass asks the Registry for the World Authority's endpoint first, so while the Gateway's port is held
    # nothing is sent; what is left is the race between a pass and the heartbeat's 409 once the port returns, which
    # the bed has not hit. The Registry self-test voxel-epoch-fence covers the World Authority's refusal.
    bench.check(
        f"[INFO] node-2 fenced during the gap: {result['fencedDuringGap']}; entries refused by the WA: {len(refused)}",
        True,
        evidence,
    )
    bench.check(
        "SE-2445: the WA's journal of the asteroid gained no entry of the Dead epoch",
        tail is not None and result["journalTailAfterGap"] == tail,
        evidence,
    )
    bench.check(
        "SE-2445: node-1's cube after the gap equals the one before the cut",
        terrain is not None and result["terrainAfterGap"] == terrain,
        evidence,
    )
    bench.check(
        "SE-2445: node-2 dropped its voxel outbox at the fence (or the WA refused it)",
        bool(dropped),
        evidence,
    )
    bench.check(
        "a live node's edit afterwards reaches the WA's journal",
        result["liveWrite"] and result["journalTailAfterLiveWrite"] is not None,
        evidence,
    )
    bench.exercised(
        cubesDuringCut=mined["cut"], cubesInGap=mined["gap"], voxelRefused=len(refused)
    )


p2_region_voxel_gap.regular_nodes = 3

SCENARIOS_REGION_VOXEL_GAP = {
    "P2-REGION-VOXEL-GAP": (
        p2_region_voxel_gap,
        "SE-2445: a region node declared Dead that hears of the fence late gets no voxel edit into the world",
        "2",
    ),
}
