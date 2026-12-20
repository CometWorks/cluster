"""SE-2199: the handover of a partition with a client aboard, per direction, on the multi-region rig.

``P2-REMOTE-CLIENT-HANDOVER`` needs the rig with ``CLUSTER_MR_REMOTE_SERVING=2``: node-1 and node-2 on the main host,
node-3 and node-4 on the remote host. One bare-bones client joins through the main relay; automatic balancing is
paused. Its character's partition is handed node-1 -> node-2 -> node-1 (main-main), then node-1 -> node-3 (main-remote),
node-3 -> node-4 -> node-3 (remote-remote) and node-3 -> node-1 (remote-main), ``ROUNDS`` times after one warm-up round.

Without the rig (no ``CLUSTER_MR``) it runs on one host with the link-delay knob, as P2-REMOTE-HANDOVER does: node-1
and node-2 are the remote pair (``CLUSTER_TEST_LINK_DELAY_MS``, the same ``CLUSTER_TEST_LINK_PEER_PORTS``), node-3 and
node-4 the main host.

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
from scenarios_core import _handover_url, _unadopted_clients

ROUNDS = int(os.environ.get("CLIENT_HANDOVER_ROUNDS", "5"))
RIG = bool(os.environ.get("CLUSTER_MR"))
LINK_DELAY_MS = int(os.environ.get("SE2192_LINK_DELAY_MS", "220"))
JITTER_MS = int(os.environ.get("SE2192_JITTER_MS", "20"))
# SE-2237, Docs/MultiRegion.md: the link round trips on each direction's critical path, per segment of a handover with
# a client aboard. capture: begun -> captured (a remote source's capture call: one crossing, its answer gzipped to about
# 4.5 KB fits the initial window; before 472f674 the 28 KB answer took a second slow-start round). import: captured -> imported (the call and the target's grant check; the client
# sessions' node-link binding moves meanwhile). client: imported -> adopted (one adopt-ready call per client that the
# target answers once it adopted the client; to a main target, whose import is fast, the remote source's detach ack that
# the binding move waits for). finish: adopted -> unfrozen (a remote target's commit; for a main target nothing crosses
# the link: the remote source's tee and release complete after the client is unfrozen).
LINK_ROUND_TRIPS = {
    "main-remote": {"capture": 0, "import": 2, "client": 1, "finish": 1},
    "remote-remote": {"capture": 1, "import": 2, "client": 1, "finish": 1},
    "remote-main": {"capture": 1, "import": 0, "client": 1, "finish": 0},
}
# SE-2237's budget over main <-> main, in round trips: on total time for the remote targets, on the client's freeze
# for remote -> main (whose source release comes after the client is back).
BUDGET_ROUND_TRIPS = {"main-remote": 4, "remote-remote": 5}
FREEZE_BUDGET_ROUND_TRIPS = {"remote-main": 2}
# With CLUSTER_MR_IMPAIR=loss1 a lost segment costs a TCP retransmission timeout (200 ms minimum on Linux, about one
# round trip here) in a few handovers, so a median moves by chance. Under loss the budgets bound the p95 instead, with
# one round trip more for that retransmission.
LOSS = os.environ.get("CLUSTER_MR_IMPAIR", "").startswith("loss")
CLIENT = 1


def _percentile(values: list[float], q: float) -> float:
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(round(q * (len(ordered) - 1))))]


def p2_remote_client_handover(bench) -> None:
    """SE-2199, see the module docstring."""
    main, remote = (
        (("node-1", "node-2"), ("node-3", "node-4"))
        if RIG
        else (("node-3", "node-4"), ("node-1", "node-2"))
    )
    if not RIG:
        nodes = {node.node_id: node for node in bench.cluster.config.nodes}
        ports = ",".join(nodes[name].control.rpartition(":")[2] for name in remote)
        for name in remote:
            bench.cluster.config.node_env_by_id[name] = {
                **bench.cluster.config.node_env_by_id.get(name, {}),
                "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
                "CLUSTER_TEST_LINK_JITTER_MS": str(JITTER_MS),
                "CLUSTER_TEST_LINK_PEER_PORTS": ports,
            }
    bench.start_cluster()
    if not RIG:
        bench.record(
            "config",
            bench.cluster.handover_config(
                {"regionLink.rttMs": str(LINK_DELAY_MS + JITTER_MS)}
            ),
        )
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    regular = sorted(name for name in nodes if name.startswith("node-"))
    bench.check(
        "four regular nodes (two per host)", len(regular) == 4, json.dumps(regular)
    )
    if len(regular) != 4:
        return
    api = bench.start_client(CLIENT, render=False)
    bench.wait_spawned(CLIENT)

    def place():
        entity = bench._server_character(CLIENT)
        rows = bench.entity_owner(bench.diag("entities"), entity) if entity else []
        return rows[0] if len(rows) == 1 else None

    side = lambda name: "main" if name in main else "remote"  # noqa: E731
    seen = {
        row["TransferId"]
        for row in bench.cluster.get("/registry/handovers/history") or []
    }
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
            bench.cluster.post(
                _handover_url(
                    bench, partition, source=source, target=target, client=CLIENT
                ),
                timeout=300,
            )
        except Exception as error:  # noqa: BLE001 - recorded and checked below
            failed.append(
                {"source": source, "target": target, "error": str(error)[:300]}
            )
            return
        wait_until(
            lambda: (place() or ("",))[0] == target or None,
            120,
            f"the character on {target}",
        )
        time.sleep(
            2
        )  # let the client's observation see the target's state syncs settle
        observation = api.get_handover_observation()
        history = bench.cluster.get("/registry/handovers/history") or []
        new = [
            row
            for row in history
            if row["TransferId"] not in seen and row.get("Partition") == partition
        ]
        seen |= {row["TransferId"] for row in history}
        if not new:
            failed.append(
                {"source": source, "target": target, "error": "no transfer record"}
            )
            return
        states = [(s["State"], s["AtMs"]) for s in new[-1]["States"]]
        if not measured:
            return
        rows.setdefault(f"{side(source)}-{side(target)}", []).append(
            {
                "source": source,
                "target": target,
                "wallS": round(time.time() - started, 2),
                "states": states,
                "maxStateSyncGapMs": observation.get("maxStateSyncGapMs"),
                "deliveryPauses": observation.get("deliveryPauses"),
                "recreations": observation.get("entityRecreations"),
                "maxPositionError": observation.get("maxPositionError"),
            }
        )

    unadopted_before = len(_unadopted_clients(bench))
    for round_ in range(1 + ROUNDS):
        measured = round_ > 0
        a, b = main
        c, d = remote
        for target in (b, a, c, d, c, a):
            move(target, measured)
    bench.record("client-handovers", rows)

    summary = {}
    for label, legs in rows.items():
        totals = [
            dict(leg["states"]).get("released", leg["states"][-1][1]) for leg in legs
        ]
        gaps: dict[str, list[float]] = {}
        for leg in legs:
            for (a, at_a), (b, at_b) in zip(leg["states"], leg["states"][1:]):
                gaps.setdefault(f"{a}>{b}", []).append(at_b - at_a)
        syncs = [
            leg["maxStateSyncGapMs"]
            for leg in legs
            if leg["maxStateSyncGapMs"] is not None
        ]
        summary[label] = {
            "n": len(legs),
            "medianMs": statistics.median(totals),
            "p95Ms": _percentile(totals, 0.95),
            "stateGapsMedianMs": {
                k: round(statistics.median(v)) for k, v in gaps.items()
            },
            "clientMaxStateSyncGapMedianMs": (
                round(statistics.median(syncs), 1) if syncs else None
            ),
            "clientMaxStateSyncGapMaxMs": round(max(syncs), 1) if syncs else None,
            "clientMaxStateSyncGapP95Ms": (
                round(_percentile(syncs, 0.95), 1) if syncs else None
            ),
            "clientDeliveryPauses": sum(leg["deliveryPauses"] or 0 for leg in legs),
        }
    bench.record("client-handover-summary", summary)
    _check_round_trips(bench, rows, summary)
    print("client handover summary:", json.dumps(summary))
    bench.check("every client handover released", not failed, json.dumps(failed[:5]))
    bench.check(
        "all four directions measured", len(summary) == 4, json.dumps(sorted(summary))
    )
    unadopted = _unadopted_clients(bench, unadopted_before)
    bench.check(
        "every client aboard a handover was adopted where its partition went",
        not unadopted,
        json.dumps(unadopted[:5]),
    )
    bench.check(
        "the client's character still lives", bench.living_character(CLIENT) is not None
    )
    bench.exercised(summary=summary)


def _segments(states: dict[str, float]) -> dict[str, float]:
    """A transfer's time in each segment of LINK_ROUND_TRIPS, from its state times."""
    return {
        "capture": states["captured"] - states["begun"],
        "import": states["imported"] - states["captured"],
        "client": states["adopted"] - states["imported"],
        "finish": states["unfrozen"] - states["adopted"],
    }


def _check_round_trips(bench, rows: dict[str, list[dict]], summary: dict) -> None:
    """SE-2237: each direction within its budget over main <-> main, and each segment within its round trips."""
    if "main-main" not in summary:
        return
    rtt = LINK_DELAY_MS + JITTER_MS
    local = summary["main-main"]
    segments = {
        label: {
            name: statistics.median(
                _segments(dict(leg["states"]))[name] for leg in legs
            )
            for name in ("capture", "import", "client", "finish")
        }
        for label, legs in rows.items()
    }
    counted = {
        label: {
            name: round((ms - segments["main-main"][name]) / LINK_DELAY_MS)
            for name, ms in parts.items()
        }
        for label, parts in segments.items()
        if label != "main-main"
    }
    bench.record(
        "segments",
        {"ms": segments, "round-trips": counted, "expected": LINK_ROUND_TRIPS},
    )
    print("link round trips per segment:", json.dumps(counted))
    total, freeze = (
        ("p95Ms", "clientMaxStateSyncGapP95Ms")
        if LOSS
        else ("medianMs", "clientMaxStateSyncGapMedianMs")
    )
    extra = 1 if LOSS else 0
    for label, n in BUDGET_ROUND_TRIPS.items():
        if label in summary:
            bench.check(
                f"{label}: a client handover takes at most {n + extra} round trips ({(n + extra) * rtt} ms) longer "
                f"than main-main ({total})",
                summary[label][total] <= local[total] + (n + extra) * rtt,
                json.dumps({label: summary[label][total], "main-main": local[total]}),
            )
    for label, n in FREEZE_BUDGET_ROUND_TRIPS.items():
        if label in summary and summary[label][freeze] is not None:
            bench.check(
                f"{label}: the client is frozen at most {n + extra} round trips longer than main-main ({freeze})",
                summary[label][freeze] <= (local[freeze] or 0) + (n + extra) * rtt,
                json.dumps({label: summary[label][freeze], "main-main": local[freeze]}),
            )
    for label, expected in LINK_ROUND_TRIPS.items():
        if label in counted:
            bench.check(
                f"{label}: crosses the link no more often than MultiRegion.md counts {expected}",
                all(counted[label][name] <= n for name, n in expected.items()),
                json.dumps({"counted": counted[label], "ms": segments[label]}),
            )


p2_remote_client_handover.regular_nodes = 4

SCENARIOS_REMOTE_CLIENT_HANDOVER = {
    "P2-REMOTE-CLIENT-HANDOVER": (
        p2_remote_client_handover,
        "SE-2199: client handover per direction (main/remote), state times and client freeze",
        "2",
    ),
}
