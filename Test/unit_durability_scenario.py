"""SE-2942: unit saves survive a Registry crash, a node loss and a clean stop (P2-UNIT-DURABLE).

    python Test/unit_durability_scenario.py [--units 20]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. The Registry commits only when it must (CLUSTER_PERSIST_INTERVAL_SECONDS=3600), so a
unit save is on disk only if its answer waited for the commit. node-1 spawns --units stations far from the origin and
each one becomes a unit owned by node-1, saved every 5 s.

1. Registry crash, then node loss: stone goes into every station and node-1 saves them all. The Gateway is SIGKILLed
   at once and started again, then node-1 is SIGKILLed. node-2 takes the units over from the Registry's saves and
   must hold the stone: an answered save the crash lost would roll a station back, and node-1 would never have sent
   it again because it believed it saved.
2. Copies: the host holds a copy of every unit's current save (no unitCopiesBehind in the readiness report). node-2
   restarts on its data folder, takes the units over again and loads each one from that copy.
3. Clean stop: unit.saveSeconds goes to 600, so no periodic save runs, and more stone goes into every station. The
   cluster stops cleanly. The Registry must classify the stop as Warm with every unit in the manifest, and after the
   restart every station holds both loads: only the final saves of the stop carried the second one.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import signal
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _lines

N1, N2 = "node-1", "node-2"
FIRST_KG, SECOND_KG = 1000, 700


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method, timeout=120)


def rows(bench) -> dict[int, dict]:
    return {r["Unit"]: r for r in bench.cluster.get("/registry/units")}


def amount(bench, name: str, grid: int) -> float | None:
    state = node(bench, name, f"/shadow-test-state?grid={grid}")
    if not state.get("present") or state.get("ghost"):
        return None
    return sum(c["amount"] for c in state["containers"] if c["name"] == "shadow-a")


def saves(bench, name: str) -> int:
    return node(bench, name, "/ghosts")["shadow"]["unitSaves"]


def kill_gateway(bench) -> None:
    cluster = bench.cluster
    pattern = f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry"
    pids = cluster._pgrep(pattern)
    bench.check("the Gateway process is found", bool(pids), str(pids))
    for pid in pids:
        os.kill(pid, signal.SIGKILL)
    wait_until(lambda: not cluster._pgrep(pattern) or None, 30, "the killed Gateway to exit")
    cluster.restart_gateway()
    cluster.wait_node_log("gateway", "Gateway listening", timeout=120)
    wait_until(lambda: _try(lambda: cluster.get("/registry/nodes")), 60, "the restarted Registry to answer")


def _try(call):
    try:
        return call()
    except Exception:
        return None


def resumed(bench, grids: list[int], expected: float) -> dict[int, tuple[str, float | None]]:
    """Each unit's owner and its station's stone, once every owner simulates it."""
    seen: dict[int, tuple[str, float | None]] = {}

    def ready():
        table = rows(bench)
        for grid in grids:
            owner = table[grid]["Owner"]["Node"]
            got = _try(lambda: amount(bench, owner, grid)) if owner else None
            seen[grid] = (owner, got)
        return all(v[1] is not None for v in seen.values()) or None

    wait_until(ready, 300, "every unit simulated by its owner")
    return seen


def run(bench, units: int) -> None:
    os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = "3600"
    bench.start_cluster()
    # The units stay on node-1 until it is lost: placement (on by default since SE-2946) would move or unload them.
    bench.cluster.handover_config(
        {"offline.enabled": "false", "unit.placement": "false", "unit.saveSeconds": "5", "unit.saveMaxSeconds": "600"}
    )
    grids = []
    for i in range(units):
        spawned = node(bench, N1, f"/shadow-test-spawn?x={i * 150.0}&y=0&z=60000&owner=0&pb=0", "POST")
        grids.append(spawned["grid"])
    # SE-2939's unit pass makes each new grid a unit on its own (unit.lifecycle); create the rest.
    for grid in grids:
        if grid not in rows(bench):
            _try(lambda: bench.cluster.post(f"/registry/units/create?unit={grid}&node={N1}"))
    wait_until(
        lambda: all((rows(bench).get(g) or {}).get("Owner", {}).get("Node") == N1 for g in grids) or None,
        60,
        "every station is a unit of node-1",
    )
    wait_until(lambda: saves(bench, N1) >= units or None, 120, "every unit has its first save")
    base = {grid: amount(bench, N1, grid) for grid in grids}

    # 1. Registry crash right after the saves were answered, then the owner's loss.
    before = saves(bench, N1)
    node(bench, N1, f"/shadow-test-cargo?grids={','.join(map(str, grids))}&kg={FIRST_KG}", "POST")
    wait_until(lambda: saves(bench, N1) >= before + units or None, 60, "node-1 saved every changed unit")
    kill_gateway(bench)
    time.sleep(10)  # node-1 heartbeats into the restarted Registry; it has nothing new to save
    bench.cluster.kill(N1)
    wait_until(
        lambda: all(r["Owner"]["Node"] == N2 for r in rows(bench).values() if r["Unit"] in grids) or None,
        180,
        "node-2 owns every unit",
    )
    after_loss = resumed(bench, grids, FIRST_KG)
    short = {g: v for g, v in after_loss.items() if v[1] is None or v[1] < base[g] + FIRST_KG - 0.5}
    bench.record("after-loss", {str(g): v for g, v in after_loss.items()})
    bench.check(
        "Registry crash and node loss: every station resumes with the stone its answered save held",
        not short,
        f"{len(short)} of {units} short: {json.dumps({str(g): v for g, v in list(short.items())[:5]})}",
    )

    # 2. Copies: the host holds a copy of every unit's current save, and a node that takes the units over loads them
    # from it instead of reading the saves over the network.
    def behind() -> bool:
        return "unitCopiesBehind" in json.dumps(bench.cluster.get("/admin/v1/recovery-readiness"))

    _try(lambda: wait_until(lambda: not behind() or None, 180, "a copy of every unit's save on the host"))
    folder = bench.cluster.config.root / f"{N2}-data" / "cluster" / "unit-copies"
    files = sorted(folder.glob("U-*.json")) if folder.exists() else []
    bench.record("copies", [p.name for p in files])
    bench.check(
        "the host holds a copy of every unit's current save",
        not behind() and {int(p.name.split("-")[1]) for p in files} >= set(grids),
        f"{len({int(p.name.split('-')[1]) for p in files} & set(grids))} of {units} units, {len(files)} files",
    )
    local_before = len(_lines(bench, N2, r"loads from this host's copy"))
    bench.cluster.restart_node(N2)
    bench.cluster.wait_ready(nodes=[N2])
    after_restart = resumed(bench, grids, FIRST_KG)
    local = len(_lines(bench, N2, r"loads from this host's copy")) - local_before
    short = {g: v for g, v in after_restart.items() if v[1] is None or v[1] < base[g] + FIRST_KG - 0.5}
    bench.check(
        "a restarted node loads every unit from the host's copy, with its stone",
        not short and local >= units,
        f"{local} local loads, {len(short)} of {units} short",
    )

    # 3. A clean stop with changes no periodic save has written.
    bench.cluster.handover_config({"unit.saveSeconds": "600"})
    # The restarted node saves each unit once at its new epoch; wait until that is over.
    quiet = {"saves": -1, "since": time.time()}

    def settled():
        now = saves(bench, N2)
        if now != quiet["saves"]:
            quiet.update(saves=now, since=time.time())
        return time.time() - quiet["since"] >= 10 or None

    wait_until(settled, 180, "node-2's saves to settle")
    stopped_saves = saves(bench, N2)
    node(bench, N2, f"/shadow-test-cargo?grids={','.join(map(str, grids))}&kg={SECOND_KG}", "POST")
    time.sleep(3)
    bench.check("no periodic save ran after the second load", saves(bench, N2) == stopped_saves,
                f"{saves(bench, N2) - stopped_saves} saves")
    bench.check("the cluster stops cleanly", bench.cluster.stop(grace=180), "graceful stop")
    os.environ.pop("CLUSTER_PERSIST_INTERVAL_SECONDS", None)
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    lifecycle = bench.cluster.get("/registry/status").get("lifecycle") or {}
    last = lifecycle.get("LastShutdown") or {}
    bench.record("lifecycle", lifecycle)
    manifest = {u["Unit"] for u in last.get("Units") or []}
    bench.check(
        "the stop is Warm and its manifest names every unit",
        lifecycle.get("Startup") == 0 and set(grids) <= manifest,
        f"Startup {lifecycle.get('Startup')}, {len(set(grids) & manifest)} of {units} units, dirty {last.get('Dirty')}",
    )
    after_stop = resumed(bench, grids, FIRST_KG + SECOND_KG)
    short = {
        g: v for g, v in after_stop.items() if v[1] is None or v[1] < base[g] + FIRST_KG + SECOND_KG - 0.5
    }
    bench.record("after-stop", {str(g): v for g, v in after_stop.items()})
    bench.check(
        "clean stop: every station comes back with the stone loaded after its last periodic save",
        not short,
        f"{len(short)} of {units} short: {json.dumps({str(g): v for g, v in list(short.items())[:5]})}",
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--units", type=int, default=20)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-durability")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.units)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-DURABLE",
        "SE-2942: unit saves survive a Registry crash, a node loss and a clean stop",
        "2",
        results,
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error, "results": str(results)}))
    print(f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed")
    for item in outcome.checks:
        print(("ok     " if item.passed else "FAILED ") + item.label + (f" - {item.detail}" if item.detail else ""))
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
