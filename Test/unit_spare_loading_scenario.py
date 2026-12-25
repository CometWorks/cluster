"""SE-3066: a node dies while the hot spare is still loading its world: how long are the dead node's units away?

    python Test/unit_spare_loading_scenario.py   (Test/'s virtualenv, host.env done)

Node control on, WA + node-1 + node-2 and a hot spare, no client. The spare is recycled, and its replacement holds its
world load for LOAD_SECONDS (``CLUSTER_TEST_SLOW_LOAD_S``), as a large world does. As soon as the replacement is
registered as the spare, node-1 is SIGKILLed with STATIONS units on it. Node control promotes the spare for the dead
node, and from then on the Registry counts it as a regular node with few units, loaded or not.

Expected: node-2, which is ready, gets the units, and they run again within BACK_SECONDS. A unit given to the loading
node runs nowhere until that has its world: live, two of 20 units were away for 133 s, the others for about 30 s.

Prints how long each unit was away, a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import signal
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, LEASE_SECONDS, N1, N2, Case, row
from scenarios_core import _lines

STATIONS = 8
LOAD_SECONDS = 90
BACK_SECONDS = 45


def registered(bench) -> dict[str, dict]:
    return {r["Node"]: r for r in bench.cluster.get("/registry/nodes")}


def step(bench) -> None:
    try:
        bench.cluster.actualize_step()
    except Exception as exception:  # noqa: BLE001 - a step can meet a node as it ends
        print(f"actualize: {exception}", flush=True)


def simulates(bench, name: str, grid: int) -> bool:
    """Asked on the game thread: /units names the unit's role on a node that is still loading, where nothing runs."""
    try:
        state = bench.cluster.node(name, f"/shadow-test-state?grid={grid}", timeout=5)
        return bool(state.get("present")) and not state.get("ghost")
    except Exception:  # noqa: BLE001 - a dead or loading node doesn't answer
        return False


def loading_spare(bench) -> str:
    """Recycles the spare; returns its replacement once that is registered as the spare, its world still loading."""
    old = registered(bench)
    spare = next(name for name, r in old.items() if r.get("Spare"))
    bench.cluster.config.node_env["CLUSTER_TEST_SLOW_LOAD_S"] = str(LOAD_SECONDS)
    bench.record(
        "recycle", bench.cluster.nodes_stop("recycle", spare, reason="SE-3066")
    )

    def replaced():
        step(bench)
        return next(
            (
                name
                for name, r in registered(bench).items()
                if name not in old
                and r.get("Spare")
                and r.get("State") in (0, "Active")
            ),
            None,
        )

    return wait_until(
        replaced, 300, "the spare's replacement is registered as the spare"
    )


def scenario(bench) -> None:
    bench.start_cluster()
    # Nothing moves or unloads a unit but the crash.
    bench.record("config", bench.cluster.handover_config(CONFIG))
    cases = [Case(bench, f"station {i}", i) for i in range(1, STATIONS + 1)]
    grids = {case.grid: case.name for case in cases}
    time.sleep(6)  # every unit has a save
    late = loading_spare(bench)
    held = r"slow load: holding the game thread"
    wait_until(
        lambda: _lines(bench, late, held), 120, f"{late} holds its load", interval=0.2
    )
    loading_since = time.monotonic()
    before = registered(bench)
    owners = {grid: row(bench, grid)["Owner"]["Node"] for grid in grids}
    bench.check(
        f"setup: node-1 has the {STATIONS} units",
        set(owners.values()) == {N1},
        json.dumps(owners),
    )
    bench.check(
        f"setup: {late} is the spare and still loading",
        before[late].get("Spare") and not _lines(bench, late, "slow load: done"),
        json.dumps(before[late]),
    )
    os.kill(bench.cluster._node_pid(N1), signal.SIGKILL)
    killed = time.monotonic()
    back: dict[int, tuple[float, str]] = {}
    given: dict[int, list] = {grid: [] for grid in grids}
    promoted = ready = None
    while time.monotonic() < killed + LOAD_SECONDS + 150 and len(back) < len(grids):
        step(bench)
        now = round(time.monotonic() - killed, 1)
        if promoted is None and not registered(bench).get(late, {}).get("Spare", True):
            promoted = now
        if ready is None and _lines(bench, late, "slow load: done"):
            ready = now
        for grid in grids:
            if grid in back:
                continue
            owner = row(bench, grid)["Owner"]["Node"]
            if owner != N1 and (not given[grid] or given[grid][-1][1] != owner):
                given[grid].append((now, owner))
            if owner == late and ready is None:
                continue
            if owner != N1 and simulates(bench, owner, grid):
                back[grid] = (round(time.monotonic() - killed, 1), owner)
        time.sleep(0.5)
    result = {
        "loadingNode": late,
        "heldForSecondsBeforeTheKill": round(killed - loading_since, 1),
        "promotedS": promoted,
        "loadHeldUntilS": ready,
        "given": {grids[g]: v for g, v in given.items()},
        "back": {grids[g]: v for g, v in back.items()},
        "gateway": _lines(bench, "gateway", rf"{late}|{N1}\b.*[Dd]ead")[-40:],
    }
    bench.record("spare-loading", result)
    for grid, name in grids.items():
        print(f"{name}: given {given[grid]}, back {back.get(grid)}", flush=True)
    bench.check(
        "every unit of the dead node runs again",
        len(back) == len(grids),
        json.dumps(result["back"]),
    )
    to_late = [grids[g] for g, v in given.items() if any(n == late for _, n in v)]
    bench.check(
        f"no unit was given to {late} while it loaded and {N2} was ready",
        not to_late,
        f"{len(to_late)} of {len(grids)}: {to_late}",
    )
    slowest = max((seconds for seconds, _ in back.values()), default=0)
    bench.check(
        f"every unit runs again within {BACK_SECONDS} s",
        len(back) == len(grids) and slowest <= BACK_SECONDS,
        f"slowest {slowest} s, the spare promoted after {promoted} s",
    )
    bench.exercised(
        killed=N1, loading=late, slowestS=slowest, toLoadingNode=len(to_late)
    )


scenario.regular_nodes = 2
scenario.node_control = True
scenario.spare_nodes = 1


def main() -> int:
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-spare-loading")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-SPARE-LOADING",
        "SE-3066: a node dies while the hot spare is still loading",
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
