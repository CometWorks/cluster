"""SE-3259: antennas and remote control work on when neighbors close, also across a change of nodes.

    python Test/closed_links_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. A line of stations of one owner, all with a radio antenna of 1 km and a remote control:

    ship ---800 m--- relay ---800 m--- far        and three neighbors within 250 m of the ship

The ship reaches the far station only through the relay. The neighbors close one at a time: before the ship changes nodes,
while it is on node-2 and after it came back. Each time the ship still reaches the relay and the far station, its owner
may use them, a stranger may not, and the closed neighbor is no longer reached. Then the relay closes and the far station
is out of reach: the links are the live ones.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

N1, N2, WA = "node-1", "node-2", "wa-1"
SETTLE = 60
CONFIG = {
    "unit.placement": "false",
    "unit.idleSeconds": "3600",
    "unit.savesPerSecond": "1000",
}


def scenario(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    node = bench.cluster.node

    def identity(name: str, steam: int) -> int:
        path = f"/bot-ship-test-identity?name={name}&steamId={steam}"
        made = int(node(WA, path, "POST")["identityId"])
        for role in (N1, N2):
            node(role, f"{path}&identityId={made}", "POST")
        return made

    owner = identity("antenna-owner", 76561190000003259)
    stranger = identity("stranger", 76561190000003260)

    def station(x: float, y: float = 0) -> int:
        path = f"/antenna-station-spawn?x={x}&y={y}&z=60000&owner={owner}&remote=1"
        return int(node(N1, path, "POST")["grid"])

    def owner_node(unit: int) -> str | None:
        for row in bench.cluster.get("/registry/units"):
            if row["Unit"] == unit:
                return row["Owner"]["Node"]
        return None

    ship, relay, far = station(0), station(800), station(1600)
    neighbors = [station(0, y) for y in (150, -150, 250)]
    for unit in (ship, relay, far, *neighbors):
        wait_until(lambda u=unit: owner_node(u) == N1, 90, f"{N1} owns {unit}")

    def links(name: str, who: int) -> dict:
        return node(name, f"/antenna-links?grid={ship}&owner={who}")

    def check(label: str, name: str, there: set[int], gone: set[int]) -> None:
        def right() -> bool:
            mine, other = links(name, owner), links(name, stranger)
            seen.update(mine=mine, stranger=other)
            return (
                mine["here"]
                and there <= set(mine["usable"])
                and not gone & set(mine["reached"])
                and mine["remotes"] == 1
                and not other["usable"]
            )

        seen: dict = {}
        try:
            ok = bool(wait_until(right, SETTLE, label))
        except Exception as error:  # noqa: BLE001 - the check records what it saw last
            ok, seen["error"] = False, str(error)[:200]
        bench.record(label, seen)
        bench.check(label, ok, json.dumps({"want": sorted(there), **seen}))

    def close(unit: int) -> None:
        node(N1, f"/test-close-entity?entity={unit}", "POST")

    def move(source: str, target: str) -> None:
        bench.cluster.post(f"/registry/units/grant?unit={ship}&target={target}")
        time.sleep(3)  # the shadow and one delta
        node(source, f"/unit-flip?unit={ship}", "POST")
        wait_until(lambda: owner_node(ship) == target, 30, f"{target} owns the ship")

    line = {relay, far}
    check("all in range on node-1", N1, line | set(neighbors), set())
    close(neighbors[0])
    check("a neighbor closed", N1, line | set(neighbors[1:]), {neighbors[0]})
    move(N1, N2)
    check("on node-2", N2, line | set(neighbors[1:]), {neighbors[0]})
    close(neighbors[1])
    check(
        "a neighbor closed on the other node",
        N2,
        line | {neighbors[2]},
        set(neighbors[:2]),
    )
    move(N2, N1)
    check("back on node-1", N1, line | {neighbors[2]}, set(neighbors[:2]))
    close(neighbors[2])
    check("the last neighbor closed", N1, line, set(neighbors))
    close(relay)
    check("without the relay the far station is out of reach", N1, set(), {relay, far})


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-closed-links")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-CLOSED-LINKS",
        "SE-3259: antennas and remote control work on when neighbors close",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
