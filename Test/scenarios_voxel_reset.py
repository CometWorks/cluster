"""SE-1595: the World Authority's voxel reset (Shared/Cluster/VoxelResetService.cs).

P2-VOX-RESET replaces asteroid ore with stone and cuts three spots deep in EarthLike from node-1, 640 m apart:
  A with nothing near,
  B with a static grid 100 m away that stays online,
  C with a static grid 100 m away whose partition then goes offline,
  D with a player's bag 100 m away, which rides one of the two grids' units (SE-3227).
With voxelReset.ageSeconds at 5 the WA must put A back to the generated content on every node (node-1, node-2
and itself) and leave B, C and D alone, also once both grids sit in offline partitions. A is 640 m from both grids:
SE-3227 is the reset keeping unit.looseMeters (1000) more than voxelReset.gridMeters from every unit. Lowering
voxelReset.gridMeters to 50 must then reset B, C and D too, which shows the grids and the bag were what held them.
A client checks A and both asteroids. On a second asteroid the WA resets opposite corners separately
while a third cube stays edited. All three servers must match the original cubes after the automatic
reset finishes, the saved partition beside B loads and the other node takes it over.

P2-VOX-RESET-MEMBERLESS (SE-1706) is the live Octahedron state: a partition whose only grid was closed the way trash
or MES closes one keeps its registry row and lease on its node until the node drains, but the node no longer reports
it. Before the fix the Gateway's occupancy stayed incomplete over that row and the WA reset nothing, ever. The test
edits spot A deep in EarthLike, spot B 1280 m from it, and a WA-spawned asteroid far out; grid E sits 100 m past B and
is then closed. With the fix the occupancy is complete, judges E's row by the sphere E was last reported with, and the
WA resets A and the whole asteroid on every node and keeps B until voxelReset.gridMeters drops to 50.

P2-VOX-RESET-LOOSE (SE-2728) is a player's hand drill hole on live: the loose ore it dropped kept the hole from its
reset. The test cuts an 8 m hole at spot A deep in EarthLike and a WA-spawned asteroid, then drops loose iron ore from node-1 into A's
hole, 250 m from the asteroid and 2 km from it. Loose ore must hold neither reset back: A and the asteroid go back to
the generated voxels on every node, node-1 removes the ore in A's hole and the ore 250 m from the asteroid (within
voxelReset.gridMeters), and the ore 2 km out stays.
"""

from __future__ import annotations

import json
import re
import time
from pathlib import Path

from cluster import ClusterError, wait_until
from scenarios_core import CLIENT_ID, _move_unit, _lines, _offline_grids, _partitions
from scenarios_planet import _earthlike, _hash, _node, _query, _write, planet_template

NODES = ["node-1", "node-2", "wa-1"]
SPACING = 640
CUBE = 64


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:500]):
        raise ClusterError(f"{label}: {detail[:500]}")


def _hashes(bench, query: str) -> dict[str, str | None]:
    return {node: _hash(bench, node, query) for node in NODES}


def _offline_members(bench) -> set[int]:
    return {grid for ids in _offline_grids(bench).values() for grid in ids}


def _ore_site(bench):
    rock = _node(
        bench,
        "wa-1",
        "/voxel-test-spawn-asteroid?x=1500&y=70000&z=0&radius=60&seed=7",
        "POST",
    )["name"]
    cube = _query(rock, 0, 0, 0, CUBE)
    wait_until(lambda: all(_hashes(bench, cube).values()), 90, "asteroid on all roles")
    site = _node(bench, "wa-1", f"/voxel-test-ore?storage={rock}")
    bench.record("ore", dict(site, storage=rock))
    # Fill an 8 m box containing a known ore voxel, even if it lies on the edge.
    origin = [max(0, min(CUBE - 8, p - 4)) for p in site["position"]]
    return cube, _query(rock, *origin, 8), site["ore"], site["stone"]


def _client_hash(bench, cube):
    log = bench.clients[CLIENT_ID].log.read_text(errors="replace")
    matches = re.findall(rf"voxel_reset_probe {cube} hash=([0-9A-F]{{64}})", log)
    return matches[-1] if matches else None


def p2_vox_reset(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=NODES)
    bench.record("config-setup", bench.cluster.handover_config({"offline.enabled": "false", "voxelReset.enabled": "false"}))
    storage, center, size = _earthlike(bench)
    corner = [c - size / 2 for c in center]
    # Cut the last 16 m leaf along every axis, with the padded journal box still
    # inside the cube. Compare all 64^3 content and material bytes, including air.
    base = size // 2
    spots = {
        "A": (base, base, base),
        "B": (base + SPACING, base, base),
        "C": (base - SPACING, base, base),
        "D": (base, base + SPACING, base),
    }
    queries = {k: _query(storage, *xyz, CUBE) for k, xyz in spots.items()}
    cuts = {
        k: _query(storage, x + 55, y + 55, z + 55, 4) for k, (x, y, z) in spots.items()
    }
    queries["rock"], fill, ore, stone = _ore_site(bench)
    partial = _node(
        bench,
        "wa-1",
        "/voxel-test-spawn-asteroid?x=0&y=70000&z=1500&radius=100&seed=23",
        "POST",
    )["name"]
    # Leave a third edit in place while resetting the lowest and highest leaves.
    corners = {"low": (0, 0, 0), "high": (64, 64, 64), "held": (64, 0, 0)}
    for key, xyz in corners.items():
        queries[key] = _query(partial, *xyz, CUBE)
    wait_until(
        lambda: all(_hashes(bench, queries["low"]).values()),
        90,
        "second asteroid on all roles",
    )
    pristine = {k: _hashes(bench, q) for k, q in queries.items()}
    bench.record("pristine", pristine)
    _require(
        bench,
        "setup: every node reads the same untouched voxels",
        all(
            len(set(h.values())) == 1 and None not in h.values()
            for h in pristine.values()
        ),
        json.dumps(pristine),
    )
    for q in cuts.values():
        _write(bench, "node-1", q, 0, 1)
    _write(bench, "node-1", fill, 255, stone)
    for xyz in ((3, 3, 3), (119, 119, 119), (72, 24, 24)):
        _write(bench, "node-1", _query(partial, *xyz, 4), 255, stone)
    edited = {k: _hash(bench, "node-1", q) for k, q in queries.items()}
    _require(
        bench,
        f"setup: all cubes changed, including stone over {ore}",
        all(h and h != pristine[k]["node-1"] for k, h in edited.items()),
        json.dumps(edited),
    )

    def converged():
        return all(
            set(_hashes(bench, queries[k]).values()) == {edited[k]} for k in queries
        )

    _require(
        bench,
        "setup: all edits reached node-2 and the WA",
        wait_until(converged, 120, "edits converged"),
    )
    probe = Path(__file__).resolve().parent / "VoxelResetProbe/VoxelResetProbe.xml"
    bench.start_client(CLIENT_ID, render=False, dev_plugins=(probe,))
    bench.wait_spawned(CLIENT_ID)
    # Keep both bodies in view but outside the 1 km reset exclusion.
    bench.apis[CLIENT_ID].character_teleport(0, 70000, 0)

    def check_client(label, expected):
        for cube in ("A", "rock", *corners):
            _require(
                bench,
                f"the connected client sees {label} {cube}",
                wait_until(
                    lambda: _client_hash(bench, cube) == expected[cube],
                    60,
                    f"client saw {label} {cube}",
                ),
            )

    check_client("edited", edited)

    expected = edited.copy()

    def partial_matches():
        return all(
            _client_hash(bench, k) == expected[k]
            and set(_hashes(bench, queries[k]).values()) == {expected[k]}
            for k in corners
        )

    for index, key in enumerate(("low", "high")):
        result = _node(
            bench,
            "wa-1",
            f"/voxel-test-reset-cube?storage={partial}&corner={index}",
            "POST",
        )
        _require(bench, f"the WA reset just the {key} cube", result["reset"])
        expected[key] = pristine[key]["wa-1"]

        _require(
            bench,
            f"client and servers agree after {key} resets and keep the other edits",
            wait_until(partial_matches, 40, f"partial reset {key}"),
        )

    places = []
    # Static grids 100 m past the +x face of B's and C's cubes.
    grids = {}
    for key in ("B", "C"):
        x, y, z = spots[key]
        face = corner[0] + (x // CUBE + 1) * CUBE
        spawned = _node(bench, "node-1", f"/trash-test-spawn?x={face + 100}&y={corner[1] + y}&z={corner[2] + z}"
                        f"&static=true&blocks=8", "POST")
        bench.record(f"grid-{key}", spawned)
        grids[key] = int(spawned["grid"])
        places.append((face + 100, corner[1] + y, corner[2] + z))

    # A bag 100 m past the +y face of D's cube, in a hole of its own so that it rests there.
    x, y, z = spots["D"]
    bag_y = (y // CUBE + 1) * CUBE + 100
    _write(bench, "node-1", _query(storage, x + 28, bag_y - 4, z + 28, 8), 0, 1)
    bag = _node(bench, "node-1", f"/bag-test-spawn?x={corner[0] + x + 32}&y={corner[1] + bag_y}&z={corner[2] + z + 32}&count=1", "POST")
    bench.record("bag-D", bag)

    def occupancy():
        """The occupancy once it holds both grids: a grid spawned just now has no unit for a second."""
        state = bench.cluster.get("/registry/voxel-reset-occupancy")
        held = all(
            any(sum((a - b) ** 2 for a, b in zip(s, at)) < 30**2 for s in state.get("spheres") or [])
            for at in places
        )
        return state if state.get("complete") and held else None

    bench.record("occupancy", wait_until(occupancy, 120, "the Gateway reports a complete occupancy with the grids"))

    bench.record("config-reset", bench.cluster.handover_config({
        "offline.enabled": "false", "voxelReset.enabled": "true", "voxelReset.ageSeconds": "5",
        "voxelReset.scanSeconds": "2", "voxelReset.gridMeters": "300", "voxelReset.playerMeters": "1000"}))
    started = time.time()
    try:
        wait_until(
            lambda: all(
                _hashes(bench, queries[k]) == pristine[k] for k in ("A", "rock", "held")
            ),
            90,
            "A and asteroid reset",
        )
        a_reset = time.time() - started
    except ClusterError:
        a_reset = None
    after_a = {k: _hashes(bench, q) for k, q in queries.items()}
    bench.record("after-a", {"seconds": a_reset, "hashes": after_a})
    bench.check(
        "A (the grids 640 m away) is back to the generated voxels on node-1, node-2 and the WA",
        after_a["A"] == pristine["A"],
        json.dumps(after_a["A"]),
    )
    bench.check(
        f"the full asteroid matches its original content and {ore} material",
        after_a["rock"] == pristine["rock"],
        json.dumps(after_a["rock"]),
    )
    check_client("restored", {k: v["node-1"] for k, v in pristine.items()})
    # A few more scans: B and C must stay edited while their grids are online.
    time.sleep(10)
    held = {k: _hashes(bench, queries[k]) for k in ("B", "C", "D")}
    bench.check("B, C and D keep the edit while a grid or a bag is online 100 m away",
                all(set(held[k].values()) == {edited[k]} for k in held), json.dumps(held))

    bench.record(
        "config-offline",
        bench.cluster.handover_config(
            {"offline.enabled": "true", "unit.idleSeconds": "5"}
        ),
    )
    try:
        wait_until(lambda: set(grids.values()) <= _offline_members(bench), 180, "both grids offline")
        offline = True
    except ClusterError:
        offline = False
    _require(bench, "setup: both grids went offline", offline, json.dumps(sorted(_offline_members(bench))))
    occupied = wait_until(occupancy, 60, "complete occupancy with the offline grids")
    bench.record("occupancy-offline", occupied)
    time.sleep(10)
    held = {k: _hashes(bench, queries[k]) for k in ("B", "C", "D")}
    bench.check("B, C and D keep the edit while the grids and the bag are in offline partitions",
                all(set(held[k].values()) == {edited[k]} for k in held), json.dumps(held))

    bench.record(
        "config-near",
        bench.cluster.handover_config(
            {
                "offline.enabled": "true",
                "unit.idleSeconds": "5",
                "voxelReset.enabled": "true",
                "voxelReset.ageSeconds": "5",
                "voxelReset.scanSeconds": "2",
                "voxelReset.gridMeters": "50",
            }
        ),
    )
    try:
        wait_until(lambda: all(set(_hashes(bench, queries[k]).values()) == {pristine[k]["node-1"]} for k in ("B", "C", "D")),
                   90, "B, C and D reset")
        released = True
    except ClusterError:
        released = False
    bench.check("with gridMeters 50 the grids and the bag 100 m away no longer hold B, C and D: all reset everywhere", released,
                json.dumps({k: _hashes(bench, queries[k]) for k in ("B", "C", "D")}))
    lines = _lines(bench, "wa-1", r"voxel_reset ")
    bench.record("wa-voxel-reset-lines", lines[-20:])
    bench.check("the WA logged each reset", len([x for x in lines if "storage=" in x]) >= 3, "\n".join(lines[-5:]))
    partition = next(
        unit for unit, ids in _offline_grids(bench).items() if grids["B"] in ids
    )
    bench.cluster.handover_config({"unit.idleSeconds": "3600"})
    bench.record(
        "wake",
        bench.cluster.post(f"/registry/units/load?unit={partition}&node=node-1"),
    )

    def check_grid(node):
        wait_until(
            lambda: grids["B"] in _node_partitions(bench, node).get(partition, []),
            90,
            f"B grid on {node}",
        )
        actual = {k: _hashes(bench, q) for k, q in queries.items()}
        bench.check(
            f"all reset cubes match the originals with B on {node}",
            actual == pristine,
            json.dumps(actual),
        )

    check_grid("node-1")
    bench.record(
        "handover",
        _move_unit(bench, partition, "node-2", timeout=120),
    )
    check_grid("node-2")
    bench.exercised(
        storage=storage, a_reset_seconds=a_reset, ore=ore, partition=partition
    )


def _node_partitions(bench, node: str) -> dict[int, list[int]]:
    return {
        row["id"]: [m["id"] for m in row["members"]] for row in _partitions(bench, node)
    }


def p2_vox_reset_loose(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=NODES)
    bench.record("config-setup", bench.cluster.handover_config({"offline.enabled": "false", "voxelReset.enabled": "false"}))
    storage, center, size = _earthlike(bench)
    corner = [c - size / 2 for c in center]
    base = (size // 2 // CUBE) * CUBE + 30
    # An 8 m hole, so the ore dropped into it sits in the open and not inside rock.
    queries = {"A": _query(storage, base, base, base, 8)}
    rock_at = (2000000, 2000000, 2000000)
    spawn = _node(bench, "wa-1", "/voxel-test-spawn-asteroid?x={}&y={}&z={}&radius=60&seed=7".format(*rock_at), "POST")
    bench.record("asteroid", spawn)
    asteroid = spawn.get("name")
    _require(bench, "setup: the asteroid spawn dispatch succeeded", asteroid, json.dumps(spawn))
    queries["rock"] = _query(asteroid, 40, 40, 40, 4)
    _require(bench, "setup: the asteroid materialized identically on every role",
             wait_until(lambda: (lambda h: None not in h.values() and len(set(h.values())) == 1)(_hashes(bench, queries["rock"])),
                        120, "asteroid everywhere"), json.dumps(_hashes(bench, queries["rock"])))
    pristine = {k: _hashes(bench, q) for k, q in queries.items()}
    edited = {k: _write(bench, "node-1", q, 0, 1)["hash"] for k, q in queries.items()}
    _require(bench, "setup: the edits reached node-2 and the WA",
             wait_until(lambda: all(set(_hashes(bench, queries[k]).values()) == {edited[k]} for k in queries), 120,
                        "edits converged"))

    # Loose iron ore: in A's 4 m hole, 250 m from the asteroid (inside gridMeters), and 2 km out (outside it).
    spots = {"hole": [corner[i] + base + 4 for i in range(3)],
             "near-rock": [rock_at[0] + 250, rock_at[1], rock_at[2]],
             "far": [rock_at[0] + 2000, rock_at[1], rock_at[2]]}

    def floating(name):
        x, y, z = spots[name]
        return _node(bench, "node-1", f"/test-floating?x={x}&y={y}&z={z}&radius=20")["floating"]

    for name, (x, y, z) in spots.items():
        bench.record(f"spawn-{name}", _node(bench, "node-1", f"/test-spawn-floating?x={x}&y={y}&z={z}", "POST"))
    ids = {name: wait_until(lambda n=name: floating(n) or None, 60, f"ore {name}") for name in spots}
    bench.record("ore", ids)
    every = {i for v in ids.values() for i in v}
    found = _node(
        bench, "node-1", "/lifecycle-test-state?ids=" + ",".join(map(str, every))
    )
    _require(
        bench,
        "setup: node-1 still holds all three ore samples",
        len(every) == 3
        and every == {row["id"] for row in found["entities"] if row["exists"]},
        json.dumps(found["entities"]),
    )

    bench.record("config-reset", bench.cluster.handover_config({
        "offline.enabled": "false", "voxelReset.enabled": "true", "voxelReset.ageSeconds": "5",
        "voxelReset.scanSeconds": "2", "voxelReset.gridMeters": "300", "voxelReset.playerMeters": "1000",
        "voxelReset.statusSeconds": "5"}))
    started = time.time()
    try:
        wait_until(lambda: all(set(_hashes(bench, queries[k]).values()) == {pristine[k]["node-1"]} for k in queries),
                   120, "A and the asteroid reset")
        reset = round(time.time() - started, 1)
    except ClusterError:
        reset = None
    after = {k: _hashes(bench, q) for k, q in queries.items()}
    bench.record("after-reset", {"seconds": reset, "hashes": after})
    bench.check("A, with loose ore in its hole, is back to the generated voxels on node-1, node-2 and the WA",
                set(after["A"].values()) == {pristine["A"]["node-1"]}, json.dumps(after["A"]))
    bench.check("the asteroid, with loose ore 250 m away, is back to the generated voxels everywhere",
                set(after["rock"].values()) == {pristine["rock"]["node-1"]}, json.dumps(after["rock"]))
    try:
        wait_until(lambda: not floating("hole") and not floating("near-rock") or None, 30, "the ore near them removed")
    except ClusterError:
        pass
    left = {name: floating(name) for name in spots}
    bench.record("ore-after", left)
    bench.check("node-1 removed the ore in A's hole", not left["hole"], json.dumps(left))
    bench.check("node-1 removed the ore 250 m from the asteroid", not left["near-rock"], json.dumps(left))
    bench.check("the ore 2 km out, past voxelReset.gridMeters, stays", set(left["far"]) == set(ids["far"]), json.dumps(left))
    lines = _lines(bench, "node-1", r"voxel_reset_loose ")
    bench.record("node-1-loose-lines", lines[-10:])
    bench.check("node-1 logged the removals", sum(int(re.search(r"removed=(\d+)", x)[1]) for x in lines) >= 2,
                "\n".join(lines[-5:]))
    bench.exercised(storage=storage, asteroid=asteroid, reset_seconds=reset, ore=ids)


SCENARIOS_VOXEL_RESET = {
    "P2-VOX-RESET": (p2_vox_reset, "Voxel reset: ore, connected client, offline reload and handover", "3"),
    "P2-VOX-RESET-LOOSE": (p2_vox_reset_loose, "SE-2728 voxel reset past loose ore, which it removes", "3"),
}
