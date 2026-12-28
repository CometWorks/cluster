"""SE-3232: what a player's drones keep when nobody is near them, at a node change and over a clean stop.

    python Test/script_memory_scenario.py [--cases far,offline,handover,stop]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 and one client, who owns three ships:

  parked   a script that counts its runs and keeps a word in a field and another one in Storage
  flown    a script flies it with thrust overrides, the dampeners off and its route only in memory
  patrol   AI Flight and AI Basic fly a patrol

Placement is on with a short idle time (unit.idleSeconds 5, 120 in production). The cases:

  far       the owner is online, 6 km away, and unit.keepPerHost is 0: every ship unloads. Loaded again once the owner is
            back, each goes on where it was
  offline   the same with the owner logged off, and back
  handover  each ship changes nodes and comes back (placement off)
  stop      the cluster stops cleanly with the ships loaded and starts again. Before SE-3232 the closing saves held no
            script memory: the scripts started from Storage and the flown ship braked

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import node_of, unit_row
from cluster import ClusterError, wait_until
from flight_handover_scenario import SCRIPT, post
from flip_scenario import CONFIG, N1, N2
from scenarios_core import CLIENT_ID, _character, _join, _lines
from scenarios_wa_ops import _try

CASES = ["far", "offline", "handover", "stop"]
AWAY_METERS = 6000
SPEED = 5
PLACED = {
    **CONFIG,
    "offline.enabled": "true",
    "unit.placement": "true",
    "unit.spread": "false",
    "unit.idleSeconds": "5",
    "offline.compensate": "false",  # its profiling holds an unload back for minutes
}
KEEPER = """
int runs; string made; string word = "none";
public Program() { made = DateTime.UtcNow.Ticks.ToString(); Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Save() { if (word != "none") Storage = "stored-" + word; }
public void Main(string argument, UpdateType source) {
  if (argument != "") word = argument;
  runs++;
  Echo("made=" + made + ";runs=" + runs + ";word=" + word + ";storage=" + Storage + ";");
}
"""


class Drones:
    def __init__(self, bench, api):
        self.bench, self.api = bench, api
        self.grids: dict[str, int] = {}

    def player(self) -> dict:
        for name in (N1, N2):
            found = _try(
                self.bench.cluster.node,
                name,
                f"/respawn-test-player?userId={CLIENT_ID}",
            )
            if isinstance(found, dict) and found.get("character"):
                return found | {"node": name}
        return {}

    def spawn(self) -> None:
        home = node_of(self.bench)
        at = _character(self.api)["position"]
        owner = self.player()["identityId"]
        for i, (name, kind, program) in enumerate(
            (
                ("parked", "script", KEEPER),
                ("flown", "script", SCRIPT),
                ("patrol", "patrol", ""),
            )
        ):
            start = [at[0] + 200, at[1] + 150 * i, at[2]]
            self.grids[name] = post(
                self.bench,
                home,
                "/flight-test-spawn",
                {
                    "kind": kind,
                    "at": start,
                    "program": program,
                    "speed": SPEED,
                    "owner": owner,
                    "route": [
                        [start[0], start[1], start[2] + z] for z in (-300, 0, -600)
                    ],
                },
            )["grid"]
        for grid in self.grids.values():
            wait_until(lambda: self.owner(grid) == home, 30, f"{grid} is a unit")
        words = {
            "parked": "route-7",
            "flown": f"far,{SPEED},{at[0] + 200},{at[1] + 150},{at[2] - 20000}",
            "patrol": "",
        }
        for name, word in words.items():
            url = f"/flight-test-start?grid={self.grids[name]}"
            post(self.bench, home, url, word)
        time.sleep(5)

    def owner(self, grid: int) -> str | None:
        row = unit_row(self.bench, grid)
        return None if row.get("Offline") else (row.get("Owner") or {}).get("Node")

    def look(self, name: str) -> dict:
        """The ship as its node simulates it; empty while none does."""
        grid = self.grids[name]
        node = self.owner(grid)
        if not node:
            return {}
        track = f"/flight-test-track?grid={grid}&from=0"
        if (
            _try(
                self.bench.cluster.node, node, f"/flight-test-watch?grid={grid}", "POST"
            )
            is None
        ):
            return {}
        time.sleep(0.5)
        answer = _try(self.bench.cluster.node, node, track)
        if not isinstance(answer, dict) or not answer.get("samples"):
            return {}
        last = answer["samples"][-1]
        found = {
            "node": node,
            "at": last[1:4],
            "speed": last[4],
            "aim": last[5],
            "controls": last[7],
            "info": answer.get("info") or "",
        }
        found |= dict(
            part.split("=", 1)
            for part in found["info"].replace("\n", "").split(";")
            if "=" in part
        )
        return found

    def looks(self) -> dict[str, dict]:
        found = {name: self.look(name) for name in self.grids}
        for _ in range(20):
            if (
                "parked" not in self.grids
                or not found.get("parked")
                or "made" in found["parked"]
            ):
                break
            time.sleep(0.5)
            found["parked"] = self.look("parked")
        return found

    def offline(self) -> bool:
        return all(
            unit_row(self.bench, grid).get("Offline") is True
            for grid in self.grids.values()
        )

    def back(self) -> dict[str, dict]:
        """All three simulated again, seen 3 s later, when the scripts have run."""
        wait_until(
            lambda: all(self.looks().values()), 240, "the ships are loaded again"
        )
        time.sleep(3)
        # A ship on its way to its owner's node is on neither for a moment.
        found = self.looks()
        for _ in range(20):
            if all(found.values()):
                break
            time.sleep(0.5)
            found = self.looks()
        return found

    def judge(self, case: str, before: dict, after: dict) -> None:
        def check(label, ok, detail) -> None:
            self.bench.check(f"{case}: {label}", bool(ok), json.dumps(detail)[:400])

        self.bench.record(case, {"before": before, "after": after})
        a, b = before["parked"], after["parked"]
        keep = ("made", "runs", "word", "storage")
        shown = [{k: x.get(k) for k in keep} for x in (a, b)]
        check(
            "the script is the same instance, with its field",
            b.get("made") == a["made"] and b.get("word") == "route-7",
            shown,
        )
        check("it counts on", int(b.get("runs") or 0) > int(a["runs"]), shown)
        check("Storage is there", b.get("storage") == "stored-route-7", shown)
        a, b = before["flown"], after["flown"]
        check(
            "the ship flown by a script flies on",
            b.get("aim") == "far" and b["speed"] > 0.8 * SPEED,
            [a, b],
        )
        a, b = before["patrol"], after["patrol"]
        # It stands for a moment where it turns at a waypoint.
        for _ in range(20):
            if b.get("speed", 0) > 0.5:
                break
            time.sleep(1)
            b = self.look("patrol") or b
        check(
            "the AI patrol flies on",
            b.get("aim") and b["speed"] > 0.5,
            [a, b],
        )

    def unloads(self, case: str, before: dict) -> float:
        """How long after the owner left the last ship was unloaded; checks that each did."""
        left = time.time()
        try:
            wait_until(self.offline, 120, f"{case}: the ships unload")
        except ClusterError:
            pass
        took = time.time() - left
        self.bench.check(
            f"{case}: every ship unloads, a running script or autopilot doesn't keep it",
            self.offline(),
            f"{took:.0f} s after the owner left",
        )
        time.sleep(20)
        self.bench.check(f"{case}: they stay unloaded", self.offline())
        return took

    def moved(self, before: dict, after: dict) -> dict:
        return {n: math.dist(before[n]["at"], after[n]["at"]) for n in self.grids}


def go(run: Drones, meters: float) -> None:
    player = run.player()
    who = player["character"]
    run.bench.cluster.node(
        player["node"],
        f"/test-position?entity={who}&relativeTo={who}&x={meters}",
        "POST",
    )


def case_far(run: Drones) -> None:
    before = run.looks()
    # Their owner is online, so they would run on (SE-3262).
    run.bench.cluster.handover_config({"unit.keepPerHost": "0"})
    go(run, -AWAY_METERS)
    run.unloads("far", before)
    go(run, AWAY_METERS)
    run.bench.cluster.handover_config({"unit.keepPerHost": "9999"})
    after = run.back()
    run.judge("far", before, after)


def case_offline(run: Drones) -> None:
    before = run.looks()
    run.bench.kill_client(CLIENT_ID)
    run.unloads("offline", before)
    run.api = run.bench.start_client(CLIENT_ID)
    run.bench.wait_spawned(CLIENT_ID)
    after = run.back()
    run.judge("offline", before, after)


def case_handover(run: Drones) -> None:
    run.bench.cluster.handover_config({"unit.placement": "false"})
    before = run.looks()
    for _ in range(2):
        for name, grid in run.grids.items():
            source = run.owner(grid)
            target = N2 if source == N1 else N1
            run.bench.cluster.post(f"/registry/units/grant?unit={grid}&target={target}")
            time.sleep(3)
            run.bench.cluster.node(source, f"/unit-flip?unit={grid}", "POST")
            wait_until(lambda: run.owner(grid) == target, 30, f"{name} is on {target}")
    after = run.back()
    run.judge("handover", before, after)


def case_stop(run: Drones) -> None:
    run.bench.cluster.handover_config({"unit.placement": "false"})
    before = run.looks()
    run.bench.kill_client(CLIENT_ID)
    stopped = run.bench.cluster.stop(grace=240)
    run.bench.check("stop: the cluster stops cleanly", stopped)
    run.bench.cluster.start()
    run.bench.cluster.wait_ready(serving=True)
    after = run.back()
    run.judge("stop", before, after)
    for name in (N1, N2):
        run.bench.record(
            f"scripts-{name}", _lines(run.bench, name, r"script of block")[-20:]
        )


def run_cases(bench, selected: list[str]) -> None:
    api = _join(bench)
    bench.record("config", bench.cluster.handover_config(PLACED))
    if (_character(api) or {}).get("state") == "sitting":
        api.character_use()
        time.sleep(2)
    drones = Drones(bench, api)
    drones.spawn()
    for name in selected:
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](drones)
        # One failing case must not hide the others.
        except Exception as exception:  # noqa: BLE001
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}"[:400],
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-script-memory")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run_cases(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-SCRIPT-MEMORY",
        "SE-3232: scripts and drones go on after an idle unload, a handover and a clean stop",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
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
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
