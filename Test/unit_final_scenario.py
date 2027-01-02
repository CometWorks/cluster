"""SE-2942 review findings 1 and 2: a clean stop's final unit saves keep what SE-2939's units hold (P2-UNIT-FINAL).

    python Test/unit_final_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, unit.lifecycle on. Five cases run on node-1, then the cluster stops cleanly
and starts again:

  loose    a station unit adopts a floating object and a bag. Only the unit's save carries them, so the stop's final
           save of the unit has to carry them too: after the restart both are back next to the station.
  regroup  a ship docks to a station and the unit pass merges the two units. The Registry takes the merge (the ship's
           row ends), and node-1 applies it unit.regroupHoldMs later; the stop begins in between. The final pass has
           to wait for the merge, or it saves the station's unit without the ship and the ship's grid is lost (its
           own final save is answered "ended"). The log shows the merge applied before the final state was taken,
           the station's unit resumes with both grids, and each grid is simulated once.

  moving   an unpowered grid coasts when the stop begins (T-0361). The final state is taken from a live body, so the
           grid comes back with its speed and direction, and flies on.
  delete   the last grid of a third unit disappears during the pending merge. Shutdown must end its row before restart.
  root     the root grid of a fourth unit, a rotor's base, disappears the same way while the rotor's top stays. The final
           pass has to save the top: before SE-2947 it saved nothing, the stop hung and the old save brought the base
           back.

Then a stop of its own (SE-3243), which ``--only late`` runs alone:

  late     a station unit goes to node-2 and back to node-1, and the stop begins as soon as node-1 simulates it again. The
           Registry hears that LATE_MS later, so node-1's final save of the unit comes before the flip is committed. The
           Registry has to refuse it and take it when it comes again. Before SE-3243 it took the save at the old epoch,
           refused node-1's Empty for good, and the stop ran into its limit (LATE_LIMIT seconds).

Then two cases with the unit pass held off (unit.lifecycleMs), and another stop and start (SE-2968):

  park     the base of a rotor goes and the unit is unloaded before the next unit pass. The parked state has to hold the
           rotor's top, which is there after the load; the base is not.
  split    a bar loses its middle block right before the stop, so the part split off is in no unit. The final pass has
           to give it one: after the restart both parts are there, each once and with their blocks.

The start after each stop must be Warm. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
import time
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_core import _lines, _move_unit
from unit_lifecycle_scenario import (
    CONFIG,
    N1,
    N2,
    Case,
    near,
    node,
    result,
    rows,
    state,
)

HOLD_MS = 45000
LATE_MS = 3000
LATE_LIMIT = 40
#: m/s of the coasting grid; the large grid limit is 100.
SPEED = 50.0


def present(bench, grid: int) -> list[str]:
    """The nodes that simulate the grid."""
    found = []
    for name in (N1, N2):
        try:
            entry = state(bench, [grid], name)[grid]
        except (
            Exception
        ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
            continue
        if entry.get("exists"):
            found.append(name)
    return found


def motion(bench, grid: int) -> dict | None:
    """The simulated grid as its physics reports it, from the node that holds it; None while no node does."""
    for name in present(bench, grid):
        try:
            row = node(bench, name, f"/fast-test-velocity?entity={grid}")
        except (
            Exception
        ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
            continue
        if row.get("found") and row.get("physicsEnabled"):
            return row
    return None


def along(start: dict, end: dict, direction: list) -> float:
    """Meters covered from start to end along direction."""
    return sum(
        (e - s) * d for s, e, d in zip(start["position"], end["position"], direction)
    ) / math.hypot(*direction)


def run(bench) -> None:
    bench.start_cluster()
    # No grid counts as at rest, so the ship joins the station by its connector only, not by resting next to it
    # (SE-2939's rest join), and the merge happens when the rig docks it.
    bench.record(
        "config",
        bench.cluster.handover_config(
            {**CONFIG, "unit.restSpeedCms": "0", "unit.looseMps": "0"}
        ),
    )

    # loose: a unit with adopted loose entities
    loose_case = Case(bench, "loose", 1)
    token = node(
        bench, N1, f"/lifecycle-test-build?{loose_case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = loose_case.units_of([grid])[grid]
    cooldown = f"/block-test-combat?grid={grid}&cooldown=600"
    hit = node(bench, N1, cooldown + "&damage=true", "POST")
    loose_case.check(
        "the hit starts a combat cooldown", hit["remainingMs"] > 0, json.dumps(hit)
    )
    node(bench, N1, f"/test-spawn-floating?{loose_case.point(dx=6)}", "POST")
    bag = node(bench, N1, f"/bag-test-spawn?{loose_case.point(dy=6)}&count=1", "POST")[
        "bags"
    ][0]

    def adopted():
        found = [
            e
            for e in near(bench, loose_case.at, 40)
            if e["type"] in ("MyFloatingObject", "MyInventoryBagEntity")
        ]
        kinds = {e["type"] for e in found if e["adoptedBy"] == unit}
        return found if kinds == {"MyFloatingObject", "MyInventoryBagEntity"} else None

    loose = wait_until(adopted, 30, "the unit adopts the floating object and the bag")
    ids = {e["id"] for e in loose}
    loose_case.record("adopted", loose)
    loose_case.check(
        "the floating object and the bag are adopted",
        bag in ids and len(ids) >= 2,
        json.dumps(loose)[:300],
    )

    # moving: one write of velocity, nothing re-applies it
    moving_case = Case(bench, "moving", 20)
    mover = node(
        bench,
        N1,
        f"/trash-test-spawn?{moving_case.point()}&static=false&blocks=27",
        "POST",
    )["grid"]
    moving_case.units_of([mover])
    push = f"/fast-test-velocity?entity={mover}&vx={SPEED}&vy=0&vz=0&wx=0&wy=0&wz=0"

    # regroup: a merge the Registry took and node-1 has not applied yet when the stop begins
    merge_case = Case(bench, "regroup", 2)
    pair = node(bench, N1, f"/lifecycle-test-pair?{merge_case.point()}", "POST")
    station, ship = pair["station"], pair["ship"]
    units = merge_case.units_of([station, ship])
    merge_case.check(
        "station and ship start as two units",
        units[station] == station and units[ship] == ship,
        json.dumps(units),
    )
    delete_case = Case(bench, "delete", 3)
    token = node(
        bench, N1, f"/lifecycle-test-build?{delete_case.point()}&static=true", "POST"
    )["token"]
    (wreck,) = result(bench, token)
    wreck_unit = delete_case.units_of([wreck])[wreck]
    query = urllib.parse.urlencode(
        {"entityId": wreck, "name": state(bench, [wreck])[wreck]["name"]}
    )
    root_case = Case(bench, "root", 4)
    token = node(
        bench, N1, f"/lifecycle-test-build?{root_case.point()}&static=true", "POST"
    )["token"]
    (root,) = result(bench, token)
    root_case.units_of([root])
    welded = node(bench, N1, f"/lifecycle-test-weld?grid={root}", "POST")
    survivor = welded["top"] or next(iter(welded["added"]))
    joined = root_case.units_of([root, survivor])
    root_case.check(
        "the rotor's base and top are one unit, the base its root",
        joined == {root: root, survivor: root},
        json.dumps(joined),
    )

    bench.cluster.handover_config({"unit.regroupHoldMs": str(HOLD_MS)})
    time.sleep(3)
    keeper, other = min(station, ship), max(station, ship)

    def committed():
        node(
            bench,
            N1,
            f"/lifecycle-test-connect?connector={pair['shipConnector']}",
            "POST",
        )
        return other not in rows(bench) or None

    wait_until(committed, 60, "the Registry takes the merge")
    pending = (
        node(bench, N1, "/unit-flips").get("lifecycle", {}).get("regrouping") or []
    )
    merge_case.check(
        "node-1 has not applied the merge when the stop begins",
        bool(set(pending) & {station, ship}),
        json.dumps(pending),
    )

    # The pending merge blocks the regular pass from ending this unit before the stop.
    deleted = node(bench, N1, f"/grid-delete?{query}", "POST")
    delete_case.check(
        "the last grid is gone while its row is still owned",
        deleted.get("deleted") is True and wreck_unit in rows(bench),
        json.dumps(deleted),
    )
    closed = node(bench, N1, f"/lifecycle-test-close?grid={root}", "POST")
    left = state(bench, [root, survivor])
    root_case.check(
        "the root is gone, the other grid is still here under the root's unit",
        not left[root]["exists"]
        and left[survivor]["exists"]
        and left[survivor]["unit"] == root,
        json.dumps({"closed": closed, "left": left}),
    )
    bench.cluster.handover_config({"unit.regroupHoldMs": "0"})
    node(bench, N1, push, "POST")
    time.sleep(1)
    first = motion(bench, mover)
    time.sleep(3)
    before = motion(bench, mover)
    moving_case.record("before", [first, before])
    moving_case.check(
        "the grid coasts when the stop begins",
        bool(first and before)
        and abs(before["speed"] - SPEED) <= 0.05 * SPEED
        and along(first, before, before["linear"]) >= SPEED,
        json.dumps([first, before])[:500],
    )
    began = time.time()
    stopped = bench.cluster.stop(grace=240)
    took = time.time() - began
    bench.check(
        "the cluster stops cleanly, long before its 240 s limit",
        stopped and took < 120,
        f"graceful stop in {took:.0f} s",
    )
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    last = lifecycle.get("LastShutdown") or {}
    bench.record("lifecycle", lifecycle)
    bench.check(
        "the start after the stop is Warm",
        lifecycle.get("Startup") == 0,
        f"Startup {lifecycle.get('Startup')}, dirty {last.get('Dirty')}",
    )

    try:
        after = wait_until(
            lambda: motion(bench, mover), 180, "the coasting grid is back"
        )
        time.sleep(4)
        later = motion(bench, mover)
    except ClusterError:
        after = later = None
    moving_case.record("after", [after, later])
    if moving_case.check("the grid is simulated after the restart", after and later):
        cosine = sum(a * b for a, b in zip(after["linear"], before["linear"])) / max(
            after["speed"] * before["speed"], 1e-6
        )
        moving_case.check(
            "it kept its speed (within 10%) and direction",
            abs(after["speed"] - before["speed"]) <= 0.1 * before["speed"]
            and cosine >= 0.99,
            f"{before['speed']:.2f} -> {after['speed']:.2f} m/s, cosine {cosine:.4f}",
        )
        moving_case.check(
            "it flies on along that direction",
            along(before, after, before["linear"]) > 0
            and along(after, later, before["linear"]) >= 0.5 * SPEED * 4,
            json.dumps([x["position"] for x in (before, after, later)]),
        )

    delete_case.check(
        "the deleted unit and grid stay gone after restart",
        wreck_unit not in rows(bench) and not present(bench, wreck),
        str(wreck_unit),
    )

    # The unit pass gives the survivor a unit of its own after the load, and the deleted root's row ends.
    def rerooted():
        table = rows(bench)
        return (
            len(present(bench, survivor)) == 1
            and survivor in table
            and root not in table
        ) or None

    try:
        wait_until(rerooted, 180, "the survivor is a unit")
    except ClusterError:
        pass
    where = {"root": present(bench, root), "survivor": present(bench, survivor)}
    root_case.check(
        "after the restart the survivor is simulated once and the deleted root stays gone",
        len(where["survivor"]) == 1 and not where["root"],
        json.dumps(where),
    )
    table = rows(bench)
    root_case.check(
        "the survivor has a unit of its own and the root's row is gone",
        survivor in table and root not in table,
    )
    finals = {
        re.sub(r"^.*?(final state)", r"\1", line)
        for line in _lines(bench, N1, rf"final state of unit {root} taken")
    }
    root_case.check(
        "its final state was taken once", len(finals) == 1, json.dumps(sorted(finals))
    )

    def loose_back() -> dict[str, list[int]]:
        """The adopted entities each node holds near the unit."""
        found = {}
        for name in (N1, N2):
            try:
                found[name] = sorted(
                    ids & {e["id"] for e in near(bench, loose_case.at, 40, name)}
                )
            except (
                Exception
            ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
                found[name] = []
        return found

    try:
        wait_until(
            lambda: ids <= {i for held in loose_back().values() for i in held} or None,
            180,
            "the loose entities are back",
        )
    except ClusterError:
        pass
    back = loose_back()
    loose_case.record(
        "back", {"owner": (rows(bench).get(unit) or {}).get("Owner"), "nodes": back}
    )
    loose_case.check(
        "after the restart the floating object and the bag are back, once each",
        sorted(i for held in back.values() for i in held) == sorted(ids),
        json.dumps(back),
    )

    holder = next((name for name, found in back.items() if found), None)
    if holder:
        combat = node(bench, holder, cooldown, "POST")
        loose_case.check(
            "the combat cooldown survives the warm start",
            0 < combat["remainingMs"] <= hit["remainingMs"],
            json.dumps(combat),
        )

    # The merge is in the final save: node-1 applied it before it took the keeper's final state, took none of the
    # ended unit, and the keeper resumed with both grids. (After the load the unit pass may split the ship off again
    # until its connector locks; that is a new unit, not this stop's doing.)
    ordered = _lines(
        bench,
        N1,
        rf"unit pass: changed {keeper} ended {other}|final state of unit ({keeper}|{other}) taken",
    )
    merge_case.record("final-lines", ordered)
    applied = [n for n, line in enumerate(ordered) if "unit pass" in line]
    finals = [
        n
        for n, line in enumerate(ordered)
        if f"final state of unit {keeper} taken" in line
    ]
    merge_case.check(
        "node-1 applied the merge before it took the final state, and took none of the ended unit",
        bool(applied and finals)
        and applied[0] < finals[0]
        and not any(f"unit {other} taken" in x for x in ordered),
        json.dumps(ordered)[:400],
    )
    pattern = rf"unit {keeper} simulated here from .*2 of 2 grids:.*{other}"
    try:
        wait_until(
            lambda: any(_lines(bench, name, pattern) for name in (N1, N2)) or None,
            180,
            "the keeper resumes with both grids",
        )
    except ClusterError:
        pass
    merge_case.check(
        "after the restart the keeper's save holds the station and the ship",
        any(_lines(bench, name, pattern) for name in (N1, N2)),
    )
    try:
        wait_until(
            lambda: (present(bench, station) and present(bench, ship)) or None,
            180,
            "the station and the ship are simulated",
        )
    except ClusterError:
        pass
    where = {"station": present(bench, station), "ship": present(bench, ship)}
    merge_case.record("where", where)
    merge_case.check(
        "after the restart the station and the ship are each simulated once",
        len(where["station"]) == 1 and len(where["ship"]) == 1,
        json.dumps(where),
    )


def run_unplaced(bench) -> None:
    """The cases park and split: what changed since the last unit pass is saved all the same."""
    park_case = Case(bench, "park", 5)
    token = node(
        bench, N1, f"/lifecycle-test-build?{park_case.point()}&static=true", "POST"
    )["token"]
    (root,) = result(bench, token)
    park_case.units_of([root])
    welded = node(bench, N1, f"/lifecycle-test-weld?grid={root}", "POST")
    top = welded["top"] or next(iter(welded["added"]))
    park_case.units_of([root, top])
    split_case = Case(bench, "split", 6)
    bar = node(bench, N1, f"/lifecycle-test-bar?{split_case.point()}", "POST")
    split_case.units_of([bar["grid"]])
    bench.cluster.handover_config({"unit.lifecycleMs": "600000"})
    time.sleep(3)

    node(bench, N1, f"/lifecycle-test-close?grid={root}", "POST")
    left = state(bench, [root, top])
    park_case.check(
        "the root is gone and the top still counts in its unit",
        not left[root]["exists"] and left[top]["exists"] and left[top]["unit"] == root,
        json.dumps(left),
    )
    bench.cluster.post(f"/registry/units/unload?unit={root}")
    wait_until(lambda: rows(bench)[root]["Offline"], 120, "park: the unit is offline")
    park_case.check("no node has the top", not present(bench, top))
    bench.cluster.post(f"/registry/units/load?unit={root}&node={N1}")
    try:
        wait_until(lambda: present(bench, top) or None, 60, "park: the top is back")
    except ClusterError:
        pass
    where = {"root": present(bench, root), "top": present(bench, top)}
    park_case.check(
        "after the load the top is there once, the deleted root is not",
        len(where["top"]) == 1 and not where["root"],
        json.dumps(where),
    )

    def blocks(grid: int) -> int:
        return sum(
            node(bench, name, f"/shadow-test-state?grid={grid}")["blocks"]
            for name in present(bench, grid)
        )

    known = {e["id"] for e in near(bench, split_case.at, 100)}
    node(bench, N1, f"/test-remove-block?entity={bar['middle']}", "POST")
    (new,) = wait_until(
        lambda: [
            e["id"]
            for e in near(bench, split_case.at, 100)
            if e["type"] == "MyCubeGrid" and e["id"] not in known
        ],
        30,
        "split: the split-off grid appears",
    )
    parts = {grid: blocks(grid) for grid in (bar["grid"], new)}
    split_case.check(
        "the split-off part is in no unit when the stop begins",
        state(bench, [new])[new]["unit"] == 0 and new not in rows(bench),
        json.dumps(parts),
    )
    began = time.time()
    stopped = bench.cluster.stop(grace=240)
    took = time.time() - began
    bench.check(
        "the second stop is clean, long before its 240 s limit",
        stopped and took < 120,
        f"graceful stop in {took:.0f} s",
    )
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config({"unit.lifecycleMs": CONFIG["unit.lifecycleMs"]})
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.check(
        "the start after the second stop is Warm",
        lifecycle.get("Startup") == 0,
        f"Startup {lifecycle.get('Startup')}",
    )
    grids = (bar["grid"], new, top)
    try:
        wait_until(
            lambda: all(present(bench, grid) for grid in grids) or None,
            180,
            "the grids are back",
        )
    except ClusterError:
        pass
    where = {grid: present(bench, grid) for grid in grids}
    after = {grid: blocks(grid) for grid in parts}
    split_case.check(
        "after the restart both parts are there, once each",
        len(where[bar["grid"]]) == 1 and len(where[new]) == 1,
        json.dumps(where),
    )
    split_case.check(
        "with the blocks they had", after == parts, json.dumps([parts, after])
    )
    split_case.check("the split-off part has a unit", new in rows(bench))
    park_case.check(
        "the top is still there after the restart, the root is not",
        len(where[top]) == 1 and not present(bench, root),
        json.dumps(where),
    )


def run_late(bench) -> None:
    """The case late: a final save that comes before its flip is committed."""
    case = Case(bench, "late", 7)
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = case.units_of([grid])[grid]

    bench.cluster.handover_config({"unit.placement": "true"})  # for the pins
    _move_unit(bench, unit, N2)
    time.sleep(11)  # a unit stays 10 s before it moves again
    node(bench, N1, f"/started-report-hold?unit={unit}&ms={LATE_MS}", "POST")
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")
    wait_until(
        lambda: bench.node_units(N1).get(unit, {}).get("role") == "sim",
        60,
        "late: node-1 simulates the unit again",
        0.05,
    )
    row = rows(bench)[unit]
    case.check(
        "the stop begins before the flip back is committed",
        row["Owner"]["Node"] == N2,
        json.dumps({k: row.get(k) for k in ("Owner", "Epoch", "Previous", "Grant")}),
    )
    began = time.time()
    stopped = bench.cluster.stop(grace=LATE_LIMIT)
    took = time.time() - began
    lines = _lines(
        bench, N1, rf"unit {unit}\b.*(not committed yet|taken at epoch|saved \(stamp)"
    )
    # The node writes each line to two files; one of them names the thread.
    lines = [line for line in lines if " - Thread:" in line]
    print("LATE " + json.dumps({"seconds": round(took, 1), "clean": stopped}))
    for line in lines[-12:]:
        print("LATE " + line[-300:], flush=True)
    early = [i for i, line in enumerate(lines) if "not committed yet" in line]
    case.check(
        "the final save before the commit is refused, and the save after it is kept",
        bool(early) and any("saved (stamp" in line for line in lines[early[-1] :]),
        f"{len(early)} refused",
    )
    case.check(
        f"the stop is clean, before its {LATE_LIMIT} s limit",
        bool(stopped),
        f"graceful stop in {took:.0f} s",
    )
    if not stopped:
        return
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)

    def holders() -> list[str]:
        return [
            name
            for name in (N1, N2)
            if bench.node_units(name).get(unit, {}).get("role") == "sim"
        ]

    try:
        # A node has the unit's role before it has built the grids.
        wait_until(
            lambda: holders() and present(bench, grid),
            120,
            "late: the unit is back with its grid",
        )
    except ClusterError:
        pass
    there = holders()
    case.check(
        "after the restart one node simulates the unit, with its grid",
        len(there) == 1 and there[0] in present(bench, grid),
        json.dumps(there),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--only", choices=("late",))
    only = parser.parse_args().only
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-final")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        if only != "late":
            run(bench)
        else:
            bench.start_cluster()
        bench.cluster.handover_config(CONFIG)
        run_late(bench)
        if only != "late":
            # last: a unit pass right after its restart, before the interval is short again, is the only one for 10 min
            bench.cluster.handover_config(CONFIG)
            run_unplaced(bench)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-FINAL",
        "SE-2942: a clean stop's final unit saves keep adopted loose entities and wait for a regroup",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
