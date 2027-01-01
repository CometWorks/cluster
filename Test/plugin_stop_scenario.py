"""SE-3353: a node that is closed gives the other plugins their stop, and one that hangs can't hold it (P2-PLUGIN-STOP).

    python Test/plugin_stop_scenario.py [--rounds N]   (Test/'s venv, host.env)

WA + node-1 + node-2, no client. The test plugin stands in for two plugins: it subscribes ServerControl.Terminating
twice, the first handler takes CLUSTER_TEST_PLUGIN_STOP_MS, the second returns at once. In each mode the cluster starts,
node-1 is recycled as in a rotation, and the cluster stops:

* quick: both return at once, so the stop is as long as without plugins;
* works: the first needs 3 s, and every node waits until it is done;
* hangs: the first never returns; every node leaves at drain.pluginStopSeconds (set to 5 s here) and the second still ran.

The times (close to process end, stop request to the last process's end) go to the record "times", to compare builds.
"""

from __future__ import annotations

import argparse
import json
import statistics
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import _field
from lost_empty_answer_scenario import alive, pid_of, refilled
from rotation_aboard_scenario import nodes, state_of
from scenarios_wa_ops import _poll, _try

LIMIT_S = 5
MODES = {"quick": 0, "works": 3000, "hangs": 3_600_000}


class Ends:
    """When each of these processes ended, by name; polled every 20 ms."""

    def __init__(self, pids: dict[str, int]):
        self.pids, self.at = pids, {}
        threading.Thread(target=self._watch, daemon=True).start()

    def _watch(self):
        while len(self.at) < len(self.pids):
            for name, pid in self.pids.items():
                if name not in self.at and not alive(pid):
                    self.at[name] = time.time()
            time.sleep(0.02)


def log_of(bench, node: str) -> str:
    """The node's console output of this start"""
    return (bench.cluster.config.root / f"{node}.log").read_text(errors="replace")


def check_log(bench, mode: str, node: str, what: str) -> None:
    text = log_of(bench, node)
    marks = {
        "slow begins": text.rfind("plugin-stop: slow begins, Shutdown"),
        "slow ends": text.rfind("plugin-stop: slow ends"),
        "quick": text.rfind("plugin-stop: quick"),
        "left without waiting": text.rfind("the node leaves without waiting for"),
        "final": text.rfind("kind Final" if node.startswith("wa") else "drain finals registered"),
        "exit": text.rfind("process exit 0"),
    }
    told = 0 <= marks["slow begins"] < marks["final"] and 0 <= marks["quick"] < marks["exit"]
    bench.check(f"{mode}: {what} {node} told both plugins, before its final was in", told, json.dumps(marks))
    if mode == "hangs":
        ended = marks["left without waiting"] > 0 > marks["slow ends"]
    else:
        ended = marks["left without waiting"] < 0 <= marks["slow ends"] < marks["exit"]
    bench.check(
        f"{mode}: {what} {node} " + ("left at the limit" if mode == "hangs" else "waited until they were done"),
        ended,
        json.dumps(marks),
    )


def one(bench, mode: str) -> dict:
    cluster = bench.cluster
    cluster.config.node_env["CLUSTER_TEST_PLUGIN_STOP_MS"] = str(MODES[mode])
    bench.start_cluster()
    limit = {"drain.pluginStopSeconds": str(LIMIT_S)}
    print(f"  config: {json.dumps(_try(cluster.handover_config, limit))[:200]}")  # an older build has no such key
    time.sleep(5)
    before = Ends({"node-1": pid_of(bench, "node-1")})
    asked = time.time()
    cluster.nodes_stop("recycle", "node-1", reason="SE-3353: an ordinary rotation")
    closed = _poll(lambda: str(state_of(bench, "node-1")) not in ("Active", "0") and time.time(), 120, 0.05)
    _poll(lambda: _try(cluster.actualize_step) is not None and before.at, 120, 0.2)
    gone = before.at.get("node-1")
    bench.check(f"{mode}: the recycled node-1 ended", bool(gone and closed))
    check_log(bench, mode, "node-1", "the recycled")
    now = refilled(bench, "node-1")
    bench.check(f"{mode}: its slot is refilled", bool(now), json.dumps(now))
    time.sleep(5)
    left = {str(_field(r, "node")): int(_field(r, "pid")) for r in nodes(bench) if _field(r, "pid")}
    ends = Ends({name: pid for name, pid in left.items() if alive(pid)})
    stopped_at = time.time()
    graceful = cluster.stop(grace=120)
    bench.check(f"{mode}: the cluster stopped by itself", bool(graceful))
    _poll(lambda: len(ends.at) == len(ends.pids), 10, 0.1)
    for node in ends.pids:
        check_log(bench, mode, node, "the stopped")
    times = {
        "recycleS": round((gone or 0) - asked, 2),
        "closedToEndS": round((gone or 0) - (closed or 0), 2),
        "stopS": round(max(ends.at.values()) - stopped_at, 2),
        "endsS": {name: round(at - stopped_at, 2) for name, at in sorted(ends.at.items())},
    }
    print(f"  {mode}: {json.dumps(times)}", flush=True)
    return times


ROUNDS = 1


def run(bench) -> None:
    times = {mode: [one(bench, mode) for _ in range(ROUNDS)] for mode in MODES}
    bench.record("times", times)
    middle = {
        mode: {key: statistics.median(t[key] for t in taken) for key in ("closedToEndS", "stopS")}
        for mode, taken in times.items()
    }
    print("  medians: " + json.dumps(middle), flush=True)
    for key, what in (("closedToEndS", "rotation"), ("stopS", "stop")):
        added = middle["hangs"][key] - middle["quick"][key]
        bench.check(
            f"a plugin that hangs adds at most the {LIMIT_S} s limit to a {what}",
            added <= LIMIT_S + 2,
            f"{added:.1f} s",
        )


run.node_control = True


def main() -> int:
    global ROUNDS
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=1)
    ROUNDS = parser.parse_args().rounds
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-plugin-stop")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-PLUGIN-STOP", "SE-3353: the other plugins' stop on a closed node", "2", results
    )
    print(json.dumps({"passed": outcome.passed, "error": outcome.error, "results": str(results)}))
    for item in outcome.checks:
        if not item.passed:
            print("FAILED: " + item.label + (f" - {item.detail}" if item.detail else ""))
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
