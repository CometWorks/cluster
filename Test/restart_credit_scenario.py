"""SE-2849: a station's production goes on over a clean stop of the cluster (P2-UNIT-RESTART-CREDIT).

    python Test/restart_credit_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, a survival world with mods as in offline_credit_scenario.py, default settings but for
unit.placement, which would unload the station. A station of node-1 refines iron ore. Its use of ore is measured against
the cluster's accounting clock, then the cluster stops cleanly and starts again, twice. The clock stands still while the
World Authority is down, but it runs while the nodes save, stop, start and load, and no node simulates the station then;
here the nodes start 45 s after it, as in a big world that takes long to load. The final save carries the station's
offline profiles, so its load credits that time: the ore used from before the stop until after the load has to match the
clock, with nothing lost and nothing counted twice. Before the change it matched only the time the station was
simulated. 150 more stations have to be credited both times, all in the same moment. Last, a restart with offline.compensate off credits nothing.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import sys
import time
from collections import Counter
from datetime import datetime, timezone

import bench as bench_module
import offline_credit_scenario as offline
from cluster import wait_until
from scenarios_blocks import _identity
from unit_final_scenario import present
from unit_lifecycle_scenario import N1, N2, node, rows, state

#: How long the live rate is measured.
MEASURE_SECONDS = 30
#: How long the World Authority runs alone after the start.
ALONE_SECONDS = 45
#: More stations of node-1, which all want their credit in the same moment after a restart.
STATIONS = 150


def reading(bench, grid: int) -> dict | None:
    """The station's ore and the accounting clock's frame at that moment; None while no node simulates it."""
    for name in present(bench, grid):
        try:
            if found := offline.reading(bench, name, grid):
                return found
        except (
            Exception
        ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
            continue
    return None


def credits(bench, unit: int) -> int:
    """The loads of the unit that credited the interval, over both nodes."""
    return sum("interval credited)" in text for text in offline.loads(bench, unit))


def restart(bench, label: str, grid: int) -> tuple[dict, dict]:
    """The readings right before a clean stop and right after the station is simulated again."""
    before = reading(bench, grid)
    began = time.time()
    stopped = bench.cluster.stop(grace=240)
    took = time.time() - began
    bench.check(
        f"{label}: the cluster stops cleanly",
        stopped and took < 120,
        f"in {took:.0f} s",
    )
    bench.cluster.start(["wa-1"])
    bench.cluster.wait_ready(nodes=["wa-1"], serving=True)
    time.sleep(ALONE_SECONDS)
    for name in (N1, N2):
        bench.cluster.start_node(name)
    bench.cluster.wait_ready(serving=True)
    after = wait_until(
        lambda: reading(bench, grid), 180, f"{label}: the station is back"
    )
    bench.record(label, {"before": before, "after": after, "stopSeconds": took})
    return before, after


def run(bench) -> None:
    offline.world(bench)
    bench.cluster.config.node_env_by_id[N2] = {"CLUSTER_TEST_TEXT_IDS": "7"}
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.record("config", bench.cluster.handover_config({"unit.placement": "false"}))
    owner = _identity(bench, "restart-credit")
    grid = node(bench, N1, f"/offline-test-owned-fixture?owner={owner}", "POST")["grid"]
    unit = wait_until(
        lambda: (
            (entry := state(bench, [grid])[grid])["unit"] in rows(bench)
            and entry["unit"]
        )
        or None,
        60,
        "the station is a unit",
    )
    stations = [
        node(
            bench,
            N1,
            f"/shadow-test-spawn?x={200000 + i % 15 * 500}&y={i // 15 * 500}&z=0&owner=0&pb=0&static=1&name=credit-{i}",
            "POST",
        )["grid"]
        for i in range(STATIONS)
    ]
    wait_until(
        lambda: all(entry["unit"] for entry in state(bench, stations).values()),
        60,
        "all stations are units",
    )
    time.sleep(10)
    start = reading(bench, grid)
    time.sleep(MEASURE_SECONDS)
    end = reading(bench, grid)
    rate = (start["ore"] - end["ore"]) / (end["frame"] - start["frame"])
    bench.record("live rate", {"start": start, "end": end, "orePerFrame": rate})
    if not bench.check(
        "the station refines ore", rate > 0, f"{rate:.5f} ore per clock frame"
    ):
        return

    for label in ("first stop", "second stop"):
        count = credits(bench, unit)
        before, after = restart(bench, label, grid)
        frames = after["frame"] - before["frame"]
        used = before["ore"] - after["ore"]
        share = used / (rate * frames)
        bench.check(
            f"{label}: the ore used over the restart matches the cluster's clock",
            0.9 <= share <= 1.1,
            f"{used:.1f} ore in {frames * 0.016:.0f} s of cluster time, {share:.0%} of the live rate",
        )
        bench.check(
            f"{label}: the load credits the interval once",
            credits(bench, unit) - count == 1,
            f"{credits(bench, unit) - count} credits: {offline.loads(bench, unit)}",
        )

    said = Counter(
        text for station in stations for text in offline.loads(bench, station)
    )
    bench.check(
        f"all {STATIONS} other stations are credited after both restarts",
        said == {"(offline interval credited)": 2 * STATIONS},
        str(dict(said)),
    )

    bench.record("off", bench.cluster.handover_config({"offline.compensate": "false"}))
    time.sleep(3)
    count = credits(bench, unit)
    before, after = restart(bench, "switched off", grid)
    bench.check(
        "switched off: nothing is credited",
        credits(bench, unit) == count,
        json.dumps([before, after]),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-restart-credit")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-UNIT-RESTART-CREDIT",
        "SE-2849: a station's production goes on over a clean stop",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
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
    sys.exit(main())
