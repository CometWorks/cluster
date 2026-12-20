"""SE-2199: three regions on the multi-region rig: handovers between the two remote regions, one region cut while the
other plays, and the balancer's region affinity with three regions.

``P2-THREE-REGION`` needs the rig with a second remote host (``CLUSTER_MR_BED_HOSTS=3`` on the namespace bed) and
``CLUSTER_MR_REGIONS=1``: node-1 on the main host (region ``home``), node-2 on the remote host (``far``), node-3 on the
second remote host (``west``), and a region relay on each remote host. Client 1 joins through the main relay, client 2
through ``far``'s relay and client 3 through ``west``'s; each is teleported into a partition of its own.

1. Handovers: client 2's partition ``far`` -> ``west`` -> ``far`` (``ROUNDS`` times, the region-to-region legs), then
   ``home`` <-> ``west``; each released, the median total per direction recorded.
2. Cut ``far`` (``CUT_S``, shorter than the hold window) with each client's character in its own region: client 3 keeps
   moving on ``west`` throughout, client 2 stays in the game on ``far`` through its own relay, no lease expires and
   every probe keeps its owner.
3. Affinity: each remote client's partition is put in the other remote region, then automatic balancing runs for up
   to ``AFFINITY_S``. Recorded: where each partition ends and the region moves the Gateway counts.
"""

from __future__ import annotations

import json
import os
import statistics
import threading
import time

from cluster import ClusterError, wait_until
from scenarios_core import _handover_url, _lines
from scenarios_region_link_loss import in_game

import netem
import remote as multiregion
from rigconfig import load

ROUNDS = int(os.environ.get("THREE_REGION_ROUNDS", "3"))
CUT_S = int(os.environ.get("THREE_REGION_CUT_S", "30"))
AFFINITY_S = int(os.environ.get("THREE_REGION_AFFINITY_S", "300"))
NODE_OF = {"home": "node-1", "far": "node-2", "west": "node-3"}


def p2_three_region(bench) -> None:
    """SE-2199, see the module docstring."""
    regions = multiregion.region_names() if multiregion.regions() else []
    bench.check(
        "runs on the three-region rig (CLUSTER_MR_REGIONS=1, a second remote host)",
        len(regions) == 3,
        json.dumps(regions),
    )
    if len(regions) != 3:
        return
    config = load()
    far_host = config.remotes[0].side
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    for client_id, region in enumerate(regions, start=1):
        api = bench.start_client(
            client_id,
            remote_port=24157 + client_id,
            render=False,
            gateway=multiregion.region_listen(region),
        )
        spawned = bench.wait_spawned(client_id)
        bench.check(
            f"client {client_id} spawned through the {region} relay", bool(spawned)
        )
        x, y, z = (spawned or {}).get("position") or (0.0, 0.0, 0.0)
        api.character_teleport(float(x) + 40_000 * client_id, float(y), float(z))

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    def character(client_id):
        return place(bench._server_character(client_id))

    seen = {
        row["TransferId"]
        for row in bench.cluster.get("/registry/handovers/history") or []
    }
    legs: dict[str, list[float]] = {}
    failed = []

    def move(client_id: int, target: str, label: str | None = None) -> None:
        nonlocal seen
        source, partition = wait_until(
            lambda: character(client_id), 120, f"client {client_id}'s character owner"
        )
        if source == target:
            return
        try:
            bench.cluster.post(
                _handover_url(
                    bench, partition, source=source, target=target, client=client_id
                ),
                timeout=300,
            )
            wait_until(
                lambda: (character(client_id) or ("",))[0] == target or None,
                120,
                f"client {client_id}'s character on {target}",
            )
        except Exception as error:  # noqa: BLE001 - recorded and checked below
            failed.append(
                {
                    "client": client_id,
                    "source": source,
                    "target": target,
                    "error": str(error)[:300],
                }
            )
            return
        history = bench.cluster.get("/registry/handovers/history") or []
        new = [
            row
            for row in history
            if row["TransferId"] not in seen and row.get("Partition") == partition
        ]
        seen |= {row["TransferId"] for row in history}
        if label and new:
            states = dict((s["State"], s["AtMs"]) for s in new[-1]["States"])
            legs.setdefault(label, []).append(
                states.get("released", max(states.values()))
            )

    # Each client's character in its own region.
    for client_id, region in enumerate(regions, start=1):
        move(client_id, NODE_OF[region])
    bench.quiesce(timeout=120)
    bench.record("start", {c: character(c) for c in (1, 2, 3)})

    # 1. Handovers between the regions.
    for _ in range(ROUNDS):
        move(2, "node-3", "far-west")
        move(2, "node-2", "west-far")
    for _ in range(ROUNDS):
        move(1, "node-3", "home-west")
        move(1, "node-1", "west-home")
    summary = {
        k: {"n": len(v), "medianMs": statistics.median(v), "maxMs": max(v)}
        for k, v in legs.items()
    }
    bench.record("handovers", summary)
    print("three-region handovers:", json.dumps(summary))
    bench.check(
        "every handover between the regions released",
        not failed,
        json.dumps(failed[:5]),
    )
    bench.check(
        "far <-> west measured both ways",
        {"far-west", "west-far"} <= set(summary),
        json.dumps(summary),
    )

    # 2. Cut far while west plays.
    probes = {}
    for node, x in (("node-1", 820000), ("node-2", 700000), ("node-3", 760000)):
        grid = bench.cluster.node(
            node,
            f"/trash-test-spawn?x={x}&y=0&z=0&builtBy=0&static=true&blocks=20",
            "POST",
        )["grid"]
        wait_until(lambda: place(grid), 120, f"the probe on {node}")
        probes[node] = grid
    bench.quiesce(timeout=120)
    owners = lambda: {
        node: (place(grid) or ("",))[0] for node, grid in probes.items()
    }  # noqa: E731
    before = owners()
    expired = lambda: len(
        _lines(bench, "gateway", r"lease expired partition=")
    )  # noqa: E731
    expired_before = expired()
    bench.assert_move_probe(3, "client 3 before the far cut")
    started = time.time()
    netem.cut(config, True, far_host)
    restore = threading.Timer(CUT_S, netem.cut, args=(config, False, far_host))
    restore.start()
    during = {}
    try:
        time.sleep(min(10, CUT_S / 3))
        during["client2InGame"] = in_game(bench, 2)
        during["client3InGame"] = in_game(bench, 3)
        report = bench.assert_move_probe(3, "client 3 during the far cut")
        during["client3Moves"] = bool(report.get("ran")) and all(
            leg["moved"] for leg in (report.get("legs") or {}).values()
        )
        during["atS"] = round(time.time() - started, 1)
    finally:
        restore.join()
    back = time.time()
    try:
        wait_until(
            lambda: bench.move_probe(1).get("ran") or None,
            120,
            "client 1 to move after the return",
        )
        during["client1BackAfterReturnS"] = round(time.time() - back, 1)
    except ClusterError:
        during["client1BackAfterReturnS"] = None
    time.sleep(5)
    after = owners()
    bench.record("cut-far", {"before": before, "after": after, **during})
    bench.check("cut far: client 3 kept moving on west", during["client3Moves"])
    bench.check("cut far: client 3 stayed in the game", during["client3InGame"])
    bench.check(
        "cut far: client 2 stayed in the game through the far relay",
        during["client2InGame"],
    )
    bench.check(
        "cut far: no lease expired",
        expired() == expired_before,
        json.dumps({"before": expired_before, "after": expired()}),
    )
    bench.check(
        "cut far: every probe kept its owner",
        after == before,
        json.dumps({"before": before, "after": after}),
    )
    bench.check(
        "cut far: client 1 moves again after the return",
        during["client1BackAfterReturnS"] is not None,
    )

    # 3. Affinity: the remote clients' partitions swapped, then the balancer runs.
    move(2, "node-3")
    move(3, "node-2")

    def regions_data():
        return (bench.cluster.get("/admin/v1/regions") or {}).get("data") or {}

    moves_before = regions_data().get("regionMoves")
    bench.cluster.post("/automatic/resume")
    started = time.time()
    home = (
        lambda: (character(2) or ("",))[0] == "node-2"
        and (character(3) or ("",))[0] == "node-3"
    )  # noqa: E731
    try:
        wait_until(
            lambda: home() or None,
            AFFINITY_S,
            "both remote clients back in their regions",
        )
        settled = round(time.time() - started, 1)
    except ClusterError:
        settled = None
    bench.cluster.post("/automatic/pause")
    data = regions_data()
    bench.record(
        "affinity",
        {
            "settledS": settled,
            "where": {c: character(c) for c in (1, 2, 3)},
            "regionMovesBefore": moves_before,
            "regions": data,
        },
    )
    bench.check(
        f"affinity: each remote client's partition went back to its region within {AFFINITY_S} s",
        settled is not None,
        json.dumps({c: character(c) for c in (1, 2, 3)}),
    )
    for client_id in (1, 2, 3):
        bench.check(
            f"client {client_id} is still in the game",
            bench.living_character(client_id) is not None,
        )
    bench.exercised(handovers=summary, cut=during.get("atS"), affinitySettledS=settled)


p2_three_region.regular_nodes = 3

SCENARIOS_THREE_REGION = {
    "P2-THREE-REGION": (
        p2_three_region,
        "SE-2199: three regions: far<->west handovers, one region cut while the other plays, affinity",
        "2",
    ),
}


def p2_three_region_reserve(bench) -> None:
    """SE-2199 / SE-2196: two region reserves with three regions.

    Needs ``CLUSTER_MR_RESERVE=far=8,west=7`` on the three-region rig; the Gateway's member limit is the bench's 16.
    Clients 2 (far) and 3 (west) join first, then client 1 through home: 2 online + 7 + 6 held = 15, one slot open.
    A fourth client through the home relay then finds 3 online + 13 held = 16, the cap: it is refused with the
    reserve's reason. A fifth through far's relay is admitted (3 online + west's 6 held), since its own region's
    reserve does not count against it. Equal reserves cannot show both: 2r < 16 and 2r + 1 >= 16 have no integer r.
    """
    regions = multiregion.region_names() if multiregion.regions() else []
    reserve = os.environ.get("CLUSTER_MR_RESERVE", "")
    bench.check(
        "runs on the three-region rig with CLUSTER_MR_RESERVE=far=8,west=7",
        len(regions) == 3 and reserve.replace(" ", "") == "far=8,west=7",
        json.dumps([regions, reserve]),
    )
    if len(regions) != 3 or reserve.replace(" ", "") != "far=8,west=7":
        return
    bench.start_cluster()
    for client_id, region in ((2, "far"), (3, "west"), (1, "home")):
        bench.start_client(
            client_id,
            remote_port=24157 + client_id,
            render=False,
            gateway=multiregion.region_listen(region),
        )
        bench.check(
            f"client {client_id} spawned through the {region} relay",
            bool(bench.wait_spawned(client_id)),
        )
    refusal = (
        r"through region home: All open slots are reserved for players of other regions"
    )
    before = len(_lines(bench, "gateway", refusal))
    refused = None
    try:
        bench.start_client(4, remote_port=24161, render=False, timeout=180)
        try:
            bench.wait_spawned(4, timeout=90)
            refused = False
        except Exception:  # noqa: BLE001 - not spawning is what is expected
            refused = True
    except Exception:  # noqa: BLE001 - the client gave up on the join
        refused = True
    lines = _lines(bench, "gateway", refusal)
    bench.record("home-join", {"refused": refused, "lines": lines[before:][:3]})
    bench.check("a fourth client through the home relay is refused", refused is True)
    bench.check(
        "the Gateway gave the reserve as the reason",
        len(lines) > before,
        json.dumps(lines[-3:])[:400],
    )
    bench.kill_client(4)
    bench.start_client(
        5, remote_port=24162, render=False, gateway=multiregion.region_listen("far")
    )
    bench.check(
        "a client through the far relay is still admitted", bool(bench.wait_spawned(5))
    )
    for client_id in (1, 2, 3, 5):
        bench.check(
            f"client {client_id} is still in the game",
            bench.living_character(client_id) is not None,
        )
    bench.exercised(refusals=lines[before:][:3])


p2_three_region_reserve.regular_nodes = 3
SCENARIOS_THREE_REGION["P2-THREE-REGION-RESERVE"] = (
    p2_three_region_reserve,
    "SE-2199: two region reserves with three regions: home refused, far admitted",
    "2",
)
