"""SE-2326: the voxel journal across the region link, with voxel edits (the synthetic worlds have none).

``P2-REGION-VOXEL`` needs the two-region rig with the delay on and a hold window (``CLUSTER_MR_REGIONS=1
CLUSTER_MR_REMOTE_SERVING=2 CLUSTER_MR_HOLD_SECONDS=30``): wa-1 and node-1 on the main host, node-2 and node-3 on the
region host. The WA dispatches an asteroid; nodes write 32^3 cubes into it with a drilled-surface pattern (``noise``),
which compresses about like a real journal entry (8-10%). Every node replicates every storage, so each edit crosses the
link once per region node. Measured: the bytes the delay's netem bands carried each way (``tc -s``, cluster ports only)
against the journal bytes the WA appended, and each region node's fetch counters where the build has them.

1. Edits on node-1 (main): node-2 and node-3 converge on the WA's content; link bytes per journal byte.
2. Edits on node-2 (region): the WA and node-1 converge.
3. node-3 is recycled: its region host starts a replacement on an empty data root, as a spare activated right after
   its start, with the cap lowered so the replay outlasts the old 120 s wait: it must not report Serving or be handed
   anything until caught up, it converges, and a handover onto it afterwards lands. Its link bytes and time.
4. A cut while node-1 edits, back inside the window: the region nodes converge afterwards.

Checks that need SE-2326: the link carries at most a third of the journal bytes per region node (the fetches are
compressed), and node-3's replay stays under ``voxel.regionFetchBytesPerSecond`` (with a 25 % margin for its burst).
On a build without it the convergence checks pass and those two fail, which are the before numbers.

Knobs: ``SE2326_PASSES`` (default 12 per phase), ``SE2326_CUT_S`` (default 20), ``SE2326_PHASE3_CAP`` (65536).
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
CAP = 5242880  # voxel.regionFetchBytesPerSecond's default (the region host budget)
# Phase 3's cap: low enough that the replay of phases 1-2 outlasts the old fixed 120 s catch-up wait.
PHASE3_CAP = int(os.environ.get("SE2326_PHASE3_CAP", "65536"))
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


def _endpoints(bench, name: str) -> tuple[str, str]:
    """A node's control and backend endpoint as the registry lists them (a replacement node too)."""
    row = next(r for r in bench.cluster.get("/registry/nodes") if r.get("Node") == name)
    return tuple(
        re.sub(r"^https?://", "", str(row.get(key))).rstrip("/")
        for key in ("ControlEndpoint", "Endpoint")
    )


def _status(bench, name: str) -> dict:
    return (
        _try(lambda: _node(bench, name, "/voxel-journal-status", timeout=20), {}) or {}
    )


def _place(bench, entity: int):
    rows = bench.entity_owner(bench.diag("entities"), entity)
    return rows[0] if len(rows) == 1 else None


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
                match = next(
                    (
                        SENT.search(rest)
                        for rest in lines[at + 1 : at + 3]
                        if SENT.search(rest)
                    ),
                    None,
                )
                if match:
                    key = f"{leg.side.name}->{leg.peer.name}"
                    out[key] = out.get(key, 0) + int(match.group(1))
    return out


def _delta(after: dict, before: dict) -> dict:
    return {key: after.get(key, 0) - before.get(key, 0) for key in after}


def _fetch(bench, name: str) -> dict:
    status = _status(bench, name)
    return {
        key: status.get(key)
        for key in ("fetchResponses", "fetchWireBytes", "fetchRawBytes", "fetchPacedMs")
    }


def _write_passes(
    bench, node: str, storage: str, cubes: list, first: int, passes: int
) -> None:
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
            time.sleep(
                1.5
            )  # the pass settles and publishes before the same cubes are written again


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


def _converged(
    bench, nodes, storage: str, cubes: list, want: dict, timeout: float = 900
) -> dict:
    seen: dict = {}

    def done():
        for node in nodes:
            got = seen.setdefault(node, {})
            got.update(
                {
                    cube: _hash(bench, node, storage, cube)
                    for cube in cubes
                    if got.get(cube) != want[cube]
                }
            )
        return all(
            seen[node].get(cube) == want[cube] for node in nodes for cube in cubes
        )

    ok = _try(
        lambda: wait_until(done, timeout, f"{', '.join(nodes)} converge", interval=5),
        False,
    )
    return (
        {
            node: [
                list(cube)
                for cube in cubes
                if seen.get(node, {}).get(cube) != want[cube]
            ][:10]
            for node in nodes
        }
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
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}"
        f"&radius={RADIUS}&seed=23",
        "POST",
    )["name"]
    held = {}
    for node in (MAIN_NODE, *REGION_NODES):
        held[node] = _try(
            lambda node=node: wait_until(
                lambda: _try(
                    lambda: _node(
                        bench,
                        node,
                        f"/voxel-test-dump?storage={storage}&x=0&y=0&z=0&mx=0&my=0&mz=0",
                    )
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
    cubes = [
        (x * STEP, y * STEP, z * STEP)
        for x in range(per_axis)
        for y in range(per_axis)
        for z in range(per_axis)
    ]
    results: dict = {"storage": storage, "cubes": len(cubes), "passes": PASSES}

    def retained() -> int:
        return int(_status(bench, "wa-1").get("retainedBytes") or 0)

    # 1. Edits on the main host reach the region nodes.
    link0, journal0, fetch0 = (
        link_bytes(config),
        retained(),
        {n: _fetch(bench, n) for n in REGION_NODES},
    )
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
        "1: node-2 and node-3 hold the WA's content of every cube node-1 wrote",
        not diverged,
        json.dumps(diverged),
    )
    to_region = sum(
        v for k, v in phase1["link"].items() if k.startswith(config.main.name)
    )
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
        "2: node-1 and node-3 hold the WA's content of every cube node-2 wrote",
        not diverged,
        json.dumps(diverged),
    )

    # 3. A region node starting on an empty data root replays the whole journal across the link: the case of a spare
    # activated right after its start. The cap is lowered so the replay outlasts the old 120 s catch-up wait. While it
    # replays, the node must not report Serving (the balancer, placement and spare activation take only Serving nodes)
    # and nothing may be handed to it; once caught up, a handover onto it lands on the terrain everyone else has.
    replay = REGION_NODES[1]
    capped = _try(
        lambda: bench.cluster.handover_config(
            {"voxel.regionFetchBytesPerSecond": str(PHASE3_CAP)}
        )
        or True,
        False,
    )
    cap = PHASE3_CAP if capped else CAP
    probe = _try(
        lambda: bench.cluster.node(
            MAIN_NODE,
            f"/trash-test-spawn?x={ORIGIN + 3 * RADIUS}&y={ORIGIN}&z={ORIGIN}&builtBy=0&static=true&blocks=20",
            "POST",
        )["grid"]
    )
    history0 = {
        row.get("Id") or row.get("TransferId")
        for row in _try(lambda: bench.cluster.get("/registry/handovers/history"), [])
        or []
    }
    link0, started = link_bytes(config), time.time()
    # The region host's own launcher (hostd) runs node-3, so it is replaced the way a region host replaces a node: a
    # node-control recycle, which starts a new node id on that host with an empty data root. (The bench's
    # restart_node only knows the main host's processes: it started a second node-3 there, without the asteroid.)
    known = {
        row.get("Node")
        for row in _try(lambda: bench.cluster.get("/registry/nodes"), []) or []
    }
    recycled = _try(
        lambda: bench.cluster.nodes_stop(
            "recycle",
            replay,
            now=True,
            reason="SE-2326: a region node on an empty root",
        )
    )
    replacement = _try(
        lambda: wait_until(
            lambda: next(
                (
                    row.get("Node")
                    for row in _try(lambda: bench.cluster.get("/registry/nodes"), [])
                    or []
                    if row.get("Node") not in known
                    and str(row.get("Node", "")).startswith("node-")
                ),
                None,
            ),
            600,
            f"the replacement of {replay}",
        )
    )
    bench.check(
        f"3: {replay} recycled; its replacement {replacement} started on an empty data root",
        bool(recycled) and replacement is not None,
        json.dumps({"recycled": recycled, "replacement": replacement}, default=str),
    )
    restarted = replacement is not None
    region_nodes = (REGION_NODES[0], replacement) if restarted else REGION_NODES
    if restarted:
        replay = replacement
    if restarted:
        bench.cluster.post("/automatic/resume")
        tail = max(
            int((_status(bench, "wa-1").get("applied") or {}).get(storage, 0)), 0
        )
        samples: list[dict] = []

        def sample() -> bool:
            row = next(
                (
                    r
                    for r in _try(lambda: bench.cluster.get("/registry/nodes"), [])
                    or []
                    if r.get("Node") == replay
                ),
                {},
            )
            applied = int(
                (
                    (_try(lambda: _status(bench, replay), {}) or {}).get("applied")
                    or {}
                ).get(storage, -1)
            )
            samples.append(
                {
                    "t": round(time.time() - started, 1),
                    "serving": bool(row.get("Serving")),
                    "applied": applied,
                }
            )
            return applied >= tail

        caught = _try(
            lambda: wait_until(sample, 1800, f"{replay} applied {tail}", interval=2),
            False,
        )
        seconds = round(time.time() - started, 1)
        early = [s for s in samples if s["serving"] and s["applied"] < tail - 64]
        handed = [
            row
            for row in _try(
                lambda: bench.cluster.get("/registry/handovers/history"), []
            )
            or []
            if (row.get("Id") or row.get("TransferId")) not in history0
            and row.get("TargetNode") == replay
        ]
        bench.cluster.post("/automatic/pause")
        diverged = _converged(bench, (replay,), storage, cubes, want)
        phase3 = {
            "seconds": seconds,
            "tail": tail,
            "cap": cap,
            "retainedBytes": retained(),
            "link": _delta(link_bytes(config), link0),
            "fetch": _fetch(bench, replay),
            "servingAt": next((s["t"] for s in samples if s["serving"]), None),
            "early": early[:5],
            "handedBeforeCaughtUp": [row.get("Partition") for row in handed],
        }
        results["phase3"] = phase3
        bench.check(
            f"3: {replay} caught up to the WA's tail {tail} and holds every cube",
            bool(caught) and not diverged,
            json.dumps({"diverged": diverged, **phase3}),
        )
        bench.check(
            f"3: {replay} did not report Serving while more than 64 entries behind ({len(early)} samples did)",
            not early,
            json.dumps(phase3),
        )
        bench.check(
            f"3: nothing was handed to {replay} before it caught up",
            not handed,
            json.dumps(phase3),
        )
        wire = phase3["fetch"].get("fetchWireBytes")
        rate = (wire or 0) / max(seconds, 1)
        bench.check(
            f"3: {replay}'s replay stayed under voxel.regionFetchBytesPerSecond {cap} "
            f"({rate / 1024:.0f} KiB/s on the wire, {seconds} s)",
            wire is not None and rate <= cap * 1.25,
            json.dumps(phase3),
        )
        # The handover onto the caught-up node: node-1's probe moves to it, and it still holds every cube.
        if probe is not None:
            partition = _try(
                lambda: wait_until(
                    lambda: _place(bench, probe), 120, "the probe's partition"
                )
            )
            moved = partition is not None and _try(
                lambda: bench.cluster.post(
                    # The replacement is not in the bench's own node list: its endpoints come from the registry.
                    f"/handover?source={_endpoints(bench, partition[0])[0]}&target={_endpoints(bench, replay)[0]}"
                    f"&backend={_endpoints(bench, replay)[1]}&partition={partition[1]}&clientless=true",
                    timeout=300,
                )
                or True,
                False,
            )
            owner = _try(
                lambda: wait_until(
                    lambda: (_place(bench, probe) or (None,))[0] == replay,
                    120,
                    "probe on node",
                )
            )
            diverged = _converged(bench, (replay,), storage, cubes, want, timeout=60)
            bench.check(
                f"3: a handover onto {replay} after its catch-up lands, and {replay} holds every cube",
                bool(moved) and bool(owner) and not diverged,
                json.dumps(
                    {"partition": partition, "moved": bool(moved), "diverged": diverged}
                ),
            )
        _try(
            lambda: bench.cluster.handover_config(
                {"voxel.regionFetchBytesPerSecond": str(CAP)}
            )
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
    diverged = _converged(bench, (MAIN_NODE, *region_nodes), storage, cubes, want)
    bench.check(
        f"4: after a {CUT_S} s cut during edits every node holds the WA's content",
        not diverged,
        json.dumps(diverged),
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


p2_region_voxel.regular_nodes = 3

SCENARIOS_REGION_VOXEL = {
    "P2-REGION-VOXEL": (
        p2_region_voxel,
        "SE-2326: voxel edits across the region link: compressed, capped, convergent",
        "2",
    ),
}
