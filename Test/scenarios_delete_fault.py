"""#1295: a graceful cluster stop ends clean although a drained grid's vanilla BeforeDelete throws.

octahedron-1191, 2026-10-21: four stops in a row lost a regular node half way through its drain. The drain
registered partition 651's Final, closed its grids, and MyCubeGrid.BeforeDelete threw a NullReferenceException
out of the game loop (PartitionPersistence.CloseWithHierarchy <- UpdateDrain). The node never reported Empty,
went Dead by lease expiry, and the CleanShutdown snapshot listed "node:<id>" as dirty.

One regular node + WA, no client. A 27-block grid is spawned far out (/trash-test-spawn) and waited for in a
partition node-1 owns; the test plugin arms a NullReferenceException in that grid's BeforeDelete
(/test-grid-delete-fault); the cluster stops the way the live one does (POST /registry/shutdown/graceful).

* ``P2-SAV-FAULT``     - GridDeleteFaultGuard on (the default): the fault is thrown and logged with its probe,
  node-1 still drains to Empty, the shutdown's Dirty list is empty, every process exits 0.
* ``P2-SAV-FAULT-RED`` - the same with CLUSTER_GRID_DELETE_GUARD=0: the fault reaches the drain's final pass
  unguarded. It proves the fixture reaches the fault. With partitions the node died there and the shutdown listed
  node:node-1 dirty, the live failure. A unit's final pass has taken the unit's state before it closes the grids,
  so it logs the fault and saves that state (SE-2947): node-1 drains to Empty and nothing is dirty. Before SE-2947
  the pass ended at the fault, node-1 stayed Closed for its 120 s patience and the shutdown answered 409.

SE-1491, octahedron-test 2026-11-14: a drain died the same way one physics step after its close, with a
NullReferenceException in MyPhysics.ProcessCollisionFilterRefreshes. The same fixture arms a stale entry in the
collision filter refresh queue at the grid's delete (/test-collision-filter-fault):

* ``P2-SAV-FILTER``     - CollisionFilterRefreshGuard on (the default): the entry is dropped and logged, node-1
  drains to Empty, nothing is dirty, every process exits 0.
* ``P2-SAV-FILTER-RED`` - the same with CLUSTER_COLLISION_FILTER_GUARD=0: node-1 dies with the live stack and the
  shutdown lists node:node-1 dirty.

SE-1964, the SE-1953 rehearsal 2026-11-26 and live since 11-18: the guarded fault threw in BeforeDelete's
MyEntities.Remove, which skips the grid systems' unregister, and the grid had gyros. MyEntity.Delete's
RaisePhysicsChanged then threw in MyGridGyroSystem.GridOnOnPhysicsChanged and ended the node after all. The
fixture adds a gyro and throws from a MyEntities.OnEntityRemove handler (at=remove):

* ``P2-SAV-REMOVE``     - the guard finishes the unregister: node-1 drains to Empty, nothing is dirty, every
  process exits 0, no NullReferenceException in the gyro system, and the guard's line keeps the frame that
  threw (the T-0404 timer finalizer on MyEntities.Remove used to cut it to "MyEntities.Remove_Patch1").
* ``P2-SAV-REMOVE-RED`` - the same with CLUSTER_GRID_DELETE_FINISH=0 (the guard as before SE-1964): the close
  throws in MyGridGyroSystem.GridOnOnPhysicsChanged, the live stack. The final pass logs it and saves the unit's
  state as above (SE-2947): node-1 drains to Empty and nothing is dirty.
"""

from __future__ import annotations

import json
import time

from cluster import ClusterError, wait_until
from scenarios import _all_partitions, _partition_of
from scenarios_core import _lines
from scenarios_recovery import RECOVERY_TIMEOUT

NODE = "node-1"
STARTED = [NODE, "wa-1"]
PROCESSES = (NODE, "wa-1", "gateway")
FAR = 600_000.0
GYRO_NRE = r"at Sandbox\.Game\.GameSystems\.MyGridGyroSystem\.GridOnOnPhysicsChanged"


def _require(bench, label: str, passed, detail: str = "") -> None:
    if not bench.check(label, bool(passed), detail[:500]):
        raise ClusterError(f"{label}: {detail[:500]}")


def _home(bench, grid: int) -> int | None:
    """The unit that holds the grid, once node-1 simulates it and the Registry says node-1 owns it."""
    unit = _partition_of(bench, NODE, grid)
    return unit if unit and _all_partitions(bench).get(unit) == NODE else None


def _alive(bench, name: str) -> bool:
    process = bench.cluster.processes.get(name)
    return process is not None and process.poll() is None


#: fault -> (test route, guard switch, the line the armed fault leaves, the guard's line). {grid} is filled in.
FAULTS = {
    "delete": (
        "/test-grid-delete-fault",
        "CLUSTER_GRID_DELETE_GUARD",
        r"test fault in MyCubeGrid.BeforeDelete of grid {grid}\b",
        r"grid delete fault: BeforeDelete of grid {grid}\b",
    ),
    "remove": (
        "/test-grid-delete-fault",
        "CLUSTER_GRID_DELETE_FINISH",
        r"test fault in MyEntities.Remove of grid {grid}\b",
        r"grid delete fault: BeforeDelete of grid {grid}\b",
    ),
    "filter": (
        "/test-collision-filter-fault",
        "CLUSTER_COLLISION_FILTER_GUARD",
        r"collision-filter-fault queued a stale refresh in the delete of grid {grid}\b",
        r"collision filter refresh dropped: null entry",
    ),
}


def _fault_run(bench, guard_on: bool, fault: str = "delete") -> dict:
    route, switch, thrown_line, guard_line = FAULTS[fault]
    if not guard_on:
        bench.cluster.config.node_env[switch] = "0"
    bench.start_cluster(nodes=STARTED)
    routes = bench.cluster.node(NODE, "/test-plugin").get("routes") or []
    _require(bench, f"setup: the test plugin serves {route}", f"POST {route}" in routes, f"{len(routes)} routes")
    grid = int(bench.cluster.node(NODE, f"/trash-test-spawn?x={FAR}&y=0&z=0&static=false&blocks=27", "POST")["grid"])
    try:
        partition = wait_until(lambda: _home(bench, grid), 90, f"grid {grid} in a partition {NODE} owns")
    except ClusterError:
        partition = None
    _require(bench, f"setup: grid {grid} is in a partition {NODE} owns", partition)
    arm = "&at=remove&gyro=true" if fault == "remove" else ""
    armed = bench.cluster.node(NODE, f"{route}?entity={grid}{arm}", "POST")
    bench.record("armed", armed)
    if fault == "remove":
        _require(bench, "setup: the grid has a gyro", (armed or {}).get("gyros") == 1, json.dumps(armed))
        time.sleep(2)  # a few frames: the idle gyro system deschedules, as the live grids' had

    shutdown = bench.cluster.post(
        f"/registry/shutdown/graceful?timeoutSeconds={RECOVERY_TIMEOUT}&forceAfterSeconds=0",
        timeout=RECOVERY_TIMEOUT + 30,
    )
    bench.record("shutdown", shutdown)
    try:
        wait_until(
            lambda: not any(_alive(bench, name) for name in PROCESSES), RECOVERY_TIMEOUT, "every process to exit"
        )
    except ClusterError:
        pass
    codes = {name: bench.cluster.processes[name].returncode for name in PROCESSES}
    last = (shutdown or {}).get("LastShutdown") or {}
    result = {
        "grid": grid,
        "partition": partition,
        "phase": (shutdown or {}).get("Phase"),
        "dirty": last.get("Dirty"),
        "codes": codes,
        "thrown": bool(_lines(bench, NODE, rf"-fault armed grid={grid}\b"))
        and bool(_lines(bench, NODE, thrown_line.format(grid=grid))),
        "guarded": _lines(bench, NODE, guard_line.format(grid=grid)),
        "crashed": bool(
            _lines(
                bench,
                NODE,
                r"at Sandbox\.Engine\.Physics\.MyPhysics\.ProcessCollisionFilterRefreshes",
            )
        ),
        "gyro_nre": bool(_lines(bench, NODE, GYRO_NRE)),
        "thrower_frame": bool(_lines(bench, NODE, r"at ClusterTestPlugin\.GridDeleteFaultRoutes\.")),
        "unloaded": bool(
            _lines(
                bench,
                NODE,
                rf"final state of unit {partition} taken at epoch .*its grids closed",
            )
        )
        and bool(_lines(bench, NODE, rf"final state of unit {partition} saved ")),
        "empty": bool(_lines(bench, NODE, r"drain finals registered; node Empty")),
        "close_fault": _lines(bench, NODE, rf"final pass: closing unit {partition} failed, its final state is saved"),
    }
    bench.record("result", result)
    bench.check("the shutdown completed (phase Down)", result["phase"] == 4, json.dumps(shutdown)[:300])
    bench.check("the armed fault was thrown in the drain's close of the grid", result["thrown"])
    return result


def p2_sav_filter(bench) -> None:
    r = _fault_run(bench, guard_on=True, fault="filter")
    bench.check("the guard dropped the stale refresh and logged it", bool(r["guarded"]), "no guard line")
    bench.check("no NullReferenceException in ProcessCollisionFilterRefreshes", not r["crashed"])
    bench.check(
        f"{NODE} unloaded the faulted unit and drained to Empty",
        r["unloaded"] and r["empty"],
        json.dumps(r)[:300],
    )
    bench.check("the shutdown left nothing dirty", r["dirty"] == [], json.dumps(r["dirty"]))
    for name, code in r["codes"].items():
        bench.check(f"{name} exited 0", code == 0, f"exit {code}")
    bench.exercised(guard="on", fault="filter", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


def p2_sav_filter_red(bench) -> None:
    """The earned red: with the guard off the stale entry must end node-1 with the live stack and leave it dirty."""
    r = _fault_run(bench, guard_on=False, fault="filter")
    bench.check("guard OFF: no guard line", not r["guarded"])
    bench.check("guard OFF: node-1 died in ProcessCollisionFilterRefreshes (the live stack)", r["crashed"])
    bench.check(f"guard OFF: {NODE} never drained to Empty", not r["empty"])
    bench.check(
        f"guard OFF: the shutdown lists node:{NODE} dirty", f"node:{NODE}" in (r["dirty"] or []), json.dumps(r["dirty"])
    )
    bench.exercised(guard="off", fault="filter", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


def p2_sav_fault(bench) -> None:
    r = _fault_run(bench, guard_on=True)
    bench.check(
        "the guard logged the fault with its probe",
        bool(r["guarded"]) and "blocks=27" in r["guarded"][0],
        (r["guarded"] or ["no guard line"])[0][:400],
    )
    bench.check(
        f"{NODE} unloaded the faulted unit and drained to Empty",
        r["unloaded"] and r["empty"],
        json.dumps(r)[:300],
    )
    bench.check("the shutdown left nothing dirty", r["dirty"] == [], json.dumps(r["dirty"]))
    for name, code in r["codes"].items():
        bench.check(f"{name} exited 0", code == 0, f"exit {code}")
    bench.exercised(guard="on", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


def _check_final_pass_kept(bench, r: dict, off: str) -> None:
    """SE-2947: the close threw in the final pass, which logged it, saved the unit's state and let the node drain."""
    bench.check(
        f"{off}: the final pass logged the fault of the close and went on",
        bool(r["close_fault"]),
        "no 'final pass: closing unit' line",
    )
    bench.check(
        f"{off}: {NODE} saved the faulted unit's final state and drained to Empty",
        r["unloaded"] and r["empty"],
        json.dumps(r)[:300],
    )
    bench.check(f"{off}: the shutdown left nothing dirty", r["dirty"] == [], json.dumps(r["dirty"]))
    for name, code in r["codes"].items():
        bench.check(f"{off}: {name} exited 0", code == 0, f"exit {code}")


def p2_sav_fault_red(bench) -> None:
    """The fixture's proof: with the guard off the fault reaches the final pass, which keeps the unit's save."""
    r = _fault_run(bench, guard_on=False)
    bench.check("guard OFF: no guard line", not r["guarded"])
    _check_final_pass_kept(bench, r, "guard OFF")
    bench.exercised(guard="off", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


def p2_sav_remove(bench) -> None:
    r = _fault_run(bench, guard_on=True, fault="remove")
    bench.check("the guard logged the fault", bool(r["guarded"]), "no guard line")
    bench.check(
        "the logged trace keeps the frame that threw, below MyEntities.Remove", r["thrower_frame"], json.dumps(r)[:300]
    )
    bench.check("no NullReferenceException in MyGridGyroSystem.GridOnOnPhysicsChanged", not r["gyro_nre"])
    bench.check(
        f"{NODE} unloaded the faulted unit and drained to Empty",
        r["unloaded"] and r["empty"],
        json.dumps(r)[:300],
    )
    bench.check("the shutdown left nothing dirty", r["dirty"] == [], json.dumps(r["dirty"]))
    for name, code in r["codes"].items():
        bench.check(f"{name} exited 0", code == 0, f"exit {code}")
    bench.exercised(finish="on", fault="remove", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


def p2_sav_remove_red(bench) -> None:
    """The fixture's proof: without the finish the close throws in the gyro system; the final pass keeps the save."""
    r = _fault_run(bench, guard_on=False, fault="remove")
    bench.check("finish OFF: the guard still logged the fault", bool(r["guarded"]), "no guard line")
    bench.check(
        "finish OFF: the close threw in MyGridGyroSystem.GridOnOnPhysicsChanged (the live stack)", r["gyro_nre"]
    )
    _check_final_pass_kept(bench, r, "finish OFF")
    bench.exercised(finish="off", fault="remove", grid=r["grid"], partition=r["partition"], dirty=r["dirty"])


SCENARIOS_DELETE_FAULT = {
    "P2-SAV-FAULT": (
        p2_sav_fault,
        "#1295: a graceful stop ends clean although a drained grid's BeforeDelete throws",
        "3",
    ),
    "P2-SAV-FAULT-RED": (
        p2_sav_fault_red,
        "#1295, SE-2947: the same with the guard off: the final pass keeps the unit's save",
        "3",
    ),
    "P2-SAV-FILTER": (
        p2_sav_filter,
        "SE-1491: a graceful stop ends clean although a drain's close leaves a stale collision filter refresh",
        "3",
    ),
    "P2-SAV-FILTER-RED": (p2_sav_filter_red, "SE-1491: the same with the guard off leaves the node dirty", "3"),
    "P2-SAV-REMOVE": (
        p2_sav_remove,
        "SE-1964: a graceful stop ends clean although a gyro grid's delete fault skips the grid systems' unregister",
        "3",
    ),
    "P2-SAV-REMOVE-RED": (
        p2_sav_remove_red,
        "SE-1964, SE-2947: the same without the guard's finish: the final pass keeps the unit's save",
        "3",
    ),
}
