"""SE-3262: a player's picked drones keep running with nobody near (P2-KEEP-RUNNING).

    python Test/keep_running_scenario.py [--case fleet|retire] [--drones 112]   (Test/'s venv, host.env)

WA + node-1 + node-2 and one client, the owner. The drones are ships with a battery and a programmable block that counts
its runs, 300 km from the player. The first twelve are picked, ten of them can run.

fleet, in this order on one cluster:
  far        exactly ten run and count on, the others unload; the screen's answer says which
  capacity   a node load budget of nothing: down to the first three, one log line per paused drone; with the budget
             back all ten run again
  node off   node-2 set to take none hands its drones to node-1
  log-off    the owner leaves: every drone unloads. The owner is back: the first three run, then ten
  restart    a clean stop and a warm start: the picks are still there and ten run once the owner has joined

retire: node control and a hot spare. A node with picked drones is recycled: each goes to another node by a grant, none
is unloaded.

The times are seconds: unit.idleSeconds, unit.keepSustainSeconds and unit.keepStepSeconds are set in CONFIG.
"""

from __future__ import annotations

import argparse
import json
import time
from collections import Counter
from datetime import datetime, timezone

import bench as bench_module
from rotation_aboard_scenario import node_at, owner, session, state_of
from cluster import wait_until
from scenarios_core import CLIENT_ID, _lines
from scenarios_wa_ops import _poll, _try

LOW, HIGH, PICKED = 3, 10, 12
CONFIG = {
    "unit.placement": "true",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "30",
    "flip.leadMs": "300",
    "offline.compensate": "false",
    "unit.idleSeconds": "3600",
    "unit.keepSustainSeconds": "10",
    "unit.keepStepSeconds": "5",
}
IDLE = "15"
PAUSED = r"Keep running: unit \d+, its owner's running drone \d+ of 10, is paused for capacity"


def rows(bench) -> dict[int, dict]:
    return {r["Unit"]: r for r in bench.cluster.get("/registry/units")}


class Fleet:
    def __init__(self, bench, count: int):
        self.bench, self.count = bench, count
        self.grids: list[int] = []
        self.identity = 0

    def loaded(self) -> dict[int, str]:
        """The loaded drones with their nodes, those being unloaded left out."""
        found = rows(self.bench)
        return {
            g: found[g]["Owner"]["Node"]
            for g in self.grids
            if g in found and not found[g]["Offline"] and not found[g]["Unload"]
        }

    def offline(self) -> int:
        found = rows(self.bench)
        return sum(1 for g in self.grids if g in found and found[g]["Offline"])

    def picks(self) -> dict:
        return self.bench.cluster.get(f"/registry/units/picks?owner={self.identity}")

    def states(self) -> Counter:
        return Counter(p["state"] for p in self.picks()["picks"])

    def runs(self) -> dict[int, int]:
        """How often each loaded drone's script ran."""
        out = {}
        for grid, node in self.loaded().items():
            state = self.bench.cluster.node(node, f"/shadow-test-state?grid={grid}")
            if state.get("present") and not state.get("ghost"):
                out[grid] = int((state.get("runs") or "n=0").rpartition("=")[2])
        return out

    def spawn(self) -> None:
        for index in range(self.count):
            node = "node-1" if index % 2 else "node-2"
            self.grids.append(
                self.bench.cluster.node(
                    node,
                    f"/shadow-test-spawn?x={index * 2000.0}&y=300000&z=0&owner={self.identity}"
                    f"&static=0&name=drone-{index + 1}",
                    "POST",
                )["grid"]
            )
        wait_until(
            lambda: len(self.loaded()) == self.count,
            120,
            f"the {self.count} drones are units",
        )

    def pick(self) -> None:
        for grid in self.grids[:PICKED]:
            self.bench.cluster.post(
                "/registry/units/picks",
                body={
                    "Grid": grid,
                    "Identity": self.identity,
                    "Client": CLIENT_ID,
                    "On": True,
                },
            )

    def wait(self, kept: int, timeout: float) -> float | None:
        """Seconds until exactly the first ``kept`` picks are loaded and every other drone is offline."""
        start = time.time()
        want = set(self.grids[:kept])
        done = _poll(
            lambda: set(self.loaded()) == want and self.offline() == self.count - kept or None,
            timeout,
        )
        return round(time.time() - start, 1) if done else None

    def seen(self) -> str:
        loaded = self.loaded()
        return json.dumps(
            {
                "loaded": [self.grids.index(g) + 1 for g in loaded],
                "nodes": Counter(loaded.values()),
                "offline": self.offline(),
                "states": self.states(),
            }
        )

    def check_running(self, label: str, kept: int) -> None:
        """The scripts of the first ``kept`` drones go on."""
        before = self.runs()
        time.sleep(5)
        after = self.runs()
        want = self.grids[:kept]
        self.bench.record(f"runs-{label}", {"before": before, "after": after})
        self.bench.check(
            f"{label}: the scripts of the {kept} running drones go on",
            all(after.get(g, 0) > before.get(g, 0) for g in want),
            json.dumps([after.get(g, 0) - before.get(g, 0) for g in want]),
        )


def join(bench) -> int:
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    row = wait_until(
        lambda: ((_try(bench.cluster.get, "/registry/character-units") or {}).get("rows") or {}).get(str(CLIENT_ID)),
        120,
        "the owner's character row",
    )
    return row["Identity"]


def setup(bench, count: int) -> Fleet:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    fleet = Fleet(bench, count)
    fleet.identity = join(bench)
    fleet.spawn()
    fleet.pick()
    answer = fleet.picks()
    bench.check(
        "the picks are kept in order",
        [p["grid"] for p in answer["picks"]] == fleet.grids[:PICKED] and (answer["low"], answer["high"]) == (LOW, HIGH),
        json.dumps(answer)[:400],
    )
    bench.cluster.handover_config({"unit.idleSeconds": IDLE})
    return fleet


def fleet_case(bench, count: int) -> None:
    fleet = setup(bench, count)
    config = bench.cluster.handover_config

    took = fleet.wait(HIGH, 600)
    bench.check(
        f"far: of {count} drones exactly the first {HIGH} picks stay loaded",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    states = _poll(
        lambda: (s := fleet.states()) == {"running": HIGH, "limit": PICKED - HIGH} and s,
        20,
    )
    bench.check(
        "far: the screen's answer says ten run and two are over the limit",
        bool(states),
        json.dumps(fleet.states()),
    )
    fleet.check_running("far", HIGH)
    time.sleep(30)
    bench.check(
        "far: and it stays so for 30 s",
        set(fleet.loaded()) == set(fleet.grids[:HIGH]),
        fleet.seen(),
    )

    before = len(_lines(bench, "gateway", PAUSED))
    config({"unit.nodeLoadUs": "1"})
    took = fleet.wait(LOW, 300)
    lines = len(_lines(bench, "gateway", PAUSED)) - before
    bench.check(
        f"capacity: without room the first {LOW} stay",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    bench.check(
        "capacity: one log line for each paused drone",
        lines == HIGH - LOW,
        f"{lines} lines for {HIGH - LOW} drones",
    )
    bench.check(
        "capacity: the screen's answer says seven wait for room",
        bool(_poll(lambda: fleet.states()["waiting"] == HIGH - LOW, 20)),
        json.dumps(fleet.states()),
    )
    fleet.check_running("capacity", LOW)
    config({"unit.nodeLoadUs": "600000"})
    took = fleet.wait(HIGH, 300)
    bench.check(
        "capacity: with room again all ten run",
        took is not None,
        f"{took} s {fleet.seen()}",
    )

    config({"unit.keepNode.node-2": "0"})
    moved = _poll(lambda: Counter(fleet.loaded().values()) == {"node-1": HIGH} or None, 180)
    bench.check("node off: node-2 hands its drones to node-1", bool(moved), fleet.seen())
    fleet.check_running("node-off", HIGH)
    config({"unit.keepNode.node-2": None})

    bench.kill_client(CLIENT_ID)
    took = fleet.wait(0, 300)
    bench.check("log-off: every drone unloads", took is not None, f"{took} s {fleet.seen()}")
    join(bench)
    took = fleet.wait(HIGH, 300)
    bench.check(
        "log-off: with the owner back all ten run",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    fleet.check_running("log-off", HIGH)

    bench.kill_client(CLIENT_ID)
    stopped = bench.cluster.stop(grace=240)
    bench.check("restart: the cluster stops cleanly", bool(stopped))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.check(
        "restart: the picks are still there",
        [p["grid"] for p in fleet.picks()["picks"]] == fleet.grids[:PICKED],
    )
    time.sleep(30)
    bench.check("restart: none runs without its owner", not fleet.loaded(), fleet.seen())
    join(bench)
    took = fleet.wait(HIGH, 300)
    bench.check(
        "restart: with the owner back all ten run",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    fleet.check_running("restart", HIGH)
    bench.exercised(drones=count, picked=PICKED, running=HIGH)


def retire_case(bench, count: int) -> None:
    fleet = setup(bench, count)
    took = fleet.wait(HIGH, 600)
    bench.check("retire: ten run", took is not None, f"{took} s {fleet.seen()}")
    home = node_at(bench, session(bench).get("backend"))
    leaving = next((n for n in fleet.loaded().values() if n != home), home)
    there = [g for g, n in fleet.loaded().items() if n == leaving]
    bench.record(
        "recycle",
        bench.cluster.nodes_stop("recycle", leaving, reason="SE-3262: picked drones"),
    )
    began = time.time()

    def left():
        _try(bench.cluster.actualize_step)
        return state_of(bench, leaving) not in ("Active", "0") or None

    closed = _poll(left, 420, 1)
    bench.check(f"retire: {leaving} closed", bool(closed), f"{time.time() - began:.0f} s")
    unloaded = [g for g in there if _lines(bench, "gateway", rf"Unit placement: unit {g} unloaded")]
    bench.check(
        f"retire: its {len(there)} drones went to another node, none was unloaded",
        bool(there) and not unloaded and all(owner(bench, g) not in (None, leaving) for g in there),
        json.dumps({"unloaded": unloaded, "owners": [owner(bench, g) for g in there]}),
    )
    time.sleep(20)
    fleet.check_running("retire", HIGH)
    bench.exercised(drones=count, retired=leaving, moved=len(there))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--case", choices=("fleet", "retire"), default="fleet")
    parser.add_argument("--drones", type=int, default=112)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime(f"%Y%m%d-%H%M%SZ-keep-running-{args.case}")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        (fleet_case if args.case == "fleet" else retire_case)(bench, args.drones)

    scenario.regular_nodes = 2
    if args.case == "retire":
        scenario.node_control = True
        scenario.spare_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-KEEP-RUNNING",
        "SE-3262: picked drones keep running with nobody near",
        "2",
        results,
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error, "results": str(results)}))
    for check in outcome.checks:
        print(f"{'PASS' if check.passed else 'FAIL'} {check.label} | {str(check.detail)[:300]}")
    print(f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
