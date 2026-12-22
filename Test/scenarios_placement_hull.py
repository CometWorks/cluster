"""SE-2906 / SE-3027: a block placement check with an armor hull that has no vertices.

``P2-PLACEMENT-HULL`` - live nodes died with SIGSEGV in Havok (``Havok.dll+0x50a7c4``, a null read) when the
placement check of an armor block queried Havok with a convex hull that came back without vertices. The check
builds that hull with the static ``MyCubeBlockCollector.AddConvexShape``; ``EmptyPlacementHullPatch`` builds it again,
or tests a box of the block's cell, when the hull is empty.

One node, two static stations of large armor cubes: one axis-aligned, one turned about all three axes. The test
plugin swaps the next one or two hulls of ``AddConvexShape`` for a crash-like empty one (no vertices, null vertex
pointer, -inf half extents) before the fix looks at them, then checks an armor block's placement in three cells:
beside the station, in the cell of one of its blocks, and inside a 200 m spherical safe zone.

Fix on (default): every check catches the empty hull once, runs with the block's own hull (one empty) or a box (two
empty), gives the same answer as the check without injection, leaves every reference count right and logs the
``SE-2906: placement hull`` line. Fix off (``CLUSTER_EMPTY_HULL_FIX=0`` in the bench's environment, which the nodes
inherit): the axis-aligned checks keep the empty hull and find nothing (Havok's query AABB is NaN), and the first
tilted check kills the node; its crash report puts the faulting instruction at ``Havok.dll+0x50a7c4``, the live
cores' address. That run passes when the node dies there.

Before any injection, both stations get the same sweep of placement checks without an injected hull, recorded in
``10-answers-*.json``: comparing those files of a fix-on and a fix-off run shows whether the fix changes an answer.
"""

from __future__ import annotations

import json
import os
import time

from cluster import ClusterError
from scenarios_blocks import ORIGIN
from scenarios_wa_ops import _require

NODE = "node-1"
#: The live cores' faulting instruction, from the file mapping base of Havok.dll.
CRASH_OFFSET = 0x50A7C4
CELLS = (("beside", 0, 0), ("inside", 1, 0), ("in a zone", 0, 200))


def _fix_off() -> bool:
    return os.environ.get("CLUSTER_EMPTY_HULL_FIX") == "0"


def _test(
    bench, grid: int, empty: int, overlap: int, zone: int, bounds: str = "inf"
) -> dict:
    return bench.cluster.node(
        NODE,
        f"/placement-hull-test?grid={grid}&empty={empty}&overlap={overlap}&zone={zone}&bounds={bounds}",
        "POST",
    )


def _crash_report(bench, timeout: float = 300) -> dict | None:
    """The node's .NET crash report (DOTNET_EnableCrashReport), once createdump has written it."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        reports = sorted(bench.run_root.glob(f"dumps/{NODE}.*.crashreport.json"))
        if reports:
            try:
                return json.loads(reports[-1].read_text())
            except (OSError, ValueError):
                pass  # still being written
        time.sleep(2)
    return None


def _crash_frame(report: dict) -> dict | None:
    """The first frame of the crashed thread."""
    for thread in (report.get("payload") or {}).get("threads") or []:
        if str(thread.get("crashed")).lower() == "true":
            frames = thread.get("stack_frames") or []
            return frames[0] if frames else None
    return None


def _check_answers(bench, name: str, answers: dict) -> None:
    bench.record(f"10-answers-{name}", answers)
    bench.check(
        f"{name} station: {answers['checks']} placement checks without an injected hull, no empty hull seen",
        answers["checks"] > 0 and answers["seen"] == 0,
        f"{answers['free']} free",
    )


def _check_fixed(bench, label: str, result: dict, empty: int, overlap: int) -> None:
    outcome = "rebuilt" if empty == 1 else "boxed"
    detail = json.dumps(result)[:900]
    if overlap:
        bench.check(
            f"{label}: Havok's query with the block's own hull returns a body, so the narrowphase runs there",
            result["controlHits"] > 0,
            detail,
        )
    bench.check(
        f"{label}: caught once and {outcome}",
        result["seen"] == 1 and result[outcome] == 1 and result["injected"] == empty,
        detail,
    )
    bench.check(
        f"{label}: the check runs with "
        + ("the block's hull" if empty == 1 else "a box"),
        [shape["type"] for shape in result["shapes"]]
        == (
            [shape["type"] for shape in result["controlShapes"]]
            if empty == 1
            else ["Box"]
        )
        and all(shape["vertices"] != 0 for shape in result["shapes"]),
        detail,
    )
    bench.check(
        f"{label}: the same answer as without an empty hull",
        result["free"] == result["control"],
        detail,
    )
    bench.check(
        f"{label}: every shape handed on holds its creator's reference alone, each empty hull lost its creator's "
        "reference once",
        all(shape["references"] == 1 for shape in result["shapes"])
        and result["injectedReferences"] == [1] * empty,
        detail,
    )
    bench.check(
        f"{label}: the log line names the block",
        "SE-2906: placement hull" in (result["line"] or "")
        and result["block"] in (result["line"] or ""),
        detail,
    )


def p2_placement_hull(bench) -> None:
    """SE-3027: an injected empty armor hull on a tilted grid kills the node without the fix and is replaced with it."""
    off = _fix_off()
    bench.start_cluster(nodes=["wa-1", NODE])
    bench.exercised(fix="off" if off else "on")
    havok = bench.cluster.node(NODE, "/placement-hull-havok")
    bench.record("00-havok", havok)
    _require(
        bench,
        f"SETUP: {NODE} has the fix {'off' if off else 'on'}",
        havok["fix"] is not off,
        json.dumps(havok),
    )
    x, y, z = ORIGIN
    aligned = bench.cluster.node(
        NODE, f"/placement-hull-spawn?x={x}&y={y}&z={z}", "POST"
    )["grid"]
    tilted = bench.cluster.node(
        NODE, f"/placement-hull-spawn?x={x - 120}&y={y + 400}&z={z}&tilt=1", "POST"
    )["grid"]
    for name, grid in (("aligned", aligned), ("tilted", tilted)):
        _check_answers(
            bench,
            name,
            bench.cluster.node(
                NODE, f"/placement-hull-answers?grid={grid}", timeout=120
            ),
        )

    # The axis-aligned station first: the -inf half extents give Havok a NaN query AABB, nothing is found, no crash.
    # Then, with the fix on only, the same station with an empty hull that has the cell's bounds (what Havok does
    # with that one unfixed is not known). Last the tilted station, which crashes the node when the fix is off.
    variants = [
        ("aligned", aligned, "inf"),
        ("valid bounds", aligned, "valid"),
        ("tilted", tilted, "inf"),
    ]
    for variant, grid, bounds in [v for v in variants if not (off and v[2] == "valid")]:
        for where, overlap, zone in CELLS:
            for empty in (1, 2):
                label = f"placement hull {variant} {where}, {empty} empty"
                key = (
                    f"20-{variant.replace(' ', '-')}-{where.replace(' ', '-')}-{empty}"
                )
                if off and variant == "tilted":
                    _crash_expected(
                        bench, label, key, grid, empty, overlap, zone, havok
                    )
                    return
                result = _test(bench, grid, empty, overlap, zone, bounds)
                bench.record(key, result)
                if off:
                    bench.check(
                        f"{label}: with the fix off the empty hull stays in the check and the node lives",
                        result["seen"] == 0
                        and result["injected"] == 1
                        and result["shapes"][-1]["vertices"] == 0,
                        json.dumps(result)[:900],
                    )
                    break  # the second empty hull is for the fix's second build, which never runs with the fix off
                _check_fixed(bench, label, result, empty, overlap)
    bench.check(
        f"{NODE} still answers after every check",
        bool(bench.cluster.node(NODE, "/placement-hull-havok")),
    )


def _crash_expected(
    bench,
    label: str,
    key: str,
    grid: int,
    empty: int,
    overlap: int,
    zone: int,
    havok: dict,
) -> None:
    error = None
    try:
        bench.record(key, _test(bench, grid, empty, overlap, zone))
    except (
        ClusterError,
        OSError,
    ) as e:  # the node dies with the request open: reset, or no answer
        error = f"{type(e).__name__}: {e}"[:300]
    bench.check(
        f"{label}: with the fix off the check never answers",
        error is not None,
        error or "it answered",
    )
    report = _crash_report(bench)
    bench.check(f"{NODE} died and left a crash report", report is not None)
    if report is None:
        return
    bench.record("30-crash-report", report)
    frame = _crash_frame(report) or {}
    base = int(havok["havokBase"], 16) if havok.get("havokBase") else None
    address = frame.get("native_address") or frame.get("ip")
    offset = int(str(address), 16) - base if base is not None and address else None
    found = {
        "frame": frame,
        "havokBase": havok.get("havokBase"),
        "offset": hex(offset) if offset is not None else None,
        "signal": (report.get("payload") or {}).get("signal"),
    }
    bench.record("31-crash-offset", found)
    bench.check(
        f"{NODE} crashed at Havok.dll+{CRASH_OFFSET:#x}, the live cores' instruction",
        offset == CRASH_OFFSET,
        json.dumps(found)[:600],
    )


SCENARIOS_PLACEMENT_HULL = {
    "P2-PLACEMENT-HULL": (
        p2_placement_hull,
        "SE-3027 an empty armor hull in a placement check: crash on a tilted grid without the fix, replaced with it",
        "2",
    ),
}
