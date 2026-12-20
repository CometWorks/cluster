"""SE-2199 / SE-2197: a real link cut between the two regions of the multi-region rig, with players on both relays.

``P2-REGION-LINK-LOSS`` needs the rig with ``CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=2
CLUSTER_MR_HOLD_SECONDS=30`` and the delay on. The main host (region ``home``) runs the Gateway, the Registry, the
World Authority and node-1; the remote host (region ``far``) runs the region relay, node-2 and node-3. The cut is netem
loss 100 % on everything the delay covers (node, control and region link ports), so the region's nodes keep running
and the region relay keeps its local clients, as on a real cut; ssh and the clients' own links to their relays stay.

Client 1 joins through the main relay, client 2 through the region relay, and both characters are moved onto node-2,
so client 1 plays across the link and client 2 locally.

1. Short cut (30 s; the window opens about 15 s in and holds 30 s): the window says ``held``, balancing is paused, client 2 keeps moving on
   node-2, client 1 moves again after the return, no lease expires, no handover starts, the probes keep their owners.
2. Flapping: four 3 s cuts with 3 s between; no lease expires, both clients are still in the game.
3. A cut 0.3 s into a handover of a 3,000-block grid from node-1 to node-2: one owner afterwards.
4. Long cut (past the window): the window runs out, node-1 recovers the region's probes from the main-host copies of
   their saves, both clients leave the game, the region nodes fence after the return, and client 2 rejoins through
   the main relay.
"""

from __future__ import annotations

import json
import os
import threading
import time

from cluster import ClusterError, wait_until
from scenarios_core import _handover_url, _lines

import base64
import urllib.request

import netem
import remote as multiregion
from clients import REMOTE_PASSWORD, REMOTE_USER
from ownership import copies as entity_copies, discard_vs_thaw, live_owners
from rigconfig import load

REGION_NODES = ("node-2", "node-3")
SHORT_CUT_S = 30
FENCE = r"registry epoch fenced|registry rejection is terminal|node admission failed terminally|registration heartbeat rejected"


def in_game(bench, client_id: int) -> bool:
    """One plain read of the client's character, without the Remote client's 503 retries and back-off: True while
    it has a living character, False on a 503, an error or no answer."""
    auth = base64.b64encode(f"{REMOTE_USER}:{REMOTE_PASSWORD}".encode()).decode()
    request = urllib.request.Request(
        f"{bench.clients[client_id].url}/v1/character",
        headers={"Authorization": "Basic " + auth},
    )
    try:
        with urllib.request.urlopen(request, timeout=5) as response:
            character = json.loads(response.read().decode() or "null")
    except Exception:  # noqa: BLE001 - a 503 or no answer: not in the game
        return False
    return bool(character) and character.get("state") != "dead"


def leave_times(bench, clients, started: float, timeout: float) -> dict:
    """Each client's own leave time in seconds since ``started`` (None: still in the game at the timeout)."""
    left = {c: None for c in clients}
    deadline = time.time() + timeout
    while time.time() < deadline and any(v is None for v in left.values()):
        for c in clients:
            if left[c] is None and not in_game(bench, c):
                left[c] = round(time.time() - started, 1)
        time.sleep(1)
    return left


def p2_region_link_loss(bench) -> None:
    """SE-2199, see the module docstring."""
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
    timings: dict = {}

    def cut(lost: bool) -> None:
        netem.cut(config, lost)

    bench.start_cluster()
    bench.quiesce(timeout=120)
    for client_id, gateway in ((1, None), (2, multiregion.region_listen())):
        bench.start_client(client_id, remote_port=24157 + client_id, gateway=gateway)
    for client_id in (1, 2):
        bench.check(f"client {client_id} spawned", bool(bench.wait_spawned(client_id)))

    def place(entity):
        rows = bench.entity_owner(bench.diag("entities"), entity)
        return rows[0] if len(rows) == 1 else None

    def character_place(client_id):
        entity = bench._server_character(client_id)
        return place(entity) if entity else None

    # Both characters onto node-2.
    bench.cluster.post("/automatic/pause")
    for client_id in (1, 2):
        where = wait_until(
            lambda: character_place(client_id),
            120,
            f"client {client_id}'s character owner",
        )
        if where[0] != "node-2":
            bench.cluster.post(
                _handover_url(
                    bench, where[1], source=where[0], target="node-2", client=client_id
                ),
                timeout=300,
            )
            wait_until(
                lambda: (character_place(client_id) or ("",))[0] == "node-2" or None,
                300,
                f"client {client_id}'s character on node-2",
            )
    bench.quiesce(timeout=120)
    bench.record("characters", {c: character_place(c) for c in (1, 2)})
    bench.check(
        "both characters play on node-2 (client 1 across the link, client 2 locally)",
        all((character_place(c) or ("",))[0] == "node-2" for c in (1, 2)),
    )

    def spawn(node: str, x: int, blocks: int = 20) -> int:
        grid = bench.cluster.node(
            node,
            f"/trash-test-spawn?x={x}&y=0&z=0&builtBy=0&static=true&blocks={blocks}",
            "POST",
        )["grid"]
        wait_until(lambda: place(grid), 120, f"the probe on {node}")
        return grid

    probes = {
        name: spawn(name, x)
        for name, x in (("node-1", 820000), ("node-2", 700000), ("node-3", 760000))
    }
    bench.quiesce(timeout=120)

    def owners():
        return {name: place(grid) for name, grid in probes.items()}

    def regions():
        answer = bench.cluster.get("/admin/v1/regions")
        return answer.get("data", answer)

    def link():
        return next(
            (row for row in regions().get("linkLoss") or [] if row.get("host") == host),
            {},
        )

    def registry_states():
        status = bench.cluster.get("/registry/status")
        rows = status.get("nodes") or status.get("Nodes") or []
        return {
            row.get("node", row.get("Node")): str(row.get("state", row.get("State")))
            for row in rows
        }

    def handovers() -> int:
        # Region moves don't count: once balancing resumes, the region tier may move a unit without players to the
        # region its owners play from (SE-2195 §6.2), such as node-3's partition 2. The cut did not start that one.
        moved = int(regions().get("regionMoves") or 0)
        return len(bench.cluster.get("/registry/handovers/history") or []) - moved

    expired = lambda: len(
        _lines(bench, "gateway", r"lease expired partition=")
    )  # noqa: E731
    before = owners()
    if not all(before.values()):
        # SE-2199: place() folds a stale node section, no row and two rows into None. Say which, with the Gateway's
        # per-node query outcome and how long the /diag call took, so an unplaced probe can be told from a node query
        # that failed or ran slow (NodeCallTimeout is 10 s).
        started = time.time()
        snapshot = bench.diag("entities")
        bench.record(
            "probes-unplaced-before",
            {
                "diagSeconds": round(time.time() - started, 2),
                "nodes": [
                    {
                        k: node.get(k)
                        for k in (
                            "nodeId",
                            "state",
                            "stale",
                            "sectionError",
                            "lastHeartbeatAgeMs",
                        )
                    }
                    for node in snapshot.get("nodes", [])
                ],
                "rows": {
                    name: entity_copies(snapshot, grid) for name, grid in probes.items()
                },
                "ownersAgain": owners(),
            },
        )
    bench.check(
        "every probe has one owner before the cuts",
        all(before.values()),
        json.dumps(before),
    )
    bench.assert_move_probe(1, "client 1 before the cuts")
    bench.assert_move_probe(2, "client 2 before the cuts")

    # 1. Short cut, inside the window. The automatic loop runs (the probes are pinned by nothing else moving
    # them in 20 s) so its pause is observable.
    expired_before, handovers_before = expired(), handovers()
    bench.cluster.post("/automatic/resume")
    started = time.time()
    cut(True)
    # The return comes from a timer, so the cut lasts SHORT_CUT_S whatever the probes below take. The window opens a
    # lease TTL (15 s) plus the Registry's sweep after the cut and lasts the hold, so 30 s ends well inside it.
    restore = threading.Timer(SHORT_CUT_S, cut, args=(False,))
    restore.start()
    try:
        held = wait_until(
            lambda: (lambda r: r if r.get("state") == "held" else None)(link()),
            SHORT_CUT_S - 2,
            "the link-loss window to open",
        )
        timings["short.heldAfterS"] = round(time.time() - started, 1)
        # The flag is set by the next balance pass, a few seconds after the window opens.
        try:
            during = wait_until(
                lambda: (lambda d: d if d.get("balancingPaused") else None)(regions()),
                8,
                "balancing to show paused",
            )
        except ClusterError:
            during = regions()
        # The server-side probe reads characters through the main side, which cannot see node-2 now: ask client 2.
        time.sleep(5)
        local = {
            "inGame": in_game(bench, 2),
            "client1InGame": in_game(bench, 1),
            "atS": round(time.time() - started, 1),
        }
    finally:
        restore.join()
        timings["short.cutS"] = round(time.time() - started, 1)
    across = {
        "skipped": "client 1 is across the cut; its stall is expected, the check is that it moves again"
    }
    back = time.time()
    wait_until(
        lambda: link().get("state") == "up" or None,
        60,
        "the window to close after the return",
    )
    timings["short.upAfterReturnS"] = round(time.time() - back, 1)
    resumed = wait_until(
        lambda: (lambda r: r if not r.get("balancingPaused") else None)(regions()),
        120,
        "balancing to resume after the quiet",
    )
    timings["short.balancingResumedAfterReturnS"] = round(time.time() - back, 1)
    try:
        recovered = wait_until(
            lambda: (lambda r: r if r.get("passed") else None)(bench.move_probe(1)),
            120,
            "client 1 to move again after the return",
        )
        timings["short.client1BackAfterReturnS"] = round(time.time() - back, 1)
    except ClusterError:
        recovered = None  # a check below; the later cases still run
    bench.cluster.post("/automatic/pause")
    time.sleep(5)
    after = owners()
    bench.record(
        "short-cut",
        {
            "held": held,
            "during": during,
            "local": local,
            "across": across,
            "recovered": recovered,
            "resumed": resumed,
            "after": after,
        },
    )
    bench.check(
        "short cut: /admin/v1/regions said held with seconds left",
        held.get("holdSecondsLeft") is not None and 0 < held["holdSecondsLeft"] <= hold,
        json.dumps(held),
    )
    bench.check(
        "short cut: balancing showed paused during the cut",
        bool(during.get("balancingPaused")),
        json.dumps(during)[:400],
    )
    bench.check(
        "short cut: client 2 stayed in the game on node-2 through the region relay during the cut",
        local["inGame"],
        json.dumps(local),
    )
    bench.check(
        "short cut: client 2 is still in the game after the return",
        bench.living_character(2) is not None,
    )
    bench.assert_move_probe(2, "client 2 after the short cut")
    bench.record("short-cut-client1-during", across)
    bench.check("short cut: client 1 moved again after the return", bool(recovered))
    bench.check("short cut: balancing resumed after the return", bool(resumed))
    bench.check("short cut: no lease expired", expired() == expired_before)
    bench.check(
        "short cut: no handover started",
        handovers() == handovers_before,
        f"{handovers_before} -> {handovers()}",
    )
    bench.check(
        "short cut: every probe kept its owner",
        after == before,
        json.dumps({"before": before, "after": after}),
    )
    bench.check(
        "short cut: no region node fenced",
        not any(_lines(bench, name, FENCE) for name in REGION_NODES),
    )

    # 2. Flapping: four 3 s cuts, 3 s apart.
    time.sleep(35)
    expired_before = expired()
    for _ in range(4):
        cut(True)
        try:
            time.sleep(3)
        finally:
            cut(False)
        time.sleep(3)
    time.sleep(15)
    flaps = owners()
    bench.check(
        "flapping: no lease expired and every probe kept its owner",
        expired() == expired_before and flaps == before,
        json.dumps(flaps),
    )
    bench.check(
        "flapping: both clients are still in the game",
        all(bench.living_character(c) is not None for c in (1, 2)),
    )
    bench.check(
        "flapping: no region node fenced",
        not any(_lines(bench, name, FENCE) for name in REGION_NODES),
    )

    # 3. A cut 0.3 s into a cross-region handover node-1 -> node-2 of a 3,000-block grid.
    time.sleep(35)
    big = spawn("node-1", 640000, 3000)
    _, partition = place(big)
    answers = {}

    def hand():
        try:
            answers["ok"] = bench.cluster.post(
                _handover_url(
                    bench, partition, clientless=True, source="node-1", target="node-2"
                ),
                timeout=300,
            )
        except ClusterError as error:
            answers["error"] = str(error)

    worker = threading.Thread(target=hand)
    worker.start()
    time.sleep(0.3)
    cut(True)
    try:
        time.sleep(20)
    finally:
        cut(False)
    # SE-2235: a body still in flight lands when the link returns, so a snapshot at the end cannot see a second copy
    # that lived for 0.3 s. Ownership is polled from the return until 40 s after it, and the logs are checked below.
    # Only live copies count as two owners: a target that holds a frozen, never-committed import copy until the
    # abort discards it owns nothing yet. Those frozen doubles are kept as evidence (test_ownership.py proves the
    # check still fails on two live copies).
    returned, polls, doubled, frozen_doubles = time.time(), 0, [], []
    while time.time() - returned < 40 or worker.is_alive():
        seen = entity_copies(bench.diag("entities"), big)
        polls += 1
        live = live_owners(seen)
        if len(live) > 1:
            doubled.append({"atS": round(time.time() - returned, 2), "places": live})
        elif len(seen) > 1:
            frozen_doubles.append(
                {"atS": round(time.time() - returned, 2), "copies": seen}
            )
        if time.time() - returned > 320:
            break
        time.sleep(0.1)
    worker.join(1)
    wait_until(
        lambda: link().get("state") == "up" or None,
        60,
        "the window to close after the handover cut",
    )
    time.sleep(10)
    big_places = bench.entity_owner(bench.diag("entities"), big)
    # The precise form: the target never imports a transfer whose source the Gateway thawed.
    thawed = {
        line.split("transferId=")[1].split()[0]
        for line in _lines(
            bench, "gateway", rf"partition={partition} state=source-thawed"
        )
    }
    imported = sorted(
        {
            transfer
            for transfer in thawed
            if _lines(
                bench,
                "node-2",
                rf"handover_phase transferId={transfer} .*phase=import_activate",
            )
        }
    )
    # How long the frozen double was seen (poll every ~0.1 s plus a /diag round trip), and, per aborted transfer,
    # the target's discard against the source's thaw: the discard must come first, unless it was a no-op (the
    # prepare-import never reached the target, which the Gateway fenced before the thaw).
    frozen_span = (
        round(frozen_doubles[-1]["atS"] - frozen_doubles[0]["atS"], 2)
        if frozen_doubles
        else None
    )
    phase = rf"handover_phase transferId=\S+ partition={partition} .*phase="
    order = discard_vs_thaw(
        _lines(bench, "node-2", phase + "discard"),
        _lines(bench, "node-1", phase + "thaw"),
    )
    bench.record(
        "handover-cut",
        {
            "answers": answers,
            "places": big_places,
            "polls": polls,
            "doubled": doubled,
            "frozenDoubles": frozen_doubles,
            "frozenDoubleSeenS": frozen_span,
            "frozenDoublePolls": len(frozen_doubles),
            "discardVsThaw": order,
            "thawedTransfers": sorted(thawed),
            "importedAfterThaw": imported,
        },
    )
    bench.check(
        "cut during a cross-region handover: the grid has exactly one owner afterwards",
        len(big_places) == 1,
        json.dumps(big_places),
    )
    bench.check(
        "cut during a cross-region handover: never two live owners while the link returned"
        f" ({polls} polls over 40 s)",
        not doubled,
        json.dumps(doubled)[:400],
    )
    bench.check(
        "cut during a cross-region handover: every aborted import was discarded before the source thawed",
        all(row["discardBeforeThawMs"] >= 0 or row["noop"] for row in order),
        json.dumps(order),
    )
    bench.check(
        "cut during a cross-region handover: the target imported no transfer whose source was thawed",
        not imported,
        json.dumps(imported),
    )

    # 4. Long cut, past the window. The region's partitions need a copy of their newest save on the main host first.
    time.sleep(35)
    region_partitions = {name: place(probes[name])[1] for name in REGION_NODES}
    for name, region_partition in region_partitions.items():
        bench.cluster.node(
            name, f"/save-capture?partition={region_partition}", method="POST"
        )

    def main_copy(region_partition):
        newest = bench.cluster.get(
            f"/registry/saves/newest?partition={region_partition}"
        )
        holders = set((newest or {}).get("LocationHolders", {}).values())
        return newest if holders & {"node-1", "wa-1"} else None

    copies = {
        p: wait_until(
            lambda p=p: main_copy(p), 180, f"a main-host copy of partition {p}"
        )
        for p in region_partitions.values()
    }
    bench.record(
        "main-copies", {p: c.get("LocationHolders") for p, c in copies.items()}
    )
    started = time.time()
    cut(True)
    left: dict = {}
    watcher = threading.Thread(
        target=lambda: left.update(leave_times(bench, (1, 2), started, 300)),
        daemon=True,
    )
    watcher.start()
    try:
        wait_until(
            lambda: link().get("state") == "lost" or None,
            30 + hold + 60,
            "the window to run out",
        )
        timings["long.lostAfterS"] = round(time.time() - started, 1)
        recovered = wait_until(
            lambda: (
                lambda o: (
                    o
                    if all(o.get(n) and o[n][0] == "node-1" for n in REGION_NODES)
                    else None
                )
            )({n: place(probes[n]) for n in REGION_NODES}),
            240,
            "node-1 to recover the region probes",
        )
        timings["long.recoveredAfterS"] = round(time.time() - started, 1)
        states = registry_states()
        watcher.join(320)
        timings.update({f"long.client{c}LeftAfterS": t for c, t in left.items()})
        gone = all(t is not None for t in left.values())
    finally:
        cut(False)
        timings["long.cutS"] = round(time.time() - started, 1)
    fenced = wait_until(
        lambda: all(_lines(bench, name, FENCE) for name in REGION_NODES) or None,
        120,
        "the region nodes to fence after the late return",
    )
    time.sleep(10)
    final = {
        name: bench.entity_owner(bench.diag("entities"), grid)
        for name, grid in probes.items()
    }
    bench.record(
        "long-cut",
        {"recovered": recovered, "states": states, "final": final, "link": link()},
    )
    bench.check(
        "long cut: the window ran out (state lost)",
        "long.lostAfterS" in timings,
        json.dumps(timings),
    )
    bench.check(
        "long cut: the region nodes were declared Dead",
        all(states.get(name) not in ("Active", "0") for name in REGION_NODES),
        json.dumps(states),
    )
    bench.check(
        "long cut: node-1 recovered the region probes from saves",
        bool(recovered),
        json.dumps(recovered),
    )
    bench.check("long cut: both clients left the game", bool(gone))
    bench.check(
        "long cut: the region nodes fenced on their late heartbeat", bool(fenced)
    )
    bench.check(
        "long cut: every probe has exactly one owner afterwards",
        all(len(rows) == 1 for rows in final.values()),
        json.dumps(final),
    )
    # Client 2 rejoins, now through the main relay.
    rejoin = time.time()
    bench.kill_client(2)
    bench.start_client(2, remote_port=24159)
    bench.check(
        "long cut: client 2 rejoined through the main relay",
        bool(bench.wait_spawned(2)),
    )
    timings["long.rejoinS"] = round(time.time() - rejoin, 1)
    bench.record("timings", timings)
    print(json.dumps(timings, indent=1))
    bench.exercised(holdSeconds=hold, timings=timings)


p2_region_link_loss.regular_nodes = 3

SCENARIOS_REGION_LINK_LOSS = {
    "P2-REGION-LINK-LOSS": (
        p2_region_link_loss,
        "SE-2199: a real cut of the region link with players on both relays (SE-2197)",
        "2",
    ),
}
