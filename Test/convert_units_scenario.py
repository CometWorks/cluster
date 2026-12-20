"""SE-2882: the offline unit converter on a stopped cluster (P2-UNIT-CONVERT).

    python Test/convert_units_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Two stations (ShadowTestHarness: a programmable block counts its runs in Storage),
one with a rotor so its unit has two grids, run on the nodes and the cluster stops cleanly. The converter then runs:
``ClusterRegistry --convert-units plan``, ``MagnetarWorld to-units`` (a dry run first, then the real one) and
``--convert-units apply``. The cluster starts again on the converted registry and saves. Checks:

- the dry run writes only its report, and its counts equal the real run's;
- every station is an offline unit row with its auto-save, and no node holds it: the partition saves lost the grids;
- a second apply is refused (the registry is stamped unit format 1);
- a load names node-2, which builds both grids of the rotor station and runs its programmable block on from the
  count it stopped with.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

N1, N2 = "node-1", "node-2"


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method, timeout=120)


def station(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/shadow-test-state?grid={grid}")


def runs(state: dict) -> int:
    return int(state.get("storage") or 0)


def spawn(bench, name: str, x: float, rotor: bool) -> int:
    grid = node(
        bench,
        name,
        f"/shadow-test-spawn?x={x}&y=0&z=0&owner=0&rotor={int(rotor)}",
        "POST",
    )["grid"]
    wait_until(lambda: runs(station(bench, name, grid)) > 2, 60, f"station {grid} runs")
    if rotor:
        wait_until(
            lambda: station(bench, name, grid).get("groupGrids") == 2,
            30,
            "the rotor top is attached",
        )
    return grid


def tool(bench, arguments: list[str], label: str) -> subprocess.CompletedProcess:
    package = bench_module.HOST.package
    executable = {
        "registry": ["dotnet", str(package / "registry/ClusterRegistry.dll")],
        "world": ["dotnet", str(package / "tools/MagnetarWorld/MagnetarWorld.dll")],
    }[label]
    started = time.time()
    done = subprocess.run(
        executable + arguments,
        capture_output=True,
        text=True,
        env=bench.cluster._tool_env(),
        timeout=3600,
    )
    bench.record(
        f"{label}-{arguments[0]}-{int(started)}.log",
        f"$ {' '.join(executable + arguments)}\nexit {done.returncode} in {time.time() - started:.1f}s\n"
        + done.stdout
        + done.stderr,
    )
    return done


def row(bench, grid: int) -> dict | None:
    return next(
        (r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid), None
    )


def scenario(bench) -> None:
    bench.start_cluster()
    rotor = spawn(bench, N1, 20000.0, rotor=True)
    plain = spawn(bench, N2, 40000.0, rotor=False)
    time.sleep(3)
    before = {
        rotor: runs(station(bench, N1, rotor)),
        plain: runs(station(bench, N2, plain)),
    }
    bench.check(
        "the cluster stops cleanly", bench.cluster.stop(grace=120), "graceful stop"
    )
    registry = bench.cluster.config.root / "gateway-registry"
    work = bench.run_root / "convert"
    plan = work / "plan.json"
    work.mkdir(parents=True, exist_ok=True)

    done = tool(
        bench, ["--convert-units", "plan", str(registry), str(plan)], "registry"
    )
    bench.check("plan", done.returncode == 0, done.stdout.strip() + done.stderr.strip())
    dry = tool(bench, ["to-units", str(plan), str(work / "dry"), "--dry-run"], "world")
    bench.check("to-units --dry-run", dry.returncode == 0, dry.stdout.strip()[-400:])
    real = tool(bench, ["to-units", str(plan), str(work / "out")], "world")
    bench.check("to-units", real.returncode == 0, real.stdout.strip()[-400:])
    dry_counts = json.loads((work / "dry/result.json").read_text())["counts"]
    real_counts = json.loads((work / "out/result.json").read_text())["counts"]
    dry_counts.pop("seconds"), real_counts.pop("seconds")
    bench.check(
        "the dry run writes only its report, with the real run's counts",
        sorted(p.name for p in (work / "dry").iterdir()) == ["result.json"]
        and dry_counts == real_counts,
        json.dumps({"dry": dry_counts, "real": real_counts}),
    )
    bench.record("convert-counts", real_counts)
    done = tool(
        bench,
        ["--convert-units", "apply", str(registry), str(work / "out")],
        "registry",
    )
    bench.check(
        "apply", done.returncode == 0, done.stdout.strip() + done.stderr.strip()
    )
    again = tool(
        bench, ["--convert-units", "plan", str(registry), str(plan)], "registry"
    )
    bench.check(
        "a converted registry is refused",
        again.returncode != 0 and "unit format 1" in again.stderr + again.stdout,
        again.stderr.strip()[-300:],
    )

    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    rows = {grid: row(bench, grid) for grid in (rotor, plain)}
    bench.check(
        "every station is an offline unit with a sphere",
        all(r and r["Offline"] and r["Sphere"] for r in rows.values()),
        json.dumps(rows),
    )
    time.sleep(10)
    held = {
        grid: {name: station(bench, name, grid) for name in (N1, N2)}
        for grid in (rotor, plain)
    }
    bench.check(
        "no node holds a converted station (the partition saves lost the grids)",
        not any(s["present"] for states in held.values() for s in states.values()),
        json.dumps(held),
    )
    bench.cluster.post(f"/registry/units/load?unit={rotor}&node={N2}")
    loaded = wait_until(
        lambda: (s := station(bench, N2, rotor))["present"] and not s["ghost"] and s,
        120,
        "node-2 builds the loaded station",
    )
    bench.check(
        "both grids of the rotor station are loaded",
        loaded.get("groupGrids") == 2,
        json.dumps(loaded),
    )
    resumed = runs(loaded)
    bench.check(
        "the station resumes from the count it stopped with",
        resumed >= before[rotor],
        f"runs {resumed}, before the stop {before[rotor]}",
    )
    later = wait_until(
        lambda: runs(station(bench, N2, rotor)) > resumed
        and runs(station(bench, N2, rotor)),
        60,
        "the station runs on node-2",
    )
    bench.check("simulated again", later > resumed, f"{resumed} -> {later}")


scenario.regular_nodes = 2


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-convert")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-CONVERT",
        "SE-2882: the offline unit converter on a stopped cluster",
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
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", "6")
    sys.exit(main())
