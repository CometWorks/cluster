"""SE-2849: a ghost goes when its grid is gone, whatever became of a handover of its unit, and stays when a node is
only silent.

    python Test/ghost_end_scenario.py [--cases refused-delete,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, with flip_scenario.py's timeouts and a 60 s Registry lease, so a node that hangs for
30 s is not declared lost. node-1 simulates every unit at first; the ghosts looked at are the other node's.

  refused-delete   node-2 has a station in the way and refuses the unit twice (SE-3029). 30 s after the second time the
                   unit is deleted on node-1. The second answer to node-2's query names an owner epoch it has seen
  returned-delete  the grant is given back once, and the unit is deleted at once, before the shadow's query
  returned-close   the same with a grid the game closes, as when it is ground down or destroyed
  returned-merge   the same with a ship that docks: its unit ends, its grid lives on in the station's. The shadow ends,
                   and both ghosts go once the grids are gone
  member-delete    after a flip to node-2, one of the unit's two grids is deleted there: node-1 drops that ghost and
                   keeps the other
  docked-delete    a ship docked to a station, one unit, whose grant was given back once: the ship is deleted on node-1.
                   node-2 drops the ship's ghost and keeps the station's
  docked-close     the same with a ship the game closes, as when it is destroyed
  docked-both      the same with ship and station deleted one right after the other
  hung-node        node-1 hangs for 30 s: node-2 keeps every ghost of its grids
  hung-gateway     the Gateway hangs for 30 s, and node-1 with it: nobody answers node-2, which keeps every ghost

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
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import (
    CONFIG,
    N1,
    N2,
    OVERLAP_CONFIG,
    Case,
    clear_faults,
    fault,
    flips,
    node,
    obstacle,
    station,
    units,
)

CASES = [
    "refused-delete",
    "returned-delete",
    "returned-close",
    "returned-merge",
    "member-delete",
    "docked-delete",
    "docked-close",
    "docked-both",
    "hung-node",
    "hung-gateway",
]
LEASE_SECONDS = "60"
# The Registry names an ended unit's grids for 15 s; a silent ghost is asked about after ghost.leaseSeconds (10 s).
GONE_SECONDS = 25
HUNG_SECONDS = 30
CROWD = 20


def ghost(bench, name: str, grid: int) -> bool:
    state = station(bench, name, grid)
    return bool(state["present"] and state.get("ghost"))


def rows(bench) -> dict[int, dict]:
    return {row["Unit"]: row for row in bench.cluster.get("/registry/units")}


def give_back(bench, unit: int, overlap: bool = False) -> None:
    """Grants the unit to node-2, which doesn't take it: node-1 gives the grant back. Returns once the Registry has
    cleared it. Without ``overlap`` node-2's ack comes too late."""
    grant = bench.cluster.post(f"/registry/units/grant?unit={unit}&target={N2}")[
        "grant"
    ]
    wait_until(
        lambda: (u := units(bench, N2, unit))["role"] == "shadow"
        and u["epoch"] == grant
        and ghost(bench, N2, unit),
        30,
        f"node-2 holds the shadow of grant {grant}",
    )
    time.sleep(1)
    abandons = flips(bench, N1)["abandons"]
    if not overlap:
        fault(bench, N2, ackDelayMs=1500)
    node(bench, N1, f"/unit-flip?unit={unit}", "POST")
    wait_until(
        lambda: flips(bench, N1)["abandons"] > abandons, 40, "node-1 gives it back"
    )
    wait_until(
        lambda: rows(bench)[unit]["Grant"] is None, 10, "the Registry clears the grant"
    )


def delete(bench, grid: int) -> None:
    name = node(bench, N1, f"/lifecycle-test-state?ids={grid}")["entities"][0]["name"]
    query = urllib.parse.urlencode({"entityId": grid, "name": name})
    node(bench, N1, f"/grid-delete?{query}", "POST")


def close(bench, name: str, grid: int) -> None:
    node(bench, name, f"/lifecycle-test-close?grid={grid}", "POST")


def check_gone(bench, label: str, name: str, grids: list[int]) -> None:
    """The ghosts of the deleted grids go within GONE_SECONDS."""
    started = time.monotonic()
    left, seconds = grids, None
    while time.monotonic() - started < GONE_SECONDS:
        left = [grid for grid in grids if station(bench, name, grid)["present"]]
        if not left:
            seconds = round(time.monotonic() - started, 1)
            break
        time.sleep(0.5)
    bench.check(
        f"{label}: {name} drops the ghost within {GONE_SECONDS} s",
        not left,
        json.dumps(
            {
                "seconds": seconds,
                "left": left,
                "units": {grid: units(bench, name, grid)["role"] for grid in grids},
            }
        ),
    )


def check_ended(bench, label: str, unit: int) -> None:
    wait_until(lambda: unit not in rows(bench), 20, f"{label}: the unit's row ends")


def case_refused_delete(bench, index: int) -> None:
    case = Case(bench, "refused-delete", index, static=False)
    obstacle(bench, case, 1.0, 0.6, 0.4)
    for _ in range(2):
        give_back(bench, case.grid, overlap=True)
        time.sleep(8)  # the shadow's query (flip.queryMs) and its answer
    role = units(bench, N2, case.grid)["role"]
    bench.check(
        "refused-delete: node-2's shadow ends with the second grant",
        role == "ghost",
        role,
    )
    time.sleep(22)
    delete(bench, case.grid)
    check_ended(bench, "refused-delete", case.grid)
    check_gone(bench, "refused-delete", N2, [case.grid])


def case_returned_delete(bench, index: int) -> None:
    case = Case(bench, "returned-delete", index)
    give_back(bench, case.grid)
    delete(bench, case.grid)
    check_ended(bench, "returned-delete", case.grid)
    check_gone(bench, "returned-delete", N2, [case.grid])


def case_returned_close(bench, index: int) -> None:
    case = Case(bench, "returned-close", index)
    give_back(bench, case.grid)
    close(bench, N1, case.grid)
    check_ended(bench, "returned-close", case.grid)
    check_gone(bench, "returned-close", N2, [case.grid])


def spawn_pair(bench, label: str, index: int) -> tuple[dict, int, int]:
    """A station and a ship 10 m above its connector, two units of node-1; and the unit that stays when they dock and
    the one that ends."""
    pair = node(
        bench,
        N1,
        f"/lifecycle-test-pair?x={index * 20000.0}&y=0&z=0&lift=10",
        "POST",
    )
    both = [pair["station"], pair["ship"]]
    keeper, ended = min(both), max(both)
    wait_until(
        lambda: all(units(bench, N1, unit)["role"] == "sim" for unit in both),
        30,
        f"{label}: node-1 owns both units",
    )
    return pair, keeper, ended


def dock(bench, label: str, pair: dict, ended: int) -> None:
    node(
        bench, N1, f"/lifecycle-test-move?grid={pair['ship']}&dx=0&dy=-10&dz=0", "POST"
    )

    def docked():
        connector = pair["shipConnector"]
        node(bench, N1, f"/lifecycle-test-connect?connector={connector}", "POST")
        return ended not in rows(bench)

    wait_until(docked, 60, f"{label}: the two units are one")


def docked(bench, label: str, index: int, remove, both: bool = False) -> None:
    pair, keeper, ended = spawn_pair(bench, label, index)
    ship, base = pair["ship"], pair["station"]
    dock(bench, label, pair, ended)
    give_back(bench, keeper)
    time.sleep(
        8
    )  # the shadow's query and its answer: plain ghosts, with or without the fix
    shown = [grid for grid in (ship, base) if ghost(bench, N2, grid)]
    bench.check(
        f"{label}: node-2 shows ship and station as ghosts",
        len(shown) == 2,
        json.dumps({"shown": shown, "role": units(bench, N2, keeper)["role"]}),
    )
    remove(bench, ship)
    if both:
        remove(bench, base)
    check_gone(bench, label, N2, [ship, base] if both else [ship])
    if not both:
        time.sleep(15)
        bench.check(
            f"{label}: node-2 keeps the station's ghost", ghost(bench, N2, base)
        )


def case_docked_delete(bench, index: int) -> None:
    docked(bench, "docked-delete", index, delete)


def case_docked_close(bench, index: int) -> None:
    docked(bench, "docked-close", index, lambda bench, grid: close(bench, N1, grid))


def case_docked_both(bench, index: int) -> None:
    docked(bench, "docked-both", index, delete, both=True)


def case_returned_merge(bench, index: int) -> None:
    pair, keeper, ended = spawn_pair(bench, "returned-merge", index)
    both = [keeper, ended]
    give_back(bench, ended)
    dock(bench, "returned-merge", pair, ended)
    time.sleep(5)
    role = units(bench, N2, ended)["role"]
    bench.check("returned-merge: node-2's shadow ends", role == "ghost", role)
    for grid in both:
        close(bench, N1, grid)
    check_ended(bench, "returned-merge", keeper)
    check_gone(bench, "returned-merge", N2, [ended])


def case_member_delete(bench, index: int) -> None:
    case = Case(bench, "member-delete", index, rotor=True)
    held = node(bench, N1, f"/lifecycle-test-state?ids={case.grid}")["entities"][0]
    (top,) = [grid for grid in held["unitGrids"] if grid != case.grid]
    case.grant()
    case.flip()
    case.owner_is(N2)
    both = [case.grid, top]
    wait_until(
        lambda: all(ghost(bench, N1, grid) for grid in both),
        30,
        "member-delete: node-1 shows both grids",
    )
    close(bench, N2, top)
    check_gone(bench, "member-delete", N1, [top])
    time.sleep(15)
    bench.check(
        "member-delete: the unit and node-1's ghost of its other grid are there",
        case.grid in rows(bench) and ghost(bench, N1, case.grid),
        json.dumps(station(bench, N1, case.grid)),
    )


def hung(bench, label: str, index: int, gateway: bool) -> None:
    grids = [
        node(
            bench,
            N1,
            f"/shadow-test-spawn?x={index * 20000.0 + 200 * at}&y=0&z=0&owner=0&pb=0",
            "POST",
        )["grid"]
        for at in range(CROWD)
    ]
    wait_until(
        lambda: all(units(bench, N1, grid)["role"] == "sim" for grid in grids),
        60,
        f"{label}: node-1 owns the units",
    )
    give_back(bench, grids[0])
    for grid in grids[1:]:
        node(bench, N2, f"/ghost-watch?source={N1}&grid={grid}&keepIds=true", "POST")
    time.sleep(5)
    pids = [bench.cluster._node_pid(N1)]
    if gateway:
        root = re.escape(str(bench.cluster.config.root))
        pids += bench.cluster._pgrep(f"ClusterRegistry.*{root}")
    fewest = CROWD
    for pid in pids:
        os.kill(pid, signal.SIGSTOP)
    try:
        started = time.monotonic()
        while time.monotonic() - started < HUNG_SECONDS:
            fewest = min(fewest, sum(ghost(bench, N2, grid) for grid in grids))
            time.sleep(1)
    finally:
        for pid in reversed(pids):
            os.kill(pid, signal.SIGCONT)
    time.sleep(10)
    after = sum(ghost(bench, N2, grid) for grid in grids)
    bench.check(
        f"{label}: node-2 keeps all {CROWD} ghosts, during the {HUNG_SECONDS} s and after",
        fewest == CROWD and after == CROWD,
        json.dumps({"fewest": fewest, "after": after}),
    )


def case_hung_node(bench, index: int) -> None:
    hung(bench, "hung-node", index, gateway=False)


def case_hung_gateway(bench, index: int) -> None:
    hung(bench, "hung-gateway", index, gateway=True)


def run(bench, selected: list[str]) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                **CONFIG,
                **OVERLAP_CONFIG,
                "flip.overlapWaitSeconds": "1",
                # The node's delete route waits this long after a unit's load otherwise.
                "gridDelete.linkSettleSeconds": "0",
            }
        ),
    )
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name.replace("-", "_")](bench, index)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
        finally:
            clear_faults(bench)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    selected = [name for name in parser.parse_args().cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-end")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GHOST-END",
        "SE-2849: ghosts of deleted grids, and of a silent node",
        "2",
        results,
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
    if outcome.error:
        print(f"  !! {outcome.error}")
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
