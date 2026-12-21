"""Save pipeline and paused handovers: the former run-cluster.sh lanes `save-pipeline`, `save-fetch`,
`save-retention`, `save-tee`, `counters` and `nodeglobal`, as native scenarios.

Every one of them boots node-1, node-2 and the World Authority with a 30 s registry lease TTL (the
shell lanes refused to run with anything else: a periodic save, a paused handover or a replica
fetch can outlast a short lease, and an expiry mid-scenario turns the assertion into a recovery),
joins one headless client on node-1, and then:

* ``P1-SAV-03`` - the adaptive save ladder steps x2 -> x4 under a forced sim ratio, honours the
  per-partition cap and the player x2 cap, recovers x4 -> x2 -> x1, and delayed-write captures
  pass through a save queue bounded at two with capture/serialize/write metrics (and P1-SAV-04);
* ``P1-SAV-09`` - a direct save transfer to node-2 is cut at byte 128 and resumed, node-1's copy
  is corrupted, the partition is released, and a late node-3 quarantines the corrupt holder,
  fetches node-2's replica and recovers the partition from it;
* ``P1-SAV-08`` - keep-N retention keeps the newest save and a snapshot pin, the node deletes the
  directed files and acknowledges the tombstones, every remaining location verifies;
* ``P1-SAV-06`` - a clientless handover paused after capture has a durable handover tee; node-1
  is SIGKILLed, the transfer is released, and node-2 activates entities semantically equal to it;
  (2026-09-17: fails on the target-commit check - the Gateway asks the dead source for the tee
  status and discards the transfer; ticket T-0161);
* ``P1-HND-04`` - on the `to-counters` fixture, 19 one-unit inventory transfers and a terminal
  rename are queued while the handover is held at captured/Begun, and arrive exactly on node-2
  (and P1-GWY-06);
* ``P1-HND-05`` - the source prunes the client's non-transfer replicables during a paused
  handover (the accepted marker blip), and the client view returns to a steady state with no
  pruned NetworkId rebound to a different replicable.
"""

from __future__ import annotations

import filecmp
import json
import re
import subprocess
import threading
import time
from pathlib import Path

from bench import HOST
from cluster import ClusterError, wait_until
from scenarios_core import CLIENT_ID, HANDOVER_TIMEOUT, _grid_ops, _handover_url, _join, _lines, _log, \
    _owners, _partitions, _wait_line
from scenarios_ext import node_self_test
from scenarios_recovery import RECOVERY_TIMEOUT, _raw, _registry_nodes, _world_tool

LEASE_TTL_SECONDS = 30
# Stable Cluster-Simple fixture entities: the Cluster Transport ship and the Start Beacon.
TRANSPORT_SHIP = 128014564749527614
START_BEACON = 114315348218176327


# -- shared plumbing ------------------------------------------------------------------------


def _join_long_lease(bench):
    bench.cluster.config.lease_ttl_seconds = LEASE_TTL_SECONDS
    return _join(bench)


def _save_status(bench, node_id: str = "node-1") -> dict:
    return bench.cluster.node(node_id, "/save-status")


def _save_test(bench, query: str, node_id: str = "node-1") -> None:
    bench.cluster.node(node_id, f"/save-test?{query}", method="POST")


def _poll(predicate, timeout: float):
    """wait_until that answers None instead of raising: the caller turns the outcome into a check."""
    try:
        return wait_until(predicate, timeout, "condition")
    except ClusterError:
        return None


def _clientless_node1_partition(bench) -> tuple[int, list[dict], list[dict]]:
    """A clientless partition node-1 owns, with the partition report and owner table it came from.

    The World Authority coalesces the near-origin Start Beacon and the Cluster Transport ship into
    one node-1 partition holding the client (gap < sync distance), which leaves no clientless
    partition. Relocating the ship 15 km away splits one back out
    (T-0375: beyond the default split distance, 4 x the 3 km sync distance since T-0319; 6 km no longer splits)."""
    def find():
        report = _partitions(bench, "node-1")
        owners = _owners(bench)
        owned = {row["Partition"] for row in owners if row["Node"] == "node-1"}
        partition = next((p["id"] for p in report if not p.get("clients") and p["id"] in owned), None)
        return (partition, report, owners) if partition is not None else None

    found = find()
    if found is None:
        _relocate_ship(bench)
        found = _poll(find, HANDOVER_TIMEOUT)
    if found is None:
        raise ClusterError("the scenario requires a clientless node-1 partition")
    return found


def _relocate_ship(bench) -> None:
    bench.cluster.node("node-1", f"/test-position?entity={TRANSPORT_SHIP}&relativeTo={START_BEACON}&z=15000",
                       method="POST")


def _holders(row: dict | None) -> list[str]:
    return list(((row or {}).get("LocationHolders") or {}).values())


def _holder_path(row: dict, node_id: str) -> str | None:
    return next((path for path, holder in (row.get("LocationHolders") or {}).items() if holder == node_id), None)


def _newest(bench, partition: int) -> dict | None:
    try:
        return bench.cluster.get(f"/registry/saves/newest?partition={partition}")
    except ClusterError:
        return None


# -- P1-SAV-03 / P1-SAV-04 ------------------------------------------------------------------


def p1_sav_03(bench) -> None:
    """Adaptive save ladder, its caps, and a bounded save queue under delayed writes."""
    _join_long_lease(bench)
    partition_ids = [p["id"] for p in _partitions(bench, "node-1")]
    if len(partition_ids) < 2:
        # The adaptive-save queue needs two partitions to exercise backpressure; the WA coalesces
        # the beacon and the ship into one (see _clientless_node1_partition).
        _relocate_ship(bench)
        partition_ids = _poll(lambda: (lambda ids: ids if len(ids) >= 2 else None)(
            [p["id"] for p in _partitions(bench, "node-1")]), HANDOVER_TIMEOUT) or partition_ids
    if len(partition_ids) < 2:
        raise ClusterError(f"save-pipeline requires at least two node-1 partitions, found {partition_ids}")

    def settled():
        status = _save_status(bench)
        return status if all(not row["pending"] for row in status["partitions"]) else None

    if _poll(settled, HANDOVER_TIMEOUT) is None:
        raise ClusterError("the initial saves did not settle")

    _save_test(bench, "simRatio=0.89&sampleSeconds=10")
    level = _save_status(bench)["adaptiveLevel"]
    bench.check("the adaptive save ladder stepped to x2", level == 2, str(level))
    _save_test(bench, "simRatio=0.89&sampleSeconds=30")
    ladder = _save_status(bench)
    bench.check("the adaptive save ladder stepped to x4", ladder["adaptiveLevel"] == 4, str(ladder["adaptiveLevel"]))

    # POLLED: the player x2 cap depends on the node's client-partition mapping, which refreshes at
    # 1 Hz - sampled right after the fixture relocation split, both fresh partitions read as
    # player-less and no row showed 60000 while the mapping caught up (2026-07-29 sweep).
    def capped():
        nonlocal ladder
        ladder = _save_status(bench)
        intervals = [row["effectiveIntervalMs"] for row in ladder["partitions"]]
        return intervals and max(intervals) <= 300000 and 60000 in intervals

    capped_ok = _poll(capped, 30) is not None
    bench.record("save-ladder-x4", ladder)
    bench.check("the x4 ladder honours the 300 s cap and the player x2 cap (a 60 s row)", capped_ok,
                json.dumps([row["effectiveIntervalMs"] for row in ladder["partitions"]]))
    _save_test(bench, "simRatio=0.98&sampleSeconds=30")
    level = _save_status(bench)["adaptiveLevel"]
    bench.check("the adaptive save ladder recovered to x2", level == 2, str(level))
    _save_test(bench, "simRatio=0.98&sampleSeconds=30&writeDelayMs=1500")
    level = _save_status(bench)["adaptiveLevel"]
    bench.check("the adaptive save ladder recovered to x1", level == 1, str(level))

    before = _save_status(bench)
    queued, last_error = 0, ""
    for partition in partition_ids:
        # 409 busy = the scheduler's own capture is pending on this partition - it drains in seconds
        # and the knob then queues. One-shot counting lost the race right after the ladder stepped
        # back to x1 and the scheduler caught up on lagged saves (2026-07-29, isolated run 3/10).
        for _ in range(30):
            try:
                bench.cluster.node("node-1", f"/save-capture?partition={partition}", method="POST")
                queued += 1
                break
            except ClusterError as error:
                last_error = str(error)
                time.sleep(1)
    bench.check("the delayed-write test queued two captures", queued >= 2, f"queued={queued} last={last_error[:200]}")
    pressured = _save_status(bench)
    bench.check("the save queue is bounded at two and exposes backpressure",
                pressured["queueDepth"] <= 2 and any(row["pending"] for row in pressured["partitions"]),
                json.dumps({"queueDepth": pressured["queueDepth"],
                            "pending": [row["partition"] for row in pressured["partitions"] if row["pending"]]}))
    after = _poll(settled, HANDOVER_TIMEOUT) or _save_status(bench)
    bench.check("the delayed captures completed with capture/serialize/write metrics",
                all(not row["pending"] and row["captureMs"] >= 0 and row["serializeMs"] > 0 and row["writeMs"] > 0
                    for row in after["partitions"]),
                json.dumps([{k: row.get(k) for k in ("partition", "pending", "captureMs", "serializeMs", "writeMs")}
                            for row in after["partitions"]])[:400])
    _save_test(bench, "simRatio=actual&writeDelayMs=0")
    bench.record("save-pipeline", {"before": before, "underBackpressure": pressured, "after": after})
    bench.exercised(partitions=partition_ids, queuedCaptures=queued)


# -- P1-SAV-09 ------------------------------------------------------------------------------


def p1_sav_09(bench) -> None:
    """Resumed replica transfer, corrupt holder quarantine, and a late node recovering from the replica."""
    _join_long_lease(bench)
    partition, report, _ = _clientless_node1_partition(bench)
    member_count = next(p["memberCount"] for p in report if p["id"] == partition)

    replicated = _poll(lambda: (lambda row: row if "node-2" in _holders(row) else None)(_newest(bench, partition)),
                       HANDOVER_TIMEOUT)
    if replicated is None:
        raise ClusterError("node-2 did not receive the initial replica")
    old_sequence = replicated["SaveId"]["Sequence"]

    _save_test(bench, "dropTransferAfterBytes=128")
    bench.cluster.node("node-1", f"/save-capture?partition={partition}", method="POST")
    last = {}

    def fresh_replica():
        nonlocal last
        last = _newest(bench, partition) or {}
        sequence = (last.get("SaveId") or {}).get("Sequence", 0)
        return last if sequence > old_sequence and "node-2" in _holders(last) else None

    replicated = _poll(fresh_replica, HANDOVER_TIMEOUT)
    if replicated is None:
        sequence = (last.get("SaveId") or {}).get("Sequence", 0)
        raise ClusterError("the fresh save was not catalogued" if sequence <= old_sequence
                           else "node-2 did not finish the interrupted replica")
    generation, sequence = replicated["SaveId"]["Generation"], replicated["SaveId"]["Sequence"]
    try:
        _wait_line(bench, "node-2", re.escape(f"resuming save {partition}/{generation}/{sequence} at byte 128"))
        bench.check("node-2 resumed the direct save transfer at byte 128", True)
    except ClusterError as error:
        bench.check("node-2 resumed the direct save transfer at byte 128", False, str(error))
    source_path, replica_path = _holder_path(replicated, "node-1"), _holder_path(replicated, "node-2")
    if not (source_path and replica_path and Path(source_path).is_file() and Path(replica_path).is_file()):
        raise ClusterError(f"the replicated save locations are missing: {replicated.get('LocationHolders')}")
    bench.check("the resumed replica is byte-identical to its source",
                filecmp.cmp(source_path, replica_path, shallow=False))
    bench.record("save-fetch-replica", _world_tool("verify-mps", replica_path))
    bench.record("save-fetch-catalog", replicated)

    _save_test(bench, "suppressRecovery=true", "node-1")
    _save_test(bench, "suppressRecovery=true", "node-2")
    with open(source_path, "r+b") as handle:
        handle.seek(100)
        original = handle.read(1)[0]
        handle.seek(100)
        handle.write(bytes([(original + 1) % 256]))
    if filecmp.cmp(source_path, replica_path, shallow=False):
        raise ClusterError("the source corruption injection did not alter the save")

    epoch = next(row["Epoch"] for row in _registry_nodes(bench) if row["Node"] == "node-1")
    release = bench.cluster.post(f"/registry/partitions/release?partition={partition}&node=node-1"
                                 f"&epoch={epoch}&generation={generation}")
    bench.record("save-fetch-release", release)
    released_generation = release["Generation"]

    node3 = bench.cluster.config.add_node("node-3")
    bench.cluster.start_node("node-3")
    bench.cluster.wait_node_log("node-3", "Game ready", timeout=300)
    for label, pattern in (
            # T-0376: on one host node-3 reads the other nodes' copies in place (T-0323), no fetch and no install.
            ("node-3 quarantined the corrupt node-1 holder", r"corrupt (remote|same-host) save holder node-1"),
            ("node-3 read node-2's healthy replica in place",
             rf"recovery reads {partition}/{generation}/{sequence} from this host's disk: .* \(holder node-2\)"),
            ("node-3 recovered the partition from the fetched save",
             rf"recovery loaded partition {partition} generation {released_generation} with {member_count} members")):
        try:
            bench.cluster.wait_node_log("node-3", pattern, timeout=RECOVERY_TIMEOUT)
            bench.check(label, True)
        except ClusterError as error:
            bench.check(label, False, str(error))

    installed = (bench.cluster.config.node_data(node3) / "cluster/saves" / f"P-{partition:016X}"
                 / f"g{generation:08X}-s{sequence:08X}.mps")
    # A fetched copy (another host) is installed atomically and must equal the replica; a same-host read installs nothing.
    if installed.is_file():
        bench.check("node-3's fetched save is byte-identical to node-2's replica", filecmp.cmp(replica_path, installed, shallow=False))
    catalog = bench.cluster.get("/registry/saves")
    row = next((r for r in catalog if r["SaveId"]["Partition"] == partition
                and r["SaveId"]["Generation"] == generation and r["SaveId"]["Sequence"] == sequence), None)
    bench.check("the Gateway retained node-1's corruption quarantine",
                row is not None and "node-1" in (row.get("CorruptHolders") or []), json.dumps(row)[:300])
    bench.record("save-fetch-node3", bench.cluster.node("node-3", "/partitions"))
    bench.record("save-fetch-catalog-after", catalog)
    bench.exercised(partition=partition, save=f"g{generation}/s{sequence}", releasedGeneration=released_generation,
                    members=member_count)


# -- P1-SAV-08 ------------------------------------------------------------------------------


def p1_sav_08(bench) -> None:
    """Keep-N retention with a snapshot pin, tombstone acknowledgement, verified survivors."""
    _join_long_lease(bench)
    partition = next((p["id"] for p in _partitions(bench, "node-1") if CLIENT_ID in (p.get("clients") or [])), None)
    if partition is None:
        raise ClusterError("node-1 did not report the client's partition")
    for _ in range(4):
        _poll(lambda: next((row for row in _save_status(bench)["partitions"]
                            if row["partition"] == partition and row["pending"] is False), None), HANDOVER_TIMEOUT)
        bench.cluster.node("node-1", f"/save-capture?partition={partition}", method="POST")

    def mine(rows):
        return [row for row in rows if row["SaveId"]["Partition"] == partition]

    saves = []

    def five():
        nonlocal saves
        saves = mine(bench.cluster.get("/registry/saves"))
        return len(saves) >= 5

    _poll(five, HANDOVER_TIMEOUT)
    ordered = sorted(saves, key=lambda row: row["SaveId"]["Sequence"])
    if len(ordered) < 2:
        raise ClusterError(f"retention could not select an old save pin from {len(ordered)} saves")
    pin = ordered[1]["SaveId"]
    bench.record("retention-snapshot", bench.cluster.post("/registry/snapshots", body={
        "SnapshotId": "p1-sav-08", "Kind": 1, "ClusterTime": 1, "PartitionRefs": [pin], "Dirty": []}))
    directives = bench.cluster.post("/registry/retention?keep=1&snapshots=1")
    bench.record("retention-directives", directives)
    bench.check("retention produced deletion directives", len(directives) > 0, str(len(directives)))
    # The newest is judged AT DECISION TIME, not from the catalog captured before the call: a
    # periodic save landing in between makes deleting the stale "newest" exactly what keep=1
    # promises (failed on that race 2026-07-28). Refetch and require whatever is newest now to be
    # neither directed for deletion nor pending-delete; the pin stays absolute.
    saves_after = mine(bench.cluster.get(f"/registry/saves?partition={partition}"))
    newest = max(saves_after, key=lambda row: row["SaveId"]["Sequence"])["SaveId"]
    bench.check("retention did not select the snapshot pin", all(d["SaveId"] != pin for d in directives), json.dumps(pin))
    bench.check("retention did not select the newest save", all(d["SaveId"] != newest for d in directives),
                json.dumps(newest))
    protected = [row for row in saves_after if row["SaveId"] in (pin, newest)]
    bench.check("neither the pin nor the newest save is pending delete",
                all(row.get("PendingDelete") is not True for row in protected), json.dumps(protected)[:300])

    remaining = []

    def acknowledged():
        nonlocal remaining
        remaining = bench.cluster.get("/registry/saves")
        return not any(row.get("PendingDelete") for row in remaining)

    bench.check("the node acknowledged every physical save deletion", _poll(acknowledged, HANDOVER_TIMEOUT) is not None,
                str(sum(1 for row in remaining if row.get("PendingDelete"))))
    left = [d["Location"] for d in directives if Path(d["Location"]).exists()]
    bench.check("retention left no deleted file on disk", not left, json.dumps(left)[:300])
    missing, unverified = [], []
    for row in remaining:
        for location in row["Locations"]:
            if not Path(location).is_file():
                missing.append(location)
                continue
            try:
                _world_tool("verify-mps", location)
            except (ClusterError, ValueError) as error:
                unverified.append(f"{location}: {str(error)[:100]}")
    bench.check("every catalogued save location exists", not missing, json.dumps(missing)[:300])
    bench.check("every catalogued save verifies", not unverified, json.dumps(unverified)[:300])
    bench.record("retention-after", remaining)
    bench.exercised(partition=partition, deleted=len(directives), pin=pin, newest=newest)


# -- P1-SAV-06 ------------------------------------------------------------------------------


# -- P1-HND-04 / P1-GWY-06 ------------------------------------------------------------------


# -- P1-HND-05 ------------------------------------------------------------------------------


SCENARIOS_SAVES = {
    "P1-SAV-03": (p1_sav_03, "adaptive save clock, ladder caps and a bounded save queue", "5"),
    "P1-SAV-09": (p1_sav_09, "replica fetch, resume and holder quarantine", "4"),
    "P1-SAV-08": (p1_sav_08, "keep-N retention and tombstones", "3"),
}
