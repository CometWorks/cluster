"""An older package goes on with the state that this one saved, after a clean stop.

    OLD_PACKAGE=folder python Test/back_scenario.py   (Test/'s virtualenv, host.env; CLUSTER_PACKAGE is the new package)

The seated leg of P2-KEEP-VIEW on the new package and a clean stop. The old one starts on that run root, loads every unit
and stops, and what is saved then is the same as before. Then it plays the seated leg too, on the new package's state
again (BACK_AFTER_LOAD=1: on the state after that load). Each part is a process of its own, because the harness reads the
package once.

    python Test/back_scenario.py stops [10]

Only the first half, that many times: no clean stop may wait for its time limit (SE-3243). Prints how long each took and
what the logs say of a final save that came before its flip was committed.
"""

import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

# Each half gets this: the import of bench sets the paths of CLUSTER_PACKAGE's binaries, and a child would keep them.
ENV = dict(os.environ)

import bench as bench_module  # noqa: E402
import keep_view_scenario as keep_view
import state_at_rest
from cluster import ClusterError
from keep_view_scenario import N1, N2
from scenarios_core import _lines
from scenarios_wa_ops import _poll

# What the older package can't do yet, whatever state it starts from. OLD_FAILS=label;label adds to it.
OLD_FAILS = [
    "the client gets every removal of a node it leaves",
    *filter(None, os.environ.get("OLD_FAILS", "").split(";")),
]


PROGRAMS = {
    "ClusterNode.dll": ("plugins/ClusterNode/ClusterNode.dll", 2),
    "WorldAuthority.dll": ("plugins/WorldAuthority/WorldAuthority.dll", 1),
    "ClusterRegistry.dll": ("registry/ClusterRegistry.dll", 1),
    "gateway-rs": ("gateway-rs/gateway-rs", 1),
}


def _hash(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()[:12]


def other_package(bench) -> None:
    """The processes of this cluster have this half's package loaded, by the hash of the files they have mapped."""
    package, loaded = bench_module.HOST.package, {name: [] for name in PROGRAMS}
    for process in Path("/proc").glob("[0-9]*"):
        try:
            if str(bench.run_root).encode() not in (process / "cmdline").read_bytes():
                continue
            maps = (process / "maps").read_text()
        except OSError:
            continue
        for path in {
            line.split(maxsplit=5)[5] for line in maps.splitlines() if "/" in line
        }:
            if (name := Path(path).name) in PROGRAMS:
                loaded[name].append(_hash(Path(path)))
    wanted = {
        name: [_hash(package / path)] * count
        for name, (path, count) in PROGRAMS.items()
    }
    relay = (package / "gateway-rs/VERSION").read_text().splitlines()[1]
    bench.check(
        f"the processes run {package.name}: nodes, WorldAuthority, Registry and relay",
        loaded == wanted,
        json.dumps({"loaded": loaded, "wanted": wanted, "relay": relay}),
    )


def at_rest(bench) -> dict:
    """The state of the stopped cluster, always read with the first half's world tool."""
    package = Path(os.environ["STATE_PACKAGE"])
    tool = package / "tools/MagnetarWorld/MagnetarWorld.dll"
    return state_at_rest.capture(bench.run_root, tool, bench_module.HOST.ds64)


def same_offline(bench, before: dict) -> None:
    """Right after the start: the same units, and offline are those that were. Call it before anything loads a unit."""
    rows = {str(r["Unit"]): r["Offline"] for r in bench.cluster.get("/registry/units")}
    saved = {unit: row["offline"] for unit, row in before["units"].items()}
    bench.check(
        "the same units are there, and the same ones are offline",
        rows == saved,
        json.dumps({"saved": saved, "now": rows}),
    )


def same_state(bench, before: dict, after: dict) -> None:
    """What was offline and got loaded in between counts as online then, so only the start is checked for that."""
    bench.record("state-before", before)
    bench.record("state-after", after)
    found = state_at_rest.compare(before, after, ignore=("offline",))
    bench.check(
        "units, grids, blocks, owners, cargo, characters and bags are the same after a start and a stop",
        bool(before["entities"]) and not found,
        f"{state_at_rest.summary(before)} -> {state_at_rest.summary(after)}; {found[:20]}",
    )


def first(bench) -> None:
    bench.keep_root = True
    keep_view.run(bench, "default", ["seated"])
    for client in list(bench.clients):
        bench.kill_client(client)
    begun = time.time()
    clean = bench.cluster.stop(grace=180)
    row = {"seconds": round(time.time() - begun, 1), "clean": clean}
    for node in ("node-1", "node-2"):
        early = _lines(
            bench, node, r"flip of unit \d+ to epoch \d+ is not committed yet"
        )
        if early:
            row[node] = {"early saves": len(early), "last": early[-1][-300:]}
    print("STOP " + json.dumps(row), flush=True)
    bench.check("the cluster stopped cleanly", clean)


def load(bench) -> None:
    """Starts on the first half's state, loads every unit there is, stops, and compares what is saved then."""
    bench.keep_root = True
    before = at_rest(bench)
    bench.cluster.prepare = lambda wipe=False: None
    bench.start_cluster()
    other_package(bench)
    same_offline(bench, before)
    refused = {}
    for unit in before["units"]:
        try:
            bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
        except ClusterError as error:
            refused[unit] = str(error)[:200]

    def missing() -> list[str]:
        here = {
            str(row["unit"])
            for node in (N1, N2)
            for row in bench.cluster.node(node, "/units")
            if row["role"] == "sim"
        }
        return sorted(before["units"].keys() - here)

    _poll(lambda: not missing(), 90, interval=1)
    bench.check(
        "every unit runs on a node",
        not (left := missing()),
        f"{left}, refused: {refused}",
    )
    time.sleep(10)
    bench.check("the cluster stopped cleanly", bench.cluster.stop(grace=180))
    same_state(bench, before, at_rest(bench))


def second(bench) -> None:
    bench.keep_root = True
    before = sorted(p.name for p in bench.run_root.iterdir())
    bench.check(
        "there is a state to start from", "gateway-registry" in before, str(before)
    )
    bench.cluster.prepare = lambda wipe=False: None
    keep_view.run(bench, "default", ["seated"])
    other_package(bench)


def half(name: str) -> bool:
    scenario = {"first": first, "load": load, "second": second}[name]
    scenario.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime(f"%Y%m%d-%H%M%SZ-back-{name}")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario, "P9-BACK", f"back to an older package, {name} half", "2", results
    )
    good = not outcome.error
    for check in outcome.checks:
        known = name == "second" and any(check.label.startswith(x) for x in OLD_FAILS)
        good &= check.passed or known
        verdict = "ok" if check.passed else "known" if known else "FAILED"
        print(f"{verdict} {name}: {check.label} {check.detail[:300]}")
    if outcome.error:
        print(f"FAILED {name}: ran to the end {outcome.error[-300:]}")
    return good


def main() -> int:
    if sys.argv[1:2] == ["stops"]:
        times = int((sys.argv[2:] or ["10"])[0])
        codes = [
            subprocess.run([sys.executable, "-u", __file__, "first"]).returncode
            for _ in range(times)
        ]
        print(f"{codes.count(0)}/{times} checks passed")
        print("FAIL" if any(codes) else "PASS")
        return 1 if any(codes) else 0
    if len(sys.argv) > 1:
        return 0 if half(sys.argv[1]) else 1
    old = {
        **ENV,
        "CLUSTER_PACKAGE": ENV["OLD_PACKAGE"],
        "STATE_PACKAGE": str(bench_module.HOST.package),
    }
    root = bench_module.HOST.test_root / "p9-back"
    kept = root.with_name("p9-back.kept")
    # All of them run: the first one is red when CLUSTER_PACKAGE lacks a self-test, and its state is good all the same.
    codes = []
    for name, env in (("first", ENV), ("load", old), ("second", old)):
        if name == "load":
            shutil.rmtree(kept, ignore_errors=True)
            # shutil.copytree stops at the relay's socket.
            subprocess.run(["cp", "-a", root, kept], check=True)
        elif name == "second" and os.environ.get("BACK_AFTER_LOAD") != "1":
            # It plays on what the first half saved: every unit loaded once would be another start.
            shutil.rmtree(root)
            kept.rename(root)
        command = [sys.executable, "-u", __file__, name]
        codes.append(subprocess.run(command, env=env).returncode)
    shutil.rmtree(kept, ignore_errors=True)
    passed = not any(codes)
    print("PASS" if passed else "FAIL")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
