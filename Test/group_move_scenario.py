"""SE-3293: an overloaded node hands a whole group of players to a node with room (P2-GROUP-MOVE).

    python Test/group_move_scenario.py [--on-foot]   (Test/'s virtualenv, host.env)

WA + node-1 + node-2, two clients. Both players are on one node: client 1 in the fixture's ship, client 2 on a station
AWAY m from it, with more stations with running scripts around. The node's load budget is then set below its measured
load, first with ``unit.groupMoves`` off: for HELD seconds nothing moves, as before SE-3293 (the known positive). Then
the rule goes on, and one of the two groups has to move whole: the player and every unit near it end up on the other
node, the other group stays, no client is reconnected, and nothing comes back.

--on-foot puts client 2 beside its station, 40 m off, so its body is aboard no unit and is sent alone. A
pin on one station of client 1's group holds that group, so client 2's has to be the one that moves.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import shutil
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from rotation_aboard_scenario import node_at, owner, row, session, setup
from scenarios_core import CLIENT_ID, _lines
from scenarios_wa_ops import _poll, _try

SECOND = CLIENT_ID + 1
AWAY = 20_000.0
HELD = 40
CONFIG = {
    "unit.groupMoves": "false",
    "unit.spreadSeconds": "2",
    "unit.groupMoveQuietSeconds": "20",
    "unit.loadMoveQuietSeconds": "20",
    "unit.moveCostUs": "1",
    # Only the group rule may move a unit near a player.
    "unit.nearMeters": "4000",
}


def units(bench) -> list[dict]:
    return [
        r
        for r in (_try(bench.cluster.get, "/admin/v1/units") or {}).get("data") or []
        if r.get("owner") and r.get("place")
    ]


def near(rows: list[dict], at) -> dict[int, dict]:
    def gap(place: dict) -> float:
        return sum((place[k] - c) ** 2 for k, c in zip("xyz", at)) ** 0.5

    return {int(r["unit"]): r for r in rows if gap(r["place"]) < 4000}


def settled_with_drones(
    bench, node: str, first: dict, second: dict, count: int
) -> None:
    """SE-3262: both rules at once. COUNT drones of the first player, 300 km away, are on the same node when it gets over its
    budget. Drones may leave it as well as a group, and then nothing moves any more."""
    identity = row(bench, CLIENT_ID)["Identity"]
    drones = [
        bench.cluster.node(
            node,
            f"/shadow-test-spawn?x={i * 2000.0}&y=300000&z=0&owner={identity}&static=0&name=drone-{i}",
            "POST",
        )["grid"]
        for i in range(count)
    ]
    wait_until(lambda: all(owner(bench, d) == node for d in drones), 60, "the drones")
    time.sleep(20)

    def loads() -> dict[str, float]:
        sums: dict[str, float] = {}
        for r in units(bench):
            sums[r["owner"]] = round(sums.get(r["owner"], 0) + (r.get("loadUs") or 0))
        return sums

    # The load of so few small ships is uneven, and it grows by up to 54 % once they are on two nodes: half of that is
    # 72 % of the most seen in this minute. The node starts with at least 93 % of it. So 85 % leaves room for an even
    # split, and units have to move.
    rest = []
    for _ in range(60):
        rest.append(sum(loads().values()))
        time.sleep(1)
    budget = 0.85 * max(rest)
    bench.cluster.handover_config(
        {
            "unit.keepWindowSeconds": "20",
            "unit.keepStepSeconds": "5",
            "unit.idleSeconds": "15",
            "unit.groupMoves": "true",
            "unit.nodeLoadUs": str(int(budget)),
        }
    )
    series, course, start = [], [], time.monotonic()
    while time.monotonic() - start < 480:
        now = {int(r["unit"]): r["owner"] for r in units(bench)}
        if not series or series[-1][1] != now:
            series.append((round(time.monotonic() - start, 1), now))
        course.append((round(time.monotonic() - start, 1), loads()))
        time.sleep(1)
    # A node that gets over its budget may take 2.5 minutes to hand a unit over.
    late = [seen for at, seen in course if at >= 240]
    totals = {n: round(sum(x.get(n, 0) for x in late) / len(late)) for n in late[-1]}
    bench.record(
        "drones",
        {
            "budget": budget,
            "series": series,
            "loads": totals,
            "rest": rest,
            "course": course,
        },
    )
    seen = json.dumps(
        {
            "budget": round(budget),
            "loads": totals,
            "last": series[-1][0],
            "rest": [min(rest), max(rest)],
        }
    )
    now = series[-1][1]
    moved = [
        sum(a.get(u) != b.get(u) for (_, a), (_, b) in zip(series, series[1:]))
        for u in now
    ]
    bench.check(
        "both nodes are within the budget",
        len(totals) == 2 and max(totals.values()) <= budget,
        seen,
    )
    bench.check("no unit moves in the last 90 s", series[-1][0] < 390, seen)
    bench.check("no unit moved twice", max(moved) <= 1, json.dumps(moved))
    bench.check("every drone stays loaded", all(now.get(d) for d in drones), seen)
    for client, group in ((CLIENT_ID, first), (SECOND, second)):
        homes = {now.get(u) for u in group} | {row(bench, client).get("Node")}
        bench.check(
            f"client {client} and the units around it are on one node",
            len(homes) == 1,
            str(homes),
        )
    bench.exercised(drones=count, budget=budget)


def without_cargo_ships(bench) -> Path:
    """The packaged world without cargo ships: one comes about 7 minutes after the start, and it alone is more load than
    all of this scenario's units."""
    source = bench_module.HOST.package / "examples/Cluster-Simple"
    target = (
        bench.run_root.parent / f"{bench.run_root.name}-templates" / "Cluster-Simple"
    )
    shutil.copytree(source, target, dirs_exist_ok=True)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        text = (target / name).read_text()
        off = text.replace(
            "<CargoShipsEnabled>true<", "<CargoShipsEnabled>false<"
        )
        assert off != text, f"{name} has no cargo ships to switch off"
        (target / name).write_text(off)
    return target


def scenario(bench, on_foot: bool, drones: int = 0) -> None:
    bench.cluster.config.world_template = without_cargo_ships(bench)
    _, ship = setup(bench)
    bench.record("config-groups", bench.cluster.handover_config(CONFIG))
    node = owner(bench, ship)
    here = (bench.living_character(CLIENT_ID) or {})["position"]
    there = (here[0] + AWAY, here[1], here[2])
    stations = []
    for base in (here, there):
        for i in range(3):
            x, y, z = base[0] + 250 + 200 * i, base[1], base[2] + 100
            stations.append(
                bench.cluster.node(
                    node,
                    f"/shadow-test-spawn?x={x}&y={y}&z={z}&owner=0&gravity=1&name=se3293-{len(stations)}",
                    "POST",
                )["grid"]
            )
    for station in stations:
        if not _poll(lambda: owner(bench, station) == node, 30):
            bench.cluster.post(f"/registry/units/create?unit={station}&node={node}")
        bench.cluster.post(f"/registry/units/pin?unit={station}&node={node}")

    bench.start_client(SECOND, remote_port=24159)
    bench.wait_spawned(SECOND)
    # Client 2 may have joined on the other node: the first station goes there, takes it aboard and brings it back.
    body = wait_until(
        lambda: row(bench, SECOND).get("Node") and row(bench, SECOND), 60, "the row"
    )
    home = stations[3]
    bench.cluster.post(f"/registry/units/pin?unit={home}&node={body['Node']}")
    wait_until(lambda: owner(bench, home) == body["Node"], 90, "the station is there")
    px, py, pz = (bench.living_character(SECOND) or {})["position"]
    at = (there[0] + 250, there[1], there[2] + 100)

    def put(node_id: str, x: float, y: float, z: float) -> None:
        bench.cluster.node(
            node_id,
            f"/test-position?entity={body['Character']}&relativeTo={body['Character']}&x={x}&y={y}&z={z}",
            "POST",
        )

    put(body["Node"], at[0] + 30 - px, at[1] + 1.3 - py, at[2] - pz)
    wait_until(
        lambda: row(bench, SECOND).get("Carrier") == home, 60, "client 2 is aboard"
    )
    bench.cluster.post(f"/registry/units/pin?unit={home}&node={node}")
    wait_until(
        lambda: row(bench, SECOND).get("Node") == node
        and not row(bench, SECOND).get("Transit"),
        120,
        "client 2 is on client 1's node",
    )
    if on_foot:
        put(node, 0, 40, 0)
        wait_until(
            lambda: row(bench, SECOND).get("Carrier") == 0, 60, "client 2 is on foot"
        )
    for station in stations[1:] if on_foot else stations:
        bench.cluster.post(f"/registry/units/pin?unit={station}&node=")
    time.sleep(20)  # the loads settle (the node smooths them over 10 s)

    rows = units(bench)
    first, second = near(rows, here), near(rows, there)
    load = {
        name: sum(r.get("loadUs") or 0 for r in group.values())
        for name, group in (("first", first), ("second", second))
    }
    bench.record("before", {"node": node, "load": load, "units": rows})
    bench.check(
        "setup: both players and the units around them are on one node",
        {row(bench, c).get("Node") for c in (CLIENT_ID, SECOND)} == {node}
        and {r["owner"] for r in [*first.values(), *second.values()]} == {node}
        and len(second) >= 3
        and min(load.values()) > 0,
        json.dumps({"load": load, "units": [len(first), len(second)]}),
    )
    if drones:
        settled_with_drones(bench, node, first, second, drones)
        return
    # The node is over it, and either group alone fits into 85% of it.
    budget = max(1.25 * max(load.values()), 0.7 * sum(load.values()))
    forced = r"Force reconnect client "
    marks = len(_lines(bench, "gateway", forced))
    bench.cluster.handover_config({"unit.nodeLoadUs": str(int(budget))})

    def split() -> dict:
        now = {int(r["unit"]): r["owner"] for r in units(bench)}
        return {
            "first": sorted({str(now.get(u)) for u in first}),
            "second": sorted({str(now.get(u)) for u in second}),
            "players": [row(bench, c).get("Node") for c in (CLIENT_ID, SECOND)],
        }

    time.sleep(HELD)
    off = split()
    bench.check(
        f"rule off: {HELD} s over the budget, both groups stay on {node}",
        off == {"first": [node], "second": [node], "players": [node, node]},
        json.dumps({"budget": budget, "load": load, "now": off}),
    )

    bench.cluster.handover_config({"unit.groupMoves": "true"})
    asked = time.monotonic()

    def divided():
        now = split()
        return (
            len(now["first"]) == len(now["second"]) == 1
            and now["first"] != now["second"]
            and now["players"] == [now["first"][0], now["second"][0]]
            and now
        )

    done = _poll(divided, 150, 1)
    seconds = round(time.monotonic() - asked, 1)
    bench.check(
        "rule on: one group moved whole, player and units, the other stayed",
        bool(done),
        json.dumps({"seconds": seconds, "now": done or split()}),
    )
    if on_foot:
        sent = _lines(bench, "gateway", rf"client {SECOND}: sending its body alone")
        bench.check(
            "the group with the pin stayed, and the player on foot was sent alone",
            bool(done) and done["first"] == [node] and bool(sent),
            json.dumps(sent)[:400],
        )
    time.sleep(45)  # past the quiet time
    after = split()
    moves = _lines(bench, "gateway", r"groups of players; ")
    totals: dict[str, float] = {}
    for r in units(bench):
        totals[r["owner"]] = round(totals.get(r["owner"], 0) + (r.get("loadUs") or 0))
    bench.record("after", {"now": after, "moves": moves, "loads": totals})
    bench.check(
        "afterwards nothing moves back, and there was one group move",
        after == done and len(moves) == 1,
        json.dumps({"now": after, "moves": moves, "loads": totals}),
    )
    bench.check(
        "each client's session follows its player",
        all(
            _poll(
                lambda: node_at(bench, session(bench, c).get("backend"))
                == row(bench, c).get("Node"),
                30,
            )
            for c in (CLIENT_ID, SECOND)
        ),
    )
    late = _lines(bench, "gateway", forced)[marks:]
    bench.check("no client was reconnected", not late, json.dumps(late)[:400])
    bench.check(
        "both players are alive in their clients",
        all(bench.living_character(c) is not None for c in (CLIENT_ID, SECOND)),
    )
    bench.exercised(budget=budget, load=load, after=totals, seconds=seconds)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--on-foot", action="store_true")
    parser.add_argument("--drones", type=int, default=0)
    args = parser.parse_args()
    case = "drones" if args.drones else "on-foot" if args.on_foot else "aboard"
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-group-move-{case}"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        lambda bench: scenario(bench, args.on_foot, args.drones),
        "P2-GROUP-MOVE",
        f"SE-3293: an overloaded node hands over a group of players ({case})",
        "2",
        results,
    )
    for c in outcome.checks:
        print(("PASS " if c.passed else "FAIL ") + c.label + f"  [{c.detail[:600]}]")
    print(
        f"{'PASS' if outcome.passed else 'FAIL'} {outcome.error or ''} results: {results}"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
