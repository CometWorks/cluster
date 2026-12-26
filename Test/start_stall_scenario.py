"""SE-3181: a long step in a node's start is no stall (P2-START-STALL).

    python Test/start_stall_scenario.py   (Test/'s venv, host.env)

WA + node-1 + node-2, no client. One of node-1's steps before it serves takes 80 s, and the node reports Serving
in the middle of it. The Registry must leave it alone. Then node-1 has started, and a step of
70 s is a stall again: the Registry closes it after 45 s.
"""

from __future__ import annotations

import json
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from rotation_aboard_scenario import state_of
from scenarios_wa_ops import _poll

FIRST_MS, LATER_MS = 80_000, 70_000


def closed_after(bench, since: float, until: float) -> float | None:
    """Seconds from ``since`` to the first moment node-1 is no longer Active, or None up to ``until``."""
    left = _poll(
        lambda: str(state_of(bench, "node-1")) not in ("Active", "0", "None")
        and time.time(),
        until - time.time(),
        0.5,
    )
    return round(left - since, 1) if left else None


def run(bench) -> None:
    cluster = bench.cluster
    cluster.config.node_env_by_id["node-1"] = {
        **cluster.config.node_env_by_id.get("node-1", {}),
        "CLUSTER_TEST_SERVING_DELAY_MS": "20000",
    }
    held = []

    def hold():
        while not held:
            try:
                # The voxel catch-up needs the game thread, so the step to hold is one after it.
                cluster.wait_node_log("node-1", "catch_up_done=true", timeout=5)
                cluster.node("node-1", f"/game-thread-stall?ms={FIRST_MS}", timeout=2)
                held.append(time.time())
            except Exception:  # noqa: BLE001 - node or Registry is not up yet
                time.sleep(0.2)

    threading.Thread(target=hold, daemon=True).start()
    bench.start_cluster()
    serving = time.time()
    if not bench.check(
        "node-1 serves in the middle of its long step",
        bool(held) and serving < held[0] + 45,
        f"{serving - held[0]:.1f} s into it" if held else "the step was never held",
    ):
        return
    closed = closed_after(bench, held[0], held[0] + FIRST_MS / 1000 + 5)
    bench.check(
        "the Registry leaves the starting node alone",
        closed is None,
        (
            f"closed after {closed} s"
            if closed
            else f"active through a step of {FIRST_MS // 1000} s"
        ),
    )
    if closed:
        return
    time.sleep(5)
    asked = time.time()
    cluster.node("node-1", f"/game-thread-stall?ms={LATER_MS}")
    closed = closed_after(bench, asked, asked + LATER_MS / 1000)
    bench.check(
        "a started node that stalls is closed after 45 s",
        closed is not None and 40 <= closed <= 60,
        f"closed after {closed} s",
    )


run.node_control = True


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-start-stall")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-START-STALL",
        "SE-3181: a long step in a node's start is no stall",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
