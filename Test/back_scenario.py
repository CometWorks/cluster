"""An older package goes on with the state that this one saved, after a clean stop.

    OLD_PACKAGE=folder python Test/back_scenario.py   (Test/'s virtualenv, host.env; CLUSTER_PACKAGE is the new package)

The seated leg of P2-KEEP-VIEW on the new package, a clean stop, then the same leg on the same run root with the old one.
Each half is a process of its own, because the harness reads the package once.

    python Test/back_scenario.py stops [10]

Only the first half, that many times: no clean stop may wait for its time limit (SE-3243). Prints how long each took and
what the logs say of a final save that came before its flip was committed.
"""

import json
import os
import re
import subprocess
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
import keep_view_scenario as keep_view

# What the older package can't do yet, whatever state it starts from. OLD_FAILS=label;label adds to it.
OLD_FAILS = [
    "the client gets every removal of a node it leaves",
    *filter(None, os.environ.get("OLD_FAILS", "").split(";")),
]


def first(bench) -> None:
    bench.keep_root = True
    keep_view.run(bench, "default", ["seated"])
    for client in list(bench.clients):
        bench.kill_client(client)
    begun = time.time()
    clean = bench.cluster.stop(grace=180)
    row = {"seconds": round(time.time() - begun, 1), "clean": clean}
    for log in sorted(bench.run_root.glob("*.log")):
        early = [
            line.strip()
            for line in log.read_text(errors="replace").splitlines()
            if re.search(r"flip of unit \d+ to epoch \d+ is not committed yet", line)
        ]
        if early:
            row[log.name] = {"early saves": len(early), "last": early[-1][-300:]}
    print("STOP " + json.dumps(row), flush=True)
    bench.check("the cluster stopped cleanly", clean)


def second(bench) -> None:
    bench.keep_root = True
    before = sorted(p.name for p in bench.run_root.iterdir())
    bench.check(
        "there is a state to start from", "gateway-registry" in before, str(before)
    )
    bench.cluster.prepare = lambda wipe=False: None
    keep_view.run(bench, "default", ["seated"])


def half(name: str) -> bool:
    scenario = {"first": first, "second": second}[name]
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
    old = {**os.environ, "CLUSTER_PACKAGE": os.environ["OLD_PACKAGE"]}
    # Both halves run: the first one is red when CLUSTER_PACKAGE lacks a self-test, and its state is good all the same.
    codes = [
        subprocess.run([sys.executable, "-u", __file__, name], env=env).returncode
        for name, env in (("first", dict(os.environ)), ("second", old))
    ]
    passed = not any(codes)
    print("PASS" if passed else "FAIL")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
