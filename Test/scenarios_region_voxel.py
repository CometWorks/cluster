"""SE-2326: the voxel journal across the region link, with voxel edits (the synthetic worlds have none).

``P2-REGION-VOXEL`` needs the two-region rig with the delay on and a hold window (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=30``): wa-1 and node-1 on the main host, node-2 and node-3 on the
region host. The WA dispatches an asteroid; nodes write 32^3 cubes into it with a drilled-surface pattern (``noise``),
which compresses about like a real journal entry (8-10%). Every node replicates every storage, so each edit crosses the
link once per region node. Measured: the bytes the delay's netem bands carried each way (``tc -s``, cluster ports only)
against the journal bytes the WA appended, and each region node's fetch counters where the build has them.

1. Edits on node-1 (main): node-2 and node-3 converge on the WA's content; link bytes per journal byte.
2. Edits on node-2 (region): the WA and node-1 converge.
3. node-3 restarts on an empty data root, as a spare activated after the edits: it replays the whole journal across the
   link and converges; its link bytes and time.
4. A cut while node-1 edits, back inside the window: the region nodes converge afterwards.

Checks that need SE-2326: the link carries at most a third of the journal bytes per region node (the fetches are
compressed), and node-3's replay stays under ``voxel.regionFetchBytesPerSecond`` (with a 25 % margin for its burst).
On a build without it the convergence checks pass and those two fail, which are the before numbers.

Knobs: ``SE2326_PASSES`` (default 12 per phase), ``SE2326_CUT_S`` (default 20).
"""

from __future__ import annotations

import json
import os
import re
import threading
import time
from concurrent.futures import ThreadPoolExecutor

from cluster import ClusterError, wait_until

import netem
import remote as multiregion
from rigconfig import load

MAIN_NODE = "node-1"
REGION_NODES = ("node-2", "node-3")
ORIGIN = 2_100_000
RADIUS = 100
CUBE = 32
STEP = 40
PASSES = int(os.environ.get("SE2326_PASSES", "12"))
CUT_S = int(os.environ.get("SE2326_CUT_S", "20"))
WRITERS = 4
CAP = 1048576  # voxel.regionFetchBytesPerSecond's default
SENT = re.compile(r"Sent (\d+) bytes")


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
    return _try(lambda: _node(bench, name, "/voxel-journal-status", timeout=20), {}) or {}


def _hash(bench, name: str, storage: str, cube) -> str | None:
    x, y, z = cube
    query = f"storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
    return _try(lambda: _node(bench, name, f"/voxel-range-hash?{query}").get("hash"))


def link_bytes(config) -> dict[str, int]:
    """Bytes each delayed direction's netem band has sent so far: only cluster ports cross it."""
    out: dict[str, int] = {}
    for leg, dev, index in netem.located(config):
        stats = netem.run(leg.side, f"sudo -n tc -s qdisc show dev {dev}")
        handle = netem.netem_handle(index)
        lines = stats.splitlines()
        for at, line in enumerate(lines):
            if line.startswith(f"qdisc netem {handle}"):
                match = next((SENT.search(rest) for rest in lines[at + 1 : at + 3] if SENT.search(rest)), None)
                if match:
                    key = f"{leg.side.name}->{leg.peer.name}"
                    out[key] = out.get(key, 0) + int(match.group(1))
    return out


def _delta(after: dict, before: dict) -> dict:
    return {key: after.get(key, 0) - before.get(key, 0) for key in after}


def _fetch(bench, name: str) -> dict:
    status = _status(bench, name)
    return {key: status.get(key) for key in ("fetchResponses", "fetchWireBytes", "fetchRawBytes", "fetchPacedMs")}


def _write_passes(bench, node: str, storage: str, cubes: list, first: int, passes: int) -> None:
    with ThreadPoolExecutor(WRITERS) as pool:
        for index in range(first, first + passes):
            content, material = 40 + (index * 37) % 200, 1 + index % 5

            def write(cube, index=index, content=content, material=material):
                x, y, z = cube
                return _node(
                    bench,
                    node,
                    f"/voxel-test-write?storage={storage}&x={x}&y={y}&z={z}&size={CUBE}"
                    f"&content={content}&material={material}&noise={index + 1}",
                    "POST",
                )

            list(pool.map(write, cubes))
            time.sleep(1.5)  # the pass settles and publishes before the same cubes are written again


def _wa_settled(bench, storage: str, cubes: list, writers: tuple[str, ...]) -> dict:
    def settled():
        for writer in writers:
            status = _status(bench, writer)
            if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
                return None
        first = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        time.sleep(5)
        second = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    return _try(lambda: wait_until(settled, 600, "the WA's copy settles", interval=5))


def _converged(bench, nodes, storage: str, cubes: list, want: dict, timeout: float = 900) -> dict:
    seen: dict = {}

    def done():
        for node in nodes:
            got = seen.setdefault(node, {})
            got.update({cube: _hash(bench, node, storage, cube) for cube in cubes if got.get(cube) != want[cube]})
        return all(seen[node].get(cube) == want[cube] for node in nodes for cube in cubes)

    ok = _try(lambda: wait_until(done, timeout, f"{', '.join(nodes)} converge", interval=5), False)
    return (
        {node: [list(cube) for cube in cubes if seen.get(node, {}).get(cube) != want[cube]][:10] for node in nodes}
        if not ok
        else {}
    )


def p2_region_voxel(bench) -> None:
    """SE-2326, see the module docstring."""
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
    bench.start_cluster()
    bench.quiesce(timeout=180)
    bench.cluster.post("/automatic/pause")
    bench.record("config", bench.cluster.handover_config({"dormant.enabled": "false"}))
    storage = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}" f"&radius={RADIUS}&seed=23",
        "POST",
    )["name"]
    held = {}
    for node in (MAIN_NODE, *REGION_NODES):
        held[node] = _try(
            lambda node=node: wait_until(
                lambda: _try(
                    lambda: _node(bench, node, f"/voxel-test-dump?storage={storage}&x=0&y=0&z=0&mx=0&my=0&mz=0")
                ),
                300,
                f"asteroid on {node}",
            )
        )
    _require(
        bench,
        f"setup: every node holds the dispatched asteroid {storage}",
        all(held.values()),
        json.dumps({node: bool(value) for node, value in held.items()}),
    )
    per_axis = max(1, (held[MAIN_NODE]["size"] - CUBE) // STEP + 1)
    cubes = [(x * STEP, y * STEP, z * STEP) for x in range(per_axis) for y in range(per_axis) for z in range(per_axis)]
    results: dict = {"storage": storage, "cubes": len(cubes), "passes": PASSES}

    def retained() -> int:
        return int(_status(bench, "wa-1").get("retainedBytes") or 0)

    # 1. Edits on the main host reach the region nodes.
    link0, journal0, fetch0 = link_bytes(config), retained(), {n: _fetch(bench, n) for n in REGION_NODES}
    started = time.time()
    _write_passes(bench, MAIN_NODE, storage, cubes, 0, PASSES)
    want = _wa_settled(bench, storage, cubes, (MAIN_NODE,))
    _require(bench, "1: node-1's edits reached the WA and its copy is stable", want)
    diverged = _converged(bench, REGION_NODES, storage, cubes, want)
    link1, journal1 = link_bytes(config), retained()
    phase1 = {
        "seconds": round(time.time() - started, 1),
        "journalBytes": journal1 - journal0,
        "link": _delta(link1, link0),
        "fetch": {n: _fetch(bench, n) for n in REGION_NODES},
        "fetchBefore": fetch0,
    }
    results["phase1"] = phase1
    bench.check(
        "1: node-2 and node-3 hold the WA's content of every cube node-1 wrote", not diverged, json.dumps(diverged)
    )
    to_region = sum(v for k, v in phase1["link"].items() if k.startswith(config.main.name))
    per_node = phase1["journalBytes"] * len(REGION_NODES)
    bench.check(
        f"[INFO] 1: {phase1['journalBytes']} journal bytes, {to_region} bytes main -> region on the link "
        f"({to_region / max(per_node, 1):.2f} per journal byte per region node)",
        True,
        json.dumps(phase1),
    )
    bench.check(
        "1: the link carries at most a third of the journal bytes per region node (compressed fetches)",
        to_region <= per_node / 3,
        json.dumps(phase1),
    )

    # 2. Edits on a region node reach the main host.
    _write_passes(bench, REGION_NODES[0], storage, cubes, PASSES, PASSES)
    want = _wa_settled(bench, storage, cubes, (REGION_NODES[0],))
    _require(bench, "2: node-2's edits reached the WA and its copy is stable", want)
    diverged = _converged(bench, (MAIN_NODE, REGION_NODES[1]), storage, cubes, want)
    bench.check(
        "2: node-1 and node-3 hold the WA's content of every cube node-2 wrote", not diverged, json.dumps(diverged)
    )

    # 3. A region node starting on an empty data root replays the whole journal across the link.
    replay = REGION_NODES[1]
    link0, started = link_bytes(config), time.time()
    restarted = _try(lambda: bench.cluster.restart_node(replay, fresh=True) or True, False)
    bench.check(f"3: {replay} restarted on an empty data root", restarted)
    if restarted:
        tail = max(int((_status(bench, "wa-1").get("applied") or {}).get(storage, 0)), 0)
        caught = _try(
            lambda: wait_until(
                lambda: int((_status(bench, replay).get("applied") or {}).get(storage, 0)) >= tail,
                1800,
                f"{replay} applied {tail}",
                interval=2,
            ),
            False,
        )
        seconds = round(time.time() - started, 1)
        diverged = _converged(bench, (replay,), storage, cubes, want)
        phase3 = {
            "seconds": seconds,
            "tail": tail,
            "retainedBytes": retained(),
            "link": _delta(link_bytes(config), link0),
            "fetch": _fetch(bench, replay),
        }
        results["phase3"] = phase3
        bench.check(
            f"3: {replay} caught up to the WA's tail {tail} and holds every cube",
            bool(caught) and not diverged,
            json.dumps({"diverged": diverged, **phase3}),
        )
        wire = phase3["fetch"].get("fetchWireBytes")
        rate = (wire or 0) / max(seconds, 1)
        bench.check(
            f"3: {replay}'s replay stayed under voxel.regionFetchBytesPerSecond "
            f"({rate / 1024:.0f} KiB/s on the wire, {seconds} s)",
            wire is not None and rate <= CAP * 1.25,
            json.dumps(phase3),
        )

    # 4. A cut while the main host edits: the region nodes can't fetch, and catch up after the return. (The bench's
    # own calls to the region nodes cross the cut, so the region side can't be driven during it.)
    netem.cut(config, True)
    restore = threading.Timer(CUT_S, netem.cut, args=(config, False))
    restore.start()
    try:
        _write_passes(bench, MAIN_NODE, storage, cubes, 2 * PASSES, 3)
    finally:
        restore.join()
        netem.cut(config, False)
    want = _wa_settled(bench, storage, cubes, (MAIN_NODE,))
    _require(bench, "4: node-1's edits during the cut reached the WA", want)
    diverged = _converged(bench, (MAIN_NODE, *REGION_NODES), storage, cubes, want)
    bench.check(
        f"4: after a {CUT_S} s cut during edits every node holds the WA's content", not diverged, json.dumps(diverged)
    )

    bench.record("voxel-link", results)
    bench.exercised(
        **{
            "cubes": len(cubes),
            "passes": PASSES,
            "phase1JournalBytes": results["phase1"]["journalBytes"],
            "phase1LinkToRegion": to_region,
            "phase3Seconds": results.get("phase3", {}).get("seconds"),
        }
    )


SCENARIOS_REGION_VOXEL = {
    "P2-REGION-VOXEL": (
        p2_region_voxel,
        "SE-2326: voxel edits across the region link: compressed, capped, convergent",
        "2",
    ),
}
