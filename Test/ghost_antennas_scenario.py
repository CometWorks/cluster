"""SE-3479: the antennas of a ghost relay like those of the grid it shows.

    python Test/ghost_antennas_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Stations of one owner, 800 m apart, with radio antennas of 1 km, and one laser link:

    ship ---800 m--- relay ---800 m--- far            laser ~~~3 km~~~ dish ---800 m--- end
    node-1           node-2            node-1         node-1           node-2           node-1

Node-1 has the relay and the dish as proxy antennas first, then as ghosts. The ship has to reach the far station through the
relay and the laser station the end through the dish all the time, and somebody on the ghost of the relay both of its
neighbors. An antenna that is switched off on node-2 relays nothing, also on its ghost, and one with a smaller radius only
that far. The same when the relay was on node-1 for a while and left a ghost there, and the laser link holds when the ghost
of the dish goes.

Each answer is the game's own (GET /antenna-links) and has to stay right for --hold seconds. Prints a line per check and
PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

N1, N2, WA = "node-1", "node-2", "wa-1"
SETTLE = 40
CONFIG = {
    "unit.placement": "false",
    "unit.idleSeconds": "3600",
    "unit.savesPerSecond": "1000",
    # A proxy antenna this near to node-1's stations closes after a while (SE-2294).
    "antenna.proxyColocationHideSeconds": "0",
}


def scenario(bench, hold: int) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    node = bench.cluster.node
    path = "/bot-ship-test-identity?name=antenna-owner&steamId=76561190000003479"
    owner = int(node(WA, path, "POST")["identityId"])
    for role in (N1, N2):
        node(role, f"{path}&identityId={owner}", "POST")

    def station(role: str, x: float, y: float) -> int:
        query = f"x={x}&y={y}&z=60000&owner={owner}&remote=1"
        return int(node(role, f"/antenna-station-spawn?{query}", "POST")["grid"])

    def dish(role: str, name: str, x: float, y: float, radio: int) -> tuple[int, int]:
        query = f"name={name}&x={x}&y={y}&z=60000&owner={owner}&radio={radio}&range=1e8"
        made = node(role, f"/igc-test-ensure-laser-at?{query}", "POST")
        return int(made["grid"]), int(made["laser"])

    def owner_node(unit: int) -> str | None:
        for row in bench.cluster.get("/registry/units"):
            if row["Unit"] == unit:
                return row["Owner"]["Node"]
        return None

    ship, relay, far = station(N1, 0, 0), station(N2, 800, 0), station(N1, 1600, 0)
    (source, source_laser), (target, target_laser) = (
        dish(N1, "laser-source", 0, 20000, 0),
        dish(N2, "laser-target", 3000, 20040, 1000),
    )
    end = station(N1, 3800, 20000)
    for role, units in ((N1, (ship, far, source, end)), (N2, (relay, target))):
        for unit in units:
            wait_until(lambda u=unit: owner_node(u) == role, 90, f"{role} owns {unit}")

    def links(grid: int) -> dict:
        return node(N1, f"/antenna-links?grid={grid}&owner={owner}")

    def check(
        label: str,
        grid: int,
        there: set[int],
        gone: set[int] = frozenset(),
        settle: int = SETTLE,
    ) -> None:
        seen: dict = {}

        def right() -> bool:
            seen["links"] = now = links(grid)
            return (
                now["here"]
                and there <= set(now["usable"])
                and not set(gone) & set(now["reached"])
            )

        started, ok = time.time(), False
        try:
            wait_until(right, settle, label)
            seen["after"] = round(time.time() - started, 1)
            ok = True
            until = time.time() + hold
            while ok and time.time() < until:
                time.sleep(0.5)
                ok = right()
        except Exception as error:  # noqa: BLE001 - the check records what it saw last
            seen["error"] = str(error)[:200]
        detail = {"want": sorted(there), "not": sorted(gone), **seen}
        bench.record(label, detail)
        bench.check(label, ok, json.dumps(detail))

    def ghost(grid: int, on: bool) -> None:
        query = f"grid={grid}"
        if on:
            query += f"&source={N2}&detail=full&keepIds=true"
        node(N1, f"/ghost-watch?{query}", "POST" if on else "DELETE")
        wait_until(
            lambda: links(grid)["here"] == on, 60, f"{N1} has the ghost of {grid}: {on}"
        )

    def antenna(grid: int, on: bool) -> None:
        query = f"grid={grid}&enabled={str(on).lower()}"
        node(N2, f"/igc-test-antenna?{query}", "POST")

    def radius(grid: int, metres: int) -> None:
        node(N2, f"/antenna-station-radius?grid={grid}&radius={metres}", "POST")

    def move(unit: int, source: str, target: str) -> None:
        bench.cluster.post(f"/registry/units/grant?unit={unit}&target={target}")
        time.sleep(3)  # the shadow and one delta
        node(source, f"/unit-flip?unit={unit}", "POST")
        wait_until(lambda: owner_node(unit) == target, 30, f"{target} owns the {unit}")

    check("radio: proxy antenna only", ship, {relay, far})
    ghost(relay, True)
    check("radio: ghost", ship, {relay, far})
    check("radio: from the ghost itself", relay, {ship, far})
    antenna(relay, False)
    check("radio: ghost, its antenna is off", ship, set(), {relay, far})
    antenna(relay, True)
    check("radio: ghost, its antenna is on again", ship, {relay, far})
    radius(relay, 300)
    check("radio: ghost, its radius is too small", ship, set(), {far})
    radius(relay, 1000)
    check("radio: ghost, its radius is large again", ship, {relay, far})
    move(relay, N2, N1)
    check("radio: the relay came to this node", ship, {relay, far})
    move(relay, N1, N2)
    check("radio: the relay left a ghost here", ship, {relay, far})
    antenna(relay, False)
    check("radio: the ghost it left, its antenna is off", ship, set(), {relay, far})
    antenna(relay, True)
    check("radio: the ghost it left, its antenna is on again", ship, {relay, far})
    move(relay, N2, N1)
    check("radio: the relay came again", ship, {relay, far})
    move(relay, N1, N2)
    time.sleep(2)
    antenna(relay, False)
    # The authority hasn't published the antenna from its new node yet: the hold after a move ends after 12 s.
    check("radio: off right after the move", ship, set(), {relay, far}, settle=14)
    antenna(relay, True)
    check("radio: on again after that", ship, {relay, far})

    node(N1, f"/igc-test-laser-connect?grid={source}&target={target_laser}", "POST")
    node(N2, f"/igc-test-laser-connect?grid={target}&target={source_laser}", "POST")
    check("laser: proxy antenna only", source, {target, end})
    ghost(target, True)
    check("laser: ghost", source, {target, end})
    check("laser: back from the end", end, {target, source})
    ghost(target, False)
    check("laser: the ghost is gone", source, {target, end})
    ghost(target, True)
    move(target, N2, N1)
    check("laser: the dish came to this node", source, {target, end})
    move(target, N1, N2)
    check("laser: the dish left a ghost here", source, {target, end})
    bench.record(
        "laser-status",
        {
            N1: node(N1, f"/igc-test-laser-status?grid={source}"),
            N2: node(N2, f"/igc-test-laser-status?grid={target}"),
        },
    )
    move(target, N2, N1)
    check("laser: the dish came again", source, {target, end})
    move(target, N1, N2)
    time.sleep(2)
    node(N2, f"/igc-test-laser-idle?grid={target}", "POST")
    # As fast as the antenna graph, not after the 30 s the link is held for at most.
    check(
        "laser: disconnected right after the move",
        source,
        set(),
        {target, end},
        settle=14,
    )
    node(N1, f"/igc-test-laser-connect?grid={source}&target={target_laser}", "POST")
    node(N2, f"/igc-test-laser-connect?grid={target}&target={source_laser}", "POST")
    check("laser: connected again after that", source, {target, end})
    antenna(target, False)
    check("laser: the dish is off", source, set(), {target, end})


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--hold", type=int, default=8)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-antennas")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        lambda bench: scenario(bench, args.hold),
        "P2-GHOST-ANTENNAS",
        "SE-3479: the antennas of a ghost relay",
        "2",
        results,
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} {item.detail}")
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
