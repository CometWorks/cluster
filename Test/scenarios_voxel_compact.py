"""SE-1893: the World Authority's scheduled voxel journal compaction, and the entries a voxel reset overwrites.

Live Octahedron, 2026-11-26: the WA held 179,397 journal entries (4.77 GB) in 246 storages and had never compacted
one, so every new node replayed all of them (SE-1941, SE-1946). The WA now compacts every night at
``voxel.compactAt`` in ``voxel.compactTimeZone`` (04:30 Europe/Stockholm); these scenarios set
``voxel.compactEverySeconds`` to run it every few seconds.

WA + one regular node, Cluster-Simple, no client. The WA dispatches an asteroid and node-1 writes 32^3 cubes into it
``SE1893_PASSES`` times (see ``scenarios_voxel_catchup``), which leaves a journal of overwrites.

P2-VOX-COMPACT:

* ``blocked``: node-1 is replaced by a fresh node, which replays the journal from sequence 0, and the compaction is
  switched on while it does. A node that has not reported a watermark in its current epoch holds the cut, so the
  first run catalogues a base and cuts nothing, names node-1 as the blocker, and the retry cuts the journal once
  node-1 has caught up. node-1 must end identical to the WA: the compaction never took an entry it still needed.
  Recorded: entries and payload bytes before and after, the run's save and wall time, and the WA's frames of 20 ms
  or more while it ran.
* ``fresh``: node-1 is replaced again. It installs the catalogued base, applies no journal entry, and matches the WA.

P2-VOX-COMPACT-SIZE: pause only the writer's watermark reports before the asteroid appears. Its active epoch
must block the first cut at the byte limit. Resume reports and require a retry to cut the same journal before
a fresh node installs the base.

P2-VOX-COMPACT-PLANET: node-1 writes 32^3 cubes deep inside EarthLike (``SE1893_PLANET_AXIS`` cubes per axis, default 6,
``SE1893_PLANET_PASSES`` passes, default 10), the WA compacts the planet (its save time and frames recorded), and a
fresh node-1 loads EarthLike from the base and matches the WA.

P2-VOX-COMPACT-BUSY: node-1 edits EarthLike one cube at a time while the WA compacts it by size every few
seconds. The WA holds each base for ``SE2728_REGISTER_DELAY_MS`` (default 1500) between writing and registering
it, and the edits are slow enough for the WA to catch up between them. Before the fix the WA reported the newer
journal tail to the Registry in that window, the Registry refused the older base, and the next size check saved the
planet again a second later. No base may fail, and a fresh node must match the WA.

P2-VOX-RESET-SUPERSEDE: with compaction off, the voxel reset (``voxelReset.ageSeconds`` 5) puts the edited asteroid
back. Every entry before the reset becomes a stub, so the WA retains only stubs and reset markers, and a
fresh node-1 that replays the journal from sequence 0 ends identical to the WA's reset asteroid.

Knobs (environment): ``SE1893_RADIUS`` (asteroid radius, m, default 100), ``SE1893_PASSES`` (default 40).
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone

from cluster import wait_until
from scenarios_planet import _earthlike, _outbox_clear, planet_template
from scenarios_planet import _hash as _planet_hash
from scenarios_planet import _query as _planet_query
from scenarios_planet import _write as _planet_write
from scenarios_voxel_catchup import (
    CUBE,
    STEP,
    _frames,
    _hash,
    _node,
    _query,
    _require,
    _try,
)

NODE = "node-1"
STARTED = ["wa-1", NODE]
ORIGIN = 2_000_000
RADIUS = int(os.environ.get("SE1893_RADIUS", "100"))
PASSES = int(os.environ.get("SE1893_PASSES", "40"))
WRITERS = 4
HITCHES = {"hitch.thresholdMs": "20", "hitch.logThresholdMs": "20"}
COMPACT_OFF = {
    "voxel.compactAt": "",
    "voxel.compactEverySeconds": "0",
    "voxel.compactBytes": "0",
    "voxel.compactEntries": "0",
}
DONE = re.compile(r"voxel_compact done=true (.*)$")


def _status(bench, name: str) -> dict:
    return (
        _try(lambda: _node(bench, name, "/voxel-journal-status", timeout=30), {}) or {}
    )


def _log(bench, name: str) -> list[str]:
    path = bench.run_root / f"{name}.log"
    return path.read_text(errors="replace").splitlines() if path.is_file() else []


def _fields(text: str) -> dict:
    return dict(pair.split("=", 1) for pair in text.split() if "=" in pair)


def _during(frames: list[dict], run: dict) -> list[dict]:
    """The frames a run covered: from its ``started`` (UTC) for ``wall_s`` seconds, give or take a second."""
    if not run.get("started"):
        return []
    begin = datetime.fromisoformat(run["started"][:26] + "+00:00").timestamp()
    end = begin + float(run.get("wall_s", 0))
    return [frame for frame in frames if begin - 1 <= frame["epoch"] <= end + 1]


def _config(bench, values: dict) -> dict:
    answer = bench.cluster.handover_config(
        {**HITCHES, "dormant.enabled": "false", **values}
    )
    refused = {
        node: text
        for node, text in ((answer.get("result") or {}).items())
        if isinstance(text, str) and text.startswith("refused")
    }
    _require(
        bench, f"config accepted: {sorted(values)}", not refused, json.dumps(refused)
    )
    return answer


def _build_journal(bench) -> tuple[str, list, dict]:
    """Spawns the asteroid, writes the passes from node-1 and returns the storage, its cubes and the WA's hashes."""
    storage = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}"
        f"&radius={RADIUS}&seed=23",
        "POST",
    )["name"]
    size = (
        1 << (RADIUS - 1).bit_length()
    )  # the storage is the next power of two of the radius (128 for 100)
    per_axis = max(1, (size - CUBE) // STEP + 1)
    cubes = [
        (x * STEP, y * STEP, z * STEP)
        for x in range(per_axis)
        for y in range(per_axis)
        for z in range(per_axis)
    ]
    _require(
        bench,
        f"setup: {NODE} holds the dispatched asteroid {storage}",
        _try(
            lambda: wait_until(
                lambda: _hash(bench, NODE, storage, cubes[0]), 180, "asteroid on node-1"
            )
        ),
    )
    pristine = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
    with ThreadPoolExecutor(WRITERS) as pool:
        for index in range(PASSES):
            content, material = 40 + (index * 37) % 200, 1 + index % 5

            def write(cube):
                return _node(
                    bench,
                    NODE,
                    f"/voxel-test-write?{_query(storage, cube)}"
                    f"&content={content}&material={material}",
                    "POST",
                )["hash"]

            list(pool.map(write, cubes))
            time.sleep(
                1.5
            )  # the pass's dirty ranges settle and publish before the same cubes are written again

    def settled():
        status = _status(bench, NODE)
        if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
            return None
        first = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        time.sleep(5)
        second = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    wa = _try(lambda: wait_until(settled, 300, "the WA's copy settles", interval=5))
    _require(
        bench, "setup: node-1's journal reached the WA and the WA's copy is stable", wa
    )
    bench.record(
        "pristine",
        {"cubes": len(cubes), "hashes": {str(k): v for k, v in pristine.items()}},
    )
    return storage, cubes, {"wa": wa, "pristine": pristine}


def _journal(bench, storage: str) -> dict:
    rows = (
        _try(
            lambda: _node(
                bench, "wa-1", f"/voxel-journal-entries?storage={storage}", timeout=120
            ),
            [],
        )
        or []
    )
    status = _status(bench, "wa-1")
    return {
        "entries": len(rows),
        "tail": max((row["sequence"] for row in rows), default=0),
        "kinds": {
            kind: sum(1 for row in rows if row["kind"] == kind)
            for kind in {row["kind"] for row in rows}
        },
        "retainedEntries": status.get("retainedEntries"),
        "retainedBytes": status.get("retainedBytes"),
        "retainedStubs": status.get("retainedStubs"),
        "compaction": status.get("compaction"),
    }


def _converged(
    bench, storage: str, cubes: list, want: dict, label: str, timeout: float = 180
) -> tuple[bool, list]:
    seen = {}

    def same():
        seen.update(
            {
                cube: _hash(bench, NODE, storage, cube)
                for cube in cubes
                if seen.get(cube) != want[cube]
            }
        )
        return all(seen[cube] == want[cube] for cube in cubes)

    ok = bool(_try(lambda: wait_until(same, timeout, label, interval=2), False))
    return ok, [list(cube) for cube in cubes if seen.get(cube) != want[cube]][:10]


def _watermark(bench, storage, epoch):
    return next(
        (
            row["Applied"]
            for row in bench.cluster.get("/registry/voxel-replicas")
            if row["Node"] == NODE
            and row["Epoch"] == epoch
            and row["StorageName"] == storage
        ),
        None,
    )


def _blocked_cut(bench, storage, before):
    last = wait_until(
        lambda: (_status(bench, "wa-1").get("compaction") or {}).get("last"),
        60,
        "size compaction finishes with reports paused",
    )
    first = _fields(last)
    node = next(
        row for row in bench.cluster.get("/registry/nodes") if row["Node"] == NODE
    )
    epoch = node["Epoch"]
    wait_until(
        lambda: _status(bench, NODE).get("applied", {}).get(storage, 0)
        >= before["tail"],
        60,
        "writer applied the full journal before reports resume",
    )
    report = _watermark(bench, storage, epoch)
    retained = _journal(bench, storage)
    evidence = dict(epoch=epoch, report=report, first=first, retained=retained)
    bench.record("held-cut", evidence)
    _require(
        bench,
        "the active writer has no watermark and holds the entire journal for retry",
        node["Role"] == 0
        and node["State"] == 0
        and report is None
        and first["blockers"] == f"{NODE}:1"
        and first["blocked"] == "1"
        and first["truncated"] == "0"
        and retained["compaction"]["retrying"] == 1
        and retained["entries"] == before["entries"] > 0
        and retained["tail"] == before["tail"],
        json.dumps(evidence),
    )
    return epoch


def p2_vox_compact_size(bench) -> None:
    p2_vox_compact(bench, by_size=True)


def p2_vox_compact(bench, *, by_size=False) -> None:
    bench.start_cluster(nodes=STARTED)
    bench.cluster.post("/automatic/pause")
    bench.record("config", _config(bench, COMPACT_OFF))
    hold = "/voxel-test-hold-reports"
    if by_size:
        _node(bench, NODE, hold + "?hold=true", "POST")
    try:
        storage, cubes, hashes = _build_journal(bench)
        want = hashes["wa"]
        before = _journal(bench, storage)
        bench.record("journal-before", before)
        bench.check(
            f"[INFO] setup: {before['entries']} journal entries (tail {before['tail']}), "
            f"{(before['retainedBytes'] or 0) / 1e6:.1f} MB of payload on the WA",
            True,
            json.dumps(before),
        )

        # The size test leaves both scheduled triggers off throughout the run.
        trigger = {"voxel.compactEverySeconds": "10"}
        if by_size:
            status = _status(bench, "wa-1")
            disk = status.get("retainedDiskBytes", 0)
            _require(
                bench, "the WA reports journal file bytes", disk > 0, json.dumps(status)
            )
            trigger = {"voxel.compactBytes": "1"}
        else:
            bench.cluster.restart_node(NODE, fresh=True)
        started = time.monotonic()
        wa_lines_before = len(_log(bench, "wa-1"))
        bench.record(
            "config-blocked",
            _config(
                bench,
                {
                    **COMPACT_OFF,
                    "voxel.compactRetrySeconds": "2" if by_size else "5",
                    **trigger,
                },
            ),
        )
        if by_size:
            epoch = _blocked_cut(bench, storage, before)
    finally:
        if by_size:
            _node(bench, NODE, hold + "?hold=false", "POST")

    if by_size:
        wait_until(
            lambda: _watermark(bench, storage, epoch) == before["tail"],
            60,
            "the same writer epoch reports the asteroid tail",
        )
        line = bench.cluster.wait_node_log(
            "wa-1",
            rf"voxel_compact retry=true truncated={before['entries']} still_blocked=0",
            timeout=30,
        )
        bench.record(
            "released-cut", {"epoch": epoch, "applied": before["tail"], "retry": line}
        )

    def cut():
        rows = _try(
            lambda: _node(
                bench, "wa-1", f"/voxel-journal-entries?storage={storage}", timeout=60
            )
        )
        return rows is not None and len(rows) == 0

    emptied = bool(
        _try(
            lambda: wait_until(
                cut,
                30 if by_size else 900,
                "the WA's journal of the asteroid is cut",
                interval=3,
            ),
            False,
        )
    )
    emptied_s = time.monotonic() - started
    bench.record("config-off", _config(bench, COMPACT_OFF))
    lines = _log(bench, "wa-1")[wa_lines_before:]
    runs = [_fields(match.group(1)) for line in lines if (match := DONE.search(line))]
    retries = [line for line in lines if "voxel_compact retry=true" in line]
    first = runs[0] if runs else {}
    bench.record(
        "runs",
        {"runs": runs, "retries": retries[-10:], "emptiedS": round(emptied_s, 1)},
    )
    _require(
        bench,
        "blocked: the WA's journal of the asteroid ends empty",
        emptied,
        json.dumps({"runs": runs[-3:], "retries": retries[-3:]}),
    )
    if by_size:
        starts = [line for line in lines if "voxel_compact start=true" in line]
        bench.check(
            "the byte limit triggers one run and a blocked cut waits for retry",
            len(starts) == 1 and "trigger=size" in starts[0],
            json.dumps(starts),
        )
        bench.check(
            "a size run leaves the full sweep timestamp alone",
            _status(bench, "wa-1").get("lastCompactionAgeSeconds") is None,
            json.dumps(first),
        )
    else:
        bench.check(
            "[INFO] first scheduled compaction blockers", True, json.dumps(first)
        )
    ok, diverged = _converged(bench, storage, cubes, want, "blocked: node-1 converged")
    bench.check("node-1 matches the WA after the cut", ok, json.dumps(diverged))
    # The run that cut the journal: the WA's frames of 20 ms or more while the first run saved and truncated.
    frames = _frames(lines)
    during = _during(frames, first)
    after = _journal(bench, storage)
    measure = {
        "entriesBefore": before["entries"],
        "bytesBefore": before["retainedBytes"],
        "entriesAfter": after["entries"],
        "bytesAfter": after["retainedBytes"],
        "firstRun": first,
        "runsUntilEmpty": len(runs),
        "retries": len(retries),
        "emptiedS": round(emptied_s, 1),
        "waFrames20msDuringFirstRun": len(during),
        "waMaxFrameMsDuringFirstRun": max((f["ms"] for f in during), default=0.0),
    }
    bench.record("measure", measure)
    bench.check(
        f"[INFO] compaction: {before['entries']} -> {after['entries']} entries, "
        f"{(before['retainedBytes'] or 0) / 1e6:.1f} -> {(after['retainedBytes'] or 0) / 1e6:.1f} MB; first run "
        f"save {first.get('save_ms')} ms (max {first.get('max_save_ms')} ms), wall {first.get('wall_s')} s; "
        f"WA frames >= 20 ms during it: {len(during)} (max {measure['waMaxFrameMsDuringFirstRun']:.0f} ms)",
        True,
        json.dumps(measure)[:1500],
    )

    # fresh: a new node-1 installs the base and needs no journal entry.
    bench.cluster.restart_node(NODE, fresh=True)
    bench.cluster.wait_ready(nodes=[NODE], serving=True)
    ok, diverged = _converged(bench, storage, cubes, want, "fresh: node-1 converged")
    node_lines = _log(bench, NODE)
    installed = [
        line
        for line in node_lines
        if "voxel_catalog asteroid_installed=true" in line and storage in line
    ]
    catch_up = [line for line in node_lines if "voxel_journal catch_up " in line]
    bench.record(
        "fresh",
        {"installed": installed, "catchUp": catch_up, "status": _status(bench, NODE)},
    )
    bench.check(
        "fresh: the new node installed the catalogued base of the asteroid",
        installed,
        "\n".join(node_lines[-20:]),
    )
    bench.check(
        "fresh: the new node matches the WA on every cube", ok, json.dumps(diverged)
    )
    bench.check(
        "fresh: the new node replayed no journal catch-up",
        not catch_up,
        "\n".join(catch_up),
    )
    bench.exercised(
        **{k: v for k, v in measure.items() if k != "firstRun"},
        radius=RADIUS,
        passes=PASSES,
        firstRunSaveMs=first.get("save_ms"),
        firstRunWallS=first.get("wall_s"),
    )


def p2_vox_reset_supersede(bench) -> None:
    # No /automatic/pause: the reset needs the partition reports it stops (the occupancy goes stale).
    bench.start_cluster(nodes=STARTED)
    bench.record(
        "config", _config(bench, {**COMPACT_OFF, "voxelReset.enabled": "false"})
    )
    storage, cubes, hashes = _build_journal(bench)
    before = _journal(bench, storage)
    bench.record("journal-before", before)

    def occupancy():
        state = bench.cluster.get("/registry/voxel-reset-occupancy")
        return state if state.get("complete") else None

    bench.record(
        "occupancy",
        wait_until(occupancy, 120, "the Gateway reports a complete occupancy"),
    )
    bench.record(
        "config-reset",
        _config(
            bench,
            {
                **COMPACT_OFF,
                "voxelReset.enabled": "true",
                "voxelReset.ageSeconds": "5",
                "voxelReset.scanSeconds": "2",
                "voxelReset.cubesPerUpdate": "8",
            },
        ),
    )
    pristine = hashes["pristine"]

    def reset_done():
        resets = [
            line
            for line in _log(bench, "wa-1")
            if "voxel_reset storage=" + storage in line
        ]
        return resets and "remaining_edited_cubes=0" in resets[-1]

    reset = bool(
        _try(
            lambda: wait_until(
                reset_done, 300, "the WA reset every edited cube", interval=3
            ),
            False,
        )
    )
    bench.record(
        "config-off", _config(bench, {**COMPACT_OFF, "voxelReset.enabled": "false"})
    )
    _require(bench, "the WA reset every edited cube of the asteroid", reset)

    def stable():
        first = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        time.sleep(3)
        second = {cube: _hash(bench, "wa-1", storage, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    wa = wait_until(stable, 120, "the WA's reset asteroid is stable", interval=3)
    back = sum(1 for cube in cubes if wa[cube] == pristine[cube])
    bench.check(
        f"reset: {back} of {len(cubes)} cubes on the WA match the hash taken when the asteroid was spawned",
        back == len(cubes),
        json.dumps([list(c) for c in cubes if wa[c] != pristine[c]][:20]),
    )
    time.sleep(3)  # the stub files are written off the game thread
    after = _journal(bench, storage)
    lines = [
        line for line in _log(bench, "wa-1") if "voxel_reset storage=" + storage in line
    ]
    superseded = sum(int(_fields(line).get("superseded", 0)) for line in lines)
    resets = len(lines)
    bench.record(
        "journal-after", {**after, "resetLines": lines[-20:], "superseded": superseded}
    )
    ranges = after["kinds"].get("Range", 0)
    stubs = after["kinds"].get("CutoutSphere", 0)
    bench.check(
        f"[INFO] reset: {before['entries']} entries, {(before['retainedBytes'] or 0) / 1e6:.1f} MB before; "
        f"after {resets} cube resets {ranges} range entries and {stubs} stubs, "
        f"{(after['retainedBytes'] or 0) / 1e6:.2f} MB",
        True,
        json.dumps(after)[:1500],
    )
    rows = _node(bench, "wa-1", f"/voxel-journal-entries?storage={storage}")
    markers = [row for row in rows if row.get("reset")]
    bench.check(
        "reset: every reset is a marker without content or material",
        len(markers) == resets > 0
        and all(row.get("payloadBytes") == 0 for row in markers),
        json.dumps(markers[:2]),
    )
    bench.check(
        "reset: every entry before the reset became a stub",
        ranges == resets
        and stubs == before["entries"]
        and superseded + before["kinds"].get("CutoutSphere", 0) == before["entries"],
        json.dumps(
            {
                "ranges": ranges,
                "resets": resets,
                "stubs": stubs,
                "superseded": superseded,
                "before": before["entries"],
            }
        ),
    )

    # The running node-1 applied the full entries it made; a fresh node-1 gets their stubs. Both then apply the same
    # reset entries. The running node, fresh node and WA must all match the unmodified asteroid.
    def node_hashes():
        first = {cube: _hash(bench, NODE, storage, cube) for cube in cubes}
        time.sleep(3)
        second = {cube: _hash(bench, NODE, storage, cube) for cube in cubes}
        return second if first == second and None not in second.values() else None

    live = _try(
        lambda: wait_until(node_hashes, 180, "the running node-1 settled", interval=3)
    )
    live_status = _status(bench, NODE)
    _require(
        bench,
        "reset: the running node-1 that made the edits settled with no own edit left pending",
        live and live_status.get("liveSelfPending") == 0,
        json.dumps({"liveSelfPending": live_status.get("liveSelfPending")}),
    )
    bench.record(
        "running-node",
        {"hashes": {str(k): v for k, v in live.items()}, "status": live_status},
    )

    bench.cluster.restart_node(NODE, fresh=True)
    bench.cluster.wait_ready(nodes=[NODE], serving=True)
    ok, diverged = _converged(
        bench,
        storage,
        cubes,
        live,
        "a fresh node-1 converged on the running node's content",
    )
    status = _status(bench, NODE)
    applied = int((status.get("applied") or {}).get(storage, 0))
    bench.check(
        f"reset: a fresh node replays the stubbed journal (applied {applied} of tail {after['tail']}) and "
        "ends identical to the node that applied the full entries",
        ok and applied >= after["tail"],
        json.dumps(diverged),
    )
    wa_differs = [list(cube) for cube in cubes if live[cube] != wa[cube]]
    bench.check(
        f"reset: {len(wa_differs)} of {len(cubes)} cubes differ between node and WA",
        not wa_differs,
        json.dumps(wa_differs[:30]),
    )
    bench.exercised(
        entriesBefore=before["entries"],
        bytesBefore=before["retainedBytes"],
        resets=resets,
        stubs=stubs,
        bytesAfter=after["retainedBytes"],
        radius=RADIUS,
        passes=PASSES,
    )


def p2_vox_supersede(bench) -> None:
    """A growing box covers all earlier writes. An overlapping corner does not."""
    bench.start_cluster(nodes=STARTED)
    bench.cluster.post("/automatic/pause")
    _config(bench, {**COMPACT_OFF, "voxelReset.enabled": "false"})
    storage = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}&radius=100&seed=23",
        "POST",
    )["name"]
    sample = _planet_query(storage, 24, 24, 24, 64)
    wait_until(lambda: _planet_hash(bench, NODE, sample), 90, "dispatched asteroid")
    path = f"/voxel-journal-entries?storage={storage}"

    def entries():
        return _node(bench, "wa-1", path)

    # Wait for each capture before writing again, so the dirty range merger
    # cannot collapse several passes into a single publication.
    start = len(entries())
    for i in range(40):
        _planet_write(
            bench, NODE, _planet_query(storage, 32, 32, 32, 10 + i), 110 + i, 1
        )
        wait_until(
            lambda: len(entries()) >= start + i + 1,
            15,
            f"capture {i + 1}",
            interval=0.1,
        )
    _planet_write(bench, NODE, _planet_query(storage, 76, 76, 76, 8), 0, 3)
    wait_until(lambda: len(entries()) >= start + 41, 15, "overlapping corner")
    rows = entries()[start:]
    bench.record("retained", rows)
    _require(
        bench,
        "39 stubs followed by two partially overlapping writes",
        len(rows) == 41
        and all(row["kind"] == "CutoutSphere" for row in rows[:-2])
        and all(row["kind"] == "Range" for row in rows[-2:])
        and len({row["operationId"] for row in rows}) == 41
        and [row["sequence"] for row in rows]
        == list(range(rows[0]["sequence"], rows[0]["sequence"] + 41)),
        json.dumps(rows[-3:]),
    )
    tail = rows[-1]["sequence"]

    def current(node):
        return _status(bench, node).get("applied", {}).get(storage, 0) >= tail

    wait_until(
        lambda: current(NODE) and current("wa-1"),
        60,
        "the running replicas reached the tail",
    )
    expected = _planet_hash(bench, "wa-1", sample)
    _require(
        bench,
        "the origin agrees with the WA",
        expected and _planet_hash(bench, NODE, sample) == expected,
    )
    bench.cluster.restart_node(NODE, fresh=True)
    bench.cluster.wait_ready(nodes=[NODE], serving=True)
    wait_until(lambda: current(NODE), 60, "a fresh replica reached the tail")
    status = _status(bench, NODE)
    _require(
        bench,
        "the fresh replica agrees on the entire edited volume",
        _planet_hash(bench, NODE, sample) == expected,
    )
    _require(
        bench,
        "a fresh replica applied the two exposed ranges",
        status.get("rangeWrites") == 2,
        json.dumps(status),
    )
    bench.exercised(
        entries=len(rows), stubs=39, writes=status["rangeWrites"], hash=expected
    )


def p2_vox_compact_planet(bench) -> None:
    """The planet case: node-1 writes 32^3 cubes deep inside EarthLike, the WA compacts it, and a fresh node-1 loads
    the planet from the base. Records the WA's save time for the planet and its frames during the run.
    """
    planet_template(bench)
    bench.start_cluster(nodes=STARTED)
    bench.cluster.post("/automatic/pause")
    bench.record("config", _config(bench, COMPACT_OFF))
    storage, _, size = _earthlike(bench)
    base = (size // 2 // 64) * 64
    per_axis = int(os.environ.get("SE1893_PLANET_AXIS", "6"))
    cubes = [
        (base + x * STEP, base + y * STEP, base + z * STEP)
        for x in range(per_axis)
        for y in range(per_axis)
        for z in range(per_axis)
    ]
    passes = int(os.environ.get("SE1893_PLANET_PASSES", "10"))
    with ThreadPoolExecutor(WRITERS) as pool:
        for index in range(passes):
            content, material = 40 + (index * 37) % 200, 1 + index % 5
            list(
                pool.map(
                    lambda cube: _planet_write(
                        bench,
                        NODE,
                        _planet_query(storage, *cube, CUBE),
                        content,
                        material,
                    ),
                    cubes,
                )
            )
            time.sleep(1.5)

    def settled():
        status = _status(bench, NODE)
        if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
            return None
        first = {
            cube: _planet_hash(bench, "wa-1", _planet_query(storage, *cube, CUBE))
            for cube in cubes
        }
        time.sleep(5)
        second = {
            cube: _planet_hash(bench, "wa-1", _planet_query(storage, *cube, CUBE))
            for cube in cubes
        }
        return second if first == second and None not in second.values() else None

    want = _try(
        lambda: wait_until(
            settled, 300, "the WA's copy of the planet settles", interval=5
        )
    )
    _require(
        bench,
        "setup: node-1's planet journal reached the WA and the WA's copy is stable",
        want,
    )
    before = _journal(bench, storage)
    bench.record("journal-before", before)
    wa_lines_before = len(_log(bench, "wa-1"))
    _config(
        bench,
        {
            "voxel.compactAt": "",
            "voxel.compactEverySeconds": "5",
            "voxel.compactRetrySeconds": "5",
        },
    )

    def cut():
        rows = _try(
            lambda: _node(
                bench, "wa-1", f"/voxel-journal-entries?storage={storage}", timeout=60
            )
        )
        return rows is not None and len(rows) == 0

    emptied = bool(
        _try(
            lambda: wait_until(cut, 600, "the WA's planet journal is cut", interval=3),
            False,
        )
    )
    _config(bench, COMPACT_OFF)
    lines = _log(bench, "wa-1")[wa_lines_before:]
    runs = [_fields(match.group(1)) for line in lines if (match := DONE.search(line))]
    first = next(
        (run for run in runs if run.get("bases") != "0"), runs[0] if runs else {}
    )
    during = _during(_frames(lines), first)
    after = _journal(bench, storage)
    measure = {
        "entriesBefore": before["entries"],
        "bytesBefore": before["retainedBytes"],
        "entriesAfter": after["entries"],
        "bytesAfter": after["retainedBytes"],
        "run": first,
        "runs": len(runs),
        "waFrames20ms": len(during),
        "waMaxFrameMs": max((f["ms"] for f in during), default=0.0),
        "frames": during,
    }
    bench.record("measure", measure)
    _require(
        bench,
        "planet: the WA's journal of EarthLike ends empty",
        emptied,
        json.dumps(runs[-3:]),
    )
    bench.check(
        f"[INFO] planet: {before['entries']} entries, {(before['retainedBytes'] or 0) / 1e6:.1f} MB -> "
        f"{after['entries']}; save {first.get('save_ms')} ms, wall {first.get('wall_s')} s; WA frames >= 20 ms "
        f"during the run: {len(during)} (max {measure['waMaxFrameMs']:.0f} ms)",
        True,
        json.dumps(measure)[:1500],
    )

    bench.cluster.restart_node(NODE, fresh=True)
    bench.cluster.wait_ready(nodes=[NODE], serving=True)
    installed = [
        line
        for line in _log(bench, NODE)
        if "voxel_catalog base_installed=true" in line and storage in line
    ]
    seen = {}

    def same():
        seen.update(
            {
                cube: _planet_hash(bench, NODE, _planet_query(storage, *cube, CUBE))
                for cube in cubes
                if seen.get(cube) != want[cube]
            }
        )
        return all(seen[cube] == want[cube] for cube in cubes)

    ok = bool(
        _try(
            lambda: wait_until(
                same, 180, "fresh node-1 matches the planet", interval=2
            ),
            False,
        )
    )
    bench.check(
        "planet: a fresh node loaded EarthLike from the catalogued base", installed, ""
    )
    bench.check(
        "planet: the fresh node matches the WA on every edited cube",
        ok,
        json.dumps([list(c) for c in cubes if seen.get(c) != want[c]][:10]),
    )
    bench.exercised(
        entriesBefore=before["entries"],
        bytesBefore=before["retainedBytes"],
        saveMs=first.get("save_ms"),
        wallS=first.get("wall_s"),
        waFrames20ms=len(during),
        waMaxFrameMs=measure["waMaxFrameMs"],
    )


def p2_vox_compact_busy(bench) -> None:
    """Size compaction of a planet that node-1 keeps editing: no base is refused, and a fresh node matches the WA."""
    planet_template(bench)
    bench.start_cluster(nodes=STARTED)
    bench.cluster.post("/automatic/pause")
    bench.record("config", _config(bench, COMPACT_OFF))
    storage, _, size = _earthlike(bench)
    base = (size // 2 // 64) * 64
    cubes = [
        (base + x * STEP, base + y * STEP, base + z * STEP)
        for x in range(4)
        for y in range(4)
        for z in range(2)
    ]
    seconds = float(os.environ.get("SE2728_BUSY_SECONDS", "90"))
    delay = int(os.environ.get("SE2728_REGISTER_DELAY_MS", "1500"))
    wa_lines_before = len(_log(bench, "wa-1"))
    _config(
        bench,
        {**COMPACT_OFF, "voxel.compactBytes": "1", "voxel.compactRetrySeconds": "2"},
    )
    _node(bench, "wa-1", f"/voxel-test-register-delay?ms={delay}", "POST")
    writes = 0
    deadline = time.monotonic() + seconds
    try:
        while time.monotonic() < deadline:
            cube = cubes[writes % len(cubes)]
            _planet_write(
                bench,
                NODE,
                _planet_query(storage, *cube, CUBE),
                40 + (writes * 37) % 200,
                1 + writes % 5,
            )
            writes += 1
            time.sleep(0.4)
    finally:
        _node(bench, "wa-1", "/voxel-test-register-delay?ms=0", "POST")
        _config(bench, COMPACT_OFF)

    def settled():
        status = _status(bench, NODE)
        if status.get("outboundQueued") != 0 or status.get("dirtyRanges") != 0:
            return None
        first = {
            cube: _planet_hash(bench, "wa-1", _planet_query(storage, *cube, CUBE))
            for cube in cubes
        }
        time.sleep(5)
        second = {
            cube: _planet_hash(bench, "wa-1", _planet_query(storage, *cube, CUBE))
            for cube in cubes
        }
        return second if first == second and None not in second.values() else None

    want = _try(
        lambda: wait_until(
            settled, 300, "the WA's copy of the planet settles", interval=5
        )
    )
    _require(
        bench, "node-1's planet writes reached the WA and its copy is stable", want
    )
    lines = _log(bench, "wa-1")[wa_lines_before:]
    failed = [
        line
        for line in lines
        if "voxel_compact storage_failed=true" in line and storage in line
    ]
    planet_saves = [
        line for line in lines if "voxel_compact storage=" + storage in line
    ]
    runs = [_fields(match.group(1)) for line in lines if (match := DONE.search(line))]
    measure = {
        "writes": writes,
        "seconds": seconds,
        "registerDelayMs": delay,
        "runs": len(runs),
        "planetSaves": len(planet_saves),
        "failed": len(failed),
        "firstFailures": failed[:3],
        "lastRuns": runs[-3:],
    }
    bench.record("measure", measure)
    bench.check(
        f"busy planet: {len(planet_saves)} saves of EarthLike in {len(runs)} size runs during {writes} writes",
        len(planet_saves) >= 3,
        json.dumps(measure)[:1500],
    )
    bench.check(
        f"busy planet: the Registry accepted every EarthLike base ({len(failed)} refused)",
        not failed,
        "\n".join(failed[:3]),
    )

    bench.cluster.restart_node(NODE, fresh=True)
    bench.cluster.wait_ready(nodes=[NODE], serving=True)
    seen = {}

    def same():
        seen.update(
            {
                cube: _planet_hash(bench, NODE, _planet_query(storage, *cube, CUBE))
                for cube in cubes
                if seen.get(cube) != want[cube]
            }
        )
        return all(seen[cube] == want[cube] for cube in cubes)

    ok = bool(
        _try(
            lambda: wait_until(
                same, 180, "fresh node-1 matches the planet", interval=2
            ),
            False,
        )
    )
    bench.check(
        "busy planet: a fresh node matches the WA on every edited cube",
        ok,
        json.dumps([list(c) for c in cubes if seen.get(c) != want[c]][:10]),
    )
    bench.exercised(writes=writes, planetSaves=len(planet_saves), failed=len(failed))


def p2_vox_compact_catchup(bench) -> None:
    """SE-2726: Octahedron's daily restart took the WA down from 03:56 to 04:03 CET, so the 04:00 compaction did not run
    on four of five days and the WA kept 8 GB of voxel journal in memory. The daily time is set two minutes into the
    past, as if the WA had been down then. ``off`` (voxel.compactCatchUpSeconds 0, the old rule): no run, the journal
    stays. ``on`` (5 s): the missed run starts and cuts the journal. ``restart``: the WA restarted on its data root keeps
    the run's time (last-compaction) and does not run again."""
    bench.start_cluster(nodes=STARTED)
    bench.cluster.post("/automatic/pause")
    bench.record("config", _config(bench, COMPACT_OFF))
    storage, _, _ = _build_journal(bench)
    before = _journal(bench, storage)
    bench.record("journal-before", before)
    _require(
        bench,
        "setup: the WA holds journal entries of the asteroid",
        before["entries"] > 0,
        json.dumps(before),
    )
    passed = (datetime.now(timezone.utc) - timedelta(minutes=2)).strftime("%H:%M")
    daily = {
        "voxel.compactAt": passed,
        "voxel.compactTimeZone": "UTC",
        "voxel.compactEverySeconds": "0",
        "voxel.compactRetrySeconds": "5",
    }

    mark = len(_log(bench, "wa-1"))
    bench.record(
        "config-off", _config(bench, {**daily, "voxel.compactCatchUpSeconds": "0"})
    )
    time.sleep(30)
    off_lines = _log(bench, "wa-1")[mark:]
    off_runs = [line for line in off_lines if "voxel_compact start=true" in line]
    off = _journal(bench, storage)
    bench.record(
        "off",
        {
            "runs": off_runs,
            "journal": off,
            "next": [line for line in off_lines if "voxel_compact next=" in line],
        },
    )
    bench.check(
        f"off: with no catch-up the run missed at {passed} UTC waits for the next day (no run in 30 s)",
        not off_runs and off["entries"] == before["entries"],
        json.dumps(off),
    )

    mark = len(_log(bench, "wa-1"))
    bench.record(
        "config-on", _config(bench, {**daily, "voxel.compactCatchUpSeconds": "5"})
    )

    def cut():
        rows = _try(
            lambda: _node(
                bench, "wa-1", f"/voxel-journal-entries?storage={storage}", timeout=60
            )
        )
        return rows is not None and len(rows) == 0

    started = time.time()
    emptied = bool(
        _try(
            lambda: wait_until(cut, 600, "the missed run cuts the journal", interval=3),
            False,
        )
    )
    on_lines = _log(bench, "wa-1")[mark:]
    runs = [
        _fields(match.group(1)) for line in on_lines if (match := DONE.search(line))
    ]
    bench.record(
        "on",
        {
            "emptiedS": round(time.time() - started, 1),
            "runs": runs,
            "next": [line for line in on_lines if "voxel_compact next=" in line],
        },
    )
    bench.check(
        "on: the missed run starts within seconds and cuts the asteroid's journal",
        emptied and bool(runs),
        json.dumps({"runs": runs, "tail": on_lines[-10:]})[:1500],
    )

    old = _log(bench, "wa-1")
    bench.cluster.restart_node("wa-1")
    bench.cluster.wait_ready(nodes=["wa-1"])
    time.sleep(45)
    # The restarted WA writes its log anew; were it appended, only the lines after the restart count.
    restart_lines = _log(bench, "wa-1")
    if restart_lines[: len(old)] == old:
        restart_lines = restart_lines[len(old) :]
    nexts = [line for line in restart_lines if "voxel_compact next=" in line]
    again = [line for line in restart_lines if "voxel_compact start=true" in line]
    bench.record("restart", {"next": nexts, "runs": again})
    age = _status(bench, "wa-1").get("lastCompactionAgeSeconds")
    bench.check(
        "the restarted WA remembers the last successful full sweep",
        isinstance(age, int) and age >= 0,
        str(age),
    )
    kept = bool(nexts) and all(
        "last=-" not in line
        and "next=" + datetime.now(timezone.utc).strftime("%Y-%m-%d") not in line
        for line in nexts
    )
    bench.check(
        "restart: the WA read the last run's time back (last= in its schedule line) and schedules the next day",
        kept,
        "\n".join(nexts),
    )
    bench.check(
        "restart: the WA did not run the compaction again after its restart",
        not again,
        "\n".join(again),
    )
    bench.exercised(
        entriesBefore=before["entries"],
        bytesBefore=before["retainedBytes"],
        missedAt=passed,
        runs=len(runs),
    )


def p2_vox_dedupe(bench) -> None:
    """Publish large boxes once and preserve intervening edits from another node."""
    from voxel_append_hold import AppendHold

    nodes = ["wa-1", "node-1", "node-2"]
    hold = AppendHold(bench)
    bench.start_cluster(nodes=nodes)
    bench.cluster.post("/automatic/pause")
    _config(bench, {**COMPACT_OFF, "voxelReset.enabled": "false"})
    storage = _node(
        bench,
        "wa-1",
        f"/voxel-test-spawn-asteroid?x={ORIGIN}&y={ORIGIN}&z={ORIGIN}&radius=100&seed=23",
        "POST",
    )["name"]
    large = _planet_query(storage, 24, 24, 24, 64)
    small = _planet_query(storage, 40, 40, 40, 4)
    wait_until(
        lambda: all(_planet_hash(bench, node, large) for node in nodes),
        90,
        "asteroid on all nodes",
    )

    def entries():
        return _node(bench, "wa-1", f"/voxel-journal-entries?storage={storage}")

    def drained():
        for node in nodes[1:]:
            status = _status(bench, node)
            if (
                not _outbox_clear(status)
                or status.get("dirtyRanges") != 0
                or status.get("liveSelfPending") != 0
            ):
                return False
        return True

    def converged(query, expected):
        return all(_planet_hash(bench, node, query) == expected for node in nodes)

    start = len(entries())
    original = _planet_write(bench, "node-1", large, 150, 1)["hash"]
    wait_until(
        lambda: drained() and converged(large, original),
        60,
        "first snapshot and settled read",
    )
    first = entries()[start:]
    bench.record("forced", first)
    bench.check("one 64³ write publishes one snapshot", len(first) == 1, str(first))

    # Hold the first append while node-2 starts an overlapping write. Both sleep
    # for the same interval. A duplicate waits in node-1's outbox behind the
    # original, so the WA receives it last and overwrites the foreign edit.
    delay = "/voxel-test-append-delay"
    held = _node(bench, "wa-1", delay + "?ms=2500", "POST")["held"]
    start += len(first)
    try:
        _planet_write(bench, "node-1", large, 180, 2)
        wait_until(
            lambda: hold.pending(storage) and hold.status()["held"] > held,
            10,
            "first append in flight",
            interval=0.1,
        )
        # Empty voxels read back with the null material (255).
        foreign = _planet_write(bench, "node-2", small, 0, 255)["hash"]
        expected = hashlib.sha256(bytes(64) + bytes([255]) * 64).hexdigest().upper()
        _require(
            bench,
            "the cut emptied all 64 voxels on the source",
            foreign == expected,
            foreign,
        )
        wait_until(
            lambda: _status(bench, "node-2").get("outboundQueued", 0) > 0,
            5,
            "node-2 persisted the cut",
            interval=0.05,
        )
        snapshot = hold.tails()
        _require(
            bench,
            "both intents overlap before the first append commits",
            storage in snapshot["pending"]
            and snapshot["tails"].get(storage) == first[-1]["sequence"],
            str(snapshot),
        )
        wait_until(
            lambda: hold.status()["held"] >= held + 2,
            10,
            "overlapping append in flight",
            interval=0.1,
        )
        wait_until(drained, 60, "all live writes acknowledged and replayed")
    finally:
        _node(bench, "wa-1", delay + "?ms=0", "POST")
    second = entries()[start:]
    bench.record("interleaved", second)
    tail = second[-1]["sequence"]
    wait_until(
        lambda: all(
            _status(bench, node).get("applied", {}).get(storage, 0) >= tail
            for node in nodes
        ),
        30,
        "both replicas and the WA applied the last write",
    )
    bench.check(
        "the large snapshot precedes the small foreign cut and is never repeated",
        len(second) == 2
        and second[0]["sequence"] + 1 == second[1]["sequence"]
        and second[0]["min"] == [23] * 3
        and second[0]["max"] == [88] * 3
        and second[1]["min"] == [39] * 3
        and second[1]["max"] == [44] * 3,
        str(second),
    )
    observed = {node: _planet_hash(bench, node, small) for node in nodes}
    bench.record("foreign-cut", {"expected": foreign, "actual": observed})
    _require(
        bench,
        "all replicas retain the foreign cut",
        foreign and set(observed.values()) == {foreign},
        f"expected {foreign}, got {observed}",
    )
    expected = _planet_hash(bench, "wa-1", large)
    _require(
        bench, "the entire edited box agrees", expected and converged(large, expected)
    )
    bench.cluster.restart_node("node-2", fresh=True)
    bench.cluster.wait_ready(nodes=["node-2"], serving=True)
    _require(
        bench,
        "a fresh node retains both edits",
        converged(large, expected) and converged(small, foreign),
    )
    bench.exercised(first=len(first), interleaved=len(second), hash=expected)


def p2_vox_regenerate(bench):
    """Regenerate an asteroid after the WA has compacted and truncated all of its edits."""
    from bench_t0367 import check

    check(bench, compact=True)


SCENARIOS_VOXEL_COMPACT = {
    "P2-VOX-REGENERATE": (
        p2_vox_regenerate,
        "Reinstall the catalogued base when a mined asteroid regenerates",
        "2",
    ),
    "P2-VOX-DEDUPE": (
        p2_vox_dedupe,
        "A forced range publishes once and a later overlapping cut survives",
        "2",
    ),
    "P2-VOX-COMPACT-SIZE": (
        p2_vox_compact_size,
        "A missing watermark blocks a size cut until the writer reports and the WA retries",
        "2",
    ),
    "P2-VOX-COMPACT": (
        p2_vox_compact,
        "SE-1893: the scheduled compaction waits for a replaying node, cuts the journal and a fresh node starts from the base",
        "2",
    ),
    "P2-VOX-COMPACT-BUSY": (
        p2_vox_compact_busy,
        "SE-2728: the WA compacts a planet by size while a node keeps "
        "editing it, and the Registry accepts every base",
        "2",
    ),
    "P2-VOX-COMPACT-PLANET": (
        p2_vox_compact_planet,
        "SE-1893: the WA compacts an edited EarthLike and a fresh node loads the planet from the base",
        "2",
    ),
    "P2-VOX-COMPACT-CATCHUP": (
        p2_vox_compact_catchup,
        "SE-2726: a daily compaction the WA missed starts once it is "
        "back, and a restart keeps the last run's time",
        "2",
    ),
    "P2-VOX-SUPERSEDE": (
        p2_vox_supersede,
        "A fresh replica skips covered ranges and preserves partial overlaps",
        "2",
    ),
    "P2-VOX-RESET-SUPERSEDE": (
        p2_vox_reset_supersede,
        "SE-1893: a voxel reset turns the entries it overwrites into stubs; a fresh node replays to the reset content",
        "2",
    ),
}
