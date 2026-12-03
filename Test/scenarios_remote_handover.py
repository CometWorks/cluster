"""SE-2192: handovers and leases with two nodes on a remote host, 220 ± 20 ms from the main host (MultiRegion.md §9, §10).

``P2-REMOTE-HANDOVER`` boots wa-1 and four regular nodes. node-1 and node-2 run with ``CLUSTER_TEST_LINK_DELAY_MS`` and
the same ``CLUSTER_TEST_LINK_PEER_PORTS``: they act as two nodes of one remote host, so every message and call between
them and the main host (the Gateway, the Registry, the WA, node-3 and node-4) takes a round trip of 220 ± 20 ms, and
calls between the two of them none. A grid then moves clientless between every kind of pair, several times:

* main <-> main (node-3, node-4) with ``handover.fetch=via-gateway``, the path from before SE-2192: the baseline;
* remote <-> remote (node-1, node-2) and across (node-1 <-> node-3) with ``handover.fetch=auto``: direct between the
  two remote nodes, through the Gateway across the link (SE-2221).

SE-2221's budget: a handover with a remote node costs at most four link round trips more than main <-> main (about
1.2 s in all at 220 ms), and remote <-> remote no more than main -> remote. A remote <-> remote handover must move
the sector node to node (the target's ``capture_fetch`` from its
peer, the Gateway's capture answer without it). Then the cluster soaks with 500 ms spikes on top of the delay, and no
lease may lapse and no node may be fenced or declared dead.
"""

from __future__ import annotations

import json
import os
import re
import statistics
import time

from cluster import wait_until
from scenarios_core import _lines

LINK_DELAY_MS = int(os.environ.get("SE2192_LINK_DELAY_MS", "220"))
JITTER_MS = int(os.environ.get("SE2192_JITTER_MS", "20"))
SPIKE_MS = int(os.environ.get("SE2192_SPIKE_MS", "500"))
SOAK_SECONDS = int(os.environ.get("SE2192_SOAK_S", "300"))
ROUNDS = int(os.environ.get("SE2192_ROUNDS", "3"))
WARMUP_ROUNDS = int(os.environ.get("SE2192_WARMUP_ROUNDS", "2"))
BLOCKS = int(os.environ.get("SE2192_BLOCKS", "3000"))
BUDGET_ROUND_TRIPS = 4
BUDGET_MS = BUDGET_ROUND_TRIPS * LINK_DELAY_MS
# On the multi-region rig (CLUSTER_MR=1, CLUSTER_MR_REMOTE_SERVING=2) node-3 and node-4 run on the remote host and
# netem on the link between the hosts is the delay, so the test knob and its spikes stay off.
MR = os.environ.get("CLUSTER_MR") == "1"
MAIN, REMOTE = (("node-1", "node-2"), ("node-3", "node-4")) if MR else (("node-3", "node-4"), ("node-1", "node-2"))


def _released(row: dict) -> float | None:
    return next((s["AtMs"] for s in row["States"] if s["State"] == "released"), None)


def _begun(row: dict) -> float | None:
    return next((s["AtMs"] for s in row["States"] if s["State"] == "begun"), None)


def p2_remote_handover(bench) -> None:
    """SE-2192, see the module docstring."""
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    ports = "" if MR else ",".join(nodes[name].control.rpartition(":")[2] for name in REMOTE)
    spike_file = bench.run_root / "link-spike"
    spike_file.unlink(missing_ok=True)
    for name in () if MR else REMOTE:
        bench.cluster.config.node_env_by_id[name] = {
            **bench.cluster.config.node_env_by_id.get(name, {}),
            "CLUSTER_TEST_LINK_DELAY_MS": str(LINK_DELAY_MS),
            "CLUSTER_TEST_LINK_JITTER_MS": str(JITTER_MS),
            "CLUSTER_TEST_LINK_PEER_PORTS": ports,
            "CLUSTER_TEST_LINK_SPIKE_MS": str(SPIKE_MS),
            "CLUSTER_TEST_LINK_SPIKE_FILE": str(spike_file),
        }
    bench.start_cluster()
    # On the rig the remote host's nodes are known (and listed with their own address) only once they serve.
    nodes = {node.node_id: node for node in bench.cluster.config.nodes}
    bench.record("config", bench.cluster.handover_config({"regionLink.rttMs": str(LINK_DELAY_MS + JITTER_MS)}))
    bench.cluster.post("/automatic/pause")
    bench.quiesce(timeout=120)

    def place(entity):
        places = bench.entity_owner(bench.diag("entities"), entity)
        return places[0] if len(places) == 1 else None

    spawned = bench.cluster.node(MAIN[0], f"/trash-test-spawn?x=850000&y=0&z=0&builtBy=0&static=true&blocks={BLOCKS}",
                                 "POST")
    grid = spawned["grid"]
    wait_until(lambda: place(grid), 120, "the probe grid's partition")
    rows: dict[str, list[dict]] = {}

    def move(label: str | None, target: str, fetch: str) -> None:
        bench.cluster.handover_config({"handover.fetch": fetch})
        bench.quiesce(timeout=120)
        source, partition = wait_until(lambda: place(grid), 120, "a single owner for the probe")
        bench.cluster.post(f"/handover?source={nodes[source].control}&target={nodes[target].control}"
                           f"&backend={nodes[target].backend}&partition={partition}&clientless=true", timeout=300)
        wait_until(lambda: (place(grid) or (None,))[0] == target or None, 300, f"the probe to arrive on {target}")
        row = wait_until(lambda: next((r for r in reversed(bench.cluster.get("/registry/handovers/history"))
                                       if int(r["Partition"]) == partition and r["SourceNode"] == source
                                       and r["TargetNode"] == target and _released(r) is not None), None),
                         60, "the released transfer row")
        if label is None:
            return
        states = {s["State"]: s["AtMs"] for s in row["States"]}
        committed = next((at for state, at in states.items() if "committed" in state.lower()), None)
        rows.setdefault(label, []).append({"transfer": row["TransferId"], "source": source, "target": target,
                                           "ms": round(_released(row) - _begun(row), 1), "fetch": fetch,
                                           "committedToReleasedMs": None if committed is None
                                           else round(_released(row) - committed, 1),
                                           "states": states})

    # handover.fetch=auto tells hosts apart by address. On one host (the knob bench, every node on loopback) it cannot,
    # so the legs ask for what auto picks between real hosts: direct between the remote nodes, via-gateway across.
    one_host = len({node.control.rpartition(":")[0] for node in nodes.values()}) == 1
    across, within = ("via-gateway", "direct") if one_host else ("auto", "auto")
    if os.environ.get("SE2192_FETCH"):  # e.g. direct, what auto picked across hosts before SE-2221
        across = within = os.environ["SE2192_FETCH"]
    # Warm-up, not measured: a node's first few imports stage the grid in ~235 ms instead of ~45 (JIT), with or without
    # the delay. WARMUP_ROUNDS of every leg run first, or the cold samples land in whichever leg first reaches a node
    # (remote-remote, both of whose nodes are new to the probe). The probe starts on MAIN[0].
    for round_ in range(WARMUP_ROUNDS + ROUNDS):
        def leg(label: str) -> str | None:
            return None if round_ < WARMUP_ROUNDS else label
        move(leg("main-main"), MAIN[1], "via-gateway")
        move(leg("main-main"), MAIN[0], "via-gateway")
    for round_ in range(WARMUP_ROUNDS + ROUNDS):
        def leg(label: str) -> str | None:
            return None if round_ < WARMUP_ROUNDS else label
        move(leg("main-remote"), REMOTE[0], across)
        move(leg("remote-remote"), REMOTE[1], within)
        move(leg("remote-remote"), REMOTE[0], within)
        move(leg("remote-main"), MAIN[0], across)
    bench.record("handovers", rows)
    medians = {label: statistics.median(r["ms"] for r in legs) for label, legs in rows.items()}
    bench.record("medians", medians)
    print(json.dumps(medians, indent=1))
    round_trips = {label: round((ms - medians["main-main"]) / LINK_DELAY_MS, 1) for label, ms in medians.items()}
    bench.record("round-trips-over-local", round_trips)
    print("link round trips over main-main:", json.dumps(round_trips))
    for label in ("remote-remote", "main-remote", "remote-main"):
        bench.check(f"{label}: a handover takes at most {BUDGET_ROUND_TRIPS} round trips ({BUDGET_MS} ms) longer than "
                    "main-main (median)", medians[label] <= medians["main-main"] + BUDGET_MS, json.dumps(medians))
    # Both legs cross the link about three times, each round trip ± JITTER_MS on its own.
    bench.check(f"remote-remote: no slower than main-remote (median, within {3 * JITTER_MS} ms of jitter)",
                medians["remote-remote"] <= medians["main-remote"] + 3 * JITTER_MS, json.dumps(medians))

    # SE-2221: a node checks each import's (and save copy's) grant with the registry on the connection its heartbeats
    # keep warm. A new HttpClient per check cost a TCP handshake as well: two round trips before every import to a
    # remote node. The knob logs every outgoing call it charges a new connection.
    cold_checks = {name: _lines(bench, name, r"test_link_new_connection to=.* path=/registry/grants/validate")
                   for name in REMOTE}
    bench.check("remote nodes: no grant check opened a new connection to the registry",
                not any(cold_checks.values()), json.dumps({k: len(v) for k, v in cold_checks.items()}))

    # remote <-> remote: the sector went node to node. The Gateway logged the capture as kept (fetch=direct), the
    # target fetched exactly that many bytes from its peer, and no fallback carried it through the Gateway.
    if MR:
        time.sleep(6)  # the remote host's node logs reach this host through a 3 s mirror
    gateway = _lines(bench, "gateway", r"captured .*fetch=direct|direct capture fetch .* failed")
    evidence = []
    for leg in rows["remote-remote"]:
        captured = next((line for line in gateway if leg["transfer"] in line and "captured" in line), None)
        sector = int(re.search(r"sectorBytes=(\d+)", captured).group(1)) if captured else None
        fetched = next((line for line in _lines(bench, leg["target"], r"capture_fetch transferId=" + leg["transfer"])),
                       None)
        fetched_bytes = int(re.search(r"bytes=(\d+)", fetched).group(1)) if fetched else None
        source_port = nodes[leg["source"]].control.rpartition(":")[2]
        evidence.append({**leg, "sectorBytes": sector, "fetchedBytes": fetched_bytes,
                         "fromPeer": bool(fetched and f":{source_port} " in fetched + " ")})
    fallbacks = [line for line in gateway if "failed" in line]
    bench.record("direct-evidence", {"legs": evidence, "fallbacks": fallbacks})
    bench.check("remote-remote: every sector went from the source node to the target node, none through the Gateway",
                all(e["sectorBytes"] and e["fetchedBytes"] == e["sectorBytes"] and e["fromPeer"] for e in evidence)
                and not fallbacks, json.dumps(evidence)[:600])

    # Soak: the delay with a 500 ms spike every 10 s. No lease lapses, no node fenced or declared dead.
    expired_before = len(_lines(bench, "gateway", r"lease expired partition="))
    if not MR:
        spike_file.write_text("on\n")
    time.sleep(SOAK_SECONDS)
    spike_file.unlink(missing_ok=True)
    spikes = {name: len(_lines(bench, name, r"heartbeat_slow ms=")) for name in REMOTE}
    expired = _lines(bench, "gateway", r"lease expired partition=")[expired_before:]
    fenced = {name: _lines(bench, name, r"registry rejection is terminal|node admission failed terminally|registration heartbeat rejected")
              for name in nodes}
    status = bench.cluster.get("/registry/status")
    rows_ = status.get("nodes") or status.get("Nodes") or []
    states = {row.get("node", row.get("Node")): row.get("state", row.get("State")) for row in rows_}
    bench.record("soak", {"seconds": SOAK_SECONDS, "expired": expired, "heartbeatSlow": spikes,
                          "fenced": {k: v[:3] for k, v in fenced.items() if v}, "states": states})
    spiked = {name: len(_lines(bench, name, r"test_link_spike ms=")) for name in REMOTE}
    if not MR:
        bench.check("soak: the spikes happened on both remote nodes", all(spiked.values()), json.dumps(spiked))
    bench.check(f"soak: no partition lease lapsed in {SOAK_SECONDS} s of {LINK_DELAY_MS} ± {JITTER_MS} ms with "
                f"{SPIKE_MS} ms spikes", not expired, json.dumps(expired[:3]))
    bench.check("soak: no node was fenced", not any(fenced.values()),
                json.dumps({k: v[:2] for k, v in fenced.items() if v})[:400])
    bench.check("soak: every node is still registered and open",
                all(str(states.get(name)) in ("Open", "0") for name in nodes), json.dumps(states))
    # The grid still has one owner after the soak.
    bench.check("soak: the probe grid still has exactly one owner", place(grid) is not None)
    bench.exercised(medians=medians, soakSeconds=SOAK_SECONDS, delayMs=LINK_DELAY_MS)


p2_remote_handover.regular_nodes = 4

SCENARIOS_REMOTE_HANDOVER = {
    "P2-REMOTE-HANDOVER": (p2_remote_handover,
                           "SE-2192: handovers to, from and between remote nodes within budget; leases hold", "2"),
}
