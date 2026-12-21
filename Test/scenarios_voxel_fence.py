"""Keep a recovered unit out of uncut rock while its last voxel edit is in flight."""

import re
from cluster import wait_until
from scenarios import _all_partitions
from scenarios_core import _lines, _unit_of
from scenarios_planet import (
    _earthlike,
    _hash,
    _node,
    _query,
    _require,
    _try,
    _write,
    planet_template,
)
from voxel_append_hold import AppendHold

NODES = ("node-1", "node-2")
PIT = 24
DEPTH = 20


def _grid(bench, node: str, entity: int) -> dict:
    return (
        _try(
            lambda: _node(
                bench, node, f"/voxel-fence-test-grid?entity={entity}", timeout=10
            ),
            {},
        )
        or {}
    )


def p2_vox_recovery(bench) -> None:
    """Kill a source with an append in flight. Its saved grid must reappear with the cut."""
    planet_template(bench)
    hold = AppendHold(bench, peers=("node-2",))
    bench.cluster.config.lease_ttl_seconds = 3
    bench.start_cluster(nodes=["wa-1", *NODES])
    bench.cluster.handover_config(
        {
            "unit.saveSeconds": "2",
            "unit.saveMaxSeconds": "2",
            "unit.placement": "false",
            "voxel.fenceSeconds": "10",
        }
    )
    storage, _, _ = _earthlike(bench)
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth={DEPTH}&size={PIT}",
    )
    query = _query(storage, *site["min"], PIT)
    before = _hash(bench, "node-2", query)
    _require(
        bench,
        "both nodes start with the same rock",
        before and before == _hash(bench, "node-1", query),
    )
    x, y, z = site["surface"]
    grid = int(
        _node(
            bench,
            "node-1",
            f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8&static=true",
            "POST",
        )["grid"]
    )
    unit = wait_until(lambda: _unit_of(bench, "node-1", grid), 15, "the grid's unit")
    wait_until(
        lambda: bench.cluster.get(f"/registry/unit-copies/stamp?unit={unit}")["stamp"]
        > 0,
        45,
        "the unit's first save",
    )
    delay = "/voxel-test-append-delay"
    _node(bench, "wa-1", f"{delay}?ms=9000", "POST")
    try:
        _write(bench, "node-1", query, 0, 0)
        cut = _hash(bench, "node-1", query)
        _require(bench, "the source cut the pit", cut is not None and cut != before)
        wait_until(
            lambda: hold.pending(storage),
            10,
            "the WA is holding the cut before append",
            interval=0.1,
        )
        bench.cluster.kill(slot="node-1")

        def reading():
            bench.cluster.post("/registry/leases/expire")
            return _all_partitions(bench).get(unit) == "node-2"

        wait_until(
            reading, 15, "the Registry reassigned the unit to node-2", interval=0.1
        )
        _require(
            bench,
            "the cut is still pending when recovery begins",
            hold.pending(storage),
        )
        _require(
            bench,
            "the recovering node still holds the uncut rock",
            _hash(bench, "node-2", query) == before,
        )
        wait_until(
            lambda: _grid(bench, "node-2", grid).get("exists"),
            40,
            "node-2 recovered the grid",
            interval=0.2,
        )
        actual = _hash(bench, "node-2", query)
    finally:
        _try(lambda: _node(bench, "wa-1", f"{delay}?ms=0", "POST"))
    lines = _lines(bench, "node-2", rf"voxel_recovery_fence unit={unit} .*met=True")
    bench.check(
        "the recovery fence saw the append in flight",
        any(
            int(match.group(1)) > 500
            for line in lines
            if (match := re.search(r"waited_ms=(\d+)", line))
        ),
        str(lines[-1:]),
    )
    bench.check(
        "the cut was applied before the grid returned",
        actual == cut,
        f"{actual} vs {cut}",
    )
    bench.exercised(unit=unit, cut=cut, atRecovery=actual, fence=lines[-1:])


SCENARIOS_VOXEL_FENCE = {
    "P2-VOX-RECOVERY": (
        p2_vox_recovery,
        "Hold a recovered grid until the replica applies the dead node's last cut at the World Authority",
        "2",
    ),
}
