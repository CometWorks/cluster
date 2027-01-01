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
  late-over        the same, with the Registry's messages to node-2 9 s late: when it hears that the ship's grant is over,
                   it already holds a shadow of the station's unit with the ship in it. That shadow stays whole, no ghost
                   is built again (a blink), and the flip hands over both grids
  member-delete    after a flip to node-2, one of the unit's two grids is deleted there: node-1 drops that ghost and
                   keeps the other
  docked-delete    a ship docked to a station, one unit with the station's id, whose grant was given back once: the
                   ship is closed on node-1, as a player's delete and a destroyed ship do. node-2 drops the ship's ghost
                   and keeps the station's
  docked-root      the same, but the station is closed: the unit ends and the ship gets a new one
  docked-both      the same with ship and station closed one right after the other
  hung-node        node-1 hangs for 30 s: node-2 keeps every ghost of its grids
  hung-gateway     the Gateway hangs for 30 s, and node-1 with it: nobody answers node-2, which keeps every ghost
  gateway-restart  the Gateway is killed and started again: no ghost of the 20 closes or is built again on node-2
  gateway-swap     the same for a planned swap (POST /admin/v1/gateway/swap) onto the same build
  unloaded         the 20 units are unloaded: node-2 keeps their ghosts for 50 s without a blink, then drops them
                   (SE-3169), and a load builds the grids again
  moved-unloaded   three units go to node-2, whose grids node-1 then shows as ghosts, with no player near. One is
                   unloaded: node-1 drops its ghost, and a load on node-1 builds the grid once. One is unloaded and
                   loaded on node-1 at once: the Registry's answer to node-1's question must not take the new grid. The
                   third stays loaded, and so does its ghost, until it flips back
  moved-on         a unit goes from node-1 to node-2 and on to node-3, with no player near (SE-3336). node-1's ghost
                   follows it to node-3 and becomes a shell from there; before, it asked node-2 every second for good
  moved-on-many    SE-3359, the live case: the same with a unit of 80 grids that moves twice within 40 s
  moved-on-near    the same, but node-1's 80 ghosts are shells and a viewer comes to node-1 as the unit reaches node-3:
                   it wants the full grids at once, and node-2 has none. The refusals end within 20 s
  moved-on-unloaded  the same 80 grids, unloaded on node-3 before node-1 asks for their shells: nobody has them for the
                   minute node-1 keeps the ghosts. It asks each time after a longer pause
  moved-on-client  the same with a stock client whose body stays on node-1 beside the unit, and with placement on, as
                   only that tells node-1 which grids are near its players. Runs only when named, as does the next one
  moved-on-arrival the player is 15 km away while the unit moves, node-1's ghosts are shells, and then comes to it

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
from pathlib import Path

import bench as bench_module
import mixed_bench
from cluster import ClusterError, wait_until
from flip_scenario import (
    CONFIG,
    N1,
    N2,
    OVERLAP_CONFIG,
    Case,
    admin,
    clear_faults,
    fault,
    flips,
    node,
    obstacle,
    station,
    units,
)
from ghost_seat_request_scenario import HOP_OFF
from scenarios_core import _character_rows, _move_unit
from scenarios_planet import CLIENT_ID

CASES = [
    "refused-delete",
    "returned-delete",
    "returned-close",
    "returned-merge",
    "late-over",
    "member-delete",
    "docked-delete",
    "docked-root",
    "docked-both",
    "hung-node",
    "hung-gateway",
    "gateway-restart",
    "gateway-swap",
    "unloaded",
    "moved-unloaded",
    "moved-on",
    "moved-on-many",
    "moved-on-near",
    "moved-on-unloaded",
]
CLIENT_CASES = ["moved-on-client", "moved-on-arrival"]
N3 = "node-3"
LEASE_SECONDS = "60"
# The Registry names an ended unit's grids for 15 s; a silent ghost is asked about after ghost.leaseSeconds (10 s).
GONE_SECONDS = 25
# A unit offline for a moment keeps its ghosts; the Registry names its grids after 60 s (OfflineGhostsFor).
OFFLINE_KEPT_SECONDS, OFFLINE_GONE_SECONDS = 50, 90
HUNG_SECONDS = 30
SHELL_AFTER_SECONDS = 20
ROTORS = 79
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
    answer = node(bench, N1, f"/grid-delete?{query}", "POST")
    if not answer["deleted"]:
        raise RuntimeError(f"node-1 did not delete grid {grid}: {answer}")


def close(bench, name: str, grid: int) -> None:
    node(bench, name, f"/lifecycle-test-close?grid={grid}", "POST")


def check_gone(
    bench, label: str, name: str, grids: list[int], within: float = GONE_SECONDS
) -> None:
    """The ghosts of the deleted or offline grids go in time."""
    started = time.monotonic()
    left, seconds = grids, None
    while time.monotonic() - started < within:
        left = [grid for grid in grids if station(bench, name, grid)["present"]]
        if not left:
            seconds = round(time.monotonic() - started, 1)
            break
        time.sleep(0.5)
    bench.check(
        f"{label}: {name} drops the ghost within {within} s",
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


def docked(bench, label: str, index: int, *gone: str) -> None:
    pair, keeper, ended = spawn_pair(bench, label, index)
    dock(bench, label, pair, ended)
    give_back(bench, keeper)
    time.sleep(
        8
    )  # the shadow's query and its answer: plain ghosts, with or without the fix
    both = [pair["station"], pair["ship"]]
    shown = [grid for grid in both if ghost(bench, N2, grid)]
    bench.check(
        f"{label}: node-2 shows ship and station as ghosts",
        shown == both and keeper == pair["station"],
        json.dumps({"pair": pair, "shown": shown}),
    )
    removed = [pair[name] for name in gone]
    for grid in removed:
        close(bench, N1, grid)
    check_gone(bench, label, N2, removed)
    kept = [grid for grid in both if grid not in removed]
    if kept:
        time.sleep(15)
        bench.check(
            f"{label}: node-2 keeps the other grid's ghost",
            all(ghost(bench, N2, grid) for grid in kept),
        )


def case_docked_delete(bench, index: int) -> None:
    docked(bench, "docked-delete", index, "ship")


def case_docked_root(bench, index: int) -> None:
    docked(bench, "docked-root", index, "station")


def case_docked_both(bench, index: int) -> None:
    docked(bench, "docked-both", index, "ship", "station")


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


def case_late_over(bench, index: int) -> None:
    pair, keeper, ended = spawn_pair(bench, "late-over", index)
    both = [keeper, ended]
    blocks = {grid: station(bench, N1, grid)["blocks"] for grid in both}

    def shadowed() -> dict[int, int]:
        return {
            row["grid"]: row["unit"]
            for row in node(bench, N2, "/ghosts")["ghosts"]
            if row["grid"] in both
        }

    fault(bench, N2, messageDelayMs=9000)
    give_back(bench, ended)
    fault(bench, N2, ackDelayMs=0)
    dock(bench, "late-over", pair, ended)
    bench.cluster.post(f"/registry/units/grant?unit={keeper}&target={N2}")
    want = {grid: keeper for grid in both}
    wait_until(
        lambda: shadowed() == want, 20, "late-over: node-2 shadows the merged unit"
    )
    time.sleep(1.5)
    churned(bench, index * 20000.0, reset=True)
    early = units(bench, N2, ended)["role"]
    wait_until(
        lambda: units(bench, N2, ended)["role"] == "ghost",
        20,
        "late-over: node-2 hears about the ship's grant",
    )
    time.sleep(3)
    now, churn = shadowed(), churned(bench, index * 20000.0)
    bench.check(
        "late-over: the merged unit's shadow keeps both grids and builds none again",
        early == "shadow" and now == want and not any(churn.values()),
        json.dumps({"before": early, "units": now, "merged": keeper, "churn": churn}),
    )
    fault(bench, N2, messageDelayMs=0)
    time.sleep(10)
    node(bench, N1, f"/unit-flip?unit={keeper}", "POST")
    wait_until(
        lambda: units(bench, N2, keeper)["role"] == "sim", 60, "late-over: the flip"
    )
    time.sleep(3)
    states = {grid: station(bench, N2, grid) for grid in both}
    bench.check(
        "late-over: node-2 simulates both grids with every block",
        all(
            state["present"] and not state["ghost"] and state["blocks"] == blocks[grid]
            for grid, state in states.items()
        ),
        json.dumps({"blocks": blocks, "node-2": states}),
    )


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


def crowd(bench, label: str, index: int) -> list[int]:
    """CROWD units of node-1, each shown as a ghost on node-2; the first one is a returned grant's."""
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
    return grids


def hung(bench, label: str, index: int, gateway: bool) -> None:
    grids = crowd(bench, label, index)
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


def churned(bench, x: float, reset: bool = False) -> dict:
    """The grids node-2 added and removed within 5 km of x since the last reset: a removal is a blink for a player."""
    query = f"x={x}&y=0&z=0&radius=5000&reset={int(reset)}"
    counts = node(bench, N2, f"/entity-churn?{query}")
    return {key: value for key, value in counts.items() if isinstance(value, int)}


def asked(bench) -> int:
    return node(bench, N2, "/ghosts")["silentAsked"]


def without_blink(bench, label: str, index: int, disturb, seconds: float) -> list[int]:
    grids = crowd(bench, label, index)
    churned(bench, index * 20000.0 + 100 * CROWD, reset=True)
    before = asked(bench)
    disturb(bench, grids)
    started, fewest = time.monotonic(), CROWD
    while time.monotonic() - started < seconds:
        fewest = min(fewest, sum(ghost(bench, N2, grid) for grid in grids))
        time.sleep(0.5)
    counts = churned(bench, index * 20000.0 + 100 * CROWD)
    questions = asked(bench) - before
    bench.check(
        f"{label}: node-2 keeps all {CROWD} ghosts for {seconds:.0f} s and builds none again",
        fewest == CROWD and not any(counts.values()),
        json.dumps(
            {
                "fewest": fewest,
                "churn": counts,
                "asked": questions,
                "askedPerGhostAndMinute": round(questions / CROWD / seconds * 60, 1),
            }
        ),
    )
    return grids


def restart_gateway(bench, _grids: list[int]) -> None:
    root = re.escape(str(bench.cluster.config.root))
    pattern = f"ClusterRegistry.*{root}/gateway-registry"
    for pid in bench.cluster._pgrep(pattern):
        os.kill(pid, signal.SIGKILL)
    wait_until(lambda: not bench.cluster._pgrep(pattern), 30, "the Gateway exits")
    bench.cluster.restart_gateway()
    wait_until(lambda: answers(bench), 120, "the Gateway answers again")


def answers(bench) -> bool:
    try:
        return bool(bench.cluster.get("/registry/nodes"))
    except Exception:  # noqa: BLE001 - not listening yet
        return False


def swap_gateway(bench, _grids: list[int]) -> None:
    """As mixed_bench.py does it: the old process exits, a new one starts on the same arguments without --paused."""
    cluster = bench.cluster
    package = Path(os.environ["CLUSTER_PACKAGE"])
    admin(
        bench,
        "/gateway/swap",
        "POST",
        {"compatibility": mixed_bench._contract_text(package)},
    )
    code = cluster.processes["gateway"].wait(timeout=130)
    launch = bench.gateway_launch
    argv = [arg for arg in launch["argv"] if arg != "--paused"]
    cluster._spawn("gateway", argv, launch["env"])

    def thawed():
        try:
            row = admin(bench, "/gateway/swap")
        except Exception:  # noqa: BLE001 - not listening yet
            return None
        return not row["frozen"] and not row["running"] and row

    row = wait_until(thawed, 130, "the new Gateway thaws")
    bench.check(
        "gateway-swap: the old Gateway exited with 0 and the new one runs",
        code == 0,
        json.dumps({"exit": code, "lastSwap": row.get("lastSwap")})[:400],
    )


def unload_all(bench, grids: list[int]) -> None:
    for grid in grids:
        bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(
        lambda: all(rows(bench)[grid]["Offline"] for grid in grids),
        120,
        "the units are offline",
    )


def case_gateway_restart(bench, index: int) -> None:
    without_blink(bench, "gateway-restart", index, restart_gateway, 60)


def case_gateway_swap(bench, index: int) -> None:
    without_blink(bench, "gateway-swap", index, swap_gateway, 60)


def load(bench, label: str, grids: list[int], blocks: dict[int, int]) -> None:
    """Loads the units on node-1 and checks 20 s later, longer than a late answer takes, that they are whole there."""
    for grid in grids:
        bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")
    wait_until(
        lambda: all(units(bench, N1, grid)["role"] == "sim" for grid in grids),
        60,
        f"{label}: node-1 simulates the loaded units",
    )
    time.sleep(20)
    states = {grid: station(bench, N1, grid) for grid in grids}
    bench.check(
        f"{label}: node-1 has the loaded grids, whole and simulated",
        all(
            state["present"] and not state["ghost"] and state["blocks"] == blocks[grid]
            for grid, state in states.items()
        ),
        json.dumps(states)[:400],
    )


def case_unloaded(bench, index: int) -> None:
    blocks = {}

    def unload(bench, grids: list[int]) -> None:
        blocks.update({grid: station(bench, N1, grid)["blocks"] for grid in grids})
        unload_all(bench, grids)

    grids = without_blink(bench, "unloaded", index, unload, OFFLINE_KEPT_SECONDS)
    check_gone(
        bench, "unloaded", N2, grids, OFFLINE_GONE_SECONDS - OFFLINE_KEPT_SECONDS
    )
    load(bench, "unloaded", grids, blocks)


def case_moved_unloaded(bench, index: int) -> None:
    label = "moved-unloaded"
    cases = [Case(bench, label, index, offset=200.0 * at) for at in range(3)]
    for case in cases:
        case.grant()
        case.flip()
        case.owner_is(N2)
    parked, quick, stays = [case.grid for case in cases]
    blocks = {case.grid: station(bench, N2, case.grid)["blocks"] for case in cases}
    wait_until(
        lambda: all(ghost(bench, N1, grid) for grid in blocks),
        30,
        f"{label}: node-1 shows the units as ghosts",
    )
    time.sleep(15)
    bench.check(
        f"{label}: node-1 keeps the ghosts of loaded units",
        all(ghost(bench, N1, grid) for grid in blocks),
    )
    unload_all(bench, [quick])
    load(bench, f"{label}, at once", [quick], blocks)
    unload_all(bench, [parked])
    check_gone(bench, label, N1, [parked], OFFLINE_GONE_SECONDS)
    bench.check(
        f"{label}: the ghost of the unit that stays loaded is there",
        ghost(bench, N1, stays),
    )
    load(bench, label, [parked], blocks)
    bench.check(
        f"{label}: node-2 has no copy of the grid that is node-1's again",
        not station(bench, N2, parked)["present"],
    )
    cases[2].grant(N1)
    cases[2].flip(N2)
    cases[2].owner_is(N1)


def ghost_row(bench, name: str, grid: int) -> dict:
    ghosts = node(bench, name, "/ghosts")["ghosts"]
    return next((row for row in ghosts if row["grid"] == grid), {})


def refusals(bench, name: str, grid: int) -> int:
    """How often the node could not build its ghost of the grid again, by its log."""
    return sum(
        path.read_text(errors="replace").count(f"rebuild of ghost {grid} failed")
        for path in bench.run_root.glob(f"{name}.log*")
    )


def case_moved_on(bench, index: int) -> None:
    label = "moved-on"
    case = Case(bench, label, index)
    case.grant(N2)
    case.flip(N1)
    case.owner_is(N2)
    wait_until(
        lambda: ghost_row(bench, N1, case.grid).get("source") == N2,
        30,
        f"{label}: node-1 shows node-2's unit",
    )
    case.grant(N3)
    case.flip(N2)
    case.owner_is(N3)
    time.sleep(SHELL_AFTER_SECONDS + 20)
    row = ghost_row(bench, N1, case.grid)
    refused = refusals(bench, N1, case.grid)
    bench.check(
        f"{label}: node-1's ghost follows the unit to node-3",
        row.get("source") == N3,
        json.dumps(row),
    )
    bench.check(
        f"{label}: it gets node-3's poses",
        0 <= row.get("poseAgeMs", -1) < 5000,
        f"{row.get('poseAgeMs')} ms",
    )
    bench.check(
        f"{label}: node-1 asked no wrong node for a snapshot",
        refused == 0,
        f"{refused} refused",
    )


def refused(bench, name: str, asker: bool, since: datetime) -> dict:
    """The refused ghost snapshots in the node's log since then, as the node that asked or the one that was asked: how
    many, for how many grids, the most in a second, the first and the last (seconds after ``since``) and the log lines
    they took."""
    entry = re.compile(
        r"(?:rebuild of ghost|nearby grid) (\d+) .*refused the snapshot"
        if asker
        else r"control request failed path=/cluster/ghost-snapshot .*?rid (\d+) "
    )
    grids, times, lines, inside = set(), [], 0, False
    for path in bench.run_root.glob(f"{name}.log*"):
        for line in path.read_text(errors="replace").splitlines():
            stamp = re.match(r"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}", line)
            if stamp:
                at = datetime.strptime(stamp[0], "%Y-%m-%d %H:%M:%S.%f").astimezone()
                found = entry.search(line) if at >= since else None
                inside = bool(found)
                if found:
                    grids.add(found[1])
                    times.append((at - since).total_seconds())
            lines += inside
    seconds = [int(at) for at in times]
    return {
        "refused": len(times),
        "grids": len(grids),
        "mostInASecond": max((seconds.count(s) for s in set(seconds)), default=0),
        "first": min(times, default=None),
        "last": max(times, default=None),
        "logLines": lines,
    }


def flip_to(bench, case, source: str, target: str) -> None:
    """Up to three times: a busy node-2 builds the 80 grids for longer than flip.attempts lasts, and the grant goes back."""
    for last in (False, False, True):
        case.grant(target)
        case.flip(source)
        try:
            case.owner_is(target, timeout=20)
            return
        except ClusterError:
            if last:
                raise


def pin_to(bench, case, _source: str, target: str) -> None:
    """The move of a cluster with placement on."""
    _move_unit(bench, case.grid, target)


def shells(bench, case) -> None:
    for grid in case.grids:
        query = f"source={N2}&grid={grid}&keepIds=true"
        node(bench, N1, f"/ghost-watch?{query}", "POST")


def move_twice(bench, label: str, index: int, between=None, move=flip_to):
    """A unit of 80 grids goes from node-1 to node-2 and on to node-3. Returns it and when node-3 had it."""
    # node-1 keeps a unit of its own: a node with nothing to simulate looks at its ghosts every 15 s only.
    Case(bench, label, index, offset=8000.0)
    case = Case(bench, label, index, rotors=ROTORS)
    move(bench, case, N1, N2)
    started = time.monotonic()
    wait_until(
        lambda: set(sources(bench, case)) == {N2},
        30,
        f"{label}: node-1 shows node-2's unit",
    )
    if between:
        between(bench, case)
    move(bench, case, N2, N3)
    at = datetime.now(timezone.utc)
    seconds = round(time.monotonic() - started, 1)
    bench.check(f"{label}: both moves within 40 s", seconds < 40, f"{seconds} s apart")
    return case, at


def sources(bench, case, key: str = "source") -> list:
    """What node-1's ghosts of the unit's grids follow, None for a grid without one."""
    rows = {row["grid"]: row for row in node(bench, N1, "/ghosts")["ghosts"]}
    return [rows.get(grid, {}).get(key) for grid in case.grids]


def report(bench, label: str, since: datetime) -> dict:
    counts = {
        "node-1 asked": refused(bench, N1, True, since),
        "node-2 refused": refused(bench, N2, False, since),
        "node-3 refused": refused(bench, N3, False, since),
    }
    bench.record(label, counts)
    print("COUNT", label, json.dumps(counts), flush=True)
    return counts["node-1 asked"]


def check_followed(bench, label: str, case) -> None:
    followed = sources(bench, case)
    bench.check(
        f"{label}: node-1's {len(case.grids)} ghosts follow the unit to node-3",
        set(followed) == {N3},
        json.dumps({str(name): followed.count(name) for name in set(followed)}),
    )


def case_moved_on_many(bench, index: int) -> None:
    label = "moved-on-many"
    case, at = move_twice(bench, label, index)
    time.sleep(SHELL_AFTER_SECONDS + 40)
    check_followed(bench, label, case)
    counts = report(bench, label, at)
    bench.check(
        f"{label}: node-1 asked no wrong node for a snapshot",
        counts["refused"] == 0,
        json.dumps(counts),
    )


def case_moved_on_near(bench, index: int) -> None:
    label = "moved-on-near"
    case, at = move_twice(bench, label, index, shells)
    bench.cluster.handover_config({"ghost.testViewerAt": f"{case.x},0,0"})
    time.sleep(60)
    check_followed(bench, label, case)
    details = sources(bench, case, "detail")
    bench.check(
        f"{label}: they are full grids for the viewer",
        set(details) == {"full"},
        json.dumps({str(name): details.count(name) for name in set(details)}),
    )
    check_brief(bench, label, case, at)
    bench.cluster.handover_config({"ghost.testViewerAt": None})


def case_moved_on_unloaded(bench, index: int) -> None:
    label = "moved-on-unloaded"
    case, at = move_twice(bench, label, index)
    unload_all(bench, [case.grid])
    check_gone(bench, label, N1, case.grids, OFFLINE_GONE_SECONDS)
    counts = report(bench, label, at)
    bench.check(
        f"{label}: node-1 asked for each grid 6 times at most",
        counts["refused"] <= 6 * len(case.grids),
        json.dumps(counts),
    )


def check_brief(bench, label: str, case, at: datetime) -> None:
    counts = report(bench, label, at)
    bench.check(
        f"{label}: the refusals end within 20 s, one in 3 s for each grid at most",
        counts["refused"] <= 7 * len(case.grids) and (counts["last"] or 0) <= 20,
        json.dumps(counts),
    )


def teleport(bench, x: float, y: float) -> None:
    query = f"client={CLIENT_ID}&x={x}&y={y}&z=0"
    node(bench, N1, f"/teleport?{query}", "POST")


def with_client(bench, label: str, index: int, arrives: bool) -> None:
    config = {**HOP_OFF, "unit.placement": "true", "unit.idleSeconds": "3600"}
    bench.cluster.handover_config(config)

    def client_node():
        return (_character_rows(bench).get(CLIENT_ID) or {}).get("Node")

    if CLIENT_ID not in bench.apis:
        bench.start_client(CLIENT_ID)
        bench.wait_spawned(CLIENT_ID)
    here = wait_until(client_node, 60, "the client's character row")
    if here != N1:
        raise RuntimeError(f"the client is on {here}, not on {N1}")
    x = index * 20000.0
    teleport(bench, x, 15000 if arrives else 300)
    case, at = move_twice(bench, label, index, shells if arrives else None, pin_to)
    if arrives:
        teleport(bench, x, 300)
    time.sleep(SHELL_AFTER_SECONDS + 40)
    check_followed(bench, label, case)
    details = sources(bench, case, "detail")
    bench.check(
        f"{label}: they are full grids for the player on node-1",
        set(details) == {"full"} and client_node() == N1,
        json.dumps({str(name): details.count(name) for name in set(details)}),
    )
    check_brief(bench, label, case, at)
    bench.cluster.handover_config({"unit.placement": "false"})


def case_moved_on_client(bench, index: int) -> None:
    with_client(bench, "moved-on-client", index, arrives=False)


def case_moved_on_arrival(bench, index: int) -> None:
    with_client(bench, "moved-on-arrival", index, arrives=True)


def run(bench, selected: list[str]) -> None:
    spawn = bench.cluster._spawn

    def capture(name, argv, env, *rest, **named):
        if name == "gateway":
            bench.gateway_launch = {"argv": list(argv), "env": dict(env)}
        return spawn(name, argv, env, *rest, **named)

    bench.cluster._spawn = capture
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                **CONFIG,
                **OVERLAP_CONFIG,
                # give_back wants a late ack to end the grant, not to put T further ahead.
                "flip.readyWaitSeconds": "0",
                "flip.overlapWaitSeconds": "1",
                # The node's delete route waits this long after a unit's load otherwise.
                "gridDelete.linkSettleSeconds": "0",
                "ghost.shellAfterSeconds": str(SHELL_AFTER_SECONDS),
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
    unknown = [name for name in selected if name not in CASES + CLIENT_CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-end")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = (
        3 if any(name.startswith("moved-on") for name in selected) else 2
    )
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
