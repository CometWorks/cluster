"""SE-2947: safe zones of units on two nodes: overlapping zones, lost reports and what the reports cost (P2-UNIT-ZONES).

    python Test/unit_zones_scenario.py [--cases overlap,reports,parts,expire] [--zones 60]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client.

  overlap  two stations 30 m apart, each with a safe zone block. While one zone is on, vanilla refuses to switch the
           other on: with both stations on one node and with one on each. Then both are on all the same, as two nodes
           made them before each saw the other's. Each comes back on after a flip to the other's node, a flip away from
           it (beside a copy of the other's zone only), an unload and load, and a restart of the cluster.
  reports  --zones stations with their zones on. An idle half minute costs a few hundred bytes a second, an edit costs
           the zone that changed, and a change made while the World Authority drops every message still arrives.
  parts    12 zones with more settings than fit one report: a full report after a lost one keeps node-2's copies.
  expire   two nodes' reports expire while the World Authority can't send: the nodes drop the zones of both.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import random
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_blocks import _identity
from unit_services_scenario import N1, N2, WA, node, poll, row, units

CASES = ["overlap", "reports", "parts", "expire"]
CONFIG = {
    "offline.enabled": "false",
    "offline.observeSeconds": "5",
    "shadow.intervalMs": "500",
    "unit.lifecycle": "true",
    "unit.lifecycleMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "unit.placement": "false",
    "flip.leadMs": "300",
}
IDLE_SECONDS = 30


def spawn(bench, owner: int, x: float, y: float, z: float) -> tuple[int, int]:
    """A powered station with a safe zone block: its grid and the block."""
    spawned = node(
        bench,
        N1,
        f"/shadow-test-spawn?x={x}&y={y}&z={z}&owner={owner}&pb=0&safezone=1",
        "POST",
    )
    return spawned["grid"], spawned["safezone"]


def owned(bench, name: str, grid: int, timeout: float = 60) -> None:
    wait_until(
        lambda: units(bench, name, grid)["role"] == "sim"
        and (s := node(bench, name, f"/shadow-test-state?grid={grid}"))["present"]
        and not s["ghost"],
        timeout,
        f"{name} simulates {grid}",
    )


def zones(bench, name: str, block: int) -> list[dict]:
    return [
        z
        for z in node(bench, name, "/block-test-safezones")["zones"]
        if z["block"] == block
    ]


def case_overlap(bench, owner: int) -> None:
    def check(label: str, ok, detail="") -> None:
        bench.check(f"overlap: {label}", bool(ok), json.dumps(detail))

    grids, blocks = zip(*(spawn(bench, owner, 0, 0, 60000 + z) for z in (0, 30)))
    for grid in grids:
        owned(bench, N1, grid)
    first, second = blocks

    def flip(index: int, source: str, target: str) -> None:
        grid = grids[index]
        bench.cluster.post(f"/registry/units/grant?unit={grid}&target={target}")
        wait_until(
            lambda: units(bench, target, grid)["role"] == "shadow",
            30,
            f"{target} holds the shadow of {grid}",
        )
        time.sleep(1.5)
        node(bench, source, f"/unit-flip?unit={grid}", "POST")
        owned(bench, target, grid)

    def is_on(block: int, name: str, timeout: float = 20):
        """The owner's own zone (its state is read through the block)."""
        return poll(
            lambda: node(bench, name, f"/block-test-safezone-state?block={block}").get(
                "enabled"
            ),
            timeout,
        )

    def both_on(leg: str, *holders: str) -> None:
        for label, block, holder in zip(("first", "second"), blocks, holders):
            on = is_on(block, holder)
            check(
                f"{leg}: the {label} station's zone is on",
                on,
                zones(bench, holder, block),
            )

    on = node(bench, N1, f"/block-test-safezone-on?block={first}", "POST")
    check("the first station's zone is on", on["enabled"], on)
    refused = node(bench, N1, f"/block-test-safezone-on?block={second}", "POST")
    check(
        "vanilla refuses the overlapping zone on the same node",
        refused["zone"] and not refused["enabled"],
        refused,
    )
    flip(1, N1, N2)
    seen = poll(lambda: any(z["enabled"] for z in zones(bench, N2, first)), 20)
    check("node-2 holds a copy of the first zone", seen, zones(bench, N2, first))
    refused = node(bench, N2, f"/block-test-safezone-enable?block={second}", "POST")
    check(
        "the overlapping zone is refused with the stations on different nodes too",
        not refused["enabled"],
        refused,
    )

    node(bench, N2, f"/block-test-safezone-overlap?block={second}", "POST")
    seen = poll(lambda: any(z["enabled"] for z in zones(bench, N1, second)), 20)
    check("node-1 holds a copy of the second zone", seen, zones(bench, N1, second))
    both_on("before", N1, N2)
    flip(0, N1, N2)
    both_on("after a flip to the other station's node", N2, N2)
    flip(1, N2, N1)
    both_on("after a flip away, beside a copy", N2, N1)

    grid = grids[1]
    time.sleep(6)  # the auto-save and the unit's ledger
    bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(lambda: row(bench, grid)["Offline"], 60, "the unit goes offline")
    bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")
    owned(bench, N1, grid)
    both_on("after an unload and load", N2, N1)

    check("the cluster stops", bench.cluster.stop(grace=240))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)

    def holder(grid: int):
        name = row(bench, grid)["Owner"]["Node"]
        if units(bench, name, grid)["role"] != "sim":
            return None
        state = node(bench, name, f"/shadow-test-state?grid={grid}")
        return name if state["present"] and not state["ghost"] else None

    both_on(
        "after a restart",
        *(
            wait_until(
                lambda grid=grid: poll(lambda: holder(grid), 5), 180, f"{grid} loads"
            )
            for grid in grids
        ),
    )


def case_reports(bench, owner: int, count: int) -> None:
    def check(label: str, ok, detail="") -> None:
        bench.check(f"reports: {label}", bool(ok), json.dumps(detail))

    stations = [
        spawn(bench, owner, 20000.0 * (i % 10), 20000.0 * (i // 10), -60000)
        for i in range(count)
    ]
    for grid, _ in stations:
        owned(bench, N1, grid, 120)
    on = [
        node(bench, N1, f"/block-test-safezone-on?block={block}", "POST")["enabled"]
        for _, block in stations
    ]
    check(f"{count} zones are on", all(on), on.count(True))

    def listed() -> int:
        known = {z["block"] for z in node(bench, N2, "/safe-zone-ledger")["remote"]}
        return len(known & {block for _, block in stations})

    check("node-2's ledger lists them", poll(lambda: listed() == count, 30), listed())

    def sent() -> dict[str, int]:
        return {
            name: sum(
                kind["bytes"]
                for kind in node(
                    bench, name, "/global-test-bytes?subsystem=safezones"
                ).values()
            )
            for name in (N1, N2, WA)
        }

    def cost(seconds: float, action=None) -> dict[str, int]:
        before = sent()
        if action:
            action()
        time.sleep(seconds)
        after = sent()
        return {name: after[name] - before[name] for name in after}

    sent()  # installs the counter
    time.sleep(3)
    idle = cost(IDLE_SECONDS)
    per_second = {name: round(value / IDLE_SECONDS) for name, value in idle.items()}
    block = stations[0][1]
    tamper = f"/block-test-safezone-tamper?block={block}"
    edit = cost(3, lambda: node(bench, N1, tamper, "POST"))
    numbers = {"zones": count, "idleBytesPerSecond": per_second, "editBytes3s": edit}
    bench.record("reports-bytes", numbers)
    print("BYTES", json.dumps(numbers), flush=True)
    check(
        "an idle second costs less than 1 kB per node",
        max(per_second.values()) < 1000,
        numbers,
    )
    check(
        "an edit does not send every zone again",
        max(edit.values()) < 300 * count,
        numbers,
    )

    # A viewer at the first station makes node-2 keep a copy of its zone.
    at = zones(bench, N1, block)[0]["position"]
    bench.cluster.handover_config({"ghost.testViewerAt": ",".join(map(str, at))})
    try:

        def shooting(name: str):
            found = zones(bench, name, block)
            return found[0]["shooting"] if found else None

        def same():
            return shooting(N2) is not None and shooting(N1) == shooting(N2)

        check("node-2 has the edited settings", poll(same, 15))
        node(bench, WA, "/test-wa-partition?ms=4000", "POST")
        node(bench, N1, tamper, "POST")
        check("the World Authority misses the next edit", not poll(same, 2))
        began = time.time()
        check(
            "node-2 gets it once the World Authority answers again",
            poll(same, 20),
            round(time.time() - began, 1),
        )
        check(
            "and still lists every zone", poll(lambda: listed() == count, 10), listed()
        )
    finally:
        bench.cluster.handover_config({"ghost.testViewerAt": None})


def copies(bench, name: str, blocks) -> dict[int, int]:
    """The enabled zone entity of each block at a node."""
    return {
        z["block"]: z["entityId"]
        for z in node(bench, name, "/block-test-safezones")["zones"]
        if z["block"] in blocks and z["enabled"]
    }


def case_parts(bench, owner: int) -> None:
    def check(label: str, ok, detail="") -> None:
        bench.check(f"parts: {label}", bool(ok), json.dumps(detail))

    stations = [
        spawn(bench, owner, 200.0 * (i % 4), 200.0 * (i // 4), 120000)
        for i in range(12)
    ]
    blocks = [block for _, block in stations]
    for grid, _ in stations:
        owned(bench, N1, grid, 120)
    bench.cluster.handover_config({"ghost.testViewerAt": "300,200,120000"})
    try:
        for block in blocks:
            node(bench, N1, f"/block-test-safezone-on?block={block}", "POST")
            node(bench, N1, f"/block-test-safezone-players?block={block}", "POST")
        poll(lambda: len(copies(bench, N2, blocks)) == len(blocks), 30)
        time.sleep(3)
        before = copies(bench, N2, blocks)
        check("node-2 has a copy of every zone", len(before) == len(blocks), before)
        sent = node(bench, N1, "/global-test-bytes?subsystem=safezones")
        node(bench, WA, "/test-wa-partition?ms=3000", "POST")
        node(bench, N1, f"/block-test-safezone-tamper?block={blocks[0]}", "POST")
        fewest, end = len(before), time.time() + 10
        while time.time() < end:
            fewest = min(fewest, len(copies(bench, N2, blocks)))
        after = copies(bench, N2, blocks)
        now = node(bench, N1, "/global-test-bytes?subsystem=safezones")
        size = now["Request"]["bytes"] - sent.get("Request", {"bytes": 0})["bytes"]
        check("node-1 sent all settings again", size > 2 * 128 * 1024, size)
        rebuilt = [block for block in blocks if after.get(block) != before.get(block)]
        check(
            "no copy closed at node-2 meanwhile",
            not rebuilt and fewest == len(before),
            {"rebuilt": len(rebuilt), "fewest": fewest},
        )
    finally:
        bench.cluster.handover_config({"ghost.testViewerAt": None})


def case_expire(bench) -> None:
    def check(label: str, ok, detail="") -> None:
        bench.check(f"expire: {label}", bool(ok), json.dumps(detail))

    blocks = [72057594999990001, 72057594999990011]
    bench.cluster.handover_config({"ghost.testViewerAt": "0,0,180000"})
    try:
        for i, block in enumerate(blocks):
            node(
                bench,
                WA,
                f"/safezone-test-report?origin=gone-{i}&block={block}&x={200 * i}&y=0&z=180000",
                "POST",
            )

        def held() -> dict[str, list]:
            return {
                name: [
                    sorted(copies(bench, name, blocks)),
                    sorted(
                        z["block"]
                        for z in node(bench, name, "/safe-zone-ledger")["remote"]
                        if z["block"] in blocks
                    ),
                ]
                for name in (N1, N2)
            }

        check(
            "both nodes hold the zones of two others",
            poll(lambda: all(v == [blocks, blocks] for v in held().values()), 15),
            held(),
        )
        node(bench, WA, "/test-wa-partition?ms=5000", "POST")
        expired = node(bench, WA, "/safezone-test-expire?origins=gone-0,gone-1", "POST")
        check("both reports expire while the link is down", expired["expired"] == 2)
        time.sleep(5)
        check(
            "both nodes drop both zones once it is back",
            poll(lambda: all(v == [[], []] for v in held().values()), 15),
            held(),
        )
    finally:
        bench.cluster.handover_config({"ghost.testViewerAt": None})


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    parser.add_argument("--zones", type=int, default=60)
    args = parser.parse_args()
    selected = args.cases.split(",")
    if unknown := set(selected) - set(CASES):
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-zones")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        bench.start_cluster()
        bench.record("config", bench.cluster.handover_config(CONFIG))
        owner = _identity(bench, f"se2947-owner-{random.randrange(10 ** 6)}")
        for name in selected:
            try:
                if name == "overlap":
                    case_overlap(bench, owner)
                elif name == "parts":
                    case_parts(bench, owner)
                elif name == "expire":
                    case_expire(bench)
                else:
                    case_reports(bench, owner, args.zones)
            except (
                Exception
            ) as exception:  # noqa: BLE001 - one case failing must not hide the other
                bench.check(
                    f"{name}: ran to the end",
                    False,
                    f"{type(exception).__name__}: {exception}",
                )

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-ZONES",
        "SE-2947: overlapping safe zones on two nodes come back, and the zone reports carry only changes",
        "2",
        results,
    )
    print(json.dumps({"error": outcome.error, "results": str(results)}))
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    for item in outcome.checks:
        print(
            f"{'ok     ' if item.passed else 'FAILED '}{item.label} - {str(item.detail)[:300]}"
        )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
