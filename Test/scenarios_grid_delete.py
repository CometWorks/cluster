"""#1334: the leftover-ship sweep removes unpiloted grids on their owning node, durably.

octahedron-1191, 2026-10-21: 191 'Ion Pilot-N' ships of recycled and killed fleet clients against 43-86 active
pilots, and 4 of 13 lane legs aborted corridor_blocked on one of them. The Remote plugin's close_grid is
client-local, so the fleet needed a server-side removal: POST /cluster/grid-delete on the node that owns the
grid, driven by Tools/leftover-ship-sweep.py.

One regular node + WA, no client. Five 27-block probes ('cluster-trash-probe-N') far out: A alone, D 100 m from
A (same partition), B and C alone, E alone. The sweep keeps A's number and deletes B, C and D; E is closed the
way trash, combat or a plugin closes a grid (the test plugin's /test-close-entity).

* ``P2-GRID-DELETE`` - refusals (wrong name, not here) change nothing; the dry run lists B, C, D; the sweep
  deletes exactly those; A stays. B's and C's partitions, emptied by the delete, get an empty Final and are
  reaped by the registry, so no recovery can load the grids back. So is E's partition, which a plain close
  emptied (SE-2039). Before SE-2039 it kept its row and its last save, which still held E, and the node's drain
  handed that to the next recovery: a grid stored in the Hangar came back in the world.
* ``P2-GRID-DELETE-SLOW-FRAME`` - SE-897: the game thread stalls right after the delete of a partition's only grid
  (/test-empty-release-stall), so heartbeats run on the member counts published before it. The partition is still
  released and reaped, not "left alone: it has members again" until the drain.
* ``P2-GRID-DELETE-WAKE`` - SE-1317, found removing abandoned trader ships on octahedron-test (2026-11-09). (a) Three
  grids of one partition deleted in a row: before the fix each answer said "not emptied" (the member set still held
  the grids closed a moment before), no empty Final was queued and the partition's older save brought all three back.
  (b) A lone grid and a pair, each in an offline partition: a wake is a recovery load, whose 300 s trash grace outlived
  the woken partition, and grid-delete refused them as "arrived recently (import grace)" on every wake. Now refused
  only for ``gridDelete.linkSettleSeconds`` (3 s here); both partitions are emptied and reaped, and a second wake
  brings nothing back.
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import time
import urllib.parse
from pathlib import Path

from cluster import ClusterError, wait_until
from scenarios import _all_partitions
from scenarios_core import _lines, _partitions

NODE = "node-1"
STARTED = [NODE, "wa-1"]
FAR = 600_000.0
SWEEP = Path(__file__).resolve().parent.parent / "Tools" / "leftover-ship-sweep.py"
REAP_TIMEOUT = 120


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:500]):
        raise ClusterError(f"{label}: {detail[:500]}")


def _members(bench) -> dict[int, int]:
    """grid id -> the node-1 partition holding it."""
    return {m["id"]: int(row["id"]) for row in _partitions(bench, NODE) for m in row.get("members") or []}


def _rows(bench) -> dict[int, dict]:
    """Every registry partition row, owned or not."""
    return {int(row["Partition"]): row for row in bench.cluster.get("/registry/partitions")}


def _newest_entities(bench, partition: int):
    saves = bench.cluster.get(f"/registry/saves?partition={partition}") or []
    newest = max(saves, key=lambda row: (row["SaveId"]["Generation"], row["SaveId"]["Sequence"]), default=None)
    return None if newest is None else newest.get("Entities")


def _sweep(bench, *args: str) -> dict:
    control = next(node.control for node in bench.cluster.config.nodes if node.node_id == NODE)
    control = re.sub(r"^https?://", "", control).rstrip("/")
    run = subprocess.run([sys.executable, str(SWEEP), "--controls", control, *args],
                         capture_output=True, text=True, timeout=120)
    bench.record(f"sweep{'-delete' if '--delete' in args else ''}.txt", run.stdout + run.stderr)
    _require(bench, f"the sweep ran ({' '.join(args)})", run.returncode == 0, run.stderr[-400:])
    return json.loads(run.stdout.strip().splitlines()[-1])


def _capture(bench, partition: int) -> None:
    """Ask for a catalogued save. /save-capture answers 409 while a periodic save is in flight."""

    def queued():
        try:
            bench.cluster.node(NODE, f"/save-capture?partition={partition}", "POST")
            return True
        except ClusterError:
            return None

    wait_until(queued, 60, f"a save of partition {partition} queued")


def p2_grid_delete(bench) -> None:
    bench.start_cluster(nodes=STARTED)
    spawned = {}
    for key, x in (("A", FAR), ("D", FAR + 100), ("B", FAR + 40_000), ("C", FAR + 80_000), ("E", FAR + 120_000)):
        spawned[key] = bench.cluster.node(NODE, f"/trash-test-spawn?x={x}&y=0&z=0&static=false&blocks=27", "POST")
    grids = {key: int(probe["grid"]) for key, probe in spawned.items()}
    names = {key: probe["name"] for key, probe in spawned.items()}
    bench.record("probes", spawned)
    try:
        homes = wait_until(lambda: (lambda m: {k: m[g] for k, g in grids.items()} if all(g in m for g in grids.values())
                                    and all(_all_partitions(bench).get(m[g]) == NODE for g in grids.values()) else None)(
            _members(bench)), 120, "every probe in a partition node-1 owns")
    except ClusterError:
        homes = None
    _require(bench, "setup: every probe is in a partition node-1 owns", homes, json.dumps(_members(bench))[:300])
    _require(bench, "setup: A and D share a partition; B, C and E are alone",
             homes["A"] == homes["D"] and len({homes[k] for k in "ABCE"}) == 4, json.dumps(homes))
    # A catalogued save that holds each probe: the newest save an emptied partition is left with.
    for key in "ABCE":
        _capture(bench, homes[key])
    try:
        wait_until(lambda: all((_newest_entities(bench, homes[k]) or 0) >= 1 for k in "ABCE"), 90, "a save of each probe")
        saved = True
    except ClusterError:
        saved = False
    _require(bench, "setup: each probe's partition has a catalogued save holding it", saved,
             json.dumps({k: _newest_entities(bench, homes[k]) for k in "ABCE"}))

    # Refusals change nothing.
    wrong = bench.cluster.node(NODE, f"/grid-delete?{urllib.parse.urlencode({'entityId': grids['A'], 'name': 'Ion Pilot-999'})}", "POST")
    absent = bench.cluster.node(NODE, f"/grid-delete?{urllib.parse.urlencode({'entityId': 4242, 'name': 'x'})}", "POST")
    bench.record("refusals", {"wrong": wrong, "absent": absent})
    bench.check("a wrong name is refused", wrong.get("deleted") is False and wrong.get("reason") == "name does not match",
                json.dumps(wrong))
    bench.check("an entity not on the node is refused", absent.get("deleted") is False
                and absent.get("reason") == "not a grid on this node", json.dumps(absent))
    bench.check("after the refusals A is still there", grids["A"] in _members(bench))

    # The control: E closed as trash or combat closes a grid.
    bench.record("control-close", bench.cluster.node(NODE, f"/test-close-entity?entity={grids['E']}", "POST"))

    number = {key: int(re.search(r"(\d+)$", names[key]).group(1)) for key in names}
    pattern = ["--pattern", r"cluster-trash-probe-(\d+)", "--active", str(number["A"])]
    dry = _sweep(bench, *pattern)
    bench.check("the dry run lists B, C and D and keeps A", sorted(dry.get("names") or []) == sorted(names[k] for k in "BCD")
                and dry.get("active") == 1, json.dumps(dry))
    bench.check("the dry run deleted nothing", all(grids[k] in _members(bench) for k in "ABCD"))
    swept = _sweep(bench, "--delete", *pattern)
    bench.check("the sweep deleted B, C and D, nothing refused", swept.get("deleted") == 3 and not swept.get("refused"),
                json.dumps(swept))
    try:
        wait_until(lambda: not any(grids[k] in _members(bench) for k in "BCD"), 30, "B, C and D out of the census")
        gone = True
    except ClusterError:
        gone = False
    members = _members(bench)
    bench.check("B, C and D are gone from node-1, A stays", gone and grids["A"] in members, json.dumps(members)[:300])
    removed = {k: bool(_lines(bench, NODE, rf"grid-delete removed grid '{re.escape(names[k])}' with entity id '{grids[k]}'"))
               for k in "BCD"}
    bench.check("node-1 logged each removal", all(removed.values()), json.dumps(removed))
    queued = {k: bool(_lines(bench, NODE, rf"partition {homes[k]} generation \d+ is empty after an admin grid delete"))
              for k in "BC"}
    bench.check("the partitions B and C emptied queued their empty release", all(queued.values()), json.dumps(queued))

    # Durable: the registry reaps the emptied rows, so nothing can recover the old saves.
    try:
        wait_until(lambda: not ({homes["B"], homes["C"]} & _rows(bench).keys()), REAP_TIMEOUT, "B's and C's rows reaped")
        reaped = True
    except ClusterError:
        reaped = False
    rows = _rows(bench)
    bench.record("rows-after", {str(k): rows.get(homes[k]) for k in "ABCE"})
    bench.check("the registry reaped the partitions B and C emptied", reaped,
                json.dumps({k: rows.get(homes[k]) for k in "BC"})[:400])
    bench.check("A's partition is still node-1's", _all_partitions(bench).get(homes["A"]) == NODE)
    # SE-2039: E's partition, emptied by a plain close, is released and reaped the same way.
    try:
        wait_until(lambda: homes["E"] not in _rows(bench), REAP_TIMEOUT, "E's row reaped")
    except ClusterError:
        pass
    rows = _rows(bench)
    bench.check("the partition a plain close emptied queued its empty release",
                bool(_lines(bench, NODE, rf"partition {homes['E']} generation \d+ is empty after its last member was destroyed")))
    bench.check("the registry reaped the partition a plain close emptied", homes["E"] not in rows,
                json.dumps({"row": rows.get(homes["E"]), "entities": _newest_entities(bench, homes["E"])})[:400])
    bench.exercised(grids=grids, partitions=homes, swept=swept)


SETTLE_SECONDS = 3


def _offline_members(bench) -> dict[int, list[int]]:
    return {int(row["Partition"]): [int(x) for x in row.get("Members") or []]
            for row in bench.cluster.get("/registry/partitions/offline").get("Partitions", [])}


def _homes(bench, grids: dict[str, int]) -> dict[str, int] | None:
    try:
        return wait_until(lambda: (lambda m: {k: m[g] for k, g in grids.items()} if all(g in m for g in grids.values())
                                   and all(_all_partitions(bench).get(m[g]) == NODE for g in grids.values()) else None)(
            _members(bench)), 120, "every probe in a partition node-1 owns")
    except ClusterError:
        return None


def _gone_for_good(bench, label: str, grids: dict[str, int], partitions: set[int]) -> None:
    """The emptied partitions' rows are reaped and no offline save lists the deleted grids."""
    ids = set(grids.values())
    try:
        wait_until(lambda: not (partitions & _rows(bench).keys()), REAP_TIMEOUT, f"{label}: rows reaped")
        reaped = True
    except ClusterError:
        reaped = False
    rows = _rows(bench)
    offline = _offline_members(bench)
    saved = sorted(ids & {m for members in offline.values() for m in members})
    bench.record(f"{label}-after", {"rows": {str(p): rows.get(p) for p in partitions},
                                     "offline": {str(p): offline.get(p) for p in partitions}, "savedOffline": saved})
    bench.check(f"{label}: the registry reaped the emptied partitions {sorted(partitions)}", reaped,
                json.dumps({str(p): rows.get(p) for p in partitions})[:400])
    bench.check(f"{label}: no offline save holds a deleted grid", not saved, json.dumps(saved))
    # Wake every row that is left: a delete that did not reach the save comes back here.
    for partition in partitions & rows.keys():
        try:
            bench.record(f"{label}-rewake-{partition}", bench.cluster.post(
                f"/registry/partitions/offline/load?partition={partition}&node={NODE}&reason=se1317"))
        except ClusterError as error:
            bench.record(f"{label}-rewake-{partition}", str(error))
    try:
        back = wait_until(lambda: (lambda m: sorted(ids & m.keys()) or None)(_members(bench)), 20, f"{label}: deleted grids back")
    except ClusterError:
        back = []
    bench.check(f"{label}: no deleted grid is back online after a wake attempt", not back, json.dumps(back))


SCENARIOS_GRID_DELETE = {
    "P2-GRID-DELETE": (p2_grid_delete, "#1334: the leftover-ship sweep deletes unpiloted grids on their node, and an emptied partition is reaped", "3"),
}
