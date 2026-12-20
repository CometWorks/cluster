"""Node lease scenarios (NodeLifecycle model, SE-2340).

P1-SELF-FENCE replays the model's MainTwoCopies trace with real processes: node-1 owns a partition, its registry
traffic is cut (CLUSTER_TEST_REGISTRY_CUT_FILE: every request to the registry waits until it times out, as on a link
that drops packets), the Gateway releases the partition after the lease and node-2 recovers it. node-1 must have held
its simulation before the release and must not advance a frame while node-2 owns the partition; once the cut heals,
its heartbeat is refused and it exits.

Red: P1_SELF_FENCE_RED=1 runs node-1 with CLUSTER_SELF_FENCE=0 (the behavior of main before SE-2340): node-1 runs on.
"""

from __future__ import annotations

import os
import time

from cluster import ClusterError, wait_until
from scenarios_core import _lines, _owners
from scenarios_recovery import RECOVERY_TIMEOUT, _wait_new_save


def _state(bench, node_id: str) -> dict | None:
    try:
        return bench.cluster.node(node_id, "/node-state", timeout=10)
    except (ClusterError, OSError):
        return None


def _row(bench, partition: int) -> dict | None:
    return next((row for row in _owners(bench) if row["Partition"] == partition), None)


def p1_self_fence(bench) -> None:
    red = os.environ.get("P1_SELF_FENCE_RED") == "1"
    cut = bench.cluster.config.root / "p1-self-fence-cut"
    cut.unlink(missing_ok=True)
    env = bench.cluster.config.node_env_by_id
    node1 = {"CLUSTER_TEST_REGISTRY_CUT_FILE": str(cut)}
    if red:
        node1["CLUSTER_SELF_FENCE"] = "0"
    env["node-1"] = {**env.get("node-1", {}), **node1}
    ttl = bench.cluster.config.lease_ttl_seconds
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.cluster.post("/automatic/pause")

    station = bench.cluster.node(
        "node-1", "/igc-test-ensure-laser-at?name=self-fence&x=870000&y=0&z=0", "POST"
    )
    grid = station.get("grid")
    if not grid:
        raise ClusterError(f"the station was not created: {station}")
    partition = wait_until(
        lambda: int(
            bench.cluster.node("node-1", f"/partition-of?entity={grid}").get(
                "partition"
            )
            or 0
        )
        or None,
        60,
        "the station in a partition on node-1",
    )
    wait_until(
        lambda: (_row(bench, partition) or {}).get("Node") == "node-1",
        60,
        f"the registry assigning partition {partition} to node-1",
    )
    _wait_new_save(bench, partition)
    generation = _row(bench, partition)["Generation"]
    before = _state(bench, "node-1")
    time.sleep(2)
    running = _state(bench, "node-1")
    bench.check(
        "node-1 simulates before the cut",
        bool(
            before
            and running
            and running["frame"] > before["frame"]
            and not running["simulationHeld"]
        ),
        f"{before} {running}",
    )

    cut.touch()
    started = time.time()
    held_at = released_at = None
    frame_at_release = None
    samples = []
    try:
        deadline = started + ttl + RECOVERY_TIMEOUT
        while time.time() < deadline:
            state = _state(bench, "node-1")
            row = _row(bench, partition)
            now = round(time.time() - started, 1)
            if state:
                samples.append(
                    (
                        now,
                        state["frame"],
                        state["simulationHeld"],
                        row and row.get("Node"),
                    )
                )
                if state["simulationHeld"] and held_at is None:
                    held_at = now
            if (
                released_at is None
                and row
                and (row.get("Node") != "node-1" or row["Generation"] != generation)
            ):
                released_at = now
                frame_at_release = state and state["frame"]
            if row and row.get("Node") == "node-2":
                break
            time.sleep(0.5)
        bench.record(
            "timeline",
            {
                "ttl": ttl,
                "heldAt": held_at,
                "releasedAt": released_at,
                "frameAtRelease": frame_at_release,
                "samples": samples[-40:],
            },
        )
        bench.check(
            "the Registry gave node-1's partition away after the lease",
            released_at is not None,
            f"released at +{released_at} s, TTL {ttl} s",
        )
        bench.check(
            "node-1 held its simulation before the release",
            held_at is not None and released_at is not None and held_at < released_at,
            f"held at +{held_at} s, released at +{released_at} s",
        )
        owner = wait_until(
            lambda: (_row(bench, partition) or {}).get("Node") == "node-2" or None,
            RECOVERY_TIMEOUT,
            f"node-2's recovery claim of partition {partition}",
        )
        loaded = wait_until(
            lambda: next(
                iter(
                    _lines(bench, "node-2", rf"recovery loaded partition {partition} ")
                ),
                None,
            ),
            RECOVERY_TIMEOUT,
            f"node-2 loading partition {partition}",
        )
        bench.record("node-2-loaded", loaded)
        first = _state(bench, "node-1")
        time.sleep(5)
        second = _state(bench, "node-1")
        bench.record(
            "node-1-while-node-2-owns",
            {"first": first, "second": second, "owner": owner},
        )
        bench.check(
            "node-1 advanced no frame while node-2 owned the partition",
            bool(first and second)
            and second["frame"] == first["frame"] == frame_at_release,
            f"at release {frame_at_release}, then {first and first['frame']}, {second and second['frame']}",
        )
    finally:
        cut.unlink(missing_ok=True)
    healed = time.time()
    wait_until(
        lambda: not bench.cluster._node_pids("node-1") or None,
        120,
        "node-1's exit after the cut heals",
    )
    refused = _lines(
        bench, "node-1", r"registry epoch fenced|registry rejection is terminal"
    )
    bench.check(
        "node-1 was refused by the Registry once the cut healed, and exited",
        bool(refused),
        f"{round(time.time() - healed, 1)} s; {refused[-1][-160:] if refused else 'no fence line'}",
    )
    held = _lines(bench, "node-1", r"simulation held \(SE-2340\)")
    bench.record("held-lines", held[-3:])
    bench.exercised(
        partition=partition,
        generation=generation,
        ttl=ttl,
        red=red,
        heldAt=held_at,
        releasedAt=released_at,
    )


SCENARIOS_LEASES = {
    "P1-SELF-FENCE": (
        p1_self_fence,
        "a node cut off from the Registry stops simulating before its lease is given away "
        "(SE-2340)",
        "3",
    ),
}
