"""SE-3262: a player's drones run on with nobody near (P2-KEEP-RUNNING).

    python Test/keep_running_scenario.py [--case fleet|retire|login] [--drones 112]   (Test/'s venv, host.env)

WA + node-1 + node-2 and one client, the owner. The drones are ships with a battery and a programmable block that counts
its runs, 300 km from the player. The last three have "Online" in the name.

fleet, in this order on one cluster:
  far        all stay loaded and their scripts run on; the sim speed and the nodes' memory, with and without them
  off, on    unit.keepPerPlayer 0 unloads all, 9999 loads them again, a few per step
  limits     ten of a player, and four per host: the three with the word are among them
  overload   both nodes run below 0.95: they give way step by step, the three last, and none comes back before its
             cooldown; at full speed all run again
  log-off    the owner leaves: every drone unloads. The owner is back: all run
  restart    a clean stop and a warm start: all run once the owner has joined, a few per step

retire: node control and a hot spare. A node with drones is recycled: each goes to another node by a grant, none is
unloaded.

login: three nodes, a second player far from the drones, and the settings of a live cluster. The owner of 180 ships logs on:
18 with "Online" in the name and 132 more are the game's light patrol drone (219 blocks, a programmable block, a remote control
and an antenna), 30 have only an antenna. How long until all run, in which order, each node's sim speed and longest stall
meanwhile, and that no ship changes nodes afterwards.

In the first two the times are seconds: CONFIG sets the idle time, the window, the steps and the cooldown.
"""

from __future__ import annotations

import argparse
import json
import threading
import time
from collections import Counter
from datetime import datetime, timezone

from urllib.parse import quote

import bench as bench_module
from rotation_aboard_scenario import node_at, owner, session, state_of
from cluster import wait_until
from scenarios_core import CLIENT_ID, _lines
from scenarios_wa_ops import _poll, _try

NAMED = 3
NODES = ("node-1", "node-2")
STEP_UNITS = 5
CONFIG = {
    "unit.placement": "true",
    "unit.saveSeconds": "5",
    "unit.saveMaxSeconds": "30",
    "flip.leadMs": "300",
    "offline.compensate": "false",
    "unit.idleSeconds": "3600",
    "unit.keepWindowSeconds": "20",
    "unit.keepStepSeconds": "5",
    "unit.keepStepUnits": str(STEP_UNITS),
    "unit.keepCooldownSeconds": "60",
    "unit.keepStartFreeMb": "4096",
    "unit.keepStopFreeMb": "1024",
}
IDLE = "15"
# The defaults, for the times that count.
LIVE = {
    "unit.keepWindowSeconds": "300",
    "unit.keepStepSeconds": "10",
    "unit.keepStepUnits": "2",
    "unit.keepCooldownSeconds": "600",
    "unit.keepStartFreeMb": "16384",
    "unit.keepStopFreeMb": "8192",
    "unit.idleSeconds": "120",
}
SCOUTS, ANTENNAS = 18, 30
PATROL = "Data/Prefabs/LegacyContent/Light patrol drone.sbc"
PAUSED = r"Keep loaded: unit \d+ of \d+ is paused for"


def rows(bench) -> dict[int, dict]:
    return {r["Unit"]: r for r in bench.cluster.get("/registry/units")}


class Fleet:
    def __init__(self, bench, count: int):
        self.bench, self.count = bench, count
        self.grids: list[int] = []
        self.identity = 0
        self.homes = NODES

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

    @property
    def named(self) -> set[int]:
        return set(self.grids[-NAMED:])

    def kept(self) -> dict:
        return self.bench.cluster.get(f"/registry/units/kept?owner={self.identity}")

    def states(self) -> Counter:
        return Counter(p["state"] for p in self.kept()["grids"])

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
                    f"&static=0&name=drone-{index + 1}"
                    + ("-online" if index >= self.count - NAMED else ""),
                    "POST",
                )["grid"]
            )
        wait_until(
            lambda: len(self.loaded()) == self.count,
            120,
            f"the {self.count} drones are units",
        )

    def wait(self, kept: int, timeout: float) -> float | None:
        """Seconds until exactly ``kept`` drones are loaded and every other one is offline."""
        start = time.time()
        done = _poll(
            lambda: len(self.loaded()) == kept
            and self.offline() == self.count - kept
            or None,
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

    def check_running(self, label: str) -> None:
        """The scripts of the loaded drones go on."""
        # A drone just granted is on its node a few seconds later.
        wait_until(lambda: len(self.runs()) == len(self.loaded()), 30, "each is there")
        before = self.runs()
        time.sleep(5)
        after = self.runs()
        self.bench.record(f"runs-{label}", {"before": before, "after": after})
        self.bench.check(
            f"{label}: the scripts of the loaded drones go on",
            bool(before) and all(after.get(g, 0) > n for g, n in before.items()),
            f"{len(before)} drones, {min(after.get(g, 0) - n for g, n in before.items())} runs or more in 5 s",
        )

    def nodes(self) -> dict[str, dict]:
        """Each node's sim speed, unit load and resident memory."""
        out = {}
        for node in self.homes:
            report = self.bench.cluster.node(node, "/cluster/partitions")
            pid = next(
                n["Pid"]
                for n in self.bench.cluster.get("/registry/nodes")
                if n["Node"] == node
            )
            with open(f"/proc/{pid}/status", encoding="ascii") as status:
                rss = next(
                    int(line.split()[1]) for line in status if line.startswith("VmRSS")
                )
            out[node] = {
                "sim": round(report["simulationRatio"], 3),
                "loadUs": round(report["unitsLoadUs"]),
                "rssMb": rss // 1024,
                "freeMb": report["freeMemoryMb"],
            }
        return out


def join(bench) -> int:
    bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    row = wait_until(
        lambda: (
            (_try(bench.cluster.get, "/registry/character-units") or {}).get("rows")
            or {}
        ).get(str(CLIENT_ID)),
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
    bench.cluster.handover_config({"unit.idleSeconds": IDLE})
    return fleet


def fleet_case(bench, count: int) -> None:
    fleet = setup(bench, count)
    config = bench.cluster.handover_config
    per_step = STEP_UNITS * len(NODES)

    time.sleep(90)
    bench.check(
        f"far: all {count} drones stay loaded",
        fleet.wait(count, 5) is not None,
        fleet.seen(),
    )
    fleet.check_running("far")
    states = fleet.states()
    bench.check(
        "far: the screens' answer says so",
        states == {"running": count},
        json.dumps(states),
    )
    loaded = fleet.nodes()

    # A node that refuses one value refuses the whole document, and so each later change.
    changed = {
        "unit.keepWord": "Drone 1",
        "unit.keepStartShare": "0.9",
        "unit.keepSlowSim": "0.94",
        "unit.keepSlowShare": "0.45",
        "unit.keepSteadyShare": "0.05",
        "unit.keepStartFreeMb": "12000",
        "unit.keepStopFreeMb": "6000",
    }
    answer = json.dumps(config(changed))
    seen = {n: bench.cluster.node(n, "/cluster/config") for n in NODES}
    bench.record("changed", {"answer": answer, "seen": seen})
    bench.check(
        "settings: every node takes the word and the shares while it runs",
        answer.count('"applied"') >= len(NODES)
        and "refused" not in answer
        and all(
            f'"{key}": "{value}"' in json.dumps(seen[n])
            for n in NODES
            for key, value in changed.items()
        ),
        answer[:400],
    )
    config({key: CONFIG.get(key) for key in changed})

    config({"unit.keepPerPlayer": "0"})
    took = fleet.wait(0, 300)
    bench.check(
        "off: a limit of 0 unloads all", took is not None, f"{took} s {fleet.seen()}"
    )
    time.sleep(20)
    empty = fleet.nodes()
    bench.record("cost", {"loaded": loaded, "empty": empty})
    bench.check(
        "off: the cost of the drones is known",
        True,
        json.dumps({"with": loaded, "without": empty}),
    )

    config({"unit.keepPerPlayer": "9999"})
    series, start = [], time.time()
    while time.time() - start < 300 and (not series or series[-1][1] < count):
        series.append((round(time.time() - start, 1), len(fleet.loaded())))
        time.sleep(1)
    bench.record("on", series)
    most = max(
        (b - a for t, a in series for u, b in series if 0 < u - t <= 5),
        default=0,
    )
    bench.check(
        "on: all load again", series[-1][1] == count, f"{series[-1]} {fleet.seen()}"
    )
    bench.check(
        "on: a few per step",
        most <= 2 * per_step,
        f"at most {most} in 5 s, {per_step} allowed per step",
    )
    # An empty node ticks at dormant.hz, which must not count as slow.
    split = Counter(fleet.loaded().values())
    bench.check("on: both nodes take some", set(split) == set(NODES), str(dict(split)))
    fleet.check_running("on")

    config({"unit.keepPerPlayer": "10"})
    took = fleet.wait(10, 300)
    bench.check(
        "limits: ten of a player, the three with the word among them",
        took is not None and fleet.named <= set(fleet.loaded()),
        f"{took} s {fleet.seen()}",
    )
    config({"unit.keepPerPlayer": "9999", "unit.keepPerHost": "4"})
    took = fleet.wait(4, 300)
    bench.check(
        "limits: four per host, the three with the word among them",
        took is not None and fleet.named <= set(fleet.loaded()),
        f"{took} s {fleet.seen()}",
    )
    config({"unit.keepPerHost": "9999"})
    bench.check(
        "limits: without them all run", fleet.wait(count, 400) is not None, fleet.seen()
    )

    # 25 ms of every frame: the simulation runs at about 0.6 whatever is loaded. An empty node would go dormant, where its
    # speed says nothing, and take drones for one more try.
    config({"dormant.enabled": "false"})
    for node in NODES:
        bench.cluster.node(node, "/test-game-thread-load?ms=25", "POST")
    start, seen, back, named_first = time.time(), fleet.loaded(), 0, False
    series = []
    while time.time() - start < 400 and seen:
        now = fleet.loaded()
        back += len(now.keys() - seen.keys())
        # Each node by itself: it gives up none with the word while it runs one without.
        others = {node for grid, node in now.items() if grid not in fleet.named}
        named_first |= any(seen.get(g) in others for g in fleet.named - now.keys())
        seen = now
        series.append((round(time.time() - start, 1), len(now)))
        time.sleep(1)
    bench.record("overload", series)
    lines = len(_lines(bench, "gateway", PAUSED))
    bench.check(
        "overload: all give way step by step",
        not seen and lines == count,
        f"{series[-1]}, {lines} lines for {count} drones",
    )
    bench.check(
        "overload: a node gives up those with the word last, and none comes back meanwhile",
        not named_first and back == 0,
        f"{back} came back",
    )
    time.sleep(90)
    bench.check(
        "overload: none loads while the nodes are slow",
        not fleet.loaded(),
        fleet.seen(),
    )
    for node in NODES:
        bench.cluster.node(node, "/test-game-thread-load?ms=0", "POST")
    config({"dormant.enabled": "true"})
    took = fleet.wait(count, 400)
    bench.check(
        "overload: at full speed all run again",
        took is not None,
        f"{took} s {fleet.seen()}",
    )

    bench.kill_client(CLIENT_ID)
    took = fleet.wait(0, 300)
    bench.check(
        "log-off: every drone unloads", took is not None, f"{took} s {fleet.seen()}"
    )
    join(bench)
    took = fleet.wait(count, 400)
    bench.check(
        "log-off: with the owner back all run",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    fleet.check_running("log-off")

    bench.kill_client(CLIENT_ID)
    stopped = bench.cluster.stop(grace=240)
    bench.check("restart: the cluster stops cleanly", bool(stopped))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    time.sleep(30)
    bench.check(
        "restart: none runs without its owner", not fleet.loaded(), fleet.seen()
    )
    join(bench)
    took = fleet.wait(count, 400)
    bench.check(
        "restart: with the owner back all run",
        took is not None,
        f"{took} s {fleet.seen()}",
    )
    fleet.check_running("restart")
    bench.exercised(drones=count)


def retire_case(bench, count: int) -> None:
    fleet = setup(bench, count)
    time.sleep(60)
    bench.check("retire: all run", fleet.wait(count, 5) is not None, fleet.seen())
    home = node_at(bench, session(bench).get("backend"))
    leaving = next((n for n in fleet.loaded().values() if n != home), home)
    there = [g for g, n in fleet.loaded().items() if n == leaving]
    bench.record(
        "recycle",
        bench.cluster.nodes_stop(
            "recycle", leaving, reason="SE-3262: drones with nobody near"
        ),
    )
    began = time.time()

    def left():
        _try(bench.cluster.actualize_step)
        return state_of(bench, leaving) not in ("Active", "0") or None

    closed = _poll(left, 420, 1)
    bench.check(
        f"retire: {leaving} closed", bool(closed), f"{time.time() - began:.0f} s"
    )
    unloaded = [
        g
        for g in there
        if _lines(bench, "gateway", rf"Unit placement: unit {g} unloaded")
    ]
    bench.check(
        f"retire: its {len(there)} drones went to another node, none was unloaded",
        bool(there)
        and not unloaded
        and all(owner(bench, g) not in (None, leaving) for g in there),
        json.dumps({"unloaded": unloaded, "owners": [owner(bench, g) for g in there]}),
    )
    time.sleep(20)
    fleet.check_running("retire")
    bench.exercised(drones=count, retired=leaving, moved=len(there))


class Frames(threading.Thread):
    """Each node's longest time without a new frame, and the sim speed of each second."""

    def __init__(self, bench, nodes):
        super().__init__(daemon=True)
        self.bench, self.nodes, self.on = bench, nodes, True
        self.samples = {n: [] for n in nodes}
        self.speeds = {n: [] for n in nodes}

    def run(self) -> None:
        pollers = [
            threading.Thread(target=self.poll, args=(n,), daemon=True)
            for n in self.nodes
        ]
        for poller in pollers:
            poller.start()
        while self.on:
            for node in self.nodes:
                report = _try(self.bench.cluster.node, node, "/cluster/partitions")
                if report:
                    self.speeds[node].append(round(report["simulationRatio"], 3))
            time.sleep(1)

    def poll(self, node: str) -> None:
        while self.on:
            seen = _try(self.bench.cluster.node, node, "/lifecycle-test-frames")
            if seen:
                self.samples[node].append((seen["utcMs"], seen["frame"]))
            time.sleep(0.03)

    def stop(self) -> dict:
        self.on = False
        out = {}
        for node, samples in self.samples.items():
            stalls, since = [], samples[0]
            for sample in samples[1:]:
                if sample[1] != since[1]:
                    stalls.append(sample[0] - since[0])
                    since = sample
            stalls.sort(reverse=True)
            speeds = self.speeds[node]
            out[node] = {
                "simLow": min(speeds),
                "simMean": round(sum(speeds) / len(speeds), 3),
                "slowShare": round(sum(s < 0.95 for s in speeds) / len(speeds), 3),
                "stallsMs": stalls[:5],
                "over250": sum(s > 250 for s in stalls),
            }
        return out


def login_case(bench, count: int) -> None:
    nodes = NODES + ("node-3",)
    config = bench.cluster.handover_config
    bench.start_cluster()
    bench.record("config", config(CONFIG | {"dormant.enabled": "false"}))
    bench.start_client(CLIENT_ID + 1, remote_port=24159)
    bench.wait_spawned(CLIENT_ID + 1)
    fleet = Fleet(bench, count)
    fleet.identity = join(bench)
    fleet.homes = nodes
    prefab = str(bench_module.HOST.server / "Content" / PATROL)
    kinds: dict[int, str] = {}
    # Those with only an antenna get the lowest ids, which come first among equals.
    for index in range(count):
        kind = (
            "antenna"
            if index < ANTENNAS
            else "named" if index >= count - SCOUTS else "script"
        )
        where = f"x={index * 2000.0}&y=300000&z=0&owner={fleet.identity}"
        name = f"drone-{index + 1}" + ("-online" if kind == "named" else "")
        node = nodes[index % len(nodes)]
        if kind == "antenna":
            grid = bench.cluster.node(
                node,
                f"/shadow-test-spawn?{where}&static=0&pb=0&antenna=1&name={name}",
                "POST",
            )["grid"]
        else:
            grid = bench.cluster.node(
                node,
                f"/blueprint-test-spawn?path={quote(prefab)}&{where}&name={name}",
                "POST",
            )["grids"][0]
        fleet.grids.append(grid)
        kinds[grid] = kind
    wait_until(lambda: len(fleet.loaded()) == count, 180, "the drones are units")
    time.sleep(60)
    bench.record("load", fleet.nodes())
    bench.kill_client(CLIENT_ID)
    config({"unit.idleSeconds": IDLE})
    bench.check(
        "login: without the owner none is loaded",
        fleet.wait(0, 400) is not None,
        fleet.seen(),
    )
    config(LIVE)
    calm = Frames(bench, nodes)
    calm.start()
    time.sleep(200)
    before = calm.stop()

    frames = Frames(bench, nodes)
    frames.start()
    start, first, series = time.time(), {}, []
    join(bench)
    joined = round(time.time() - start, 1)
    while time.time() - start < 1500 and len(first) < count:
        now = fleet.loaded()
        for grid in now:
            first.setdefault(grid, round(time.time() - start, 1))
        series.append((round(time.time() - start, 1), len(now)))
        time.sleep(1)
    took = round(time.time() - start, 1)
    during = frames.stop()
    at = {
        k: sorted(t for g, t in first.items() if kinds[g] == k)
        for k in ("named", "script", "antenna")
    }
    result = {
        "joinedS": joined,
        "allS": took,
        "ranges": {k: [v[0], v[-1]] for k, v in at.items() if v},
        "before": before,
        "during": during,
        "nodes": fleet.nodes(),
    }
    bench.record("login", {**result, "series": series})
    print("LOGIN " + json.dumps(result), flush=True)
    bench.check(
        "login: all run again",
        len(first) == count,
        f"{len(first)} after {took} s, the owner joined after {joined} s",
    )
    bench.check(
        "login: first the named, then those with a script, then the antennas",
        all(at.values())
        and at["named"][-1] <= at["script"][0] + 12
        and at["script"][-1] <= at["antenna"][0] + 12,
        json.dumps(result["ranges"]),
    )
    bench.check(
        "login: every node keeps up",
        all(n["slowShare"] < 0.05 for n in during.values()),
        json.dumps(during),
    )
    worst = max(n["stallsMs"][0] for n in before.values())
    bench.check(
        "login: no lag spike the nodes don't have without it",
        max(n["stallsMs"][0] for n in during.values()) <= max(250, 1.5 * worst),
        json.dumps(
            {n: [before[n]["stallsMs"][:3], during[n]["stallsMs"][:3]] for n in nodes}
        ),
    )
    homes, moved = fleet.loaded(), 0
    begin = time.time()
    while time.time() - begin < 180:
        now = fleet.loaded()
        moved += sum(now.get(g) != n for g, n in homes.items())
        homes = {**homes, **now}
        time.sleep(2)
    bench.check(
        "login: then all stay where they are for 3 minutes",
        moved == 0 and len(homes) == count,
        f"{moved} changes",
    )
    bench.exercised(drones=count, seconds=took)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--case", choices=("fleet", "retire", "login"), default="fleet")
    parser.add_argument("--drones", type=int, default=112)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime(
        f"%Y%m%d-%H%M%SZ-keep-running-{args.case}"
    )
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        cases = {"fleet": fleet_case, "retire": retire_case, "login": login_case}
        cases[args.case](bench, args.drones)

    scenario.regular_nodes = 3 if args.case == "login" else 2
    if args.case == "retire":
        scenario.node_control = True
        scenario.spare_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-KEEP-RUNNING",
        "SE-3262: a player's drones run on with nobody near",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for check in outcome.checks:
        print(
            f"{'PASS' if check.passed else 'FAIL'} {check.label} | {str(check.detail)[:300]}"
        )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
