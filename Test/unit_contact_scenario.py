"""SE-3026: two units of different nodes on a contact course come onto one node before they touch.

    python Test/unit_contact_scenario.py [--cases base,headon,flyby]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. A ship is the test station spawned as a dynamic grid (ShadowTestHarness, static=0),
a unit of its node, pushed with /ghost-hit-test-velocity; nothing steers it. Placement is on and no player is near, so
only the contact course rule moves a unit:

  base     a station on node-1 and a ship on node-2 flying at it at 90 m/s from 1.5 km: the Gateway grants the ship to
           node-1 on a contact course, and node-1 simulates it while the gap between the two spheres is still open
  headon   a ship on each node, 2 km apart, flying at each other at 50 m/s each: one is granted to the other's node,
           and both run on one node while the gap is still open
  flyby    a ship on node-2 passes the station of node-1 at 90 m/s, 600 m to the side: no grant, node-2 keeps it

A ship is stopped as soon as its case has its answer. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _lines

N1, N2 = "node-1", "node-2"
CASES = ["base", "headon", "flyby"]
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "flip.leadMs": "300",
    # No player is near: keep placement from unloading the units while a case runs.
    "unit.idleSeconds": "3600",
}
SPEED = 90
HEADON_SPEED = 50
TAKEOVER_SECONDS = 60


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def simulates(bench, name: str, grid: int) -> bool:
    return any(
        row["unit"] == grid and row["role"] == "sim"
        for row in node(bench, name, "/units")
    )


class Craft:
    """A test station as a unit of `owner`; `center` and `radius` are its bounding sphere where it was spawned."""

    def __init__(self, bench, owner: str, at: tuple[float, float, float], static: bool):
        self.bench, self.at = bench, at
        spawned = node(
            bench,
            owner,
            f"/shadow-test-spawn?x={at[0]}&y={at[1]}&z={at[2]}&owner=0&pb=0"
            f"&static={int(static)}",
            "POST",
        )
        self.grid, self.radius = spawned["grid"], spawned["radius"]
        self.offset = [c - a for c, a in zip(spawned["center"], at)]
        bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={owner}")
        wait_until(
            lambda: simulates(bench, owner, self.grid),
            30,
            f"{owner} owns unit {self.grid}",
        )

    def owner(self) -> str | None:
        return next(
            (name for name in (N1, N2) if simulates(self.bench, name, self.grid)), None
        )

    def center(self, owner: str) -> list[float]:
        motion = node(self.bench, owner, f"/fast-test-velocity?entity={self.grid}")
        return [p + o for p, o in zip(motion["position"], self.offset)]

    def push(self, owner: str, vx: float) -> None:
        node(
            self.bench,
            owner,
            f"/ghost-hit-test-velocity?grid={self.grid}&vx={vx}&vy=0&vz=0",
            "POST",
        )


def gap(a: Craft, b: Craft, owner: str) -> float:
    return math.dist(a.center(owner), b.center(owner)) - a.radius - b.radius


def course_lines(bench, mover: Craft, keeper: Craft) -> list[str]:
    return _lines(
        bench,
        "gateway",
        rf"unit {mover.grid} granted to \S+ at \d+: on a contact course with unit {keeper.grid} ",
    )


def meet(bench, name: str, a: Craft, b: Craft) -> None:
    """Waits until one node simulates both crafts, then checks the gap there and the Gateway's line."""

    def together():
        owner = a.owner()
        return owner if owner is not None and owner == b.owner() else None

    try:
        owner = wait_until(
            together, TAKEOVER_SECONDS, f"{name}: one node simulates both", interval=0.1
        )
    except Exception as exception:  # noqa: BLE001
        bench.check(f"{name}: one node simulates both units", False, str(exception))
        return
    finally:
        for craft in (a, b):
            if (owner_now := craft.owner()) is not None:
                craft.push(owner_now, 0)
    open_gap = gap(a, b, owner)
    bench.check(
        f"{name}: one node simulates both units while the gap is open",
        open_gap > 0,
        f"{open_gap:.0f} m on {owner}",
    )
    lines = course_lines(bench, a, b) + course_lines(bench, b, a)
    bench.check(
        f"{name}: the Gateway granted one unit on a contact course",
        len(lines) == 1,
        "; ".join(line.strip() for line in lines)[:300],
    )


def case_base(bench, x: float) -> None:
    station = Craft(bench, N1, (x, 0, 0), static=True)
    ship = Craft(bench, N2, (x + 1500, 0, 0), static=False)
    ship.push(N2, -SPEED)
    meet(bench, "base", ship, station)
    bench.check("base: the station stays on node-1", station.owner() == N1)


def case_headon(bench, x: float) -> None:
    one = Craft(bench, N1, (x, 0, 0), static=False)
    two = Craft(bench, N2, (x + 2000, 0, 0), static=False)
    one.push(N1, HEADON_SPEED)
    two.push(N2, -HEADON_SPEED)
    meet(bench, "headon", one, two)


def case_flyby(bench, x: float) -> None:
    station = Craft(bench, N1, (x, 0, 0), static=True)
    ship = Craft(bench, N2, (x + 1500, 600, 0), static=False)
    ship.push(N2, -SPEED)
    started = time.monotonic()
    try:
        wait_until(
            lambda: (owner := ship.owner()) is not None
            and ship.center(owner)[0] < x - 300,
            60,
            "flyby: the ship has passed the station",
        )
    except Exception as exception:  # noqa: BLE001
        bench.check("flyby: the ship has passed the station", False, str(exception))
    finally:
        if (owner_now := ship.owner()) is not None:
            ship.push(owner_now, 0)
    bench.check(
        "flyby: node-2 keeps the ship",
        ship.owner() == N2,
        f"{time.monotonic() - started:.0f} s of flight",
    )
    lines = course_lines(bench, ship, station) + course_lines(bench, station, ship)
    bench.check(
        "flyby: no grant on a contact course", not lines, "; ".join(lines)[:300]
    )


def run(bench, selected: list[str]) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](bench, index * 20000.0)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-contact")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-CONTACT",
        "SE-3026: units on a contact course come onto one node before they touch",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
