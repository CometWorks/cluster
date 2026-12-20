"""SE-2326: a node restarted on an empty data root does not serve until its voxel replica has caught up, on one host.

``P2-VOX-SERVE-GATE``: WA + node-1 + node-2, no client. The WA dispatches an asteroid, node-1 writes ``SE2326_PASSES``
passes over its 32^3 cubes, and node-2 is then replaced by a fresh node on an empty data root, which has to load the
asteroid and replay the whole journal. ``CLUSTER_VOXEL_CATCHUP_SECONDS`` is lowered to 3 s for the run, so the replay
outlasts it the way a long journal outlasts the default 120 s on a live cluster.

Before SE-2326 the wait was a fixed deadline, and a node that had not loaded the asteroid yet saw no storage and called
itself caught up: node-2 reported Serving while it was still far behind the World Authority, and the balancer,
placement and spare activation could hand it partitions on stale terrain. With SE-2326 the deadline counts from the
last fetched or applied entry, and the asteroid must be loaded first:
- node-2 never reports Serving while more than 64 entries behind the WA's tail;
- it ends holding the WA's content of every cube;
- a clientless handover onto it afterwards commits.
"""

from __future__ import annotations

import json
import os
import time
from concurrent.futures import ThreadPoolExecutor

from cluster import ClusterError, wait_until

from scenarios_core import _handover_url

WRITER, REPLAY = "node-1", "node-2"
ORIGIN = 2_000_000
RADIUS = 100
CUBE = 32
STEP = 40
PASSES = int(os.environ.get("SE2326_PASSES", "40"))
WRITERS = 4
CATCHUP_S = 3
BEHIND = 64


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:1500]):
        raise ClusterError(f"{label}: {detail[:1500]}")


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def _node(bench, name: str, path: str, method: str = "GET", timeout: float = 40):
    return bench.cluster.node(name, path, method=method, timeout=timeout)


def _hash(bench, name: str, storage: str, cube) -> str | None:
    x, y, z = cube
    query = f"storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
    return _try(lambda: _node(bench, name, f"/voxel-range-hash?{query}").get("hash"))


def _applied(bench, name: str, storage: str) -> int:
    status = (
        _try(lambda: _node(bench, name, "/voxel-journal-status", timeout=5), {}) or {}
    )
    return int((status.get("applied") or {}).get(storage, -1))


def _row(bench, name: str) -> dict:
    rows = _try(lambda: bench.cluster.get("/registry/nodes"), []) or []
    return next(
        (row for row in rows if isinstance(row, dict) and row.get("Node") == name), {}
    )


def p2_vox_serve_gate(bench) -> None:
    """SE-2326, see the module docstring."""
    previous = os.environ.get("CLUSTER_VOXEL_CATCHUP_SECONDS")
    os.environ["CLUSTER_VOXEL_CATCHUP_SECONDS"] = str(CATCHUP_S)
    try:
        _run(bench)
    finally:
        if previous is None:
            os.environ.pop("CLUSTER_VOXEL_CATCHUP_SECONDS", None)
        else:
            os.environ["CLUSTER_VOXEL_CATCHUP_SECONDS"] = previous


def _run(bench) -> None:
    bench.start_cluster(nodes=["wa-1", WRITER, REPLAY])
    bench.cluster.post("/automatic/pause")
    # Awake while node-1 writes: a dormant node runs one frame per 250 ms, and each write waits for one.
    bench.record("config", bench.cluster.handover_config({"dormant.enabled": "false"}))
    storage = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}&radius={RADIUS}&seed=29",
        "POST",
    )["name"]
    held = _try(
        lambda: wait_until(
            lambda: _try(
                lambda: _node(
                    bench,
                    WRITER,
                    f"/voxel-test-dump?storage={storage}&x=0&y=0&z=0&mx=0&my=0&mz=0",
                )
            ),
            180,
            f"asteroid on {WRITER}",
        )
    )
    _require(bench, f"setup: {WRITER} holds the dispatched asteroid {storage}", held)
    per_axis = max(1, (held["size"] - CUBE) // STEP + 1)
    cubes = [
        (x * STEP, y * STEP, z * STEP)
        for x in range(per_axis)
        for y in range(per_axis)
        for z in range(per_axis)
    ]
    with ThreadPoolExecutor(WRITERS) as pool:
        for index in range(PASSES):
            content, material = 40 + (index * 37) % 200, 1 + index % 5

            def write(cube, content=content, material=material):
                x, y, z = cube
                return _node(
                    bench,
                    WRITER,
                    f"/voxel-test-write?storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
                    f"&content={content}&material={material}",
                    "POST",
                )

            list(pool.map(write, cubes))
            time.sleep(
                1.5
            )  # the pass settles and publishes before the same cubes are written again

    def settled():
        status = _try(lambda: _node(bench, WRITER, "/voxel-journal-status"), {}) or {}
        if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
            return None
        first = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        time.sleep(5)
        second = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    want = _try(lambda: wait_until(settled, 300, "the WA's copy settles", interval=5))
    _require(
        bench,
        f"setup: {WRITER}'s journal reached the WA and the WA's copy is stable",
        want,
    )
    tail = max(
        int(
            (_try(lambda: _node(bench, "wa-1", "/voxel-journal-status"), {}) or {})
            .get("applied", {})
            .get(storage, 0)
        ),
        0,
    )
    _require(
        bench,
        f"setup: the WA's journal of {storage} has entries",
        tail > BEHIND,
        str(tail),
    )

    # A probe grid on node-1 to hand over once node-2 has caught up.
    probe = bench.cluster.node(
        WRITER,
        f"/trash-test-spawn?x={ORIGIN + 3 * RADIUS}&y={ORIGIN}&z={ORIGIN}&builtBy=0&static=true&blocks=20",
        "POST",
    )["grid"]
    partition = _try(
        lambda: wait_until(
            lambda: _try(
                lambda: _node(bench, WRITER, f"/partition-of?entity={probe}"), {}
            ).get("partition"),
            60,
            "the probe's partition",
        )
    )

    # node-2 on an empty data root; the default dormant 4 Hz loop, as on a fresh spare. One entry per frame, so the
    # replay of a few hundred entries takes about a minute: well past the 3 s wait.
    bench.cluster.handover_config(
        {"dormant.enabled": "true", "voxel.applyMs": "1", "voxel.applyCatchUpMs": "1"}
    )
    old_epoch = _row(bench, REPLAY).get("Epoch")
    started = time.time()
    bench.cluster.restart_node(REPLAY, fresh=True)
    samples: list[dict] = []

    def sample() -> bool:
        applied = _applied(bench, REPLAY, storage)
        # Only the new incarnation's row: right after the restart the registry still lists the old one as Serving.
        row = _row(bench, REPLAY)
        serving = bool(row.get("Serving")) and row.get("Epoch") != old_epoch
        samples.append(
            {
                "t": round(time.time() - started, 1),
                "serving": serving,
                "applied": applied,
            }
        )
        return applied >= tail and samples[-1]["serving"]

    done = _try(
        lambda: wait_until(
            sample, 1200, f"{REPLAY} applied {tail} and serves", interval=0.5
        ),
        False,
    )
    early = [s for s in samples if s["serving"] and s["applied"] < tail - BEHIND]
    serving_at = next((s["t"] for s in samples if s["serving"]), None)
    caught_at = next((s["t"] for s in samples if s["applied"] >= tail), None)
    first_applied = next((s["t"] for s in samples if s["applied"] > 0), None)
    seen: dict = {}

    def converged():
        seen.update(
            {
                cube: _hash(bench, REPLAY, storage, cube)
                for cube in cubes
                if seen.get(cube) != want[cube]
            }
        )
        return all(seen[cube] == want[cube] for cube in cubes)

    same = _try(
        lambda: wait_until(converged, 120, f"{REPLAY} converged", interval=2), False
    )
    result = {
        "tail": tail,
        "cubes": len(cubes),
        "passes": PASSES,
        "catchUpSeconds": CATCHUP_S,
        "firstAppliedAtS": first_applied,
        "servingAtS": serving_at,
        "caughtUpAtS": caught_at,
        "replaySeconds": (
            None
            if caught_at is None or first_applied is None
            else round(caught_at - first_applied, 1)
        ),
        "early": early[:5],
        "earlySamples": len(early),
        "diverged": [list(cube) for cube in cubes if seen.get(cube) != want[cube]][:10],
    }
    bench.record("serve-gate", {**result, "samples": samples})
    bench.check(
        f"[INFO] {REPLAY} applied the WA's tail {tail} {caught_at} s after its restart, reported Serving at "
        f"{serving_at} s (catch-up wait {CATCHUP_S} s)",
        True,
        json.dumps(result),
    )
    bench.check(
        f"the replay outlasted the {CATCHUP_S} s catch-up wait (else this run proves nothing)",
        result["replaySeconds"] is not None and result["replaySeconds"] > CATCHUP_S + 1,
        json.dumps(result),
    )
    bench.check(
        f"{REPLAY} did not report Serving while more than {BEHIND} entries behind ({len(early)} samples did)",
        bool(done) and not early,
        json.dumps(result),
    )
    bench.check(
        f"{REPLAY} holds the WA's content of every cube", same, json.dumps(result)
    )

    owner = None
    if partition is not None:
        _try(
            lambda: bench.cluster.post(
                _handover_url(
                    bench, partition, clientless=True, source=WRITER, target=REPLAY
                ),
                timeout=180,
            )
        )
        deadline = time.time() + 60
        while owner != REPLAY and time.time() < deadline:
            rows = _try(lambda: bench.cluster.get("/registry/partitions"), []) or []
            owner = next(
                (
                    r.get("Node")
                    for r in rows
                    if isinstance(r, dict) and r.get("Partition") == partition
                ),
                None,
            )
            time.sleep(1)
    bench.check(
        f"a clientless handover onto {REPLAY} after its catch-up commits",
        owner == REPLAY,
        json.dumps({"partition": partition, "owner": owner}),
    )
    bench.exercised(
        tail=tail,
        passes=PASSES,
        servingAtS=serving_at,
        caughtUpAtS=caught_at,
        earlySamples=len(early),
    )


SCENARIOS_VOXEL_SERVE_GATE = {
    "P2-VOX-SERVE-GATE": (
        p2_vox_serve_gate,
        "SE-2326: a node on an empty data root does not serve until its voxel replica has caught up",
        "2",
    ),
}
