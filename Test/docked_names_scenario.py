"""SE-3292: drones that were docked together get a row each in the remote access list once they undock.

    python Test/docked_names_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 and one client. Each node has a platform with three docked drones, 20 km from the player and in range
of their antennas, so that the client gets one group from its own node and one from the other. A client lists an antenna
under the grid it was sent with: the platform while docked, the drone itself once it has left, the platform again after it
docked again. The player logs in while the drones are docked.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from rotation_aboard_scenario import node_at, session
from scenarios_core import CLIENT_ID

NODES = ("node-1", "node-2")
SETTLE = 40
CONFIG = {
    "unit.placement": "false",
    "unit.idleSeconds": "3600",
    "npc.sweepSeconds": "0",
}


def scenario(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    characters = bench.cluster.get("/registry/character-units")["rows"]
    owner = characters[str(CLIENT_ID)]["Identity"]
    x, y, z = bench.living_character(CLIENT_ID)["position"]
    groups = {}
    for n, name in enumerate(NODES):
        path = f"/docked-drones-spawn?x={x}&y={y + (20000 - n * 40000)}&z={z}&owner={owner}"
        groups[name] = bench.cluster.node(name, path, "POST")
    time.sleep(5)

    def act(action: str) -> None:
        for name, group in groups.items():
            for drone in group["drones"]:
                path = f"/changes-dock-act?grid={drone}&action={action}"
                bench.cluster.node(name, path, "POST")

    # As a player who logs in while the drones are docked.
    act("close")
    bench.kill_client(CLIENT_ID)
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    home = node_at(bench, session(bench)["backend"])
    bench.record("player", {"node": home, "position": [x, y, z]})

    def check(label: str, name: str, docked: bool) -> None:
        group = groups[name]
        members = {group["platform"], *group["drones"]}
        want = {group["platform"]} if docked else set(group["drones"])
        seen: dict = {}

        def right() -> bool:
            rows = bench.cluster.node(home, f"/sent-antennas?client={CLIENT_ID}")
            mine = [row for row in rows if {row["sent"], row["now"]} & members]
            seen.update(rows=mine, others=len(rows) - len(mine))
            return len(mine) == 3 and {row["sent"] for row in mine} == want

        try:
            ok = bool(wait_until(right, SETTLE, label))
        except Exception as error:  # noqa: BLE001 - the check records what it saw last
            ok, seen["error"] = False, str(error)[:200]
        where = "the player's node" if name == home else "the other node"
        bench.check(f"{label}, {where}", ok, json.dumps({"want": sorted(want), **seen}))

    for label, action, docked in (
        ("docked: one row", "close", True),
        ("undocked: a row each", "open", False),
        ("docked again: one row", "close", True),
    ):
        act(action)
        for name in NODES:
            check(label, name, docked)


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-docked-names")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-DOCKED-NAMES",
        "SE-3292: undocked drones get a row each in the remote access list",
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
