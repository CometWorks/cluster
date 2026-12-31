"""SE-3363: what the game thread does while a node holds a base with docked drones, projectors, welders and scripts.

    python Test/drone_hub_scenario.py [--drones 40] [--missing 60] [--welders 4] [--seconds 20] [--trace]

WA + node-1 + node-2 (shows the base's ghosts), no client. The parts are switched on one after the other (/drone-hub-switch), so each step's extra time is that
part's. For each step: the game thread's CPU time, the frame load, the summed work of the "Parallel" threads and the unit
loads of the node's report. --trace also samples the stacks (dotnet-trace) after the measurement of each step, never during it.
The last line starts with DRONE-HUB and has the numbers as JSON.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
import ghost_profile
from flip_scenario import CONFIG, N1, N2, node
from scenarios_pb_worker import log_text

PROCESSES = [N1, N2, "wa-1"]
PARTS = ("scripts", "projectors", "welders", "ghosts")
STEPS = (
    ("all off", ()),
    ("ghosts", ("ghosts",)),
    ("projectors + welders", ("projectors", "welders")),
    ("all on", PARTS),
)


def cpu(pid: int) -> dict[str, float]:
    """CPU seconds by kind of thread."""
    spent = {"main": 0.0, "parallel": 0.0, "havok": 0.0}
    for task in Path(f"/proc/{pid}/task").iterdir():
        try:
            name = (task / "comm").read_text()
            seconds = int((task / "schedstat").read_text().split()[0]) / 1e9
        except OSError:  # The thread ended.
            continue
        if task.name == str(pid):
            spent["main"] += seconds
        elif name.startswith("Parallel"):
            spent["parallel"] += seconds
        elif name.startswith("HkThread"):
            spent["havok"] += seconds
    return spent


def line_checks(bench, measure) -> None:
    """The slow_main_thread line with everything on, and what it costs: the setting off and on in turn."""
    on = {"mainThread.logBelowSimSpeed": "10", "mainThread.logSeconds": "5"}
    off = {"mainThread.logBelowSimSpeed": "0"}
    base = CONFIG | {"dormant.enabled": "false"}
    early = log_text(bench, N1).count("slow_main_thread")
    bench.check("a node at full speed doesn't log the line", early == 0, str(early))
    rules = node(bench, N1, "/cluster/self-test?section=main-thread-time")
    bench.check("the self-test of the time parts passes", rules.get("ok"), str(rules))
    rows = {"off": [], "on": []}
    for label in ("off", "on", "on", "off", "off", "on"):
        bench.cluster.handover_config(base | (on if label == "on" else off))
        rows[label].append(measure(f"line {label}")["mainMs"])
    text = log_text(bench, N1)
    lines = [row for row in text.splitlines() if "slow_main_thread" in row]
    bench.check("a slow node logs the line", len(lines) >= 3, str(len(lines)))
    if not lines:
        return
    print("  " + lines[-1], flush=True)
    parts = re.search(r"ms_per_s:(.*?) of_it:", lines[-1])[1].split()
    values = {key: int(value) for key, value in (one.split("=") for one in parts)}
    bench.check(
        "the parts add up to the wall time",
        985 < sum(values.values()) < 1015,
        str(values),
    )
    bench.check(
        "every part the rig runs has time",
        all(values[one] for one in ("entities", "scripts", "components", "cluster")),
        str(values),
    )
    bench.check(
        "the top lists are filled",
        not re.search(r"(grids|types|session)=-", lines[-1]),
        lines[-1][-400:],
    )
    cost = sum(rows["on"]) / 3 - sum(rows["off"]) / 3
    bench.check("the line costs under 5 ms/s", cost < 5, f"{cost:.1f} ms/s, {rows}")


def scenario(bench, args) -> None:
    bench.cluster.config.world_template = (
        bench_module.HOST.package / "examples/Cluster-Simple"
    )
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    bench.cluster.start(PROCESSES)
    bench.cluster.wait_ready(nodes=PROCESSES)
    bench.cluster.handover_config(CONFIG | {"dormant.enabled": "false"})
    time.sleep(10)
    pid = bench.cluster._node_pid(N1)

    def measure(label: str) -> dict:
        time.sleep(args.settle)
        if grid:
            node(
                bench, N1, f"/drone-hub-state?grid={grid}"
            )  # Starts a new mean of the frame load.
        before, start = cpu(pid), time.time()
        time.sleep(args.seconds)
        spent, wall = cpu(pid), time.time() - start
        row = {
            f"{kind}Ms": round((spent[kind] - before[kind]) / wall * 1000)
            for kind in spent
        }
        row["unitsLoadMs"] = round(
            node(bench, N1, "/cluster/partitions")["unitsLoadUs"] / 1000
        )
        if grid:
            row |= node(bench, N1, f"/drone-hub-state?grid={grid}")
        print(f"  {label}: {json.dumps(row)}", flush=True)
        if args.trace and grid:
            ghost_profile.trace(bench, pid, label.replace(" ", "-"), 12)
        return row

    grid = 0
    result = {"empty": measure("empty")}
    made = node(
        bench,
        N1,
        f"/drone-hub-spawn?x=20000&y=0&z=0&drones={args.drones}&missing={args.missing}&welders={args.welders}",
        "POST",
    )
    grid = made["grid"]
    print(f"  spawned {made['grids']} grids, {made['blocks']} blocks", flush=True)
    time.sleep(8)
    node(bench, N1, f"/drone-hub-dock?grid={grid}", "POST")
    time.sleep(5)
    ghosts = False
    for label, on in STEPS:
        for one in made["ids"]:
            query = f"/ghost-watch?source={N1}&grid={one}&detail=full&keepIds=true"
            if "ghosts" in on:
                node(bench, N2, query, "POST")
            elif ghosts:
                node(bench, N2, f"/ghost-watch?grid={one}", "DELETE")
        ghosts = "ghosts" in on
        for what in PARTS[:-1]:
            node(
                bench,
                N1,
                f"/drone-hub-switch?grid={grid}&what={what}&on={int(what in on)}",
                "POST",
            )
        result[label] = measure(label)
    last = result["all on"]
    line_checks(bench, measure)
    bench.check(
        "the drones are docked", last["docked"] == args.drones, str(last["docked"])
    )
    bench.check("they project themselves", last["projecting"] == args.drones, str(last))
    bench.check(
        "the welders work",
        last["welders"] == args.drones * args.welders,
        str(last["welders"]),
    )
    bench.check(
        "something is left to weld",
        last["buildable"] > 0 or not args.missing,
        str(last),
    )
    bench.record("drone-hub", result)
    print("DRONE-HUB " + json.dumps(result), flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--drones", type=int, default=40)
    parser.add_argument("--missing", type=int, default=60)
    parser.add_argument("--welders", type=int, default=4)
    parser.add_argument("--seconds", type=int, default=15)
    parser.add_argument("--settle", type=int, default=5)
    parser.add_argument("--trace", action="store_true")
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-drone-hub")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-DRONE-HUB",
        "SE-3363: a base with docked drones, projectors and welders",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ")
            + f"{item.label} - {str(item.detail)[:600]}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
