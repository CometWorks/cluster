"""SE-2199: the handover of a partition with a client aboard, per direction, on the multi-region rig.

``P2-REMOTE-CLIENT-HANDOVER`` needs the rig with ``CLUSTER_MR_REMOTE_SERVING=2``: node-1 and node-2 on the main host,
node-3 and node-4 on the remote host. One bare-bones client joins through the main relay; automatic balancing is
paused. Its character's partition is handed node-1 -> node-2 -> node-1 (main-main), then node-1 -> node-3 (main-remote),
node-3 -> node-4 -> node-3 (remote-remote) and node-3 -> node-1 (remote-main), ``ROUNDS`` times after one warm-up round.

It is a measurement, run with and without the delay and with ``CLUSTER_MR_IMPAIR=loss1``. Recorded per direction: the
median total (begun -> released) and p95, the median time between consecutive transfer states from the Gateway's
records, and what the client saw: the longest gap between state-sync packets for its character (Remote's handover
observation, ``maxStateSyncGapMs``) and the delivery pauses over 200 ms. Checks: every handover released and the
character still lives on its target.
"""

from __future__ import annotations

import json
import os
import statistics
import time

from cluster import wait_until
from scenarios_core import _handover_url

ROUNDS = int(os.environ.get("CLIENT_HANDOVER_ROUNDS", "5"))
CLIENT = 1


def _percentile(values: list[float], q: float) -> float:
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(round(q * (len(ordered) - 1))))]


def p2_remote_client_handover(bench) -> None:
    """SE-2199, see the module docstring."""
    bench.start_cluster()
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    regular = sorted(name for name in nodes if name.startswith("node-"))
    bench.check("four regular nodes (two per host)", len(regular) == 4, json.dumps(regular))
    if len(regular) != 4:
        return
    main, remote = ("node-1", "node-2"), ("node-3", "node-4")
    api = bench.start_client(CLIENT, render=False)
    bench.wait_spawned(CLIENT)

    def place():
        entity = bench._server_character(CLIENT)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    side = lambda name: "main" if name in main else "remote"  # noqa: E731
    seen = {row["TransferId"] for row in bench.cluster.get("/registry/handovers/history") or []}
    rows: dict[str, list[dict]] = {}
    failed = []

    def move(target: str, measured: bool) -> None:
        nonlocal seen
        source, partition = wait_until(place, 120, "the client's character owner")
        if source == target:
            return
        entity = bench._server_character(CLIENT)
        api.start_handover_observation(entity)
        started = time.time()
        try:
            bench.cluster.post(_handover_url(bench, partition, source=source, target=target, client=CLIENT), timeout=300)
        except Exception as error:  # noqa: BLE001 - recorded and checked below
            failed.append({"source": source, "target": target, "error": str(error)[:300]})
            return
        wait_until(lambda: (place() or ("",))[0] == target or None, 120, f"the character on {target}")
        time.sleep(2)  # let the client's observation see the target's state syncs settle
        observation = api.get_handover_observation()
        history = bench.cluster.get("/registry/handovers/history") or []
        new = [row for row in history if row["TransferId"] not in seen and row.get("Partition") == partition]
        seen |= {row["TransferId"] for row in history}
        if not new:
            failed.append({"source": source, "target": target, "error": "no transfer record"})
            return
        states = [(s["State"], s["AtMs"]) for s in new[-1]["States"]]
        if not measured:
            return
        rows.setdefault(f"{side(source)}-{side(target)}", []).append({
            "source": source, "target": target, "wallS": round(time.time() - started, 2), "states": states,
            "maxStateSyncGapMs": observation.get("maxStateSyncGapMs"),
            "deliveryPauses": observation.get("deliveryPauses"),
            "recreations": observation.get("entityRecreations"), "maxPositionError": observation.get("maxPositionError")})

    for round_ in range(1 + ROUNDS):
        measured = round_ > 0
        for target in ("node-2", "node-1", "node-3", "node-4", "node-3", "node-1"):
            move(target, measured)
    bench.record("client-handovers", rows)

    summary = {}
    for label, legs in rows.items():
        totals = [dict(leg["states"]).get("released", leg["states"][-1][1]) for leg in legs]
        gaps: dict[str, list[float]] = {}
        for leg in legs:
            for (a, at_a), (b, at_b) in zip(leg["states"], leg["states"][1:]):
                gaps.setdefault(f"{a}>{b}", []).append(at_b - at_a)
        syncs = [leg["maxStateSyncGapMs"] for leg in legs if leg["maxStateSyncGapMs"] is not None]
        summary[label] = {
            "n": len(legs), "medianMs": statistics.median(totals), "p95Ms": _percentile(totals, 0.95),
            "stateGapsMedianMs": {k: round(statistics.median(v)) for k, v in gaps.items()},
            "clientMaxStateSyncGapMedianMs": round(statistics.median(syncs), 1) if syncs else None,
            "clientMaxStateSyncGapMaxMs": round(max(syncs), 1) if syncs else None,
            "clientDeliveryPauses": sum(leg["deliveryPauses"] or 0 for leg in legs),
        }
    bench.record("client-handover-summary", summary)
    print("client handover summary:", json.dumps(summary))
    bench.check("every client handover released", not failed, json.dumps(failed[:5]))
    bench.check("all four directions measured", len(summary) == 4, json.dumps(sorted(summary)))
    bench.check("the client's character still lives", bench.living_character(CLIENT) is not None)
    bench.exercised(summary=summary)


p2_remote_client_handover.regular_nodes = 4

SCENARIOS_REMOTE_CLIENT_HANDOVER = {
    "P2-REMOTE-CLIENT-HANDOVER": (p2_remote_client_handover,
                                  "SE-2199: client handover per direction (main/remote), state times and client freeze",
                                  "2"),
}
