"""SE-2345: a partition save the Registry catalogued but whose answer the node never got.

Before the fix the node gave the save's sequence back, saved the next capture under the same SaveId with other
content, and every save after that was refused "already registered differently". The drain's Final was refused the
same way, the node never became Empty, and a graceful stop could not finish.

``P1-SAV-LOST-ANSWER`` (one host, node-1 and the World Authority): the Gateway is SIGSTOPped for longer than the
node's registry timeout (10 s) while node-1 registers a save. The lease TTL is raised to 60 s so the freeze expires
no lease. The node times out ("written but not registered"); on SIGCONT the Gateway reads the request that waited in
its socket and catalogues the save. Then:
- node-1's next saves register under new sequences, with no "already registered differently" refusal and no fence;
- node-1 reports no catalogue lag (``/node-state`` ``catalogueLag``);
- a graceful stop drains node-1 and ends clean, with no "drain blocked" line.
"""

from __future__ import annotations

import json
import re
import signal
import os
import threading
import time

from cluster import ClusterError, wait_until
from scenarios_core import _lines, _owners
from scenarios_recovery import _save_writers

FREEZE_SECONDS = 14  # longer than the node's 10 s registry timeout
LEASE_TTL_SECONDS = 60  # no lease expires during the freeze
UNREGISTERED = r"partition save written but not registered: partition (\d+) generation (\d+) sequence (\d+)"
REFUSED = r"already registered differently|save registration fenced"


def _try(function, default=None):
    try:
        return function()
    except Exception:  # noqa: BLE001 - a polled read that fails is "not yet"
        return default


def p1_sav_lost_answer(bench) -> None:
    """SE-2345, see the module docstring."""
    bench.cluster.config.lease_ttl_seconds = LEASE_TTL_SECONDS
    bench.start_cluster(nodes=["node-1", "wa-1"])
    cluster = bench.cluster
    pids = cluster._pgrep(
        f"ClusterRegistry.*{re.escape(str(cluster.config.root))}/gateway-registry"
    )
    bench.check("the Gateway process is found", bool(pids), str(pids))
    refused_before = len(_lines(bench, "node-1", REFUSED)) + len(
        _lines(bench, "gateway", REFUSED)
    )
    record: dict = {"replaced": []}

    def owned() -> list[int]:
        return sorted(
            row["Partition"] for row in _owners(bench) if row["Node"] == "node-1"
        )

    def settle() -> None:
        # A merge after the start replaces node-1's partition (as in P2-WAR-02): wait until its set holds 10 s.
        settled = {"set": None, "since": time.time()}

        def stable() -> bool:
            now = owned()
            if now != settled["set"]:
                settled.update(set=now, since=time.time())
            return bool(now) and time.time() - settled["since"] >= 10

        wait_until(lambda: stable() or None, 120, "node-1's partitions to settle")

    def attempt() -> dict:
        partition, _newest_global, newest_save, capture_both = _save_writers(bench)
        capture_both()
        result: dict = {"partition": partition, "before": newest_save()}
        unregistered_before = len(_lines(bench, "node-1", UNREGISTERED))
        # The capture asks node-1, which writes the file and blocks on the frozen Registry until its timeout.
        capture = threading.Thread(
            target=lambda: _try(
                lambda: cluster.node(
                    "node-1", f"/save-capture?partition={partition}", "POST", timeout=30
                )
            ),
            daemon=True,
        )
        for pid in pids:
            os.kill(pid, signal.SIGSTOP)
        frozen = time.time()
        try:
            capture.start()
            time.sleep(FREEZE_SECONDS)
        finally:
            for pid in pids:
                os.kill(pid, signal.SIGCONT)
        result["frozenSeconds"] = round(time.time() - frozen, 1)
        capture.join(30)

        def lost_answer():
            lines = _lines(bench, "node-1", UNREGISTERED)[unregistered_before:]
            found = [
                tuple(int(x) for x in re.search(UNREGISTERED, line).groups())
                for line in lines
            ]
            found = sorted({f for f in found if f[0] == partition})
            result["unanswered"] = found
            return found or None

        _try(
            lambda: wait_until(
                lost_answer, 30, "node-1 to log the unanswered registration"
            )
        )
        lost = result.get("unanswered") or []
        result["catalogued"] = bool(lost) and bool(
            _try(
                lambda: wait_until(
                    lambda: newest_save() >= max(s for _p, _g, s in lost) or None,
                    30,
                    "the late registration",
                ),
                False,
            )
        )
        # The next two saves must register under new sequences.
        capture_both()
        first = newest_save()
        capture_both()
        result["next"] = [first, newest_save()]
        return result

    result = None
    for _ in range(3):
        settle()
        before = owned()
        try:
            result = attempt()
        except ClusterError as error:
            if owned() == before:
                raise
            result = {"error": str(error)[:300]}
        if owned() == before:
            break
        record["replaced"].append(
            {"before": before, "after": owned(), "result": result}
        )
        result = None
    if result is None:
        raise ClusterError(
            f"node-1's partitions changed during three attempts: {record['replaced']}"
        )
    record.update(result)
    lost = result.get("unanswered") or []
    # PRECONDITION, NOT THE RESULT: the node saw no answer for a save the Registry catalogued.
    bench.check(
        "node-1 got no answer for a save the Registry catalogued after the freeze (precondition)",
        bool(lost) and result["catalogued"],
        json.dumps(record),
    )
    first, second = result["next"]
    bench.check(
        "node-1's next saves register under new sequences after the unanswered one",
        bool(lost) and first > max(s for _p, _g, s in lost) and second > first,
        json.dumps(record),
    )
    refused = (_lines(bench, "node-1", REFUSED) + _lines(bench, "gateway", REFUSED))[
        refused_before:
    ]
    bench.check(
        "no save was refused as registered differently or fenced",
        not refused,
        "; ".join(refused)[:400],
    )
    state = _try(lambda: cluster.node("node-1", "/node-state")) or {}
    record["catalogueLag"] = state.get("catalogueLag")
    bench.check(
        "node-1 reports no catalogue lag",
        state.get("catalogueLag") == [],
        json.dumps(state)[:300],
    )

    shutdown = cluster.post(
        "/registry/shutdown/graceful?timeoutSeconds=180&forceAfterSeconds=0",
        timeout=210,
    )
    last = (shutdown or {}).get("LastShutdown") or {}
    record["shutdown"] = {"phase": shutdown.get("Phase"), "dirty": last.get("Dirty")}
    bench.check(
        "the graceful stop drains node-1 and ends clean",
        shutdown.get("Phase") == 4 and last.get("Dirty") == [],
        json.dumps(shutdown)[:400],
    )
    blocked = _lines(bench, "node-1", r"drain blocked|drain final not accepted")
    bench.check(
        "node-1's drain was never blocked", not blocked, "; ".join(blocked)[:400]
    )
    bench.record("save-lost-answer", record)
    bench.exercised(
        route="SIGSTOP Gateway during a save registration -> node timeout, late catalogue -> saves -> stop"
    )


p1_sav_lost_answer.regular_nodes = 1

SCENARIOS_SAVE_LOST_ANSWER = {
    "P1-SAV-LOST-ANSWER": (
        p1_sav_lost_answer,
        "SE-2345: a save catalogued without an answer to the node: next saves register, the drain and stop finish",
        "3",
    ),
}
