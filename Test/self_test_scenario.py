"""Every section of the plugin's self-test (ClusterSelfTest) on node-1 and on the World Authority of a running cluster,
one by one, then the whole test in one call as an operator would run it; the Gateway's own self-test with it.
"""

from __future__ import annotations

import json
import os
import subprocess
from datetime import datetime, timezone

import bench as bench_module
from cluster import CRASH_ENV, ClusterError
from scenarios_ext import GATEWAY_DLL

# These would touch live data on the World Authority and say so.
REGULAR_NODE_ONLY = ("ship-storage-takes", "ship-storage-retry")


def ask(bench, node, path):
    try:
        return bench.cluster.node(node, path, timeout=300)
    except ClusterError as error:
        return {"ok": False, "error": str(error)[:600]}


def scenario(bench) -> None:
    bench.start_cluster()
    names = (
        ask(bench, "node-1", "/self-test?section=node-link-hold").get("sections") or []
    )
    bench.check("the node lists its sections", len(names) > 80, f"{len(names)}")
    # The whole test first, on a fresh node: antenna-fastpath leaves its strings in the node's parse cache, so a second
    # run in the same process cannot see the patch it checks for.
    got = ask(bench, "node-1", "/self-test")
    bench.check(
        "node-1: the whole self-test in one call",
        bool(got.get("ok")) and got.get("ran") == names,
        f"{len(got.get('ran') or [])} of {len(names)} sections {got.get('error', '')}",
    )
    for name in names:
        got = ask(bench, "wa-1", f"/self-test?section={name}")
        if name in REGULAR_NODE_ONLY:
            bench.check(
                f"wa-1: {name} refuses the World Authority",
                "runs on a regular node" in str(got.get("error")),
                json.dumps(got)[:300],
            )
            continue
        ok = bool(got.get("ok")) and got.get("ran") == [name]
        bench.check(f"wa-1: {name}", ok, "" if ok else json.dumps(got)[:600])
    done = subprocess.run(
        ["dotnet", str(GATEWAY_DLL), "--self-test"],
        cwd=bench_module.HOST.package,
        capture_output=True,
        text=True,
        timeout=900,
        env={**os.environ, **CRASH_ENV},
    )
    bench.check(
        "the Gateway's whole self-test",
        done.returncode == 0,
        (done.stderr or done.stdout)[-500:],
    )


def main() -> int:
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-self-test"
    )
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario, "P2-SELF-TEST", "the whole self-test on a node", "2", results
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for c in outcome.checks:
        if not c.passed:
            print("FAIL " + c.label + (f"  [{c.detail[:600]}]" if c.detail else ""))
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
