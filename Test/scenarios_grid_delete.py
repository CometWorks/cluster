"""#1334: the leftover-ship sweep removes unpiloted grids on their owning node, durably.

octahedron-1191, 2026-10-21: 191 'Ion Pilot-N' ships of recycled and killed fleet clients against 43-86 active
pilots, and 4 of 13 lane legs aborted corridor_blocked on one of them. The Remote plugin's close_grid is
client-local, so the fleet needed a server-side removal: POST /cluster/grid-delete on the node that owns the
grid, driven by Tools/leftover-ship-sweep.py.

Five probes are saved on one regular node. Keep A, sweep B, C and D (parked only 100 m from A)
and close E the way a plugin would. Neither removal path may leave a recoverable save behind.
"""

from __future__ import annotations

import json
import re
import subprocess
import sys
import urllib.parse
from pathlib import Path

from cluster import ClusterError, wait_until
from scenarios_saves import capture_units, unit_stamp
from scenarios import _all_partitions
from scenarios_core import _lines, _partitions, _offline_grids

NODE = "node-1"
STARTED = [NODE, "wa-1"]
FAR = 600_000.0
SWEEP = Path(__file__).resolve().parent.parent / "Tools" / "leftover-ship-sweep.py"
REAP_TIMEOUT = 120


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:500]):
        raise ClusterError(f"{label}: {detail[:500]}")


def _members(bench) -> dict[int, int]:
    """grid id -> the node-1 unit holding it."""
    return {m["id"]: int(row["id"]) for row in _partitions(bench, NODE) for m in row.get("members") or []}


def _rows(bench) -> dict[int, dict]:
    """Registry units, including offline ones."""
    return {row["Unit"]: row for row in bench.cluster.get("/registry/units")}


def _sweep(bench, *args: str) -> dict:
    control = next(node.control for node in bench.cluster.config.nodes if node.node_id == NODE)
    control = re.sub(r"^https?://", "", control).rstrip("/")
    run = subprocess.run([sys.executable, str(SWEEP), "--controls", control, *args],
                         capture_output=True, text=True, timeout=120)
    bench.record(f"sweep{'-delete' if '--delete' in args else ''}.txt", run.stdout + run.stderr)
    _require(bench, f"the sweep ran ({' '.join(args)})", run.returncode == 0, run.stderr[-400:])
    return json.loads(run.stdout.strip().splitlines()[-1])


def p2_grid_delete(bench) -> None:
    bench.start_cluster(nodes=STARTED)
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    spawned = {}
    for key, x in (("A", FAR), ("D", FAR + 100), ("B", FAR + 40_000), ("C", FAR + 80_000), ("E", FAR + 120_000)):
        spawned[key] = bench.cluster.node(NODE, f"/trash-test-spawn?x={x}&y=0&z=0&static=false&blocks=27", "POST")
    grids = {key: int(probe["grid"]) for key, probe in spawned.items()}
    names = {key: probe["name"] for key, probe in spawned.items()}
    bench.record("probes", spawned)
    homes = _homes(bench, grids)
    _require(
        bench,
        "every probe has its own unit on node-1",
        homes and len(set(homes.values())) == len(grids),
        json.dumps(homes),
    )
    capture_units(bench, NODE, homes.values())
    stamps = {key: unit_stamp(bench, unit) for key, unit in homes.items()}
    _require(
        bench, "a save exists for each probe", all(stamps.values()), json.dumps(stamps)
    )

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
    deleted = {k: grids[k] for k in "BCDE"}
    _gone_for_good(bench, "swept and closed", deleted, {homes[k] for k in deleted})
    index = bench.cluster.get("/registry/unit-copies/index")
    ended = set(map(int, index["Ended"]))
    active = {row["Unit"] for row in index["Units"]}
    bench.check(
        "the durable index retires all four units",
        all(homes[k] in ended - active for k in deleted),
    )
    bench.check(
        "A still has its original unit and a durable save",
        _members(bench).get(grids["A"]) == homes["A"] and homes["A"] in active,
    )
    bench.exercised(grids=grids, units=homes, swept=swept)


def _homes(bench, grids: dict[str, int]) -> dict[str, int] | None:
    try:
        return wait_until(
            lambda: (
                lambda m: (
                    {k: m[g] for k, g in grids.items()}
                    if all(g in m for g in grids.values())
                    and all(
                        _all_partitions(bench).get(m[g]) == NODE for g in grids.values()
                    )
                    else None
                )
            )(_members(bench)),
            120,
            "every probe in a unit node-1 owns",
        )
    except ClusterError:
        return None


def _gone_for_good(bench, label: str, grids: dict[str, int], partitions: set[int]) -> None:
    """The emptied units' rows are reaped and no offline save lists the deleted grids."""
    ids = set(grids.values())
    try:
        wait_until(lambda: not (partitions & _rows(bench).keys()), REAP_TIMEOUT, f"{label}: rows reaped")
        reaped = True
    except ClusterError:
        reaped = False
    rows = _rows(bench)
    offline = _offline_grids(bench)
    saved = sorted(ids & {m for members in offline.values() for m in members})
    bench.record(f"{label}-after", {"rows": {str(p): rows.get(p) for p in partitions},
                                     "offline": {str(p): offline.get(p) for p in partitions}, "savedOffline": saved})
    bench.check(
        f"{label}: the registry reaped the emptied units {sorted(partitions)}",
        reaped,
        json.dumps({str(p): rows.get(p) for p in partitions})[:400],
    )
    bench.check(f"{label}: no offline save holds a deleted grid", not saved, json.dumps(saved))
    # Wake every row that is left: a delete that did not reach the save comes back here.
    for partition in partitions & rows.keys():
        try:
            bench.record(
                f"{label}-rewake-{partition}",
                bench.cluster.post(
                    f"/registry/units/load?unit={partition}&node={NODE}"
                ),
            )
        except ClusterError as error:
            bench.record(f"{label}-rewake-{partition}", str(error))
    try:
        back = wait_until(lambda: (lambda m: sorted(ids & m.keys()) or None)(_members(bench)), 20, f"{label}: deleted grids back")
    except ClusterError:
        back = []
    bench.check(f"{label}: no deleted grid is back online after a wake attempt", not back, json.dumps(back))


SCENARIOS_GRID_DELETE = {
    "P2-GRID-DELETE": (
        p2_grid_delete,
        "#1334: the leftover-ship sweep deletes unpiloted grids on their node, and an emptied unit is reaped",
        "3",
    ),
}
