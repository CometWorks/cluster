"""SE-2849: where the frame time of idle ghosts goes. CPU traces of the viewer node with and without resting ghosts.

    python Test/ghost_profile.py [--class large] [--seconds 20]   (Test/'s virtualenv, host.env done, dotnet-trace)

Same cluster as P2-GHOST-COST (ghost_cost_scenario.py): the class's grids are spawned on node-1 and node-2 traces
(dotnet-trace, sampled thread time) three windows: empty, with every grid ghosted at full detail and at rest, and with the
real grids spawned on node-2 itself at rest. The .nettrace files and their top-N reports land in the results folder.
"""

from __future__ import annotations

import argparse
import os
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
import ghost_cost_scenario as ghost

TRACE = Path(os.environ.get("DOTNET_TRACE", Path.home() / ".dotnet/tools/dotnet-trace"))


def node_pid(name: str) -> int:
    """The node's process: its data folder is in its command line."""
    out = subprocess.run(
        ["pgrep", "-f", "--", f"-path [^ ]*/{name}-data( |$)"],
        capture_output=True,
        text=True,
    ).stdout
    # Wrappers (flock, the launch bash) carry the same command line; the node is the dotnet process.
    comms = {int(p): Path(f"/proc/{p}/comm").read_text().strip() for p in out.split()}
    print(f"[pid] {name}: {comms}", flush=True)
    pids = [p for p, comm in comms.items() if comm not in ("flock", "bash", "sh")]
    if len(pids) != 1:
        raise RuntimeError(f"{name}: expected one process, found {pids}")
    return pids[0]


def target_env(pid: int) -> dict[str, str]:
    """dotnet-trace finds the runtime's diagnostics socket in the target's TMPDIR."""
    env = dict(os.environ)
    for entry in Path(f"/proc/{pid}/environ").read_bytes().split(b"\0"):
        if entry.startswith(b"TMPDIR="):
            env["TMPDIR"] = entry[7:].decode()
    return env


def trace(bench, pid: int, label: str, seconds: int) -> None:
    out = bench.dir / f"{label}.nettrace"
    collected = subprocess.run(
        [
            str(TRACE),
            "collect",
            "-p",
            str(pid),
            "--profile",
            "dotnet-sampled-thread-time,dotnet-common",
            "--duration",
            time.strftime("%H:%M:%S", time.gmtime(seconds)),
            "-o",
            str(out),
        ],
        capture_output=True,
        text=True,
        env=target_env(pid),
    )
    if collected.returncode != 0:
        raise RuntimeError(
            f"dotnet-trace {collected.returncode}: {collected.stdout[-800:]} {collected.stderr[-800:]}"
        )
    subprocess.run(
        [
            str(TRACE),
            "convert",
            str(out),
            "--format",
            "Speedscope",
            "-o",
            str(out.with_suffix("")),
        ],
        capture_output=True,
        text=True,
    )
    for kind in ("--inclusive", ""):
        report = subprocess.run(
            [
                str(TRACE),
                "report",
                str(out),
                "topN",
                "-n",
                "60",
                *([kind] if kind else []),
            ],
            capture_output=True,
            text=True,
        )
        bench.record(
            f"{label}-top{'-inclusive' if kind else ''}.txt",
            report.stdout + report.stderr,
        )
    print(f"[trace] {label}: {out}", flush=True)


def run(bench, cls: str, seconds: int) -> None:
    bench.start_cluster()
    bench.cluster.handover_config({"offline.enabled": "false"})
    bench.cluster.post(
        "/balance/cost-model?BalanceRiskTolerance=1000&ColocationEngageFraction=0.1"
    )
    pid = node_pid(ghost.VIEWER)
    count = ghost.CLASSES[cls][1]
    source = ghost.spawn(
        bench, ghost.SOURCE, cls, ghost.SOURCE_AT, count * ghost.GHOST_FACTOR
    )
    time.sleep(15)
    trace(bench, pid, "empty", seconds)
    ghost.watch(bench, source, "full")
    time.sleep(10)
    trace(bench, pid, f"ghosts-{len(source)}", seconds)
    ghost.unwatch(bench)
    ghost.close(bench, ghost.SOURCE, source)
    real = ghost.spawn(
        bench, ghost.VIEWER, cls, ghost.VIEWER_AT, count * ghost.GHOST_FACTOR
    )
    time.sleep(30)  # until Havok puts them to sleep
    trace(bench, pid, f"real-{len(real)}", seconds)
    bench.check(
        "traces written", all((bench.dir / f).exists() for f in ("empty.nettrace",))
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--class", dest="cls", default="large")
    parser.add_argument("--seconds", type=int, default=20)
    args = parser.parse_args()
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-ghost-profile"
    )
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.cls, args.seconds)

    outcome = bench_module.run_scenario(
        scenario, "P2-GHOST-PROFILE", "SE-2849: idle ghost frame time", "2", results
    )
    print(results)
    print("PASS" if outcome.passed else f"FAIL {outcome.error}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
