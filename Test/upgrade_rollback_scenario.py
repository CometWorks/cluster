"""SE-2854: upgrade an existing world to the ghost grids build, use it, and roll back (P2-GHOST-UPGRADE).

    python Test/upgrade_rollback_scenario.py --main BUILD --ghosts BUILD   (Test/'s virtualenv, host.env done)

Each BUILD folder holds one cluster build's ClusterNode.dll, WorldAuthority.dll and ClusterRegistry.dll and its test
plugin (test-plugin/ClusterTestNode, test-plugin/ClusterTestWA, from Test/ClusterTestPlugin/build.sh). The rig swaps
them into CLUSTER_PACKAGE in place, so give it a package copy of its own. WA + node-1 + node-2, no client.

1. main: a fresh world with four ships, then a graceful shutdown (Final saves, a clean global snapshot).
2. ghosts: a warm restart of that world. Nothing is lost and no unit exists. Then the new routes: one ship becomes a
   unit, is granted and flipped to the other node, the first node ghosts another ship, then a graceful shutdown.
3. main again: a warm restart of what the ghosts build left. The Registry loads its database (with the unit tables
   main does not know), every partition recovers, the nodes serve and a new ship joins a partition. The other ships
   are there exactly once (no ghost was saved). The unit's ship is reported: a unit's grid lives outside the
   partitions, so main cannot load it.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import sqlite3
import sys
import time
import urllib.parse
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_core import HANDOVER_TIMEOUT, _owners
from scenarios_recovery import RECOVERY_TIMEOUT
from scenarios_restart import (
    SERVER_TIMEOUT,
    _graceful_shutdown,
    _newest,
    _retry_post,
    _sequence,
    _preserve_logs,
    _start_gateway,
    _start_restarted,
    _tool_json,
    _entity_ids,
    _values,
    _verifies,
    _wait_all_exited,
)

N1, N2 = "node-1", "node-2"
DLLS = {
    "ClusterNode.dll": "plugins/ClusterNode",
    "WorldAuthority.dll": "plugins/WorldAuthority",
    "ClusterRegistry.dll": "registry",
}
CONFIG = {
    "offline.enabled": "false",
}
# The ghosts build's timeouts in seconds, as in flip_scenario.py.
GHOST_CONFIG = {
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    # SE-2893: save every pass, changed or not: the checks expect the programmable block's newest state.
    "unit.saveMaxSeconds": "2",
    "flip.queryMs": "3000",
}
PREFAB = "Economy/Sales/Eco_Ship_TIon.sbc"
# --world, --workshop, --plugins and --at (set in main()): another world than the package's example, its Workshop mods
# linked into every data root, plugin folders the nodes run on top of the build's (a live node's), and where the
# ships go.
WORKSHOP: Path | None = None
PLUGINS: list[Path] = []
AT = (0.0, 0.0, 0.0)
# With --world the world's own entities may churn between the legs (MES encounters spawn and despawn): only the rig's
# ships and the ghost are checked strictly then, the rest is recorded.
STRICT_WORLD = True
SHIPS = [
    (0.0, 0.0, 600.0),
    (400.0, 0.0, 600.0),
    (0.0, 400.0, 600.0),
    (400.0, 400.0, 600.0),
]


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def other(name: str) -> str:
    return N2 if name == N1 else N1


def use(bench, build: Path, label: str) -> dict:
    """Swap one build into the package and point the nodes at its test plugin."""
    package = bench_module.HOST.package
    digests = {}
    for dll, folder in DLLS.items():
        source = build / dll
        shutil.copy2(source, package / folder / dll)
        digests[dll] = hashlib.sha256(source.read_bytes()).hexdigest()[:12]
    bench.cluster.config.extra_plugins = {
        "node": [build / "test-plugin/ClusterTestNode", *PLUGINS],
        "wa": [build / "test-plugin/ClusterTestWA"],
    }
    bench.record(f"build-{label}", {"folder": str(build), "sha256": digests})
    return digests


def world_mods(bench) -> list[str]:
    config = Path(bench.cluster.config.world_template) / "Sandbox_config.sbc"
    text = config.read_text(encoding="utf-8-sig")
    return [
        mod
        for mod in re.findall(r"<PublishedFileId>(\d+)</PublishedFileId>", text)
        if mod != "0"
    ]


def stage_mods(bench) -> None:
    """Links the world's Workshop mods into every process's current data root (round_trip_sweep.py's stage_mods)."""
    if WORKSHOP is None:
        return
    mods = world_mods(bench)
    sources = {
        mod: next(
            (f for f in (WORKSHOP / f"{mod}.sbm", WORKSHOP / mod) if f.is_dir()), None
        )
        for mod in mods
    }
    missing = [mod for mod, source in sources.items() if source is None]
    if missing:
        raise ClusterError(
            f"Workshop items missing in {WORKSHOP}: {', '.join(missing)}"
        )
    config = bench.cluster.config
    for spec in config.nodes:
        folder = config.node_data(spec) / "Mods"
        folder.mkdir(parents=True, exist_ok=True)
        for mod in mods:
            link = folder / f"{mod}.sbm"
            if not link.exists():
                link.symlink_to(sources[mod])


def ship_at(offset) -> tuple[float, float, float]:
    return (AT[0] + offset[0], AT[1] + offset[1], AT[2] + offset[2])


def blueprint(bench) -> Path:
    """The prefab rewritten as a ship blueprint: main's /blueprint-test-spawn takes blueprints only."""
    text = (bench_module.HOST.server / "Content/Data/Prefabs" / PREFAB).read_text(
        encoding="utf-8-sig"
    )
    for old, new in (
        ("<Prefabs>", "<ShipBlueprints>"),
        ("</Prefabs>", "</ShipBlueprints>"),
        ("<Prefab ", "<ShipBlueprint "),
        ("</Prefab>", "</ShipBlueprint>"),
        ("MyObjectBuilder_PrefabDefinition", "MyObjectBuilder_ShipBlueprintDefinition"),
    ):
        text = text.replace(old, new)
    path = bench.cluster.config.root / "se2854-upgrade-ship.sbc"
    path.write_text(text, encoding="utf-8")
    return path


def spawn(bench, name: str, at, label: str) -> list[int]:
    path = urllib.parse.quote(str(blueprint(bench)))
    reply = node(
        bench,
        name,
        f"/blueprint-test-spawn?path={path}&x={at[0]}&y={at[1]}&z={at[2]}&name={label}",
        "POST",
    )
    return reply["grids"]


def census(bench) -> dict[int, list]:
    """Entity id -> every (node, partition) that holds it."""
    snapshot = bench.diag()
    found: dict[int, list] = {}
    for node_id, section in bench.sections(snapshot).items():
        for partition in section["partitions"]:
            for entity in partition["entities"] or []:
                found.setdefault(entity["entityId"], []).append(
                    [node_id, partition["partitionId"]]
                )
    return found


def wait_present(
    bench, grids: list[int], label: str, timeout: float = RECOVERY_TIMEOUT
) -> dict:
    def ready():
        found = census(bench)
        return found if all(grid in found for grid in grids) else None

    try:
        return wait_until(ready, timeout, label)
    except ClusterError:
        return census(bench)


def registry_state(directory: Path) -> dict:
    """The Registry's state from its SQLite store (RegistryStore.cs): the small properties in table ``state``, one
    row per name, and each tracked collection in a table of its own name, keyed rows of JSON. scenarios_restart.py's
    reader still expects the registry.json of the store before T-0227."""
    db = sqlite3.connect(directory / "registry.db")
    try:
        state = {
            name: json.loads(value)
            for name, value in db.execute('SELECT k, v FROM "state"')
        }
        tables = [
            row[0]
            for row in db.execute("SELECT name FROM sqlite_master WHERE type = 'table'")
        ]
        for table in tables:
            if table in ("state", "ArchivedSaves", "ArchiveRetention"):
                continue
            state[table] = {
                key: json.loads(value) if value else True
                for key, value in db.execute(
                    f'SELECT k, v FROM "{table}" ORDER BY rowid'
                )
            }
        return state
    finally:
        db.close()


def shutdown(bench, leg: str) -> tuple[dict, dict]:
    result = _graceful_shutdown(bench, f"shutdown-{leg}")
    bench.check(
        f"{leg}: the graceful shutdown is clean",
        True,
        json.dumps(result.get("LastShutdown"))[:300],
    )
    _wait_all_exited(bench, f"after the {leg} shutdown")
    _preserve_logs(bench, leg)
    state = registry_state(bench.run_root / "gateway-registry")
    bench.record(
        f"registry-tables-{leg}",
        {name: len(rows) for name, rows in state.items() if isinstance(rows, dict)},
    )
    return result, state


def warm_restart(bench, leg: str, result: dict, state: dict) -> None:
    """The warm restart of scenarios_restart.py: the WA from the Final global save, each node from the Finals in
    its own data root, every process on a fresh data root of this leg."""
    config = bench.cluster.config
    root = config.root
    ref = result["LastShutdown"]["GlobalRef"]
    final_global = next(
        save
        for save in _values(state.get("GlobalSaves"))
        if save["SaveId"] == ref and save.get("Kind") == 2
    )
    location = final_global["Locations"][0]
    bench.check(
        f"{leg}: the Final global save verifies", _verifies(bench, location), location
    )
    warm_world = root / f"wa-warm-world-{leg}"
    shutil.rmtree(warm_world, ignore_errors=True)
    shutil.copytree(config.split_world, warm_world)
    _tool_json(bench, "global-to-checkpoint", location, str(warm_world / "Sandbox.sbc"))
    manifest = result["LastShutdown"]["Manifest"]
    finals = [
        save for save in _values(state.get("Saves")) if save["SaveId"] in manifest
    ]
    paths: dict[str, list[str]] = {N1: [], N2: []}
    for save in finals:
        path = save["Locations"][0]
        paths[N2 if f"/{N2}-data" in path else N1].append(path)
    bench.record(f"finals-{leg}", paths)
    saved = {
        entity
        for found in paths.values()
        for path in found
        for entity in _entity_ids(bench, path)
    }
    bench.record(f"finals-{leg}-entities", sorted(saved))
    expect = [
        entity for entity in getattr(bench, "expect_saved", []) if entity not in saved
    ]
    bench.check(
        f"{leg}: the Finals hold every grid the leg expects",
        not expect,
        f"missing {expect}",
    )
    bench.check(
        f"{leg}: every staged Final verifies",
        all(_verifies(bench, p) for ps in paths.values() for p in ps),
    )
    for spec in config.nodes:
        shutil.rmtree(root / f"{spec.node_id}-data-{leg}", ignore_errors=True)
    config.node_data = lambda spec: root / f"{spec.node_id}-data-{leg}"
    stage_mods(bench)
    _start_gateway(bench)
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.check(
        f"{leg}: the Registry loaded its database and classified the start Warm",
        lifecycle.get("Startup") == 0
        and (lifecycle.get("LastShutdown") or {}).get("GlobalRef") == ref,
        json.dumps(lifecycle)[:300],
    )
    warm = {"CLUSTER_WARM_RECOVERY": "1"}
    _start_restarted(
        bench,
        [N2, N1, "wa-1"],
        {
            name: {**warm, "CLUSTER_MPS_PATHS": ":".join(found)}
            for name, found in paths.items()
        },
        wa_world=warm_world,
    )
    bench.cluster.wait_ready(
        timeout=SERVER_TIMEOUT, nodes=[N2, N1, "wa-1"], serving=True
    )
    bench.check(f"{leg}: every node serves", True)


def units(bench, name: str, grid: int) -> dict:
    for row in node(bench, name, "/units"):
        if row["unit"] == grid:
            return row
    return {"unit": grid, "role": "ghost", "epoch": 0}


def snapshot(bench) -> None:
    """A fresh save of every owned partition, as the restart lanes take before their graceful shutdown. A partition
    may change owners meanwhile (the balancer co-locates the world's own grids): ask its owner again then.
    """
    for row in _owners(bench):
        partition = row["Partition"]
        if row.get("Node") not in (N1, N2):
            continue
        before = _sequence(
            _newest(bench, f"/registry/saves/newest?partition={partition}")
        )
        for attempt in range(3):
            owner = next(
                (r.get("Node") for r in _owners(bench) if r["Partition"] == partition),
                None,
            )
            if owner not in (N1, N2):
                break
            _retry_post(bench, owner, f"/save-capture?partition={partition}")
            try:
                wait_until(
                    lambda: _sequence(
                        _newest(bench, f"/registry/saves/newest?partition={partition}")
                    )
                    > before,
                    HANDOVER_TIMEOUT,
                    f"a fresh save of partition {partition}",
                )
                break
            except ClusterError:
                if attempt == 2:
                    raise


def churn(bench, leg: str, lost: list[int], new: list[int]) -> None:
    bench.record(f"churn-{leg}", {"lost": lost, "new": new})
    print(
        f"  {leg}: {len(lost)} entities of the main world gone, {len(new)} new",
        flush=True,
    )


def leg_main(bench, main: Path) -> dict:
    use(bench, main, "main")
    # bench.start_cluster() with the mods linked between the prepare and the start
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    bench_module.hostenv.repoint_cached_assets()
    stage_mods(bench)
    bench.cluster.start()
    bench.cluster.wait_ready(nodes=None, serving=True)
    bench.record("config-main", bench.cluster.handover_config(CONFIG))
    grids = {}
    for index, at in enumerate(SHIPS):
        grids[index] = spawn(bench, N1, ship_at(at), f"se2854-upgrade-{index}")
    found = wait_present(
        bench,
        [g for gs in grids.values() for g in gs],
        "main: the ships join partitions",
        120,
    )
    bench.check(
        "main: the four ships are in partitions",
        all(g in found for gs in grids.values() for g in gs),
        json.dumps({str(k): v for k, v in grids.items()}),
    )
    ships = [g for gs in grids.values() for g in gs]

    def members():
        partitions = {
            ship: max(
                node(bench, name, f"/partition-of?entity={ship}")["partition"]
                for name in (N1, N2)
            )
            for ship in ships
        }
        return partitions if all(partitions.values()) else None

    # A new grid joins its partition a little after the spawn; a drain before that saves the partition without it.
    joined = wait_until(members, 120, "main: the ships join partitions as members")
    bench.check("main: the four ships are partition members", True, json.dumps(joined))
    bench.quiesce()
    snapshot(bench)
    return {"grids": grids, "census": census(bench)}


def leg_ghosts(bench, ghosts: Path, before: dict) -> dict:
    result, state = shutdown(bench, "main")
    bench.expect_saved = [g for gs in before["grids"].values() for g in gs]
    use(bench, ghosts, "ghosts")
    warm_restart(bench, "ghosts", result, state)
    everything = list(before["census"])
    found = wait_present(
        bench, everything, "ghosts: every entity of the main world is back"
    )
    lost = [entity for entity in everything if entity not in found]
    ships = [g for gs in before["grids"].values() for g in gs]
    churn(bench, "ghosts", lost, [e for e in found if e not in before["census"]])
    bench.check(
        (
            "ghosts: the upgrade loaded every entity of the main world"
            if STRICT_WORLD
            else "ghosts: the upgrade loaded the rig's ships"
        ),
        not (lost if STRICT_WORLD else [e for e in lost if e in ships]),
        f"lost {lost}",
    )
    doubled = {entity: owners for entity, owners in found.items() if len(owners) > 1}
    bench.check(
        "ghosts: every entity is held once", not doubled, json.dumps(doubled)[:300]
    )
    rows = bench.cluster.get("/registry/units")
    bench.check(
        "ghosts: an upgraded world has no units", rows == [], json.dumps(rows)[:300]
    )
    bench.record(
        "config-ghosts", bench.cluster.handover_config({**CONFIG, **GHOST_CONFIG})
    )

    # The routes: ship 0 becomes a unit of the node that holds it, is granted and flipped to the other node.
    unit = before["grids"][0][0]
    owner = found[unit][0][0]
    target = other(owner)
    bench.cluster.post(f"/registry/units/create?unit={unit}&node={owner}")
    wait_until(
        lambda: units(bench, owner, unit)["role"] == "sim", 60, f"{owner} owns the unit"
    )
    wait_until(
        lambda: node(bench, owner, f"/partition-of?entity={unit}")["partition"] == 0,
        60,
        "the unit's ship leaves its partition",
    )
    grant = bench.cluster.post(f"/registry/units/grant?unit={unit}&target={target}")[
        "grant"
    ]
    wait_until(
        lambda: units(bench, target, unit)["role"] == "shadow"
        and units(bench, target, unit)["epoch"] == grant,
        60,
        f"{target} holds the shadow",
    )
    time.sleep(1.0)
    node(bench, owner, f"/unit-flip?unit={unit}", "POST")
    wait_until(
        lambda: units(bench, target, unit)["role"] == "sim",
        60,
        f"{target} simulates the unit",
    )
    states = {
        name: node(bench, name, f"/shadow-test-state?grid={unit}") for name in (N1, N2)
    }
    simulated = [name for name, s in states.items() if s["present"] and not s["ghost"]]
    bench.check(
        f"ghosts: the unit flipped to {target}, one simulated copy",
        simulated == [target],
        json.dumps(states),
    )

    # The first node shows ship 1 as a ghost of the node that holds it.
    watched = before["grids"][1][0]
    holder = found[watched][0][0]
    viewer = other(holder)
    node(
        bench,
        viewer,
        f"/ghost-watch?source={holder}&grid={watched}&detail=full",
        "POST",
    )
    shown = wait_until(
        lambda: next(
            (
                g
                for g in node(bench, viewer, "/ghosts")["ghosts"]
                if g["grid"] == watched and g["ghost"]
            ),
            None,
        ),
        60,
        f"{viewer} shows ship 1 as a ghost",
    )
    bench.check(
        f"ghosts: {viewer} shows ship 1 as a ghost", True, json.dumps(shown)[:200]
    )
    bench.record(
        "routes",
        {
            "unit": unit,
            "owner": owner,
            "target": target,
            "grant": grant,
            "ghost": shown,
        },
    )
    return {
        "unit": unit,
        "unitGrids": before["grids"][0],
        "ghost": shown["ghost"],
        "census": census(bench),
    }


def leg_rollback(bench, main: Path, before: dict, used: dict) -> None:
    result, state = shutdown(bench, "ghosts")
    bench.check(
        "ghosts: the Registry database holds the unit row",
        any(row.get("Unit") == used["unit"] for row in _values(state.get("Units"))),
    )
    bench.expect_saved = [g for i, gs in before["grids"].items() if i != 0 for g in gs]
    use(bench, main, "rollback")
    warm_restart(bench, "rollback", result, state)
    expected = [
        entity for entity in before["census"] if entity not in used["unitGrids"]
    ]
    found = wait_present(
        bench, expected, "rollback: every entity outside the unit is back"
    )
    lost = [entity for entity in expected if entity not in found]
    ships = [g for i, gs in before["grids"].items() if i != 0 for g in gs]
    churn(bench, "rollback", lost, [e for e in found if e not in before["census"]])
    bench.check(
        (
            "rollback: main loaded every entity outside the unit"
            if STRICT_WORLD
            else "rollback: main loaded the rig's ships outside the unit"
        ),
        not (lost if STRICT_WORLD else [e for e in lost if e in ships]),
        f"lost {lost}",
    )
    doubled = {entity: owners for entity, owners in found.items() if len(owners) > 1}
    bench.check(
        "rollback: every entity is held once", not doubled, json.dumps(doubled)[:300]
    )
    extra = [entity for entity in found if entity not in before["census"]]
    bench.check(
        "rollback: no saved ghost came back as an entity",
        used["ghost"] not in found and (not extra or not STRICT_WORLD),
        f"extra {extra}",
    )
    unit_back = [grid for grid in used["unitGrids"] if grid in found]
    bench.record("rollback-unit", {"unitGrids": used["unitGrids"], "loaded": unit_back})
    print(
        f"  rollback: the unit's ship {'came back' if unit_back else 'is not in the world'}",
        flush=True,
    )
    bench.cluster.handover_config(CONFIG)
    fresh = spawn(bench, N1, ship_at((800.0, 0.0, 600.0)), "se2854-upgrade-after")
    after = wait_present(bench, fresh, "rollback: a new ship joins a partition", 120)
    bench.check(
        "rollback: main serves, a new ship joins a partition",
        all(g in after for g in fresh),
        json.dumps(fresh),
    )
    bench.exercised(unitLostOnRollback=not unit_back, entities=len(before["census"]))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--main", type=Path, required=True)
    parser.add_argument("--ghosts", type=Path, required=True)
    parser.add_argument(
        "--world",
        type=Path,
        help="the world to start from (default: the package's example)",
    )
    parser.add_argument(
        "--workshop",
        type=Path,
        help="the world's Workshop mods: <id>.sbm or <id> folders",
    )
    parser.add_argument(
        "--plugins", type=Path, help="a folder of plugin folders the nodes run too"
    )
    parser.add_argument(
        "--at", default="0,0,0", help="x,y,z the ships are placed around"
    )
    args = parser.parse_args()
    global WORKSHOP, PLUGINS, AT, STRICT_WORLD
    STRICT_WORLD = args.world is None
    WORKSHOP = args.workshop.resolve() if args.workshop else None
    PLUGINS = (
        sorted(p.resolve() for p in args.plugins.iterdir() if p.is_dir())
        if args.plugins
        else []
    )
    AT = tuple(float(v) for v in args.at.split(","))
    for build in (args.main, args.ghosts):
        missing = [
            name
            for name in [
                *DLLS,
                "test-plugin/ClusterTestNode",
                "test-plugin/ClusterTestWA",
            ]
            if not (build / name).exists()
        ]
        if missing:
            parser.error(f"{build} lacks {missing}")
    # The rig swaps the test plugin with the build; the bench must not build its own.
    os.environ["CLUSTER_TEST_PLUGIN"] = "0"
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-upgrade")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        before = leg_main(bench, args.main.resolve())
        used = leg_ghosts(bench, args.ghosts.resolve(), before)
        leg_rollback(bench, args.main.resolve(), before, used)

    scenario.regular_nodes = 2
    if args.world:
        scenario.world_template = args.world.resolve()
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GHOST-UPGRADE",
        "SE-2854: upgrade an existing world to the ghost grids build, use it, roll back",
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
