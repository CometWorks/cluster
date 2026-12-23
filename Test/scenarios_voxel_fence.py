"""Keep a recovered unit out of uncut rock while its last voxel edit is in flight."""

import json
import re
import time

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


SIDE = 12
PIT_LAYERS = 12
DEEPER = 5
BOX_LAYERS = 40
WATCH_SECONDS = 8
# name, direction from the planet's center, World Authority append delay ms, frames per layer the ship digs, config
FLIP_LEGS = (
    ("pit", (0.0, 1.0, 0.0), 4000, 0, {}),
    ("drill", (0.01, 1.0, 0.0), 0, 30, {}),
    ("quiet", (0.02, 1.0, 0.0), 4000, 0, {}),
    ("off", (0.03, 1.0, 0.0), 4000, 0, {"voxel.fenceSeconds": "0"}),
    ("late", (0.04, 1.0, 0.0), 9000, 0, {"voxel.fenceSeconds": "2"}),
)


def _box(storage: str, site: dict, layers: int, top: int) -> str:
    """``layers`` voxel layers of the shaft whose highest one is ``top``."""
    x, _, z = site["min"]
    return f"storage={storage}&x={x}&y={top - layers + 1}&z={z}"


def _cut(bench, storage: str, site: dict, top: int, layers: int) -> None:
    """Cuts whole layers of the shaft on node-1, downward from ``top``."""
    for row in range(0, layers, SIDE):
        y = top - row - SIDE + 1
        _node(
            bench,
            "node-1",
            f"/voxel-test-write?storage={storage}&x={site['min'][0]}&y={y}&z={site['min'][2]}"
            f"&size={SIDE}&content=0&material=0",
            "POST",
        )


def _push(bench, ship: int) -> None:
    """A spawned ship, and one whose floor a script cut away, sleeps in the air until something moves it."""
    _node(
        bench,
        "node-1",
        f"/fast-test-velocity?entity={ship}&vx=0&vy=-1&vz=0",
        "POST",
    )


def _flip_leg(bench, storage: str, name: str, direction, delay_ms, drill):
    """One ship in a shaft on node-1, flipped to node-2 right after (or while) the floor under it is cut."""
    dx, dy, dz = direction
    site = _node(
        bench,
        "node-1",
        f"/voxel-fence-test-site?storage={storage}&depth=0&size={SIDE}&dx={dx}&dy={dy}&dz={dz}",
    )
    # The shaft: air above the surface included, its floor PIT_LAYERS under the surface.
    top = site["min"][1] + SIDE + SIDE - 1
    _cut(bench, storage, site, top, SIDE + PIT_LAYERS)
    floor = top - SIDE - PIT_LAYERS
    box = _box(storage, site, BOX_LAYERS, top)
    hashed = _query(storage, site["min"][0] - 2, floor - 24, site["min"][2] - 2, 32)
    _try(
        lambda: wait_until(
            lambda: _hash(bench, "node-1", hashed) == _hash(bench, "node-2", hashed),
            30,
            f"{name}: both nodes hold the shaft",
        )
    )
    x, y, z = site["pitCenter"]
    ship = int(
        _node(bench, "node-1", f"/trash-test-spawn?x={x}&y={y}&z={z}&blocks=8", "POST")[
            "grid"
        ]
    )
    unit = wait_until(lambda: _unit_of(bench, "node-1", ship), 30, f"{name}: the unit")
    _push(bench, ship)
    time.sleep(3)  # it lands on the floor
    grant = bench.cluster.post(f"/registry/units/grant?unit={unit}&target=node-2")[
        "grant"
    ]
    wait_until(
        lambda: (row := bench.node_units("node-2").get(unit))
        and row["role"] == "shadow"
        and row["epoch"] == grant,
        30,
        f"{name}: node-2 holds the shadow",
    )
    time.sleep(1)
    for node in NODES:
        _node(
            bench,
            node,
            f"/voxel-flip-test-watch?grid={ship}&{box}&side={SIDE}&layers={BOX_LAYERS}&drill={drill}",
            "POST",
        )
    delay = "/voxel-test-append-delay"
    if delay_ms:
        _node(bench, "wa-1", f"{delay}?ms={delay_ms}", "POST")
    try:
        if name == "quiet":
            # The cut is far from the ship: nothing to wait for.
            far = _node(
                bench,
                "node-1",
                f"/voxel-fence-test-site?storage={storage}&depth=0&size={SIDE}&dx=0&dy=1&dz=0.1",
            )
            _cut(bench, storage, far, far["min"][1] + SIDE - 1, SIDE)
        elif not drill:
            _cut(bench, storage, site, floor + SIDE - DEEPER, SIDE)
        _push(bench, ship)
        time.sleep(2.5 if drill else 1.3)  # the ship falls to the new floor
        _node(bench, "node-1", f"/unit-flip?unit={unit}", "POST")

        def started():
            state = _node(bench, "node-2", "/voxel-flip-test-watch")
            return state if state["live"] else None

        wait_until(started, 30, f"{name}: node-2 simulates the ship", interval=0.1)
        time.sleep(WATCH_SECONDS)
        source = _node(bench, "node-1", "/voxel-flip-test-watch")
        target = _node(bench, "node-2", "/voxel-flip-test-watch")
    finally:
        _try(lambda: _node(bench, "wa-1", f"{delay}?ms=0", "POST"))
    for node in NODES:  # stops the digging
        _node(
            bench,
            node,
            f"/voxel-flip-test-watch?grid={ship}&{box}&side={SIDE}&layers={BOX_LAYERS}",
            "POST",
        )
    stop = [e for e in source["events"] if e["kind"] == "stop"][-1]
    start = [e for e in target["events"] if e["kind"] == "start"][0]
    same = _try(
        lambda: wait_until(
            lambda: len({_hash(bench, n, hashed) for n in ("wa-1", *NODES)}) == 1,
            30,
            f"{name}: every node holds the same rock",
            interval=1,
        )
    )
    result = {
        "gapMs": start["ms"] - stop["ms"],
        # cells the source had cut at T and the target still held when the ship started there
        "uncut": sum(max(0, b - a) for a, b in zip(stop["rock"], start["rock"])),
        "fell": round(source["farthest"], 2),
        "blocks": [start["blocks"], target["blocks"]],
        "farthest": round(target["farthest"], 2),
        "fastest": round(target["fastest"], 2),
        "cuts": [source["cuts"], target["cuts"]],
        "converged": bool(same),
        "wait": _lines(bench, "node-1", rf"voxel_flip_fence unit={unit} ")[-1:],
    }
    bench.record(f"{name}-events", {"node-1": source, "node-2": target})
    print(f"  [INFO] {name}: {json.dumps(result)}", flush=True)
    return result


def p2_vox_flip(bench) -> None:
    """A ship on fresh cuts changes node: it starts on the target only once the target holds the cuts."""
    planet_template(bench)
    bench.start_cluster(nodes=["wa-1", *NODES])
    base = {
        "unit.placement": "false",
        "offline.enabled": "false",
        "voxel.fenceSeconds": "5",
    }
    bench.cluster.handover_config(base)
    storage, _, _ = _earthlike(bench)
    results = {}
    for name, direction, delay_ms, drill, config in FLIP_LEGS:
        bench.cluster.handover_config({**base, **config})
        try:
            results[name] = _flip_leg(bench, storage, name, direction, delay_ms, drill)
        except (
            Exception
        ) as error:  # noqa: BLE001 - one leg failing must not hide the others
            bench.check(f"{name}: ran to the end", False, f"{error}")
            continue
        result = results[name]
        detail = json.dumps(result)
        waits = name in ("pit", "drill")
        if waits:
            bench.check(
                f"{name}: the target held every cut when the ship started there",
                result["uncut"] == 0,
                detail,
            )
            bench.check(
                f"{name}: the ship kept its blocks",
                result["blocks"] == [8, 8],
                detail,
            )
        if name == "pit":
            bench.check(
                "pit: the ship stayed where it stood", result["farthest"] < 1, detail
            )
        if name == "quiet":
            bench.check(
                "quiet: a cut far from the ship delays nothing",
                result["gapMs"] < 500,
                detail,
            )
        if name == "off":
            bench.check(
                "off: no wait, the ship starts in uncut rock",
                result["uncut"] > 0 and result["gapMs"] < 500,
                detail,
            )
        if name == "late":
            bench.check(
                "late: the ship starts after voxel.fenceSeconds although the cut is missing",
                2000 <= result["gapMs"] < 3500,
                detail,
            )
        bench.check(
            f"{name}: every node ends with the same rock", result["converged"], detail
        )
    bench.exercised(**results)


SCENARIOS_VOXEL_FENCE = {
    "P2-VOX-FLIP": (
        p2_vox_flip,
        "A ship standing on fresh cuts or digging changes node: the target starts it once it holds the cuts",
        "2",
    ),
    "P2-VOX-RECOVERY": (
        p2_vox_recovery,
        "Hold a recovered grid until the replica applies the dead node's last cut at the World Authority",
        "2",
    ),
}
