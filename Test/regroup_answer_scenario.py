"""SE-3102: a ship that docks and leaves again while the answer to the docking's regroup is lost keeps a row and a save.

    python Test/regroup_answer_scenario.py [--cases ship,pilot,split,closed]   (Test/'s venv, host.env)

P2-REGROUP-ANSWER, the UnitLifecycle model's AnswerLost. WA + node-1 + node-2 and one client. Each case has a station and
a ship with connectors near the player, on the player's node. The unit-fault regroup=1 loses one answer after the
Registry took the regroup, as a timeout does; the node tries again 5 s later.

  ship    the ship docks, the Registry ends its unit and the answer is lost. The ship undocks and leaves before the next
          try. Within 20 s it has a row at a new epoch, on its node, and a save with its grid, and the station's save is
          without it.
  pilot   the same with the player in the ship's seat. The player stays seated and its body belongs to the ship's unit.
  split   the ship is docked and undocks, and the answer to the regroup that makes its unit is lost. The node ends up
          with the unit the Registry made: one row, saves go on, and the node regroups again.
  closed  the same, and the ship is deleted before the next try: its row ends and it does not come back from the save.

Then the player's node is killed. The other node must load the ships of the first three cases from their saves, the
player's body in the seat of the second.

    python Test/regroup_answer_scenario.py --stop

P2-REGROUP-ANSWER-STOP. No answer to a regroup gets through, a ship docks and leaves, and the cluster stops cleanly. The
stop waits for the answer no longer than for its final saves (120 s), a unit outside the regroup gets its final save,
and after the start station and ship are there, once each.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import signal
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import body_row, node_of, unit_row
from cluster import ClusterError, wait_until
from scenarios_core import CLIENT_ID, _character, _join, _lines
from scenarios_wa_ops import _poll, _try
from unit_lifecycle_scenario import unit_save

N1, N2 = "node-1", "node-2"
CASES = ["ship", "pilot", "split", "closed"]
CONFIG = {
    "offline.enabled": "false",
    # The units stay where the cases put them.
    "unit.placement": "false",
    "unit.lifecycleMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
}
RECOVER_SECONDS = 20


class Pair:
    """A station and a ship 10 m above its docking spot. The ship's id is the higher one, so its unit ends in the dock."""

    def __init__(self, bench, name: str, here: str, at):
        self.bench, self.name, self.here = bench, name, here
        for attempt in range(10):
            x, y, z = at[0], at[1] + 60 * attempt, at[2]
            made = self.node(
                f"/lifecycle-test-pair?x={x}&y={y}&z={z}&lift=10&seat=true", "POST"
            )
            if made["ship"] > made["station"]:
                break
            for grid in (made["ship"], made["station"]):
                self.node(f"/lifecycle-test-close?grid={grid}", "POST")
        else:
            raise ClusterError(
                f"{name}: no pair with the ship's id above the station's"
            )
        self.station, self.ship, self.seat = (
            made[k] for k in ("station", "ship", "seat")
        )
        self.connector = made["shipConnector"]
        wait_until(
            lambda: self.saved(self.ship) and self.saved(self.station),
            30,
            f"{name}: station and ship are units with a save",
        )

    def node(self, path: str, method: str = "GET", on: str | None = None):
        return self.bench.cluster.node(on or self.here, path, method)

    def check(self, label: str, ok, detail=None) -> bool:
        return self.bench.check(
            f"{self.name}: {label}",
            bool(ok),
            (detail if isinstance(detail, str) else json.dumps(detail))[:500],
        )

    def grid(self, grid: int, on: str | None = None) -> dict:
        return self.node(f"/lifecycle-test-state?ids={grid}", on=on)["entities"][0]

    def row(self, grid: int) -> dict:
        return unit_row(self.bench, grid)

    def saved(self, grid: int) -> tuple[int, int] | None:
        """The stamp and entity count of the unit's save, None without a row or a save."""
        if not self.row(grid):
            return None
        save = _try(unit_save, self.bench, grid)
        return save if isinstance(save, tuple) else None

    def dock(self) -> None:
        self.node(f"/lifecycle-test-move?grid={self.ship}&dx=0&dy=-10&dz=0", "POST")

        def locked() -> bool:
            self.node(f"/lifecycle-test-connect?connector={self.connector}", "POST")
            return self.ship in self.grid(self.station)["group"]

        wait_until(locked, 60, f"{self.name}: the connectors lock", interval=0.1)

    def leave(self) -> None:
        self.node(f"/rich-test-act?grid={self.ship}&action=disconnect", "POST")
        self.node(f"/lifecycle-test-move?grid={self.ship}&dx=0&dy=25&dz=0", "POST")

    def lose_answer(self) -> None:
        self.node("/unit-fault?regroup=1", "POST")

    def answer_lost(self, what: str, done) -> None:
        wait_until(
            lambda: done() and self.node("/unit-fault", "POST")["regroup"] == 0,
            30,
            f"{self.name}: the Registry {what} and the answer is lost",
            interval=0.05,
        )

    def simulated(self) -> dict:
        return next(
            (u for u in self.node("/units") if u["unit"] == self.ship),
            {},
        )

    def recovered(self, epoch: int, since: float) -> None:
        """The ship is a unit of its own again: the row and the node agree, and a save after the undocking holds it."""
        before = self.saved(self.ship)

        def whole():
            row, unit = self.row(self.ship), self.simulated()
            save = self.saved(self.ship)
            state = self.grid(self.ship)
            good = (
                row
                and save
                and save[1] >= 1
                and (before is None or save[0] > before[0])
                and row["Epoch"] >= epoch
                and row["Owner"]["Node"] == self.here
                and unit.get("role") == "sim"
                and unit.get("epoch") == row["Epoch"]
                and state["unit"] == self.ship
                and state["unitGrids"] == [self.ship]
            )
            return {"row": row, "save": save} if good else None

        found = _poll(whole, RECOVER_SECONDS, 0.25)
        took = time.monotonic() - since
        self.check(
            f"the ship has a row and a new save within {RECOVER_SECONDS} s of the undocking",
            found,
            f"{took:.1f} s, "
            + json.dumps(
                {
                    "row": self.row(self.ship),
                    "save": self.saved(self.ship),
                    "node": self.simulated(),
                }
            ),
        )
        alone = _poll(lambda: (self.saved(self.station) or (0, 0))[1] == 1, 10)
        self.check(
            "the station's save is without the ship", alone, self.saved(self.station)
        )
        needless = _lines(
            self.bench,
            self.here,
            rf"auto-save of unit {self.ship} not needed: the unit has ended",
        )
        self.check(
            "no save of the ship was turned away as ended", not needless, needless[-3:]
        )


def dock_and_leave(pair: Pair) -> None:
    epoch = pair.row(pair.ship)["Epoch"]
    pair.lose_answer()
    pair.dock()
    pair.answer_lost("ended the ship's unit", lambda: not pair.row(pair.ship))
    pair.leave()
    since = time.monotonic()
    pair.check(
        "the ship left before the node tried again",
        not pair.row(pair.ship) and pair.grid(pair.ship)["group"] == [pair.ship],
        pair.grid(pair.ship),
    )
    pair.recovered(epoch + 1, since)


def seated(pair: Pair, on: str) -> dict:
    """The seat with its pilot on the node, {} while the ship is not there."""
    seats = _try(pair.node, f"/pilot-test-seats?grid={pair.ship}", on=on)
    seats = seats if isinstance(seats, dict) and not seats.get("ghost") else {}
    return next(iter(seats.get("seats") or []), {})


def case_ship(bench, pair: Pair) -> None:
    dock_and_leave(pair)


def case_pilot(bench, pair: Pair) -> None:
    pair.node(f"/pilot-test-seat?client={CLIENT_ID}&block={pair.seat}", "POST")
    pilot = seated(pair, pair.here).get("pilot")
    pair.check("the player sits in the ship", pilot, seated(pair, pair.here))
    pair.pilot = pilot
    dock_and_leave(pair)

    def aboard():
        row = body_row(bench)
        return row.get("Carrier") == pair.ship and row

    row = _poll(aboard, 15)
    pair.check(
        "the player's body belongs to the ship's unit and is still in the seat",
        row and seated(pair, pair.here).get("pilot") == pilot,
        {"body": body_row(bench), "seat": seated(pair, pair.here)},
    )


def split(pair: Pair) -> None:
    pair.dock()
    wait_until(
        lambda: not pair.row(pair.ship)
        and not pair.simulated()
        and pair.grid(pair.ship)["unit"] == pair.station,
        30,
        f"{pair.name}: station and ship are one unit",
    )
    pair.lose_answer()
    pair.leave()
    pair.answer_lost("made the ship's unit", lambda: pair.row(pair.ship))


def case_split(bench, pair: Pair) -> None:
    split(pair)
    pair.recovered(pair.row(pair.ship)["Epoch"], time.monotonic())
    # The node still regroups: the ship docks once more and is one unit with the station again.
    pair.node(f"/lifecycle-test-move?grid={pair.ship}&dx=0&dy=-15&dz=0", "POST")
    pair.dock()
    pair.check(
        "docked again, the ship's unit ends",
        _poll(lambda: not pair.row(pair.ship), 20, 0.25),
        pair.row(pair.ship),
    )
    pair.leave()
    pair.check(
        "undocked again, it has a row and a save",
        _poll(lambda: pair.saved(pair.ship), 20, 0.25),
        pair.row(pair.ship),
    )


def case_closed(bench, pair: Pair) -> None:
    split(pair)
    pair.node(f"/lifecycle-test-close?grid={pair.ship}", "POST")
    came_back = []
    until = time.monotonic() + 15
    while time.monotonic() < until:
        if pair.grid(pair.ship)["exists"]:
            came_back.append(pair.grid(pair.ship))
        time.sleep(0.5)
    pair.check("the deleted ship does not come back", not came_back, came_back[:1])
    pair.check("its row ended", not pair.row(pair.ship), pair.row(pair.ship))


def node_loss(bench, pairs: list[Pair], here: str) -> None:
    other = N2 if here == N1 else N1
    epochs = {pair.name: pair.row(pair.ship).get("Epoch") for pair in pairs}
    pid = bench.cluster._node_pid(here)
    if not bench.check(f"loss: {here} has a process", pid is not None):
        return
    os.kill(pid, signal.SIGKILL)
    for pair in pairs:

        def back(pair=pair):
            state = _try(pair.grid, pair.ship, other)
            return state.get("exists") and state.get("unit") == pair.ship and state

        found = _poll(back, 120)
        pair.check(
            f"{here} killed: {other} loads the ship from its save",
            found,
            {"epochBefore": epochs[pair.name], "row": pair.row(pair.ship)},
        )
        if getattr(pair, "pilot", None):
            pilot = _poll(lambda: seated(pair, other).get("pilot") == pair.pilot, 30)
            pair.check(
                "the player's body is back in its seat", pilot, seated(pair, other)
            )


def run(bench, selected: list[str]) -> None:
    api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: body_row(bench).get("Node"), 30, "the player's body has a row")
    here = node_of(bench)
    x, y, z = _character(api)["position"]
    pairs = []
    for index, name in enumerate(selected):
        print(f"--- case {name}", flush=True)
        try:
            pair = Pair(bench, name, here, (x + 150 + 100 * index, y, z + 100))
            if name != "closed":
                pairs.append(pair)
            globals()["case_" + name](bench, pair)
        except (
            Exception
        ) as error:  # noqa: BLE001 - a failed case must not hide the next one
            bench.check(
                f"{name}: ran to the end", False, f"{type(error).__name__}: {error}"
            )
        finally:
            _try(bench.cluster.node, here, "/unit-fault?regroup=0", "POST")
    bench.record("lifecycle", bench.cluster.node(here, "/unit-flips").get("lifecycle"))
    node_loss(bench, pairs, here)
    bench.record("registry-units", bench.cluster.get("/registry/units"))
    bench.exercised(cases=selected)


def run_stop(bench) -> None:
    api = _join(bench)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: body_row(bench).get("Node"), 30, "the player's body has a row")
    here = node_of(bench)
    x, y, z = _character(api)["position"]
    other = Pair(bench, "other", here, (x + 150, y, z + 100))
    pair = Pair(bench, "stop", here, (x + 250, y, z + 100))
    bench.kill_client(CLIENT_ID)
    pair.node("/unit-fault?regroup=1000", "POST")
    pair.dock()
    wait_until(lambda: not pair.row(pair.ship), 30, "stop: the Registry ended the ship")
    pair.leave()
    began = time.monotonic()
    stopped = bench.cluster.stop(grace=240)
    took = time.monotonic() - began
    bench.check(
        "the stop goes on after the 120 s it gives the final saves",
        took < 170,
        f"{took:.0f} s, clean {stopped}",
    )
    repeats = _lines(bench, here, "has no answer, sent again")
    bench.check(
        "the node repeated the regroup until then",
        len(repeats) >= 10,
        f"{len(repeats)} times",
    )
    for grid in (other.station, other.ship):
        bench.check(
            f"unit {grid} outside the regroup got its final save",
            _lines(bench, here, rf"final state of unit {grid} taken"),
        )
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    where = _poll(
        lambda: (
            lambda found: all(len(nodes) == 1 for nodes in found.values()) and found
        )(present(bench, pair, other)),
        120,
    )
    bench.check(
        "after the start stations and ships are there, once each",
        where,
        json.dumps(present(bench, pair, other)),
    )


def present(bench, *pairs: Pair) -> dict:
    """The nodes that simulate each grid."""
    grids = [grid for pair in pairs for grid in (pair.station, pair.ship)]
    found = {grid: [] for grid in grids}
    for node in (N1, N2):
        for state in bench.cluster.node(
            node, "/lifecycle-test-state?ids=" + ",".join(map(str, grids))
        )["entities"]:
            if state["exists"] and state["unit"]:
                found[state["id"]].append(node)
    return found


def p2_regroup_answer(bench) -> None:
    run(bench, CASES)


p2_regroup_answer.regular_nodes = 2


def p2_regroup_answer_stop(bench) -> None:
    run_stop(bench)


p2_regroup_answer_stop.regular_nodes = 2

SCENARIOS_REGROUP_ANSWER = {
    "P2-REGROUP-ANSWER": (
        p2_regroup_answer,
        "SE-3102: a ship keeps its row and save when the answer to its docking is lost and it leaves before the retry",
        "2",
    ),
    "P2-REGROUP-ANSWER-STOP": (
        p2_regroup_answer_stop,
        "SE-3102: a clean stop ends in its time and loses no ship while no answer to a regroup gets through",
        "2",
    ),
}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    parser.add_argument("--stop", action="store_true")
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    if unknown := [name for name in selected if name not in CASES]:
        parser.error(f"unknown cases {unknown}")
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-regroup-answer"
    )
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run_stop(bench) if args.stop else run(bench, selected)

    scenario.regular_nodes = 2
    row = "P2-REGROUP-ANSWER-STOP" if args.stop else "P2-REGROUP-ANSWER"
    _, title, tier = SCENARIOS_REGROUP_ANSWER[row]
    outcome = bench_module.run_scenario(scenario, row, title, tier, results)
    print(json.dumps({"error": outcome.error, "results": str(results)}))
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
