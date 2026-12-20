"""SE-2444: a Gateway crash right after a region host's link-loss window opened does not reopen a full window.

``P2-REGION-WINDOW-CRASH`` needs the rig with ``CLUSTER_MR_REGIONS=1 CLUSTER_MR_REMOTE_SERVING=2`` and
``CLUSTER_MR_HOLD_SECONDS`` of 60 or more, with the delay on (as ``P2-REGION-LINK-LOSS``).

SE-2367 keeps the window in the Registry state, but opening it only marked the state dirty: the interval flush runs
up to ``CLUSTER_PERSIST_INTERVAL_SECONDS`` later. In a running cluster a World Authority heartbeat whose frame moved
commits the accounting clock about once a second, which flushes the window too; this row holds that commit
(``/accounting-clock-hold``, as P2-WAR-02 does) and sets the interval to an hour, which leaves the window's own commit
as the only one. The link is cut, the window opens, and the Gateway is SIGKILLed a few seconds later and started
again.

Before SE-2444 the restarted Registry had no window: the region's leases started fresh and lapsed again, and a new
window opened from that later time, so the takeover came up to a window late. With the fix the window is held after the
restart with the time it opened before the kill.
"""

from __future__ import annotations

import json
import os
import re
import signal
import time

from cluster import wait_until

import netem
import remote as multiregion
from rigconfig import load


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def _kill_gateway(bench) -> None:
    """SIGKILL the Gateway alone and start it again on its registry folder (the multi-host start refuses a partial
    start, so this uses Cluster.restart_gateway)."""
    cluster = bench.cluster
    pattern = f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry"
    pids = cluster._pgrep(pattern)
    bench.check("the Gateway process is found", bool(pids), str(pids))
    for pid in pids:
        os.kill(pid, signal.SIGKILL)
    wait_until(
        lambda: not cluster._pgrep(pattern) or None, 30, "the killed Gateway to exit"
    )
    cluster.restart_gateway()
    cluster.wait_node_log("gateway", "Gateway listening", timeout=120)
    wait_until(
        lambda: _try(lambda: cluster.get("/registry/nodes")) or None,
        60,
        "the restarted Registry to answer",
    )


def p2_region_window_crash(bench) -> None:
    """SE-2444, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(3) == 2
        and hold >= 60
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        "runs on the two-region rig with two region nodes, a hold window of 60 s or more and the delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    previous = os.environ.get("CLUSTER_PERSIST_INTERVAL_SECONDS")
    os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = "3600"
    cut = False
    try:
        bench.start_cluster()
        bench.quiesce(timeout=120)
        cluster = bench.cluster
        cluster.post("/automatic/pause")

        def link():
            answer = _try(lambda: cluster.get("/admin/v1/regions"), {}) or {}
            rows = answer.get("data", answer).get("linkLoss") or []
            return next((row for row in rows if row.get("host") == host), {})

        cluster.node("wa-1", "/accounting-clock-hold?ms=300000", "POST")
        started = time.time()
        netem.cut(config, True)
        cut = True
        held = wait_until(
            lambda: link() if link().get("state") == "held" else None,
            60,
            "the window to open",
        )
        opened = held.get("openedAt")
        time.sleep(3)  # well inside the hour's flush interval
        _kill_gateway(bench)
        restarted = time.time() - started
        after = (
            _try(
                lambda: wait_until(
                    lambda: link() if link().get("state") else None,
                    30,
                    "the window row",
                ),
                {},
            )
            or {}
        )
        cluster.node("wa-1", "/accounting-clock-hold?ms=0", "POST")
        lost = (
            _try(
                lambda: wait_until(
                    lambda: link() if link().get("state") == "lost" else None,
                    hold + 120,
                    "the window to run out",
                ),
                {},
            )
            or {}
        )
        lost_after = round(time.time() - started, 1)
        netem.cut(config, False)
        cut = False
        result = {
            "hold": hold,
            "openedBefore": opened,
            "afterRestart": after,
            "restartedAfterS": round(restarted, 1),
            "lostAfterS": lost_after,
            "lost": lost,
        }
        bench.record("window-crash", result)
        bench.check(
            "the window is held after the Gateway crash, with the time it opened before",
            after.get("state") == "held"
            and opened is not None
            and after.get("openedAt") == opened,
            json.dumps(result),
        )
        bench.check(
            f"the window ran out once, about {hold} s after it opened, not a window after the restart",
            lost.get("state") == "lost"
            and opened is not None
            and lost.get("openedAt") == opened,
            json.dumps(result),
        )
        bench.exercised(restartedAfterS=round(restarted, 1), lostAfterS=lost_after)
    finally:
        if cut:
            netem.cut(config, False)
        _try(lambda: bench.cluster.node("wa-1", "/accounting-clock-hold?ms=0", "POST"))
        if previous is None:
            os.environ.pop("CLUSTER_PERSIST_INTERVAL_SECONDS", None)
        else:
            os.environ["CLUSTER_PERSIST_INTERVAL_SECONDS"] = previous


p2_region_window_crash.regular_nodes = 3

SCENARIOS_REGION_WINDOW_CRASH = {
    "P2-REGION-WINDOW-CRASH": (
        p2_region_window_crash,
        "SE-2444: a Gateway crash right after a region's link-loss window opened keeps the window",
        "2",
    ),
}
