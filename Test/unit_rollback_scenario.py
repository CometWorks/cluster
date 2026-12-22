"""SE-2946: going back from the units-only build to the build a world was converted from (P2-UNIT-ROLLBACK).

    CONVERT_SOURCE_BUILD=/path/to/cluster-0.3.84 python Test/unit_rollback_scenario.py [--no-restore]
    (Test/'s virtualenv, host.env done; CONVERT_SOURCE_BUILD as in convert_units_scenario.py)

A converted Registry can't go back to an older build, so a rollback restores the backup of the stopped cluster taken
before the conversion, together with the old build, and loses what was played since (Docs/GhostGrids.md, "Converting a
world"). WA + node-1 + node-2, no client:

1. The source build runs a world with three stations, in partitions, and stops cleanly.
2. The run root is copied: the backup.
3. The converter and the build under test take the world over. One station is deleted, another is built, and the
   cluster stops cleanly.
4. The backup replaces the run root and the source build starts on it. The start must be Warm, the three stations are
   back with their blocks and places, each on one node, the later one is not there, and a new station joins a
   partition.

The source build's Registry, gateway-rs, plugins and world tool run in 1 and 4; the start script is the one of the
build under test. Quasar's own backup and restore are not part of this: the rehearsal on a test host covers them.
--no-restore leaves out the restore, to show that the checks notice.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from convert_units_scenario import source_build, tool, use_source_build
from scenarios_saves import capture_units

N1, N2 = "node-1", "node-2"
SPOTS = {"first": (20000.0, N1), "second": (24000.0, N1), "third": (40000.0, N2)}
RESTORE = "--no-restore" not in sys.argv[1:]


def seen(bench, grid: int) -> dict:
    """Node -> what it simulates of the grid (a ghost is a copy, not a simulation)."""
    found = {}
    for name in (N1, N2):
        row = bench.cluster.node(name, f"/fast-test-grid-state?grid={grid}")
        ghosts = bench.node_units(name) if row.get("found") else {}
        if row.get("found") and ghosts.get(grid, {}).get("role", "sim") == "sim":
            place = bench.cluster.node(name, f"/fast-test-velocity?entity={grid}")
            found[name] = {
                "blocks": row["blocks"],
                "name": place["name"],
                "position": [round(v, 1) for v in place["position"]],
            }
    return found


def spawn(bench, name: str, x: float) -> int:
    return bench.cluster.node(
        name, f"/trash-test-spawn?x={x}&y=0&z=0&static=true&blocks=27", "POST"
    )["grid"]


def partition(bench, name: str, grid: int) -> int | None:
    """The grid's partition on the source build, once the Registry has it."""
    own = bench.cluster.node(name, f"/partition-of?entity={grid}").get("partition")
    rows = bench.cluster.get("/registry/partitions")
    return own if own in {row["Partition"] for row in rows} else None


def warm(bench, label: str) -> None:
    status = bench.cluster.get("/registry/status").get("lifecycle") or {}
    bench.check(
        f"{label} starts Warm",
        status.get("Startup") == 0,
        f"Startup {status.get('Startup')}, dirty {json.dumps(status.get('DirtyReasons'))}",
    )


def start(bench, label: str) -> None:
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    warm(bench, label)


def stop(bench, label: str) -> None:
    bench.check(f"{label} stops cleanly", bench.cluster.stop(grace=240))


def scenario(bench) -> None:
    source = source_build()
    under_test = use_source_build(bench, source)
    bench.start_cluster()
    bench.cluster.handover_config({"offline.enabled": "false"})
    grids = {key: spawn(bench, name, x) for key, (x, name) in SPOTS.items()}
    before = {key: seen(bench, grid) for key, grid in grids.items()}
    wait_until(
        lambda: all(
            partition(bench, name, grids[key]) for key, (_, name) in SPOTS.items()
        ),
        60,
        "every station's partition has a Registry row",
    )
    bench.record("backed-up", {"grids": grids, "state": before})
    stop(bench, "the source build")

    root = bench.cluster.config.root
    backup = root.with_name(root.name + "-backup")
    shutil.rmtree(backup, ignore_errors=True)
    subprocess.run(["cp", "-a", str(root), str(backup)], check=True)

    under_test()
    registry, work = root / "gateway-registry", root / "convert"
    shutil.rmtree(work, ignore_errors=True)
    work.mkdir()
    for label, arguments in (
        (
            "registry",
            ["--convert-units", "plan", str(registry), str(work / "plan.json")],
        ),
        ("world", ["to-units", str(work / "plan.json"), str(work / "out")]),
        (
            "registry",
            ["--convert-units", "apply", str(registry), str(work / "out")],
        ),
    ):
        done = tool(bench, arguments, label)
        if done.returncode:
            raise ClusterError(
                f"{' '.join(arguments[:2])}: {(done.stdout + done.stderr)[-600:]}"
            )
    start(bench, "the converted world")
    # Units that just started are kept from deletion for a minute (SE-2961).
    bench.cluster.handover_config({"unit.arrivalGraceSeconds": "1"})
    for grid in grids.values():
        bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")
    wait_until(
        lambda: all(seen(bench, grid) for grid in grids.values()),
        120,
        "the units are loaded",
    )
    # The Registry takes the end of a unit only from a node that saved it (SE-2943).
    capture_units(bench, N1, [grids["first"]], 90)
    query = urllib.parse.urlencode(
        {"entityId": grids["first"], "name": before["first"][N1]["name"]}
    )
    wait_until(
        lambda: bench.cluster.node(N1, f"/grid-delete?{query}", "POST")["deleted"],
        120,
        "the first station is deleted",
    )
    later = spawn(bench, N1, 28000.0)

    def played():
        rows = {row["Unit"] for row in bench.cluster.get("/registry/units")}
        return later in rows and grids["first"] not in rows

    bench.check(
        "the units-only build deleted a station and built another",
        bool(wait_until(played, 90, "the Registry has the changes")),
        f"deleted {grids['first']}, built {later}",
    )
    stop(bench, "the units-only build")

    if RESTORE:
        shutil.rmtree(root)
        backup.rename(root)
    use_source_build(bench, source)
    start(bench, "the source build on the restored backup")
    bench.cluster.handover_config({"offline.enabled": "false"})

    def back():
        now = {key: seen(bench, grid) for key, grid in grids.items()}
        return now if all(now.values()) else None

    try:
        after = wait_until(back, 120, "the stations are simulated")
    except ClusterError:
        after = {key: seen(bench, grid) for key, grid in grids.items()}
    bench.record("restored", after)
    bench.check(
        "every station of the backup is back, on one node, with its blocks and place",
        all(
            len(after[key]) == 1
            and list(after[key].values()) == list(before[key].values())
            for key in grids
        ),
        json.dumps({"before": before, "after": after}),
    )
    bench.check(
        "the station built after the backup is gone",
        not seen(bench, later),
        str(later),
    )
    fresh = spawn(bench, N1, 32000.0)
    joined = wait_until(
        lambda: partition(bench, N1, fresh), 60, "a new station joins a partition"
    )
    bench.check("a new station joins a partition", bool(joined), str(joined))
    failed = [
        line
        for name in ("wa-1", N1, N2, "gateway")
        for line in (root / f"{name}.log").read_text(errors="replace").splitlines()
        if re.search(r"node_state=Failed|Unhandled exception", line)
    ]
    bench.check("no process reports a failure", not failed, json.dumps(failed[:5]))
    stop(bench, "the source build after the rollback")


def main() -> int:
    source_build()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-rollback"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-ROLLBACK",
        "SE-2946: restore the backup from before the conversion on the old build",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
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
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", "6")
    sys.exit(main())
