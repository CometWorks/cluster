"""SE-2946: a fresh world starts on units, and a grid a player places survives a restart (P2-UNIT-FRESH).

    python Test/units_fresh_world_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 and one client. The bench starts the package's example world fresh: the split writes units-seed/
beside the world, and the CLI makes the new registry from it with ``--convert-units apply --fresh`` before the first
Gateway start. Checks:

- the split wrote units-seed/, the registry is in unit format 2 with no partition row, and the cluster serves;
- the client joins and spawns, and pastes a grid through the game's own paste event;
- the grid becomes a unit: a Registry row owned by the node that holds the client's body, which counts the grid in it;
- the client leaves and the cluster stops cleanly and starts again Warm, its stop marker naming the unit;
- the unit's row is still there, the client joins again, and the grid is back on one node, in the same unit, with the
  blocks it had. Placement loads it next to the player; if it has not within a minute, the rig pins it to node-1.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from convert_units_scenario import registry_counts
from scenarios_core import CLIENT_ID, _client_node, _unit_of
from unit_lifecycle_scenario import rows, state

N1, N2 = "node-1", "node-2"
NAME = "SE2946Fresh"
CONFIG = {"unit.saveSeconds": "2", "unit.saveMaxSeconds": "2"}
BLUEPRINT = (
    '<?xml version="1.0"?>\n<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
    'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><ShipBlueprints>'
    '<ShipBlueprint xsi:type="MyObjectBuilder_ShipBlueprintDefinition">'
    f'<Id Type="MyObjectBuilder_ShipBlueprintDefinition" Subtype="{NAME}" />'
    "<CubeGrids><CubeGrid><SubtypeName /><EntityId>0</EntityId>"
    "<PersistentFlags>InScene</PersistentFlags><GridSizeEnum>Large</GridSizeEnum><CubeBlocks>"
    '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">'
    '<SubtypeName>LargeBlockArmorBlock</SubtypeName><Min x="0" y="0" z="0" /></MyObjectBuilder_CubeBlock>'
    '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_BatteryBlock">'
    '<SubtypeName>LargeBlockBatteryBlock</SubtypeName><Min x="1" y="0" z="0" /></MyObjectBuilder_CubeBlock>'
    '<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">'
    '<SubtypeName>LargeBlockArmorBlock</SubtypeName><Min x="2" y="0" z="0" /></MyObjectBuilder_CubeBlock>'
    f"</CubeBlocks><DisplayName>{NAME}</DisplayName></CubeGrid></CubeGrids>"
    "</ShipBlueprint></ShipBlueprints></Definitions>\n"
)


def where(bench, grid: int) -> dict[str, dict]:
    """The nodes that simulate the grid (no ghost), with its unit there and its block count."""
    found = {}
    for name in (N1, N2):
        try:
            shown = bench.cluster.node(name, f"/shadow-test-state?grid={grid}")
            unit = state(bench, [grid], name)[grid]["unit"]
        except (
            Exception
        ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
            continue
        if shown.get("present") and not shown.get("ghost"):
            found[name] = {"unit": unit, "blocks": shown.get("blocks")}
    return found


def run(bench) -> None:
    bench.start_cluster()
    registry = bench.cluster.config.root / "gateway-registry"
    seed = bench.cluster.config.split_world / "units-seed"
    bench.check("the split wrote units-seed/", seed.is_dir(), str(seed))
    counts = registry_counts(registry)
    bench.record("registry-start", counts)
    bench.check(
        "the fresh registry is in unit format 2 with no partition row or save",
        counts["unitFormat"] == 2
        and counts["partitions"] == 0
        and counts["saves"] == 0,
        json.dumps(counts),
    )
    seeded = rows(bench)
    bench.record("seeded-units", seeded)
    bench.check(
        "the cluster serves the fresh world", True, f"{len(seeded)} units from the seed"
    )
    bench.record("config", bench.cluster.handover_config(CONFIG))

    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    here = wait_until(
        lambda: _client_node(bench), 60, "the Registry names the body's node"
    )
    bench.check("the client joins and spawns", True, f"body on {here}")
    api.set_admin_flag("creativeTools", True)
    time.sleep(2)
    pasted = api.paste_blueprint(xml=BLUEPRINT, own=True, timeout_seconds=90)
    bench.record("pasted", pasted)
    grid = pasted[0]["entityId"] if pasted else 0
    if not bench.check("the client pastes a grid", bool(grid), json.dumps(pasted)):
        return

    def unit_row():
        unit = _unit_of(bench, here, grid)
        row = rows(bench).get(unit) if unit else None
        if row and (row.get("Owner") or {}).get("Node") == here:
            return unit, row
        return None

    try:
        unit, row = wait_until(unit_row, 60, "the pasted grid becomes a unit")
    except ClusterError as error:
        bench.check(
            "the pasted grid becomes a unit of the body's node", False, str(error)
        )
        return
    before = where(bench, grid)
    bench.record("unit-before", {"unit": unit, "row": row, "nodes": before})
    blocks = (before.get(here) or {}).get("blocks")
    bench.check(
        "the pasted grid becomes a unit of the body's node, which counts it there",
        (before.get(here) or {}).get("unit") == unit and set(before) == {here},
        json.dumps({"unit": unit, "owner": row.get("Owner"), "nodes": before})[:400],
    )
    time.sleep(5)  # a unit save or two (unit.saveSeconds 2) before the stop

    bench.kill_client(CLIENT_ID)
    began = time.time()
    bench.check(
        "the cluster stops cleanly",
        bench.cluster.stop(grace=240),
        f"graceful stop in {time.time() - began:.0f} s",
    )
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.record("lifecycle", lifecycle)
    named = {
        u["Unit"] for u in (lifecycle.get("LastShutdown") or {}).get("Units") or []
    }
    bench.check(
        "the start after the stop is Warm, its stop marker naming the grid's unit",
        lifecycle.get("Startup") == 0 and unit in named,
        f"Startup {lifecycle.get('Startup')}, {len(named)} units named",
    )
    after = rows(bench).get(unit)
    bench.record("row-after", after)
    bench.check(
        "the grid's unit row is still in the Registry",
        after is not None,
        json.dumps(after)[:300],
    )

    api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.check(
        "the client joins the restarted cluster", True, f"body on {_client_node(bench)}"
    )
    how = "placement"
    try:
        wait_until(lambda: where(bench, grid) or None, 60, "the grid is loaded")
    except ClusterError:
        how = "pin"
        bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N1}")
        try:
            wait_until(
                lambda: where(bench, grid) or None, 120, "the pinned grid is loaded"
            )
        except ClusterError:
            pass
    back = where(bench, grid)
    bench.record("back", {"how": how, "nodes": back, "row": rows(bench).get(unit)})
    bench.check(
        "after the restart the grid is back on one node, in its unit, with its blocks",
        len(back) == 1
        and all(
            e.get("unit") == unit and e.get("blocks") == blocks for e in back.values()
        ),
        json.dumps({"how": how, "blocks": blocks, "nodes": back})[:400],
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-fresh")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-FRESH",
        "SE-2946: a fresh world starts on units and a placed grid survives a restart",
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
