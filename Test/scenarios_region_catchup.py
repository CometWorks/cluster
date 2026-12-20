"""SE-2727: a fresh region node replays a long voxel journal across the region link and serves before the Host's
ready deadline.

Live, 2026-12-12: the US region nodes of Octahedron restarted every 10 minutes and never served. Quasar.Host kills a
node that has not reported ready within the bundle's ``readyTimeoutSeconds`` (600 s), and a regular node reports ready
only once it serves, after its voxel replica caught up. The catch-up wait may run 1200 s
(``CLUSTER_VOXEL_CATCHUP_MAX_SECONDS``), and the replay of about 55k entries (Moon, EarthLike, 200 asteroids, 2006
storages) did not finish in the 460 s left after the start: ~4 apply slices a second of 50 ms on ~250 ms frames, plus
serial per-storage requests at 150-190 ms RTT.

``P2-REGION-CATCHUP`` needs the two-region rig with the delay on (``CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=1
CLUSTER_MR_DELAY_MS=75 CLUSTER_MR_HOLD_SECONDS=30``, 150 ms RTT): wa-1 and node-1 on the main host, node-2 on the region
host. The WA dispatches a big asteroid and ``SE2727_STORAGES`` small ones; node-1 writes ``SE2727_PASSES`` passes of
8^3 cubes (8 voxels apart) into the big one, which its dirty-range capture joins into entries of up to 64^3 like
the live reset cubes, and one cube into each small one. node-2 is then recycled: the region host
starts a replacement on an empty data root, with every frame loaded by ``SE2727_LOAD_MS`` from its start (the live
host's slow start frames; test plugin, ``CLUSTER_TEST_GAME_THREAD_LOAD_MS``), which replays the whole journal across the
link.

The node's catch-up limits are seconds: ``CLUSTER_VOXEL_CATCHUP_SECONDS`` 30 and ``CLUSTER_VOXEL_CATCHUP_MAX_SECONDS``
``SE2727_CATCHUP_MAX_S``. The Host's ready deadline, counted from the recycle, is stood in for both ways:
- the old one, half the catch-up maximum (live: 600 s against 1200 s). Reported: a replay longer than it is the restart
  loop of the live region;
- the new one, a start budget ``SE2727_START_S`` plus the catch-up maximum (``Cli/managed_deployment.py``). Checked: the
  replacement registers within the start budget and serves within the deadline, because its own wait ends at the
  maximum;
- it does not serve while more than 64 entries behind the WA, and it ends holding the WA's content.
The deadline itself (the Host's ``readyTimeoutSeconds`` against the catch-up wait) is checked in
``Cli/test_managed_deployment.py``.

Knobs: ``SE2727_PASSES`` (24), ``SE2727_STORAGES`` (60), ``SE2727_LOAD_MS`` (200), ``SE2727_CATCHUP_MAX_S`` (60),
``SE2727_START_S`` (60),
``SE2727_APPLY_MS`` (``voxel.applyCatchUpMs`` for the run, to compare budgets on one package).
"""

from __future__ import annotations

import json
import os
import time
from concurrent.futures import ThreadPoolExecutor

from cluster import ClusterError, wait_until

import remote as multiregion

MAIN_NODE, REGION_NODE = "node-1", "node-2"
ORIGIN = 2_100_000
RADIUS = 100
SMALL_RADIUS = 30
CUBE = 8
STEP = 16
PASSES = int(os.environ.get("SE2727_PASSES", "24"))
STORAGES = int(os.environ.get("SE2727_STORAGES", "60"))
LOAD_MS = int(os.environ.get("SE2727_LOAD_MS", "200"))
CATCHUP_MAX_S = int(os.environ.get("SE2727_CATCHUP_MAX_S", "60"))
START_S = int(os.environ.get("SE2727_START_S", "60"))
OLD_DEADLINE_S = (
    CATCHUP_MAX_S // 2
)  # live: readyTimeoutSeconds 600 against CLUSTER_VOXEL_CATCHUP_MAX_SECONDS 1200
NEW_DEADLINE_S = (
    START_S + CATCHUP_MAX_S
)  # managed_deployment.NODE_READY_TIMEOUT_SECONDS, scaled
APPLY_MS = os.environ.get(
    "SE2727_APPLY_MS", ""
)  # voxel.applyCatchUpMs for the run; empty = the default
WRITERS = 8
BEHIND = 64


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:1500]):
        raise ClusterError(f"{label}: {detail[:1500]}")


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def _node(bench, name: str, path: str, method: str = "GET", timeout: float = 60):
    return bench.cluster.node(name, path, method=method, timeout=timeout)


def _status(bench, name: str) -> dict:
    return (
        _try(lambda: _node(bench, name, "/voxel-journal-status", timeout=20), {}) or {}
    )


def _rows(bench) -> list:
    return _try(lambda: bench.cluster.get("/registry/nodes"), []) or []


def _hash(bench, name: str, storage: str, cube) -> str | None:
    x, y, z = cube
    query = f"storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
    return _try(lambda: _node(bench, name, f"/voxel-range-hash?{query}").get("hash"))


def _write(bench, storage: str, cube, index: int):
    x, y, z = cube
    return _node(
        bench,
        MAIN_NODE,
        f"/voxel-test-write?storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
        f"&content={40 + (index * 37) % 200}&material={1 + index % 5}&noise={index + 1}",
        "POST",
    )


def p2_region_catchup(bench) -> None:
    """SE-2727, see the module docstring."""
    ready = (
        multiregion.regions()
        and multiregion.remote_share(2) == 1
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        "runs on the two-region rig with one region node and the delay on",
        ready,
        json.dumps(
            {"regions": multiregion.regions(), "share": multiregion.remote_share(2)}
        ),
    )
    if not ready:
        return
    limits = {
        "CLUSTER_VOXEL_CATCHUP_SECONDS": "30",
        "CLUSTER_VOXEL_CATCHUP_MAX_SECONDS": str(CATCHUP_MAX_S),
        "CLUSTER_TEST_GAME_THREAD_LOAD_MS": str(LOAD_MS),
    }
    previous = {key: os.environ.get(key) for key in limits}
    os.environ.update(limits)
    try:
        _run(bench)
    finally:
        for key, value in previous.items():
            if value is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = value


def _run(bench) -> None:
    bench.start_cluster()
    # Only the replacement below runs on loaded frames: the nodes started here write and serve at full speed.
    for name in ("wa-1", MAIN_NODE, REGION_NODE):
        _try(
            lambda name=name: _node(bench, name, "/test-game-thread-load?ms=0", "POST")
        )
    bench.quiesce(timeout=180)
    bench.cluster.post("/automatic/pause")
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                "dormant.enabled": "false",
                **({"voxel.applyCatchUpMs": APPLY_MS} if APPLY_MS else {}),
            }
        ),
    )
    big = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}&radius={RADIUS}&seed=27",
        "POST",
    )["name"]
    small = [
        _node(
            bench,
            "wa-1",
            f"/voxel-test-spawn-asteroid?x={ORIGIN + 600 * (i + 1)}&y={ORIGIN}&z={ORIGIN}"
            f"&radius={SMALL_RADIUS}&seed={100 + i}",
            "POST",
        )["name"]
        for i in range(STORAGES)
    ]
    for storage in (big, *small):
        _require(
            bench,
            f"setup: node-1 holds the dispatched asteroid {storage}",
            _try(
                lambda storage=storage: wait_until(
                    lambda: _try(
                        lambda: _node(
                            bench,
                            MAIN_NODE,
                            f"/voxel-test-dump?storage={storage}&x=0&y=0&z=0&mx=0&my=0&mz=0",
                        )
                    ),
                    300,
                    f"{storage} on node-1",
                )
            ),
        )
    size = _node(
        bench, MAIN_NODE, f"/voxel-test-dump?storage={big}&x=0&y=0&z=0&mx=0&my=0&mz=0"
    )["size"]
    per_axis = max(1, (size - CUBE) // STEP + 1)
    cubes = [
        (x * STEP, y * STEP, z * STEP)
        for x in range(per_axis)
        for y in range(per_axis)
        for z in range(per_axis)
    ]
    started = time.time()
    with ThreadPoolExecutor(WRITERS) as pool:
        for index in range(PASSES):
            list(
                pool.map(
                    lambda cube, index=index: _write(bench, big, cube, index), cubes
                )
            )
            time.sleep(
                1.5
            )  # the pass settles and publishes before the same cubes are written again
        list(pool.map(lambda storage: _write(bench, storage, (0, 0, 0), 1), small))
    writes = round(time.time() - started, 1)

    def settled():
        status = _status(bench, MAIN_NODE)
        if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
            return None
        first = {cube: _hash(bench, "wa-1", big, cube) for cube in cubes}
        time.sleep(5)
        second = {cube: _hash(bench, "wa-1", big, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    want = _try(lambda: wait_until(settled, 600, "the WA's copy settles", interval=5))
    _require(bench, "setup: node-1's edits reached the WA and its copy is stable", want)
    tails = _status(bench, "wa-1").get("applied") or {}
    journal = sum(int(tails.get(s, 0)) for s in (big, *small))
    bench.check(
        f"[INFO] journal: {journal} entries over {1 + len(small)} storages ({len(cubes)} cubes x {PASSES} passes), "
        f"written in {writes} s",
        True,
    )

    # The recycle: the region host's launcher starts a new node id on an empty data root (see P2-REGION-VOXEL).
    known = {row.get("Node") for row in _rows(bench)}
    started = time.time()
    recycled = _try(
        lambda: bench.cluster.nodes_stop(
            "recycle",
            REGION_NODE,
            now=True,
            reason="SE-2727: catch-up on an empty root",
        )
    )
    replay = _try(
        lambda: wait_until(
            lambda: next(
                (
                    row.get("Node")
                    for row in _rows(bench)
                    if row.get("Node") not in known
                    and str(row.get("Node", "")).startswith("node-")
                ),
                None,
            ),
            600,
            f"the replacement of {REGION_NODE}",
        )
    )
    _require(
        bench,
        f"{REGION_NODE} recycled; its replacement {replay} registered",
        recycled and replay,
        json.dumps({"recycled": recycled, "replacement": replay}, default=str),
    )
    registered = round(time.time() - started, 1)
    samples: list[dict] = []

    def sample() -> bool:
        row = next((r for r in _rows(bench) if r.get("Node") == replay), {})
        applied = (_status(bench, replay).get("applied")) or {}
        behind = sum(
            max(0, int(tails.get(s, 0)) - int(applied.get(s, -1)))
            for s in (big, *small)
        )
        samples.append(
            {
                "t": round(time.time() - started, 1),
                "serving": bool(row.get("Serving")),
                "behind": behind,
            }
        )
        return bool(row.get("Serving")) and behind == 0

    _try(
        lambda: wait_until(
            sample,
            NEW_DEADLINE_S + 600,
            f"{replay} serves and holds the WA's tails",
            interval=2,
        )
    )
    serving_at = next((s["t"] for s in samples if s["serving"]), None)
    caught_at = next((s["t"] for s in samples if s["behind"] == 0), None)
    # Serving while behind is the wait's fail-open once it reaches the maximum; before that it is a defect.
    early = [
        s
        for s in samples
        if s["serving"] and s["behind"] > BEHIND and s["t"] < registered + CATCHUP_MAX_S
    ]
    status = _status(bench, replay)
    result = {
        "journal": journal,
        "registeredAt": registered,
        "servingAt": serving_at,
        "caughtUpAt": caught_at,
        "catchUpMax": CATCHUP_MAX_S,
        "oldDeadline": OLD_DEADLINE_S,
        "newDeadline": NEW_DEADLINE_S,
        "loadMs": LOAD_MS,
        "applyCatchUpMs": APPLY_MS or "default",
        "fetch": {
            k: status.get(k)
            for k in (
                "fetchResponses",
                "fetchWireBytes",
                "fetchRawBytes",
                "fetchPacedMs",
            )
        },
        "early": early[:5],
        "samples": samples[:: max(1, len(samples) // 40)],
    }
    bench.record("catch-up", result)
    bench.check(
        f"[INFO] {replay}: registered at {registered} s, caught up at {caught_at} s, serving at {serving_at} s "
        f"({journal} entries, {LOAD_MS} ms frame load)",
        True,
        json.dumps(result),
    )
    bench.check(
        f"[INFO] {replay} would hit the old ready deadline ({OLD_DEADLINE_S} s, half the catch-up maximum): "
        f"{serving_at is None or serving_at > OLD_DEADLINE_S}",
        True,
        json.dumps(result),
    )
    bench.check(
        f"{replay} registers within the {START_S} s start budget (at {registered} s)",
        registered <= START_S,
        json.dumps(result),
    )
    bench.check(
        f"{replay} serves within the new ready deadline, start budget + catch-up maximum = {NEW_DEADLINE_S} s "
        f"(serving at {serving_at} s)",
        serving_at is not None and serving_at <= NEW_DEADLINE_S,
        json.dumps(result),
    )
    bench.check(
        f"{replay} did not serve while more than {BEHIND} entries behind ({len(early)} samples did)",
        not early,
        json.dumps(result),
    )
    diverged = [list(c) for c in cubes if _hash(bench, replay, big, c) != want[c]]
    bench.check(
        f"{replay} holds the WA's content of every cube",
        not diverged,
        json.dumps(diverged[:10]),
    )
    bench.exercised(journal=journal, servingAt=serving_at, caughtUpAt=caught_at)


p2_region_catchup.regular_nodes = 2

SCENARIOS_REGION_CATCHUP = {
    "P2-REGION-CATCHUP": (
        p2_region_catchup,
        "SE-2727: a fresh region node catches up on a long voxel journal before the ready deadline",
        "2",
    ),
}
