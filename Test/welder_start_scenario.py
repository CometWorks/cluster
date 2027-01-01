"""SE-3316: welders that are on go on working after a node change, and after the base was unloaded and loaded.

    MODS_SOURCE=folder python Test/welder_start_scenario.py

WA + node-1 + node-2, no client. MODS_SOURCE as for first_build_scenario.py (ToolCore and OmniArc). Four bases with
four welders that are on: vanilla or Omni Arc ones, with and without a safe zone that allows welding. With the zone each node
builds the base again at the start; without it the base goes on in place. Each base changes the node there and back and is loaded
on the other node and back. Afterwards every welder must be on, working and running, without being switched off and on, and
together they must weld four damaged armor blocks.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from first_build_scenario import OTHER, install_mods, world
from flip_scenario import CONFIG, N1, N2, node, row, units

WELD_SECONDS = 15


def stopped(state: dict, omni: int) -> list[str]:
    """What is wrong with the welders, empty when all run."""
    if not state.get("present"):
        return ["not there"]
    kind = "omni" if omni else "vanilla"
    bad = [f"{kind} {len(state[kind])} of 4"] if len(state[kind]) != 4 else []
    if len(state["targets"]) != 4 or min(state["targets"]) < 1:
        bad.append(f"armor welded to {state['targets']}, plates {state['plates']}")
    for one in state["vanilla"]:
        if not (one["on"] and one["working"] and one["started"] and one["updates"] and one["idleMs"] < 1500):
            bad.append(f"vanilla {one}")
    for one in state["omni"]:
        if not (one["on"] and one["working"] and one["active"] and one["tracks"] and one["powered"]):
            bad.append(f"omni {one}")
    return bad


def scenario(bench) -> None:
    processes = [N1, N2, "wa-1"]
    bench.cluster.config.world_template = world(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    install_mods(bench, processes)
    bench.cluster.start(processes)
    bench.cluster.wait_ready(nodes=processes)
    bench.cluster.handover_config(CONFIG)
    time.sleep(10)
    post = bench.cluster.post

    for index, (zone, omni) in enumerate(((0, 0), (0, 1), (1, 0), (1, 1))):
        name = ("Omni Arc" if omni else "vanilla") + (" base with a zone" if zone else " base")
        grid = node(bench, N1, f"/welder-start-spawn?x={(index + 1) * 200000}&zone={zone}&omni={omni}", "POST")["grid"]
        state = lambda at: node(bench, at, f"/welder-start-state?grid={grid}")  # noqa: E731
        time.sleep(4)
        node(bench, N1, f"/welder-start-on?grid={grid}", "POST")
        try:
            post(f"/registry/units/create?unit={grid}&node={N1}")
        except Exception as exception:  # noqa: BLE001 - the unit pass was faster
            if "already has an owner row" not in str(exception):
                raise
        wait_until(lambda: units(bench, N1, grid)["role"] == "sim", 60, f"{name}: node-1 owns it")
        node(bench, N1, f"/welder-start-damage?grid={grid}", "POST")
        time.sleep(WELD_SECONDS)
        bad = stopped(state(N1), omni)
        bench.record(f"{name} at the start", state(N1))
        bench.check(f"{name}: all welders run at first", not bad, json.dumps(bad))

        def change(target: str) -> None:
            source = OTHER[target]

            def shadow() -> bool:
                if row(bench, grid)["Grant"] is None:
                    post(f"/registry/units/grant?unit={grid}&target={target}")
                return units(bench, target, grid)["role"] == "shadow" and state(target)["present"]

            wait_until(shadow, 60, f"{name}: shadow on {target}", 1)
            time.sleep(5)
            bench.record(f"{name} shadow on {target}", state(target))
            node(bench, source, f"/unit-flip?unit={grid}", "POST")

        def load(target: str) -> None:
            post(f"/registry/units/unload?unit={grid}")
            wait_until(lambda: row(bench, grid)["Offline"], 90, f"{name}: offline")
            time.sleep(3)
            post(f"/registry/units/load?unit={grid}&node={target}")

        for label, step, target in (
            ("node change", change, N2),
            ("node change back", change, N1),
            ("load", load, N2),
            ("load back", load, N1),
        ):
            step(target)
            wait_until(
                lambda: units(bench, target, grid)["role"] == "sim" and state(target)["present"],
                90,
                f"{name}, {label}: {target} simulates it",
                0.25,
            )
            node(bench, target, f"/welder-start-damage?grid={grid}", "POST")
            time.sleep(WELD_SECONDS)
            after = state(target)
            bench.record(f"{name} {label}", after)
            bad = stopped(after, omni)
            bench.check(f"{name}, {label}: all welders run", not bad, json.dumps(bad or after["zones"])[:900])
            # A welder that stopped must not hide what the next step does.
            if bad and after["present"]:
                node(bench, target, f"/welder-start-on?grid={grid}", "POST")
                time.sleep(3)


def main() -> int:
    scenario.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-welder-start")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario, "P2-WELDER-START", "SE-3316: welders run on after a node change", "2", results
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} - {str(item.detail)[:900]}")
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
