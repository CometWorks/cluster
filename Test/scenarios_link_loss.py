"""SE-2197: link loss to a region host, freeze and resume (Plan/MultiRegion.md §11).

``P2-LINK-LOSS`` boots wa-1 and three regular nodes. node-1 and node-2 register on host ``eu1``, which the Gateway knows
as a region host with a 30 s link-loss window (``CLUSTER_REGION_LINK_HOSTS=eu1=30``); node-3 is on the main host. The
cut is a SIGSTOP of both region nodes: to the Registry that is exactly a lost link, every heartbeat of the host stops.
(The nodes stop simulating as well, which a real cut does not do; the Registry side is what this proves.)

1. A cut shorter than the window: the region nodes stay Active, their partitions keep their owners, no lease expires,
   /admin/v1/regions says ``held`` with the seconds left, balancing pauses with ``link-loss eu1``, a handover into the
   host is refused; after SIGCONT the window closes and nothing was lost.
2. A flapping link: two 18 s cuts with a 2 s return between; the second continues the first window.
3. A cut during a handover out of the region host: afterwards the grid has exactly one owner.
4. A cut longer than the window: the region nodes are declared Dead, node-3 recovers their partitions from the copies
   of their saves on the main host, and after SIGCONT the region nodes fence on their next heartbeat.
"""

from __future__ import annotations

import json
import os
import signal
import threading
import time

from cluster import ClusterError, wait_until
from scenarios_core import _lines

HOLD_SECONDS = 30
REGION = ("node-1", "node-2")
FENCE = r"registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"


def p2_link_loss(bench) -> None:
    """SE-2197, see the module docstring."""
    bench.cluster.config.gateway_env["CLUSTER_REGION_LINK_HOSTS"] = (
        f"eu1={HOLD_SECONDS}"
    )
    for name in REGION:
        bench.cluster.config.node_env_by_id[name] = {
            **bench.cluster.config.node_env_by_id.get(name, {}),
            "CLUSTER_NODE_HOST": "eu1",
        }
    bench.start_cluster()
    bench.quiesce(timeout=120)
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}

    def place(entity):
        places = bench.entity_owner(bench.diag("entities"), entity)
        return places[0] if len(places) == 1 else None

    def places(entity):
        return bench.entity_owner(bench.diag("entities"), entity)

    def spawn(node: str, x: int, blocks: int = 20) -> int:
        grid = bench.cluster.node(
            node,
            f"/trash-test-spawn?x={x}&y=0&z=0&builtBy=0&static=true&blocks={blocks}",
            "POST",
        )["grid"]
        wait_until(lambda: place(grid), 120, f"the probe on {node}")
        return grid

    probes = {
        "node-1": spawn("node-1", 700000),
        "node-2": spawn("node-2", 760000),
        "node-3": spawn("node-3", 820000),
    }
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    probes = {
        wait_until(lambda: place(grid), 60, "a probe owner")[0]: grid
        for grid in probes.values()
    }
    bench.record("probes", probes)

    def pids():
        return {name: bench.cluster._node_pid(name) for name in REGION}

    def cut():
        for name, pid in pids().items():
            if not pid:
                raise ClusterError(f"{name} is not running, so it cannot be cut")
            os.kill(pid, signal.SIGSTOP)

    def restore():
        for pid in pids().values():
            if pid:
                os.kill(pid, signal.SIGCONT)

    def regions():
        answer = bench.cluster.get("/admin/v1/regions")
        return answer.get("data", answer)  # the admin envelope

    def link():
        return next(
            (row for row in regions().get("linkLoss") or [] if row["host"] == "eu1"), {}
        )

    def owners():
        return {name: place(grid) for name, grid in probes.items()}

    def registry_states():
        status = bench.cluster.get("/registry/status")
        rows = status.get("nodes") or status.get("Nodes") or []
        return {
            row.get("node", row.get("Node")): str(row.get("state", row.get("State")))
            for row in rows
        }

    expired = lambda: len(
        _lines(bench, "gateway", r"lease expired partition=")
    )  # noqa: E731
    before = owners()
    bench.check(
        "every probe has one owner before the cuts",
        all(before.values()),
        json.dumps(before),
    )

    # 1. Short cut: about 20 s, past the 10 s lease TTL, inside the window. The automatic loop runs through it (it is
    # suspended elsewhere so nothing moves the probes): its balance pass logs the pause reason. That pass waits on the
    # frozen nodes' reports, so the line may come only at the return, as "link-loss eu1 (quiet after its return)".
    expired_before = expired()
    bench.cluster.post("/automatic/resume")
    cut()
    try:
        held = wait_until(
            lambda: (lambda r: r if r.get("state") == "held" else None)(link()),
            30,
            "the link-loss window to open",
        )
        time.sleep(3)
        during = link()
        refused = None
        try:
            bench.cluster.post(
                f"/handover?source={nodes['node-3'].control}&target={nodes['node-1'].control}"
                f"&backend={nodes['node-1'].backend}&partition={before['node-3'][1]}"
                f"&clientless=true",
                timeout=60,
            )
        except ClusterError as error:
            refused = str(error)
    finally:
        restore()
    wait_until(
        lambda: link().get("state") == "up" or None,
        60,
        "the window to close after the return",
    )
    paused = wait_until(
        lambda: (
            _lines(bench, "gateway", r"Balancing paused: link-loss eu1") or [None]
        )[-1],
        40,
        "the balancer's link-loss pause",
    )
    bench.cluster.post("/automatic/pause")
    time.sleep(5)
    after = owners()
    bench.record(
        "short-cut",
        {
            "held": held,
            "during": during,
            "refused": refused,
            "paused": paused,
            "after": after,
        },
    )
    bench.check(
        "short cut: /admin/v1/regions said held with seconds left",
        held.get("holdSecondsLeft") is not None
        and 0 < held["holdSecondsLeft"] <= HOLD_SECONDS,
        json.dumps(held),
    )
    bench.check(
        "short cut: balancing paused with link-loss eu1",
        "link-loss eu1" in str(paused),
        str(paused),
    )
    bench.check(
        "short cut: a handover into the held host was refused",
        refused is not None and "link-loss" in refused,
        str(refused)[:300],
    )
    bench.check("short cut: no lease expired", expired() == expired_before)
    bench.check(
        "short cut: every probe kept its owner",
        after == before,
        json.dumps({"before": before, "after": after}),
    )
    bench.check(
        "short cut: the region nodes are still Active",
        all(registry_states().get(name) in ("Active", "0") for name in REGION),
        json.dumps(registry_states()),
    )
    bench.check(
        "short cut: no region node fenced",
        not any(_lines(bench, name, FENCE) for name in REGION),
    )
    bench.check(
        "short cut: the Gateway logged the window and the return",
        bool(
            _lines(
                bench,
                "gateway",
                r"link-loss: no heartbeat from any node of region host eu1",
            )
        )
        and bool(
            _lines(
                bench, "gateway", r"link-loss: region host eu1 is back .* nothing lost"
            )
        ),
    )

    # 2. Flapping: 18 s cut, 2 s up, 18 s cut. Each cut outlasts the lease TTL plus the Registry's expiry sweep, so each
    # opens the window; the second opens inside the 30 s quiet, continues the first window and still ends inside it.
    time.sleep(35)  # past the quiet of the first return, so this is a new window
    expired_before = expired()
    cut()
    time.sleep(18)
    restore()
    time.sleep(2)
    cut()
    try:
        time.sleep(18)
    finally:
        restore()
    wait_until(
        lambda: link().get("state") == "up" or None,
        60,
        "the window to close after the flaps",
    )
    time.sleep(5)
    flaps = owners()
    bench.check(
        "flapping: the second cut continued the first window",
        bool(_lines(bench, "gateway", r"the link flapped: the window continues")),
    )
    bench.check(
        "flapping: no lease expired and every probe kept its owner",
        expired() == expired_before and flaps == before,
        json.dumps(flaps),
    )

    # 3. A cut during a handover node-1 -> node-3 of a 3,000-block grid.
    time.sleep(35)
    big = spawn("node-1", 640000, 3000)
    _, partition = place(big)
    answers = {}

    def hand():
        try:
            answers["ok"] = bench.cluster.post(
                f"/handover?source={nodes['node-1'].control}&target={nodes['node-3'].control}"
                f"&backend={nodes['node-3'].backend}&partition={partition}&clientless=true",
                timeout=300,
            )
        except ClusterError as error:
            answers["error"] = str(error)

    worker = threading.Thread(target=hand)
    worker.start()
    time.sleep(0.3)
    cut()
    try:
        time.sleep(20)
    finally:
        restore()
    worker.join(320)
    wait_until(
        lambda: link().get("state") == "up" or None,
        60,
        "the window to close after the handover cut",
    )
    time.sleep(10)
    bench.record("handover-cut", {"answers": answers, "places": places(big)})
    bench.check(
        "cut during handover: the grid has exactly one owner afterwards",
        len(places(big)) == 1,
        json.dumps(places(big)),
    )

    # 4. Long cut: past the window. The region partitions need a copy of their newest save on the main host first.
    time.sleep(35)
    region_partitions = {
        name: place(grid)[1] for name, grid in probes.items() if name in REGION
    }
    for name, region_partition in region_partitions.items():
        bench.cluster.node(
            name, f"/save-capture?partition={region_partition}", method="POST"
        )

    def main_copy(region_partition):
        newest = bench.cluster.get(
            f"/registry/saves/newest?partition={region_partition}"
        )
        holders = set((newest or {}).get("LocationHolders", {}).values())
        return newest if "node-3" in holders or "wa-1" in holders else None

    copies = {
        p: wait_until(
            lambda p=p: main_copy(p), 180, f"a main-host copy of partition {p}"
        )
        for p in region_partitions.values()
    }
    bench.record(
        "main-copies", {p: c.get("LocationHolders") for p, c in copies.items()}
    )
    bench.check(
        "long cut: the newest save of every region partition has a copy on a main-host node",
        True,
    )
    cut()
    try:
        wait_until(
            lambda: link().get("state") == "lost" or None,
            10 + HOLD_SECONDS + 30,
            "the window to run out",
        )
        recovered = wait_until(
            lambda: (
                lambda o: (
                    o if all(o.get(n) and o[n][0] == "node-3" for n in REGION) else None
                )
            )({name: place(probes[name]) for name in REGION}),
            240,
            "node-3 to recover the region probes",
        )
        states = registry_states()
    finally:
        restore()
    fenced = wait_until(
        lambda: all(_lines(bench, name, FENCE) for name in REGION) or None,
        120,
        "the region nodes to fence after the late return",
    )
    time.sleep(10)
    final = {name: places(grid) for name, grid in probes.items()}
    bench.record(
        "long-cut",
        {"recovered": recovered, "states": states, "final": final, "link": link()},
    )
    bench.check(
        "long cut: the Gateway logged the window running out",
        bool(
            _lines(
                bench,
                "gateway",
                r"link-loss: region host eu1 stayed silent for the whole",
            )
        ),
    )
    bench.check(
        "long cut: the region nodes were declared Dead",
        all(states.get(name) not in ("Active", "0") for name in REGION),
        json.dumps(states),
    )
    bench.check(
        "long cut: node-3 recovered the region partitions from saves",
        bool(recovered),
        json.dumps(recovered),
    )
    bench.check(
        "long cut: the region nodes fenced on their late heartbeat", bool(fenced)
    )
    bench.check(
        "long cut: every probe has exactly one owner afterwards",
        all(len(rows) == 1 for rows in final.values()),
        json.dumps(final),
    )
    bench.exercised(holdSeconds=HOLD_SECONDS)


p2_link_loss.regular_nodes = 3

SCENARIOS_LINK_LOSS = {
    "P2-LINK-LOSS": (
        p2_link_loss,
        "SE-2197: region host link loss: hold inside the window, takeover after it",
        "2",
    ),
}
