"""SE-2849: the first parked unit a node loads after its start gets its offline credit (P2-OFFLINE-CREDIT).

    python Test/offline_credit_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, a survival world with three mods. unit.placement is off, so that only this script parks
and loads units. The credit needs a hash over all mod files, and one of the mods is big enough to keep that hash busy for
a while. Node-2 numbers its text ids differently from node-1, as any two processes with mods do, and the credit must not
depend on them. A station of node-1 refines iron ore. Its use of ore is measured against the cluster's accounting clock.

  late     the station is parked, node-2 is started anew, and long after that the station is its first load. The credit
           has to match the interval. Before the fix this first load started the hash, and lost its credit for good.
  early    the same with the load right after node-2's start: it waits for the hash and is credited, while another station
           flips to node-2 at once.
  queue    eight more stations load before it, and each calculation takes 20 s. Only four are started at a time, but a long
           one doesn't keep its place in the queue, so the station waits for about one of them and not for three.
  long     one calculation takes 90 s, longer than any other wait here: the station is still credited.
  clock    the World Authority gives no clock sample for 15 s: the load waits for it and is credited. When it gives none
           for longer, all nine give up together after about 30 s, and the log says why.
  closing  the load waits again, and the cluster stops cleanly. The stop doesn't wait for the hash, and after the start
           the station is credited.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import re
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import Case, fault, restart, units
from scenarios_blocks import _identity
from scenarios_core import _lines
from scenarios_offline import _survival_template
from unit_lifecycle_scenario import N1, N2, node, rows, state

ORE = "MyObjectBuilder_Ore/Iron"
MODS = {9990031: 1, 9990032: 1, 9990033: 48_000}  # id: MB
#: How long the live rate is measured, and how long the station is parked in the late case.
MEASURE_SECONDS = 30
PARKED_SECONDS = 60
#: More stations for the queue and clock cases.
STATIONS = 8


def world(bench) -> None:
    """A survival world that lists the mods, each staged in every process's own folder."""
    _survival_template(bench)
    items = "".join(
        f'<ModItem FriendlyName="Offline credit {mod}"><Name>{mod}.sbm</Name>'
        f"<PublishedFileId>{mod}</PublishedFileId><PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        for mod in MODS
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = bench.cluster.config.world_template / name
        text, count = re.subn(
            r"<Mods\s*/>", f"<Mods>{items}</Mods>", path.read_text(), count=1
        )
        if count != 1:
            raise AssertionError(f"{name}: no empty <Mods /> to replace")
        path.write_text(text)
    # The game keeps the sun direction as two angles and calculates it anew at each load. From this one it never gets back
    # the same last digits, so every node start has a slightly different sun.
    sector = bench.cluster.config.world_template / "SANDBOX_0_0_0_.sbs"
    text = sector.read_text()
    for name, value in (("SunAzimuth", "2.0392892"), ("SunElevation", "0.022790115")):
        text, count = re.subn(rf"<{name}>[^<]*<", f"<{name}>{value}<", text)
        if count != 1:
            raise AssertionError(f"SANDBOX_0_0_0_.sbs: {count} times {name}")
    sector.write_text(text)
    (sector.parent / (sector.name + "B5")).unlink(missing_ok=True)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for process in ("wa-1", N1, N2):
        for mod, megabytes in MODS.items():
            data = bench.run_root / f"{process}-data" / "Mods" / f"{mod}.sbm" / "Data"
            data.mkdir(parents=True, exist_ok=True)
            with open(data / "padding.bin", "wb") as padding:
                padding.truncate(megabytes * 1_000_000)  # sparse: takes no disk


def reading(bench, name: str, grid: int) -> dict | None:
    """The station's ore and the accounting clock's frame at that moment; None while the node doesn't simulate it."""
    if not state(bench, [grid], name)[grid].get("exists"):
        return None
    before = node(bench, name, "/offline-test-observed")["authorityFrame"]
    (row,) = node(bench, name, f"/offline-test-state?grid={grid}")
    after = node(bench, name, "/offline-test-observed")["authorityFrame"]
    ore = sum(
        float(item["amount"])
        for block in row["blocks"]
        for inventory in block["inventories"]
        for item in inventory["items"]
        if item["type"] == ORE
    )
    return {"ore": ore, "frame": (before + after) / 2}


def loads(bench, unit: int) -> list[str]:
    """What the log says on each load of the unit from its save, oldest first."""
    found = {}
    for name in (N1, N2):
        for line in _lines(
            bench, name, rf"unit {unit} simulated here from the auto-save"
        ):
            stamp = re.search(r"stamp (\d+)", line)[1]
            found[stamp] = line.split("the auto-save", 1)[1].split("(stamp")[0].strip()
    return [text for _, text in sorted(found.items())]


def park(bench, unit: int, grid: int, name: str) -> dict:
    """Parks the unit and returns the last reading before it."""
    before = reading(bench, name, grid)
    bench.cluster.post(f"/registry/units/unload?unit={unit}")

    def parked():
        nonlocal before
        if rows(bench)[unit].get("Offline"):
            return True
        before = reading(bench, name, grid) or before
        return None

    wait_until(parked, 120, "the station is parked")
    return before


def credited(
    bench,
    label: str,
    unit: int,
    before: dict,
    after: dict,
    rate: float,
    held: float = 0,
):
    """``held``: seconds the calculation was held, after the clock's sample that the credit ends at."""
    frames = after["frame"] - before["frame"] - held / 0.016
    used = before["ore"] - after["ore"]
    share = used / (rate * frames)
    bench.check(
        f"{label}: the ore used matches the cluster's clock",
        0.9 <= share <= 1.1,
        f"{used:.1f} ore in {frames * 0.016:.0f} s, {share:.0%} of the live rate",
    )
    said = loads(bench, unit)[-1:]
    bench.check(
        f"{label}: the log says it was credited",
        said == ["(offline interval credited)"],
        str(said),
    )


def back(bench, grid: int, name: str = N2, timeout: float = 90) -> dict:
    return wait_until(
        lambda: reading(bench, name, grid), timeout, f"the station is on {name}", 0.2
    )


def queue_and_clock(bench, unit: int, grid: int, rate: float) -> None:
    others = [
        node(
            bench,
            N2,
            f"/shadow-test-spawn?x={200000 + i * 500}&y=0&z=0&owner=0&pb=0&static=1&name=credit-{i}",
            "POST",
        )["grid"]
        for i in range(STATIONS)
    ]
    wait_until(
        lambda: all(entry["unit"] for entry in state(bench, others, N2).values()),
        60,
        "the other stations are units",
    )
    time.sleep(10)

    def park_all() -> dict:
        for other in others:
            bench.cluster.post(f"/registry/units/unload?unit={other}")
        before = park(bench, unit, grid, N2)
        wait_until(
            lambda: all(rows(bench)[other].get("Offline") for other in others),
            60,
            "the other stations are parked",
        )
        return before

    def load_all() -> float:
        began = time.time()
        for each in [*others, unit]:
            bench.cluster.post(f"/registry/units/load?unit={each}&node={N2}")
        return began

    def last_loads() -> dict:
        """What the log says on the last load of each of the nine; None until all are there again."""
        there = state(bench, [*others, grid], N2)
        if not all(entry.get("exists") for entry in there.values()):
            return None
        return {each: (loads(bench, each) or [""])[-1] for each in [*others, unit]}

    # queue
    before = park_all()
    time.sleep(PARKED_SECONDS)
    fault(bench, N2, creditHoldMs=20000)
    began = load_all()
    after = back(bench, grid)
    took = time.time() - began
    bench.check(
        "queue: a long calculation doesn't hold the others back",
        20 <= took < 35,
        f"the ninth station is there after {took:.1f} s",
    )
    credited(bench, "queue", unit, before, after, rate, held=20)
    said = wait_until(last_loads, 60, "all nine are there")
    bench.check(
        "queue: all are credited",
        set(said.values()) == {"(offline interval credited)"},
        str(set(said.values())),
    )

    # long
    before = park(bench, unit, grid, N2)
    time.sleep(PARKED_SECONDS)
    fault(bench, N2, creditHoldMs=90000)
    began = time.time()
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N2}")
    after = back(bench, grid, timeout=150)
    took = time.time() - began
    bench.check(
        "long: the load waits for its calculation", 90 <= took < 120, f"{took:.1f} s"
    )
    credited(bench, "long", unit, before, after, rate, held=90)
    fault(bench, N2, creditHoldMs=0)

    # clock
    before = park(bench, unit, grid, N2)
    node(bench, "wa-1", "/accounting-clock-hold?ms=15000", "POST")
    began = time.time()
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N2}")
    after = back(bench, grid)
    took = time.time() - began
    bench.check("clock: the load waits for the clock", 10 < took < 30, f"{took:.1f} s")
    credited(bench, "clock", unit, before, after, rate)

    park_all()
    node(bench, "wa-1", "/accounting-clock-hold?ms=120000", "POST")
    began = load_all()
    said = wait_until(last_loads, 110, "all nine are there without a clock")
    took = time.time() - began
    node(bench, "wa-1", "/accounting-clock-hold?ms=0", "POST")
    bench.check(
        "clock: without one, all give up together",
        25 < took < 50
        and all(
            "NOT credited: a fresh accounting clock" in text for text in said.values()
        ),
        f"after {took:.1f} s: {set(said.values())}",
    )


def run(bench) -> None:
    world(bench)
    bench.cluster.config.node_env_by_id[N2] = {"CLUSTER_TEST_TEXT_IDS": "7"}
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.record(
        "config",
        bench.cluster.handover_config(
            {"unit.placement": "false", "offline.observeSeconds": "5"}
        ),
    )
    owner = _identity(bench, "offline-credit")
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
    time.sleep(10)
    start = reading(bench, N1, grid)
    time.sleep(MEASURE_SECONDS)
    end = reading(bench, N1, grid)
    rate = (start["ore"] - end["ore"]) / (end["frame"] - start["frame"])
    bench.record("live rate", {"start": start, "end": end, "orePerFrame": rate})
    if not bench.check(
        "the station refines ore", rate > 0, f"{rate:.5f} ore per clock frame"
    ):
        return

    # late: node-2 has been up for a while, and this is its first load
    before = park(bench, unit, grid, N1)
    restart(bench, N2)
    time.sleep(PARKED_SECONDS)
    began = time.time()
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N2}")
    after = back(bench, grid)
    took = time.time() - began
    credited(bench, "late", unit, before, after, rate)
    bench.check("late: the load doesn't wait for the hash", took < 10, f"{took:.1f} s")
    hashes = sorted(
        set(
            line.split("content hash", 1)[1]
            for line in _lines(bench, N2, "content hash of")
        )
    )
    bench.check(
        "late: the log has the hash's time and the number of mods",
        any(f"of {len(MODS)} mods done after" in line for line in hashes),
        str(hashes),
    )

    # early: node-2 is hashing when the load comes, and another station flips to it meanwhile
    other = Case(bench, "early", 3)
    before = park(bench, unit, grid, N2)
    restart(bench, N2)
    began = time.time()
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N2}")
    other.grant()
    other.flip()
    other.owner_is(N2)
    flipped = time.time() - began
    waiting = reading(bench, N2, grid) is None
    after = back(bench, grid)
    took = time.time() - began
    bench.check(
        "early: the flip doesn't wait, the load does",
        waiting and flipped < 10 and flipped < took,
        f"flip done after {flipped:.1f} s, load after {took:.1f} s",
    )
    credited(bench, "early", unit, before, after, rate)

    queue_and_clock(bench, unit, grid, rate)

    # closing: a clean stop while the load waits
    before = park(bench, unit, grid, N2)
    restart(bench, N2)
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N2}")
    wait_until(
        lambda: units(bench, N2, unit)["role"] == "sim", 20, "node-2 takes it", 0.1
    )
    waiting = reading(bench, N2, grid) is None
    began = time.time()
    stopped = bench.cluster.stop(grace=240)
    took = time.time() - began
    copies = _lines(bench, N2, rf"final state of unit {unit} is the copy it was to be")
    bench.check(
        "closing: the stop doesn't wait for the hash",
        waiting and stopped and took < 30 and bool(copies),
        f"clean {stopped} in {took:.0f} s, {len(copies)} log lines",
    )
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)

    def anywhere():
        for name in (N1, N2):
            try:
                if found := reading(bench, name, grid):
                    return found
            except (
                Exception
            ):  # noqa: BLE001 - a node that has not started its routes yet holds nothing
                continue
        return None

    after = wait_until(anywhere, 120, "the station is back")
    credited(bench, "closing", unit, before, after, rate)
    bench.record("loads", loads(bench, unit))


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-offline-credit")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-OFFLINE-CREDIT",
        "SE-2849: the first parked unit a node loads after its start gets its offline credit",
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
