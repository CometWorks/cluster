"""SE-3480: a stopped script stays stopped when its ship changes nodes, and starts when the ship is loaded.

    python Test/stopped_scripts_scenario.py [--old PACKAGE] [--compile-on-workers on|off] [--welded]
    (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in survival, no client. Six ships with one programmable block each, three scripts in two arms:

  run    runs all the time
  error  throws in its 20th run, which stops it, with the longest echo the game takes, so the error comes after it
  owner  is stopped by a change of owner while it runs

  kept     one grid: the target simulates the grid its players see already
  rebuilt  with a rotor and its top

Each script counts its starts in its Storage and its runs in a field, and shows both in its Custom Data. The steps:

  hop 1, hop 2  every ship goes to node-2 and back. Each script is as before: a stopped one has not been started, has
                its reason and shows the same text, a running one goes on with its memory
  unload        the ships are to be unloaded, but the Registry refuses it, and node-1 simulates them again: as before
  recompile     the stopped owner scripts are recompiled, as a player does it: they run, also after hop 3
  refused       node-1 finds an overlap and doesn't start the ships, so node-2 takes them back: as before
  load          the ships are unloaded and loaded again. As at a load of the world, the stopped scripts start, once.
                Running ones go on with their memory

--old: node-2 runs that release package, from before SE-3480. Hop 1 goes from the new build to the old one and hop 2
back. Running scripts have to keep their memory both ways. Stopped ones start again, as on every older build.
--welded: two other steps instead, which need the Performance plugin's worker compiles. Every compile takes
WELD_COMPILE_MS longer. Each ship gets a new programmable block as from a welder and goes to node-2 and back while the
compile is under way, first on node-1 and then on node-2. A script nobody stopped starts once and only on node-1. In the
second round the owner changes during the compile, after the block's first update: that script stays stopped.
--compile-on-workers: the setting of the Performance plugin, for a run with it in CLUSTER_EXTRA_PLUGINS.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
import mixed_bench
from cluster import wait_until
from flight_handover_scenario import post
from flip_scenario import CONFIG, N1, N2, check_logs, fault, flips, offline, row

OTHER = 144115188075855999  # an identity nobody has
SCRIPT = """// RUN
int n, c;
public Program() { int.TryParse(Storage, out c); c++; Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Save() { Storage = c.ToString(); }
public void Main(string a, UpdateType t) {
  n++; Me.CustomData = "starts=" + c + " runs=" + n; Echo("run " + n);
  THROW
}
"""
SHIPS = [
    f"{kind} {arm}" for kind in ("run", "error", "owner") for arm in ("kept", "rebuilt")
]
WELD_COMPILE_MS = 20000
PERFORMANCE = """<?xml version="1.0" encoding="utf-8"?>
<PerformanceConfig>
<CompileOnWorkerThreads>{}</CompileOnWorkerThreads>
</PerformanceConfig>
"""


def shown(states: list[dict]) -> str:
    """The states as JSON, with the repeated letters of a long echo left out."""
    return re.sub("e{100,}", "e...e", json.dumps(states))[:900]


class Ships:
    def __init__(self, bench):
        self.bench = bench
        self.grids: dict[str, int] = {}
        self.home = N1

    def program(self, name: str) -> str:
        fails = "if (n == 20) { Echo(new string('e', 7990)); throw new Exception(\"probe\"); }"
        # Its own text for every ship and run: a compiled script is cached by it.
        return SCRIPT.replace("RUN", f"{uuid.uuid4().hex} {name}").replace(
            "THROW", fails if name.startswith("error") else ""
        )

    def spawn(self) -> None:
        for i, name in enumerate(SHIPS, 1):
            self.grids[name] = post(
                self.bench,
                N1,
                "/flight-test-spawn",
                {
                    "kind": "script",
                    "at": [i * 20000.0, 0.0, 0.0],
                    "route": [],
                    "program": self.program(name),
                    "display": "",
                    "rotor": name.endswith("rebuilt"),
                    "drill": False,
                },
            )["grid"]
        for name, grid in self.grids.items():
            wait_until(
                lambda: any(
                    unit["Unit"] == grid and (unit["Owner"] or {}).get("Node") == N1
                    for unit in self.bench.cluster.get("/registry/units")
                ),
                60,
                f"{name} is a unit of node-1",
            )

    def look(self) -> dict[str, dict]:
        """Every ship's script on the node that simulates the ships."""
        answer = self.bench.cluster.node(
            self.home, "/pb-test-state?all=true", timeout=120
        )
        found = {block["grid"]: block for block in answer["pbs"]}
        states = {}
        for name, grid in self.grids.items():
            block = found.get(grid) or {}
            counts = re.match(r"starts=(\d+) runs=(\d+)", block.get("customData") or "")
            starts, runs = map(int, counts.groups()) if counts else (0, 0)
            states[name] = {
                "id": block.get("id"),
                "runs on": bool(block.get("instance")),
                "reason": block.get("termination"),
                "text": block.get("info"),
                "starts": starts,
                "runs": runs,
            }
        return states

    def compare(self, step: str, before: dict, names=SHIPS, seconds: float = 8) -> dict:
        """Every script is as it was: stopped with its reason and text, or going on with its memory."""
        time.sleep(seconds)
        after = self.look()
        self.bench.record(step, {"before": before, "after": after})
        for name in names:
            a, b = before[name], after[name]
            if a["runs on"]:
                label = "goes on with its memory"
                ok = (
                    b["runs on"]
                    and b["starts"] == a["starts"]
                    and b["runs"] > a["runs"]
                )
            else:
                label = "stays stopped, with its reason and text"
                ok = b == a
            self.bench.check(f"{step}: {name} {label}", ok, shown([a, b]))
        return after

    def flip(self, target: str) -> dict[str, int]:
        grants = {
            name: self.bench.cluster.post(
                f"/registry/units/grant?unit={grid}&target={target}"
            )["grant"]
            for name, grid in self.grids.items()
        }
        time.sleep(3)
        for grid in self.grids.values():
            self.bench.cluster.node(self.home, f"/unit-flip?unit={grid}", "POST")
        return grants

    def hop(self) -> None:
        target = N2 if self.home == N1 else N1
        self.flip(target)
        for name, grid in self.grids.items():
            wait_until(
                lambda: row(self.bench, grid)["Owner"]["Node"] == target,
                60,
                f"{name} is on {target}",
            )
        self.home = target


def start(bench, ships: Ships) -> dict:
    """Six ships on node-1, two scripts run, the others were stopped."""
    bench.start_cluster()
    # As in the overlap cases of flip_scenario: two units that rest on each other must not become one.
    bench.record(
        "config",
        bench.cluster.handover_config({**CONFIG, "unit.restJoinMeters": "0"}),
    )
    ships.spawn()
    wait_until(
        lambda: all(
            s["runs"] >= 20 and s["runs on"] != name.startswith("error")
            for name, s in ships.look().items()
        ),
        120,
        "the scripts run and the failing ones stopped",
    )
    for name, grid in ships.grids.items():
        if name.startswith("owner"):
            post(bench, N1, f"/pb-test-op?grid={grid}&op=owner&other={OTHER}", {})
    time.sleep(2)
    now = ships.look()
    reasons = {"run": "None", "error": "RuntimeException", "owner": "OwnershipChange"}
    bench.check(
        "before: the error and the owner scripts are stopped, each was started once",
        all(
            s["reason"] == reasons[name.split()[0]]
            and s["runs on"] == name.startswith("run")
            and s["starts"] == 1
            and (
                not name.startswith("error")
                or len(s["text"]) > 8000
                and "probe" in s["text"][7990:]
            )
            for name, s in now.items()
        ),
        json.dumps(now),
    )
    return now


def mixed(bench, ships: Ships) -> None:
    now = start(bench, ships)
    running = [name for name in SHIPS if name.startswith("run")]
    for step in ("new build to old", "old build to new"):
        ships.hop()
        now = ships.compare(step, now, running)
        # An owner script that the older build started runs on, so it has to keep its memory as well.
        running = [name for name in SHIPS if now[name]["runs on"]]
        bench.check(
            f"{step}: every stopped script was started at most once",
            all(s["starts"] <= 3 for s in now.values()),
            json.dumps(now)[:900],
        )


def steps(bench, ships: Ships) -> None:
    now = start(bench, ships)
    for number in (1, 2):
        ships.hop()
        now = ships.compare(f"hop {number}", now)

    # The grant comes after the park, so the Registry refuses the offer (flip_scenario, offline-refused).
    fault(bench, N1, holdOffer=1)
    for grid in ships.grids.values():
        bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(
        lambda: len(offline(bench, N1, 0)["parked"]) == len(SHIPS),
        60,
        "node-1 parks the ships",
    )
    for grid in ships.grids.values():
        bench.cluster.post(f"/registry/units/grant?unit={grid}&target={N2}")
    fault(bench, N1, holdOffer=0)
    wait_until(
        lambda: offline(bench, N1, 0)["thaws"] >= len(SHIPS),
        60,
        "node-1 simulates the ships again",
    )
    for grid in ships.grids.values():
        bench.cluster.post(f"/registry/units/withdraw?unit={grid}")
    now = ships.compare("unload refused", now)

    owners = [name for name in SHIPS if name.startswith("owner")]
    for name in owners:
        url = f"/pb-test-program?block={now[name]['id']}"
        post(bench, N1, url, ships.program(name))
    time.sleep(5)
    now = ships.look()
    bench.check(
        "recompile: the owner scripts run again",
        all(now[name]["runs on"] and now[name]["starts"] == 2 for name in owners),
        json.dumps([now[name] for name in owners]),
    )
    ships.hop()
    now = ships.compare("hop 3", now)

    for i in range(1, len(SHIPS) + 1):
        bench.cluster.node(
            N1,
            f"/overlap-test-row?x={i * 20000.0 - 10}&y=0.6&z=0.4&count=12"
            "&subtype=LargeBlockArmorBlock&name=stopped-scripts-obstacle",
            "POST",
        )
    refusals = flips(bench, N1)["overlapRefusals"]
    fault(bench, N1, blindAnnounce=1)
    grants = ships.flip(N1)
    for name, grid in ships.grids.items():
        wait_until(
            lambda: (r := row(bench, grid))["Owner"]["Node"] == N2
            and r["Epoch"] > grants[name]
            and r["Grant"] is None,
            60,
            f"node-2 has {name} back",
        )
    fault(bench, N1, blindAnnounce=0)
    bench.check(
        "refused: node-1 started none of the ships",
        flips(bench, N1)["overlapRefusals"] - refusals == len(SHIPS),
    )
    now = ships.compare("refused", now)

    for grid in ships.grids.values():
        bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(
        lambda: all(row(bench, grid)["Offline"] for grid in ships.grids.values()),
        90,
        "the ships are unloaded",
    )
    for grid in ships.grids.values():
        bench.cluster.post(f"/registry/units/load?unit={grid}&node={N2}")
    wait_until(
        lambda: all(s["id"] for s in ships.look().values()),
        90,
        "the ships are loaded again",
    )
    running = [name for name in SHIPS if now[name]["runs on"]]
    after = ships.compare("load", now, running)
    for name in SHIPS:
        if name not in running:
            bench.check(
                f"load: {name} started again, once",
                after[name]["starts"] == now[name]["starts"] + 1,
                json.dumps([now[name], after[name]])[:900],
            )


def welded(bench, ships: Ships) -> None:
    bench.start_cluster()
    bench.cluster.handover_config(CONFIG)
    ships.spawn()
    wait_until(
        lambda: all(s["runs"] > 0 for s in ships.look().values()),
        120,
        "the scripts of the ships run",
    )

    def blocks(node: str) -> dict[int, dict]:
        answer = bench.cluster.node(node, "/pb-test-state?all=true", timeout=120)
        return {block["id"]: block for block in answer["pbs"]}

    def brief(found: dict[int, dict], ids: dict[str, int]) -> dict:
        keys = ("instance", "termination", "customData", "info")
        return {n: {k: found.get(i, {}).get(k) for k in keys} for n, i in ids.items()}

    for late_owner in (False, True):
        step = "owner changed during the compile" if late_owner else "welded"
        for node in (N1, N2):
            post(bench, node, f"/pb-test-slow-compile?ms={WELD_COMPILE_MS}", {})
        ids = {
            name: post(
                bench, N1, f"/pb-test-weld?grid={grid}", ships.program("run " + name)
            )["block"]
            for name, grid in ships.grids.items()
        }
        began = time.monotonic()
        if late_owner:
            time.sleep(1)
            for name, grid in ships.grids.items():
                post(bench, N1, f"/pb-test-op?grid={grid}&op=owner&other={OTHER}", {})
        for target in (N2, N1):
            waiting = brief(blocks(ships.home), ids)
            seconds = time.monotonic() - began
            bench.check(
                f"{step}: no script has started when the ships leave for {target}",
                seconds < WELD_COMPILE_MS / 1000
                and all(not s["instance"] for s in waiting.values()),
                f"{seconds:.1f} s after the compile began: {json.dumps(waiting)[:700]}",
            )
            ships.hop()
            began = time.monotonic()
        # Both nodes' compiles are through after this, also the ones that began on node-1 before it gave the ships away
        time.sleep(WELD_COMPILE_MS / 1000 + 10)
        here, there = brief(blocks(N1), ids), brief(blocks(N2), ids)
        bench.record(step, {N1: here, N2: there})
        for name in ids:
            state = here[name]
            if late_owner:
                label = "stays stopped"
                ok = not state["instance"] and state["termination"] == "OwnershipChange"
            else:
                label = "runs, started once"
                ok = state["instance"] and (state["customData"] or "").startswith(
                    "starts=1 "
                )
            bench.check(f"{step}: {name} {label}", ok, json.dumps(state))
        bench.check(
            f"{step}: no script runs on node-2",
            all(not s["instance"] for s in there.values()),
            json.dumps(there)[:900],
        )
        for name, block in ids.items():
            post(bench, N1, f"/pb-test-raze?block={block}", {})


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--old", type=Path)
    parser.add_argument("--compile-on-workers", choices=("on", "off"))
    parser.add_argument("--welded", action="store_true")
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-stopped-scripts")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        cluster = bench.cluster
        cluster.config.world_template = bench_module.survival_template(bench)
        if args.compile_on_workers:
            prepare = cluster.prepare
            text = PERFORMANCE.format(str(args.compile_on_workers == "on").lower())

            def prepared(*arguments, **options):
                prepare(*arguments, **options)
                for name in (N1, N2):
                    folder = bench.run_root / f"{name}-data"
                    folder.mkdir(parents=True, exist_ok=True)
                    (folder / "Performance.cfg").write_text(text, encoding="utf-8")

            cluster.prepare = prepared
        if args.old:
            new, old = bench_module.HOST.package, args.old.expanduser().resolve()
            extras = cluster.config.extra_plugins
            for name, package in (("new", new), ("old", old)):
                mixed_bench.BUILDS[name] = (
                    package / "plugins",
                    mixed_bench._test_plugin_for(extras, package),
                )
            mixed_bench.assign(bench, {"wa-1": "new", N1: "new", N2: "old"})
        test = welded if args.welded else mixed if args.old else steps
        test(bench, Ships(bench))
        for name in (N1, N2):
            bench.record(f"scripts-{name}", flips(bench, name).get("scripts"))
        check_logs(bench)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-STOPPED-SCRIPTS",
        "SE-3480: a stopped script stays stopped when its ship changes nodes",
        "2",
        results,
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        if not item.passed:
            print(f"FAILED {item.label} - {item.detail}")
    if outcome.error:
        print("error: " + str(outcome.error))
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
