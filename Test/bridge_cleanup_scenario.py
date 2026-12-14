"""SE-2484: under load, the node removes the abandoned, ownerless and NPC grids that hold a partition together.

    python Test/bridge_cleanup_scenario.py [GRID_BACKUPS_REPO]   (Test/'s virtualenv, host.env done)

WA + node-1, no client. Five probe grids far out, in a row: A and A2 150 m apart, a bridge grid 2.6 km on, then B and
B2. Gaps under the merge distance (3000 m) chain them into one partition, while A and B are 5.2 km apart. A and B spin,
so their physics share makes them the measured cores. The player's bridge ship is dynamic. A2, B2 and the ownerless
grids that later replace the ship are static. Once the five grids join, partition.oversizeMembers=3 puts the partition
over the member cap. The bridge grid is the cut at the 4000 m floor. The cap is off while grids join (SE-2389).
Short timers:
partition.bridgeSeconds=1, bridge.triggerSeconds=2, bridge.removeSeconds=1. The balancer's saturated-node shed
(SaturatedNodeLoad, SE-2388) is off: the cleanup acts on the node's own report, never through a balancer move.

Without GRID_BACKUPS_REPO no Grid Backups is loaded and bridge.needsBackup is off. With it (a CometWorks/grid-backups
checkout, built and loaded as in grid_backups_scenario.py, its own scans off) bridge.needsBackup is on, and every
removed grid must have a Manual backup of its own.
The bridge grid's owner changes between the steps:

1. The player ship stays by default. Only bridge.movePlayers allows a move, and turning it off withdraws the offer.
2. SPRT's, kept by npc.sweepKeepFactions and not in bridge.removeFactions: never cut, no bridge members;
3. SPRT in bridge.removeFactions (as OAB is), bridge.cleanup off: the cut is a removal, but nothing goes (the
   behavior without the feature); without Grid Backups, also bridge.cleanup on with bridge.needsBackup: nothing goes,
   "no Grid Backups copy";
4. bridge.cleanup on, a person 100 m from the bridge grid: not cut while they are there;
5. the person gone: the bridge grid goes, the BeforeBridgeRemove hook sees it before it closes, and the partition
   splits into A, A2 and B, B2;
6. An ownerless static grid, a connector pair and a gear-locked pair each bridge the gap in turn.
   The removal hook must see both grids in a locked pair together before either closes.
7. the node trigger alone: no member or load threshold, the node's sim speed held at 0.5 (save-test override): the
   partition gets a "node" bridge and another such grid goes.
8. Two static player bases flank a dynamic ship between two spinning cores. The cut and the BridgeMoves slot must
   both list only the ship.
9. Two powered player ships flank an armor and cargo wreck with no power blocks. The Hangar list includes only the wreck,
   ahead of the powered ship from the first chain.
10. Sleeping groups come first. A partial group or a moving child protects the entire ship.
11. The powered ship starts moving after publication. Hangar drops it and the next search cannot cut it.
Prints a pass/fail line per check and the timings.
"""

from __future__ import annotations

import json
import os
import sys
import time
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError
from scenarios_core import _lines, _partitions
from scenarios_wa_ops import _poll

GRID_BACKUPS = len(sys.argv) > 1
if GRID_BACKUPS:
    import grid_backups_scenario as backups_module  # reads the repo from sys.argv[1]

    # Only the bridge cleanup's own backups: no scans of their own
    backups_module.CONFIG.update(
        {
            "ScanIntervalSeconds": 3600,
            "BackupNobodyGrids": False,
            "BackupNpcGrids": False,
            "ClusterSettleSeconds": 0,
        }
    )

NODE = "node-1"
X = 620_000.0
LAYOUT = (("A", 0), ("A2", 150), ("bridge", 2600), ("B", 5200), ("B2", 5350))
QUIET = (
    8  # s a grid that must stay is watched: four removal passes, past the trigger time
)


def spawn(
    bench,
    x: float,
    owner: int | None,
    core: bool = False,
    *,
    static: bool = True,
    powered: bool = True,
) -> int:
    query = f"x={X + x}&y=0&z=0&blocks=8" + (
        "&static=false&spin=0.5" if core else f"&static={str(static).lower()}"
    )
    if owner is not None:
        query += f"&npc=true&owner={owner}"
        if not powered:
            query += "&cargoOwner=true"
    return int(bench.cluster.node(NODE, "/trash-test-spawn?" + query, "POST")["grid"])


def rows(bench) -> list[dict]:
    return _partitions(bench, NODE)


def row_with(bench, *grids: int) -> dict | None:
    for row in rows(bench):
        if set(grids) <= {m["id"] for m in row["members"]}:
            return row
    return None


def present(bench, grid: int) -> bool:
    return any(grid == m["id"] for row in rows(bench) for m in row["members"])


def slots(bench, grid: int) -> dict:
    return bench.cluster.node(NODE, f"/test-grid-cost?entities={grid}")


def check_backup(bench, what: str, *grids: int) -> None:
    if not GRID_BACKUPS:
        return

    # Grid Backups names the folder after the biggest grid. Either can win a tie.
    def blueprints():
        found = {}
        for grid in grids:
            for path in bench.cluster.config.root.rglob(f"*_{grid}/*.sbc"):
                try:
                    ids = ET.parse(path).findall(".//CubeGrids/CubeGrid/EntityId")
                except ET.ParseError:
                    return None  # The worker may still be writing.
                found[str(path)] = sorted(int(node.text) for node in ids)
        return found or None

    found = _poll(blueprints, 30, 1) or {}
    bench.record(f"backup-{grids[0]}", found)
    bench.check(
        f"{what}: one backup contains the complete group",
        list(found.values()) == [sorted(grids)],
        json.dumps(found),
    )


def run(bench) -> None:
    bench.start_cluster(nodes=[NODE, "wa-1"])
    # SE-2388's saturated-node shed off, as on live since 2026-12-07: the cleanup must not need it. Once SE-2504's
    # revert is in, the cost model has no such field and there is nothing to turn off.
    if "SaturatedNodeLoad" in bench.cluster.get("/balance/cost-model"):
        bench.cluster.post("/balance/cost-model?SaturatedNodeLoad=0")
    model = bench.cluster.get("/balance/cost-model")
    bench.record("cost-model", model)
    saturated = model.get("SaturatedNodeLoad", "none (reverted)")
    bench.check(
        "the balancer's saturated-node shed is off (SaturatedNodeLoad 0 or reverted)",
        saturated in (0, "none (reverted)"),
        json.dumps({"SaturatedNodeLoad": saturated}),
    )
    bench.record(
        "config-setup",
        bench.cluster.handover_config(
            {
                "npc.sweepSeconds": "0",
                "offline.enabled": "false",
                "partition.oversizeMembers": "0",
                "partition.bridgeSeconds": "1",
                "bridge.cleanup": "false",
                "bridge.triggerSeconds": "2",
                "bridge.removeSeconds": "1",
                "bridge.needsBackup": "true" if GRID_BACKUPS else "false",
                "bridge.removeFactions": "NONE",
                "npc.sweepKeepFactions": "SPRT",
            }
        ),
    )
    bench.cluster.node(NODE, "/test-bridge-hook", "POST")
    player = bench.cluster.node(
        NODE,
        "/bot-ship-test-identity?name=se2484-player&steamId=76561199500024840",
        "POST",
    )
    sprt = bench.cluster.node(NODE, "/faction-test-status?tag=SPRT")["founderId"]
    bench.record("owners", {"player": player, "sprt": sprt})
    grids = {
        name: spawn(
            bench,
            x,
            player["identityId"] if name == "bridge" else None,
            core=name in ("A", "B"),
            static=name != "bridge",
        )
        for name, x in LAYOUT
    }
    bench.record("grids", grids)
    bridge = grids["bridge"]

    def owner(identity: int) -> None:
        bench.cluster.node(
            NODE, f"/bot-ship-test-owner?grid={bridge}&owner={identity}", "POST"
        )

    row = _poll(lambda: row_with(bench, *grids.values()), 90, 2)
    bench.check("the five grids are one partition", row is not None, json.dumps(grids))
    if row is None:
        raise ClusterError("the grids never formed one partition")
    cap = {"partition.oversizeMembers": "3"}
    bench.record("config-cap", bench.cluster.handover_config(cap))

    ids = {grid: name for name, grid in grids.items()}
    costs = _poll(
        lambda: (lambda c: c if {"A", "B"} <= set(c) else None)(
            {
                ids.get(x["id"]): x["us"]
                for x in (row_with(bench, *grids.values()) or {}).get("cost") or []
            }
        ),
        60,
        2,
    )
    bench.record("costs", costs)
    bench.check(
        "A and B (spinning) are the costliest members",
        costs is not None,
        json.dumps(costs),
    )

    def bridge_row(predicate):
        def probe():
            found = (row_with(bench, *grids.values()) or {}).get("bridge")
            return found if found and predicate(found) else None

        return probe

    # 1. A player's bridge: a move, never removed.
    bench.record("config-1", bench.cluster.handover_config({"bridge.cleanup": "true"}))
    default = _poll(bridge_row(lambda b: b.get("overloadedS", 0) >= 3), 15, 0.5) or {}
    bench.check(
        "player grids stay out of cuts and Hangar by default",
        default.get("members") == [] and not slots(bench, bridge)["moves"],
        json.dumps(default),
    )
    bench.cluster.handover_config({"bridge.movePlayers": "true"})
    found = (
        _poll(
            bridge_row(
                lambda b: b.get("move") == [bridge] and b.get("overloadedS", 0) >= 3
            ),
            30,
            1,
        )
        or {}
    )
    bench.record("bridge-player", found)
    bench.check(
        "player: the bridge grid is the cut, as a move",
        found.get("members") == [bridge]
        and found.get("move") == [bridge]
        and found.get("reason") == "members",
        json.dumps(found),
    )
    moved = _poll(lambda: slots(bench, bridge).get("moves") == [bridge] or None, 10, 1)
    bench.check(
        "player: the BridgeMoves slot lists it",
        moved is True,
        json.dumps(slots(bench, bridge)),
    )
    time.sleep(QUIET)
    bench.check("player: the bridge grid is not removed", present(bench, bridge))

    bench.cluster.handover_config({"bridge.movePlayers": "false"})
    bench.check("opt-out withdraws published ships", not slots(bench, bridge)["moves"])

    # 2. SPRT, kept: never cut.
    owner(sprt)
    found = _poll(bridge_row(lambda b: b.get("members") == []), 30, 1) or {}
    bench.record("bridge-kept", found)
    bench.check(
        "kept faction: no cut (the bridge grid is never cut)",
        found.get("members") == [],
        json.dumps(found),
    )
    bench.check(
        "kept faction: the BridgeMoves slot is empty",
        _poll(lambda: slots(bench, bridge).get("moves") == [] or None, 10, 1) is True,
    )
    time.sleep(QUIET)
    bench.check("kept faction: the bridge grid is not removed", present(bench, bridge))

    # 3. SPRT removable (as OAB), cleanup off: the cut, no removal.
    bench.record(
        "config-3",
        bench.cluster.handover_config(
            {"bridge.removeFactions": "SPRT", "bridge.cleanup": "false"}
        ),
    )
    found = (
        _poll(
            bridge_row(lambda b: b.get("members") == [bridge] and b.get("move") == []),
            30,
            1,
        )
        or {}
    )
    bench.record("bridge-off", found)
    bench.check(
        "removable faction: the bridge grid is the cut, a removal",
        found.get("members") == [bridge],
        json.dumps(found),
    )
    started = time.monotonic()
    time.sleep(QUIET)
    whole = row_with(bench, *grids.values())
    bench.record(
        "off",
        {
            "seconds": round(time.monotonic() - started, 1),
            "members": len((whole or {}).get("members") or []),
        },
    )
    bench.check(
        f"cleanup off (no feature): after {QUIET} s the bridge grid is there and the partition whole",
        present(bench, bridge) and whole is not None and len(whole["members"]) == 5,
    )
    if not GRID_BACKUPS:
        # 3b. Cleanup on, a copy required, no Grid Backups loaded: kept.
        bench.record(
            "config-3b",
            bench.cluster.handover_config(
                {"bridge.cleanup": "true", "bridge.needsBackup": "true"}
            ),
        )
        time.sleep(QUIET)
        kept = _lines(
            bench, NODE, r"bridge cleanup kept bridge grid\(s\): .*no Grid Backups copy"
        )
        bench.check(
            f"no Grid Backups, bridge.needsBackup on: after {QUIET} s the bridge grid is there, kept for want of a copy",
            present(bench, bridge) and bool(kept),
            json.dumps(kept),
        )
        bench.record(
            "config-3c",
            bench.cluster.handover_config(
                {"bridge.cleanup": "false", "bridge.needsBackup": "false"}
            ),
        )

    # 4. Cleanup on, a person 100 m off the bridge grid: not cut.
    near = f"/bot-ship-test-person?key=se2484&steamId=76561199500024841&x={X + 2600}&y=100&z=0"
    bench.cluster.node(NODE, near, "POST")
    bench.record("config-4", bench.cluster.handover_config({"bridge.cleanup": "true"}))
    found = _poll(bridge_row(lambda b: b.get("members") == []), 30, 1) or {}
    bench.check(
        "person within 200 m: no cut", found.get("members") == [], json.dumps(found)
    )
    time.sleep(QUIET)
    bench.check(
        "person within 200 m: the bridge grid is not removed", present(bench, bridge)
    )

    # 5. The person gone: it goes, the hook sees it first, the partition splits.
    bench.cluster.node(
        NODE, "/bot-ship-test-person?key=se2484&steamId=76561199500024841", "POST"
    )
    started = time.monotonic()
    gone = _poll(lambda: not present(bench, bridge) or None, 60, 1)
    removed_after = round(time.monotonic() - started, 1)
    split = _poll(
        lambda: (lambda a, b: (a, b) if a and b and a["id"] != b["id"] else None)(
            row_with(bench, grids["A"], grids["A2"]),
            row_with(bench, grids["B"], grids["B2"]),
        ),
        60,
        1,
    )
    split_after = round(time.monotonic() - started, 1)
    calls = bench.cluster.node(NODE, "/test-bridge-hook")["calls"]
    lines = _lines(bench, NODE, r"bridge cleanup removed grid")
    bench.record(
        "removal",
        {
            "seconds": removed_after,
            "splitSeconds": split_after,
            "calls": calls,
            "lines": lines,
        },
    )
    print(
        f"[removal] removed after {removed_after} s, split after {split_after} s, calls {json.dumps(calls)}",
        flush=True,
    )
    bench.check(f"removable: the bridge grid goes ({removed_after} s)", gone is True)
    check_backup(bench, "removable", bridge)
    bench.check(
        "the BeforeBridgeRemove hook got its id while it was still there",
        any(c["ids"] == [bridge] and c["present"] == [True] for c in calls),
        json.dumps(calls),
    )
    bench.check(
        "one log line, kind keep (a kept faction's grid in bridge.removeFactions), reason members",
        len(lines) == 1
        and f"grid {bridge} " in lines[0]
        and "kind keep" in lines[0]
        and "(members," in lines[0]
        and ("backup yes" in lines[0] if GRID_BACKUPS else True),
        json.dumps(lines),
    )
    bench.check(
        f"the partition splits into A, A2 and B, B2 ({split_after} s)",
        split is not None
        and len(split[0]["members"]) == 2
        and len(split[1]["members"]) == 2,
        json.dumps([[m["id"] for m in r["members"]] for r in split or []]),
    )

    # 6. An ownerless static grid in its place chains them again, and goes too.
    bench.cluster.handover_config({"partition.oversizeMembers": "0"})
    scrap = spawn(bench, 2600, None)
    joined = _poll(lambda: row_with(bench, grids["A"], grids["B"], scrap), 60, 1)
    bench.cluster.handover_config(cap)
    bench.check(
        "an ownerless grid in its place joins the partition again", joined is not None
    )
    started = time.monotonic()
    gone = _poll(lambda: not present(bench, scrap) or None, 60, 1)
    took = round(time.monotonic() - started, 1)
    lines = _lines(bench, NODE, rf"bridge cleanup removed grid {scrap} ")
    bench.record("scrap", {"grid": scrap, "seconds": took, "lines": lines})
    bench.check(
        f"ownerless: it goes ({took} s), kind unowned",
        gone is True and len(lines) == 1 and "kind unowned" in lines[0],
        json.dumps(lines),
    )
    check_backup(bench, "ownerless", scrap)
    bench.check(
        "A, A2, B and B2 are all still there",
        all(present(bench, grids[n]) for n in ("A", "A2", "B", "B2")),
    )

    def link(parent, child, action):
        return bench.cluster.node(
            NODE,
            f"/test-bridge-group?parent={parent}&child={child}&action={action}",
            "POST",
        )

    def locked_pair(kind, x):
        spawned = bench.cluster.node(
            NODE, f"/rich-test-spawn?kind={kind}pair&x={X + x}&y=0&z=0", "POST"
        )
        pair = [grid["grid"] for grid in spawned["grids"]]
        action, field, expected = (
            ("connect", "status", "Connected")
            if kind == "connector"
            else ("gear-lock", "lockMode", "Locked")
        )

        def lock():
            return (
                bench.cluster.node(
                    NODE, f"/rich-test-act?grid={pair[0]}&action={action}", "POST"
                )[field]
                == expected
            )

        if not _poll(lock, 15, 0.5):
            raise ClusterError(f"{kind} pair {pair} never reached {expected}")
        return pair

    for action, logical in (("connector", 2), ("gear", 1)):
        bench.cluster.handover_config({"partition.oversizeMembers": "0"})
        pair = locked_pair(action, 2600)
        info = link(*pair, "inspect")
        bench.check(
            f"{action} lock allows complete cleanup and refuses Hangar",
            info["physical"] == 2
            and info["logical"] == logical
            and info["mechanical"] == 1
            and info["whole"]
            and not info["hangar"],
            json.dumps(info),
        )
        joined = _poll(lambda: row_with(bench, grids["A"], grids["B"], *pair), 30, 0.5)
        bench.cluster.handover_config(cap)
        removed = _poll(lambda: all(not present(bench, g) for g in pair), 15, 0.5)
        calls = bench.cluster.node(NODE, "/test-bridge-hook")["calls"]
        hits = [c for c in calls if set(pair).intersection(c["ids"])]
        bench.check(
            f"{action} lock goes in one removal with both grids present",
            bool(joined and removed)
            and len(hits) == 1
            and sorted(hits[0]["ids"]) == sorted(pair)
            and hits[0]["present"] == [True, True],
            json.dumps(calls),
        )
        check_backup(bench, action, *pair)

    # 7. The node trigger: no member or load trigger, the cut at 4000 m (the split distance here), and the node's sim
    # speed held at 0.5. Every partition of more than two members gets a "node" bridge, and the scrap in this one goes.
    bench.record(
        "config-7",
        bench.cluster.handover_config(
            {
                "partition.oversizeMembers": "0",
                "partition.bridgeLoadUs": "0",
                "partition.splitDistance": "4000",
            }
        ),
    )
    scrap = spawn(bench, 2600, None)
    joined = _poll(lambda: row_with(bench, grids["A"], grids["B"], scrap), 60, 1)
    time.sleep(QUIET)
    loads = [
        {"id": r["id"], "members": len(r["members"]), "simLoadUs": r.get("simLoadUs")}
        for r in rows(bench)
    ]
    bench.record("loads-7", loads)
    print(f"[node] partitions before the slowdown: {json.dumps(loads)}", flush=True)
    bench.check(
        "node trigger: the scrap joins them again and stays while the node is fast",
        joined is not None
        and present(bench, scrap)
        and (row_with(bench, scrap) or {}).get("bridge") is None,
        json.dumps((row_with(bench, scrap) or {}).get("bridge")),
    )
    bench.cluster.node(NODE, "/save-test?simRatio=0.5", "POST")
    started = time.monotonic()
    seen = {}

    def node_bridge_or_gone():
        bridge = (row_with(bench, grids["A"], grids["B"], scrap) or {}).get("bridge")
        if bridge and bridge.get("reason") == "node":
            seen.update(bridge)
        return not present(bench, scrap) or None

    gone = _poll(node_bridge_or_gone, 60, 0.5)
    found = seen
    node_took = round(time.monotonic() - started, 1)
    bench.cluster.node(NODE, "/save-test?simRatio=actual", "POST")
    lines = _lines(bench, NODE, rf"bridge cleanup removed grid {scrap} ")
    bench.record("node", {"bridge": found, "seconds": node_took, "lines": lines})
    bench.check(
        f"node sim speed 0.5: the scrap goes by the node trigger ({node_took} s)",
        gone is True and len(lines) == 1 and "(node," in lines[0],
        json.dumps([found, lines]),
    )
    bench.cluster.handover_config({"bridge.movePlayers": "true"})
    start = 40_000
    ship = check_chain(bench, player["identityId"], start, bases=True)
    wreck = check_chain(bench, player["identityId"], 80_000, bases=False)
    moves = slots(bench, wreck).get("moves")
    bench.check(
        "Hangar gets the unpowered wreck ahead of the lower-ID powered ship",
        moves == [wreck, ship],
        json.dumps(moves),
    )
    priority = bench.cluster.node(
        NODE, f"/test-bridge-group?parent={ship}&child={wreck}&action=priority", "POST"
    )
    bench.check(
        "sleeping ship precedes the awake but steady unpowered wreck",
        priority["moves"] == [ship, wreck],
        json.dumps(priority),
    )
    # Keep both members in the middle of the cut, clear of the two static bases.
    child = spawn(bench, start + 5200 + 50, player["identityId"], static=False)
    if not _poll(lambda: row_with(bench, ship, child), 30, 0.5):
        raise ClusterError("the child never joined the ship's partition")

    linked = link(ship, child, "logical")
    bench.check("a physical subset cannot be removed", not linked["whole"])
    bench.check(
        "vanilla trash leaves a logical child in place",
        linked["logical"] == 2 and linked["present"] and not linked["marked"],
        json.dumps(linked),
    )
    bench.check(
        "Hangar refuses a partial logical group",
        ship not in slots(bench, ship)["moves"],
    )
    attached = link(ship, child, "attach")

    def offered():
        return {ship, child}.intersection(slots(bench, ship)["moves"])

    listed = _poll(offered, 12, 0.5)
    bench.check(
        "a complete steady group gets exactly one offer",
        attached["hangar"] and len(listed or []) == 1,
        json.dumps({"group": attached, "offered": sorted(listed or [])}),
    )

    def velocity(v, w):
        bench.cluster.node(
            NODE, f"/fast-test-velocity?entity={child}&vx={v}&vy=0&vz=0&wx={w}", "POST"
        )

    velocity(0.05, 0.001)
    bench.check("a child below both thresholds is steady", bool(offered()))
    velocity(0, 0.01)
    bench.check("a child turning at 0.57 degrees/s protects the group", not offered())
    velocity(0.2, 0)
    bench.check("a child moving at 0.2 m/s protects the group", not offered())
    velocity(0, 0)
    link(ship, child, "detach")
    bench.check(
        "the original ship is offered again after a fresh search",
        bool(_poll(lambda: ship in slots(bench, ship)["moves"], 12, 0.5)),
    )
    # Hold the published list still so only a live check can spare a ship that just took off.
    bench.cluster.handover_config({"bridge.removeSeconds": "60"})
    bench.cluster.node(
        NODE, f"/fast-test-velocity?entity={ship}&vx=0&vy=50&vz=0", "POST"
    )
    moves = slots(bench, ship)["moves"]
    bench.check(
        "a moving ship leaves the Hangar list before the next pass",
        ship not in moves and wreck in moves,
        json.dumps(moves),
    )

    def protected():
        report = (row_with(bench, ship) or {}).get("bridge") or {}
        return (
            report
            if report.get("members") == [] and report.get("reason") == "members"
            else None
        )

    bench.check("the moving player ship cannot be cut", bool(_poll(protected, 6, 0.5)))
    outside = locked_pair("gear", 120_000)
    bench.check(
        "outside-world removal closes the whole physical group",
        link(*outside, "outside")["closed"],
    )
    bench.exercised(
        grids=grids,
        removedSeconds=removed_after,
        splitSeconds=split_after,
        scrapSeconds=took,
        nodeSeconds=node_took,
    )


def check_chain(bench, player_id: int, start: int, *, bases: bool) -> int:
    # From either spinning core, the nearest cut would take one of the flanking grids.
    bench.cluster.handover_config(
        {"bridge.nodeSimSpeed": "0", "partition.oversizeMembers": "0"}
    )
    chain = [
        spawn(bench, start, None, core=True),
        spawn(bench, start + 2600, player_id, static=bases),
        spawn(bench, start + 5200, player_id, static=False, powered=bases),
        spawn(bench, start + 7800, player_id, static=bases),
        spawn(bench, start + 10400, None, core=True),
    ]
    if not _poll(lambda: row_with(bench, *chain), 60, 1):
        raise ClusterError("the five grids never formed one partition")
    bench.cluster.handover_config({"partition.oversizeMembers": "3"})
    ship = chain[2]

    # The first cut can precede the cost samples for the spinning cores.
    # Wait for those cores and several publication passes before checking the cut.
    def settled():
        report = (row_with(bench, *chain) or {}).get("bridge") or {}
        if (
            report.get("reason") == "members"
            and report.get("overloadedS", 0) >= QUIET
            and set(report.get("cores", [])) == {chain[0], chain[-1]}
        ):
            return report

    report = _poll(settled, 30, 1) or {}
    moves = slots(bench, ship).get("moves")
    expected = "ship between two bases" if bases else "wreck between two powered ships"
    bench.check(
        f"the cut and BridgeMoves slot select only the {expected}",
        report.get("members") == [ship]
        and report.get("move") == [ship]
        and set(moves or []).intersection(chain) == {ship},
        json.dumps({"chain": chain, "bridge": report, "slot": moves}),
    )
    return ship


def main() -> int:
    if GRID_BACKUPS:
        backups_module.ROOT.mkdir(parents=True, exist_ok=True)
        backups_module.build()
        os.environ["CLUSTER_EXTRA_PLUGINS"] = str(
            backups_module.PLUGINS / "GridBackups"
        )
        os.environ["QUASAR_DATA_DIR"] = str(backups_module.QUASAR_DATA)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-bridge-cleanup")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-BRIDGE-CLEANUP",
        "SE-2484: under load, remove the abandoned, ownerless and NPC grids that hold a partition together",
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
