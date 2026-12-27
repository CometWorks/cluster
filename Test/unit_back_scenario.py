"""An older package takes over an offline unit that this one parked, after a clean stop.

    OLD_PACKAGE=folder python Test/unit_back_scenario.py   (Test/'s virtualenv, host.env; CLUSTER_PACKAGE is the new package)

A station with a safe zone that is on, one bag beside it and one 60 m away go offline on the new package, which writes the
zone's center and the bags' places into the rows (SE-3048, SE-3227). The older package starts on that state, still has the
unit and its zone, and loads it with both bags. Each half is a process of its own, because the harness reads the package
once. Prints a line per check and PASS or FAIL.
"""

import json
import os
import random
import subprocess
import sys
import time
from datetime import datetime, timezone

# Each half gets this: the import of bench sets the paths of CLUSTER_PACKAGE's binaries, and a child would keep them.
ENV = dict(os.environ)

import bench as bench_module  # noqa: E402
from back_scenario import at_rest, other_package, same_offline, same_state
from scenarios_blocks import _identity
from unit_lifecycle_scenario import N1, near
from unit_services_scenario import (
    CONFIG,
    SETTLE,
    WA,
    Fixture,
    ledgers,
    node,
    poll,
    row,
    units,
)

AT = (20000.0, 0.0, 50000.0)
NOTE = "unit-back.json"


def zones(bench, name: str, origin: str) -> list[dict]:
    status = node(bench, name, "/safe-zone-ledger")["status"]
    return [z for r in status["nodes"] if r["origin"] == origin for z in r["zones"]]


def first(bench) -> None:
    bench.keep_root = True
    bench.start_cluster()
    bench.cluster.handover_config(CONFIG)
    fx = Fixture(bench, _identity(bench, f"unit-back-{random.randrange(10 ** 6)}"))
    spawned = fx.station("unit-back", 1, "&safezone=1")
    grid, block = spawned["grid"], spawned["safezone"]
    on = node(bench, N1, f"/block-test-safezone-on?block={block}", "POST")
    x, y, z = AT
    bags = [
        node(bench, N1, f"/bag-test-spawn?x={x}&y={y + up}&z={z}&count=1", "POST")[
            "bags"
        ][0]
        for up in (12, 60)
    ]

    def adopted() -> bool:
        rides = {e["id"]: e["adoptedBy"] for e in near(bench, AT, 100)}
        return all(rides.get(bag) == grid for bag in bags)

    bench.check(
        "the zone is on, and the unit has both bags",
        on.get("enabled") is True and bool(poll(adopted, 30)),
        json.dumps({"on": on, "near": near(bench, AT, 100), "bags": bags})[:600],
    )
    fx.unload("unit-back", grid)
    # Without the new fields in the rows the way back proves nothing.
    stored = poll(
        lambda: next(
            (
                led
                for led in ledgers(bench)
                if grid in (led.get("unit"), led.get("Unit"))
                and '"x":' in json.dumps(led).replace("\\", "")
            ),
            None,
        ),
        SETTLE,
    )
    bench.check(
        "the offline unit's row has the zone's center",
        bool(stored),
        json.dumps(ledgers(bench))[:600],
    )

    def kept() -> bool:
        spheres = bench.cluster.get("/registry/voxel-reset-occupancy")["spheres"]
        return any(
            abs(s[0] - x) + abs(s[1] - y - 60) + abs(s[2] - z) < 10 and s[3] < 20
            for s in spheres
        )

    bench.check(
        "the offline unit's row has the bag 60 m away",
        bool(poll(kept, SETTLE)),
        json.dumps(bench.cluster.get("/registry/voxel-reset-occupancy"))[:600],
    )
    (bench.run_root / NOTE).write_text(
        json.dumps({"grid": grid, "block": block, "bags": bags})
    )
    bench.check("the cluster stopped cleanly", bench.cluster.stop(grace=180))


def second(bench) -> None:
    bench.keep_root = True
    note = json.loads((bench.run_root / NOTE).read_text())
    grid, block, bags = note["grid"], note["block"], note["bags"]
    before = at_rest(bench)
    bench.cluster.prepare = lambda wipe=False: None
    bench.start_cluster()
    other_package(bench)
    same_offline(bench, before)
    bench.check(
        "the older package still has the unit, offline",
        bool(row(bench, grid)["Offline"]),
        json.dumps(row(bench, grid)),
    )
    bench.check(
        "the older package still lists the offline unit's zone",
        bool(
            poll(
                lambda: any(
                    z["i"] == block for z in zones(bench, WA, "offline:partitions")
                ),
                SETTLE,
            )
        ),
        json.dumps(node(bench, WA, "/safe-zone-ledger"))[:600],
    )
    bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")

    def loaded() -> bool:
        here = {e["id"] for e in near(bench, AT, 100)}
        return (
            units(bench, N1, grid)["role"] == "sim"
            and node(bench, N1, f"/shadow-test-state?grid={grid}")["present"]
            and set(bags) <= here
        )

    bench.check(
        "loaded: the station and both bags are on node-1",
        bool(poll(loaded, 90)),
        json.dumps({"near": near(bench, AT, 100), "bags": bags})[:600],
    )
    bench.check(
        "loaded: the zone is on",
        bool(poll(lambda: any(z["i"] == block for z in zones(bench, WA, N1)), SETTLE)),
        json.dumps(node(bench, WA, "/safe-zone-ledger"))[:600],
    )
    time.sleep(5)
    bench.check("the older package stopped cleanly", bench.cluster.stop(grace=180))
    same_state(bench, before, at_rest(bench))


def half(name: str) -> bool:
    scenario = {"first": first, "second": second}[name]
    scenario.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime(f"%Y%m%d-%H%M%SZ-unit-back-{name}")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        scenario,
        "P9-UNIT-BACK",
        f"offline unit on an older package, {name} half",
        "2",
        results,
    )
    for check in outcome.checks:
        verdict = "ok" if check.passed else "FAILED"
        print(f"{verdict} {name}: {check.label} {str(check.detail)[:500]}")
    if outcome.error:
        print(f"FAILED {name}: ran to the end {outcome.error[-300:]}")
    return outcome.passed and not outcome.error


def main() -> int:
    if len(sys.argv) > 1:
        return 0 if half(sys.argv[1]) else 1
    old = {
        **ENV,
        "CLUSTER_PACKAGE": ENV["OLD_PACKAGE"],
        "STATE_PACKAGE": str(bench_module.HOST.package),
    }
    passed = all(
        subprocess.run([sys.executable, "-u", __file__, name], env=env).returncode == 0
        for name, env in (("first", ENV), ("second", old))
    )
    print("PASS" if passed else "FAIL")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
