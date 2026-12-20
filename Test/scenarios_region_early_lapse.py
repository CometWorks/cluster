"""SE-2508: a region node whose lease lapses first in a cut waits for its host's link-loss window, not Dead.

``P2-REGION-EARLY-LAPSE`` needs the two-region rig with the delay on, ``CLUSTER_MR_REGIONS=1``, four region nodes
(``CLUSTER_MR_REMOTE_SERVING=4``) and a hold of at least the cut plus 30 s (``CLUSTER_MR_HOLD_SECONDS=150``).

On LINK-HOLD with 0.3.64 the nodes of the region host did not go silent together: node-2, busy with an import, lapsed
11.5 s before node-3, which got a heartbeat through after the cut started. LinkLossHeld reads "another node of the
host heard in the last half TTL" as "this node failed on its own", so node-2 was declared Dead 8 s before the window
opened, and fenced on the return.

Here one region node is SIGSTOPped, the link is cut ``LAG_S`` later, so its lease lapses while the others were heard
less than half a TTL before. The #1218 hold (``CLUSTER_LIVE_PROCESS_GRACE_SECONDS=0``) is off: it only delays the
same decision while the host agent's last report is fresh, and on the rig that report outlives the gap. The stopped
node is resumed during the cut. Checks: the window opens, the link comes back inside it, and within three lease TTLs
of the return every region node is Active on its epoch, with no "failed holding" line.
"""

from __future__ import annotations

import json
import os
import re
import signal
import time

from scenarios_core import _lines

import netem
import remote as multiregion
from rigconfig import load

from cluster import wait_until

CUT_S = 40
LAG_S = 7  # the cut comes this long after the stop: the lapse is 3 s into the cut, the others heard 7 s earlier
LEASE_TTL_S = 10
REGION_NODES = 4
FAILED = r"Node control: (node-\d+) @\S+ failed holding"
WAITS = r"link-loss: lease of (node-\d+) .* waits up to"
STATES = (
    "Active",
    "Closed",
    "Dead",
    "Empty",
)  # NodeState, serialized as a number or a name


def _state(row: dict | None) -> str | None:
    value = (row or {}).get("State")
    return (
        STATES[value] if isinstance(value, int) and 0 <= value < len(STATES) else value
    )


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def p2_region_early_lapse(bench) -> None:
    """SE-2508, see the module docstring."""
    hold = int(os.environ.get("CLUSTER_MR_HOLD_SECONDS", "0"))
    ready = (
        multiregion.regions()
        and multiregion.remote_share(REGION_NODES + 1) == REGION_NODES
        and hold >= CUT_S + 30
        and os.environ.get("CLUSTER_MR_DELAYED") == "1"
    )
    bench.check(
        f"runs on the two-region rig with {REGION_NODES} region nodes, a hold of at least {CUT_S + 30} s and the "
        f"delay on",
        ready,
        json.dumps({"regions": multiregion.regions(), "hold": hold}),
    )
    if not ready:
        return
    config = load()
    host = config.remote.name
    bench.cluster.config.lease_ttl_seconds = LEASE_TTL_S
    bench.cluster.config.gateway_env["CLUSTER_LIVE_PROCESS_GRACE_SECONDS"] = "0"
    bench.start_cluster()
    bench.quiesce(timeout=120)
    cluster = bench.cluster
    cluster.post("/automatic/pause")

    def region_rows() -> dict:
        rows = _try(lambda: cluster.get("/registry/nodes"), []) or []
        return {
            r["Node"]: r
            for r in rows
            if r.get("Host") == host and r.get("Role", 0) in (0, "Regular")
        }

    def link() -> dict:
        answer = _try(lambda: cluster.get("/admin/v1/regions"), {}) or {}
        rows = answer.get("data", answer).get("linkLoss") or []
        return next((row for row in rows if row.get("host") == host), {})

    before = region_rows()
    bench.check(
        f"{REGION_NODES} region nodes are Active before the cut",
        len(before) == REGION_NODES
        and all(_state(r) == "Active" for r in before.values()),
        json.dumps({n: _state(r) for n, r in before.items()}),
    )
    time.sleep(5)
    first = sorted(before)[0]
    failed0 = len(_lines(bench, "gateway", FAILED))
    waits0 = len(_lines(bench, "gateway", WAITS))
    stopped = multiregion.signal_node(bench, first, signal.SIGSTOP)
    resumed = None
    try:
        time.sleep(LAG_S)
        netem.cut(config, True)
        cut_at = time.time()
        try:
            held = _try(
                lambda: wait_until(
                    lambda: link() if link().get("state") == "held" else None,
                    60,
                    "the window",
                ),
                {},
            )
            mid = region_rows()
            time.sleep(max(0.0, CUT_S / 2 - (time.time() - cut_at)))
            resumed = multiregion.signal_node(bench, first, signal.SIGCONT)
            time.sleep(max(0.0, CUT_S - (time.time() - cut_at)))
        finally:
            netem.cut(config, False)
    finally:
        if resumed is None:
            resumed = multiregion.signal_node(bench, first, signal.SIGCONT)
    back = _try(
        lambda: wait_until(
            lambda: link() if link().get("state") == "up" else None, 60, "the return"
        ),
        {},
    )
    time.sleep(3 * LEASE_TTL_S)
    after = region_rows()
    failed = _lines(bench, "gateway", FAILED)[failed0:]
    waits = _lines(bench, "gateway", WAITS)[waits0:]
    result = {
        "first": first,
        "stopped": stopped,
        "resumed": resumed,
        "held": held,
        "back": back,
        "during": {n: [r.get("Epoch"), _state(r)] for n, r in mid.items()},
        "before": {n: [r.get("Epoch"), _state(r)] for n, r in before.items()},
        "after": {n: [r.get("Epoch"), _state(r)] for n, r in after.items()},
        "waits": waits[:4],
        "failed": failed[:8],
    }
    bench.record("early-lapse", result)
    detail = json.dumps(result)
    bench.check(
        "the link-loss window opened during the cut",
        held.get("state") == "held",
        detail,
    )
    bench.check(
        f"{first}, stopped before the cut, is not Dead while the window holds",
        _state(mid.get(first)) == "Active",
        detail,
    )
    bench.check(
        "the link came back inside the window", back.get("state") == "up", detail
    )
    lost = [
        n
        for n in before
        if _state(after.get(n)) != "Active"
        or (after.get(n) or {}).get("Epoch") != before[n].get("Epoch")
    ]
    bench.check(
        f"within {3 * LEASE_TTL_S} s of the return every region node is Active on the same epoch (not: {lost})",
        not lost,
        detail,
    )
    bench.check(
        "no region node failed holding",
        not [line for line in failed if re.search(FAILED, line)],
        detail,
    )
    bench.exercised(first=first)


p2_region_early_lapse.regular_nodes = REGION_NODES + 1

SCENARIOS_REGION_EARLY_LAPSE = {
    "P2-REGION-EARLY-LAPSE": (
        p2_region_early_lapse,
        "SE-2508: a region node whose lease lapses first in a cut waits for its host's link-loss window",
        "2",
    ),
}
