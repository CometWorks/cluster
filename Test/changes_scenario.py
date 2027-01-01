"""SE-3168: nothing that changes on a ship during a flip is lost.

    python Test/changes_scenario.py [--flips 72] [--modes values,once,all,calm] [--skip KIND,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Two ships fly back and forth as units, a small one and one of 4,500 blocks whose target has
a busy game thread. From the first shadow state until T the owner makes a change every few frames (ChangesRoutes):

  values  what a shadow follows in place: names, custom data, texts, lights, items moved, added and removed, production,
          ore, toolbars, owners with ids near each other, sharing, battery and tank levels, gyros, rotors, a beacon,
          a searchlight, a tank that stockpiles, a sensor, a maintenance panel (SE-3358), doors, a farm (SE-3184)
  once    two changes of blocks first, which leave the shadow outdated, then values: the states after it must not get lost
  all     any of these, blocks added, removed, ground down, damaged and painted among them
  calm    values without toolbars and custom data, which need the ship built again: it starts in place, unless an
          armor block was hit since it ran there or a block went from an NPC to a player for the first time (SE-3358)

At every start the target compares, in the same frame: each block's bytes with the ones the owner stopped with (wire), and
the ship it simulates with the owner's last state, field by field (differs). Every sixth flip the ship is unloaded and
loaded on the other node, and compared again. One end marker loses a block on purpose: the checksum finds it, and the ship
still starts whole.
"""

from __future__ import annotations

import argparse
import json
import math
import re
import sys
import time
from collections import Counter
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, check_logs, flips, node, row, units

MODES = ("values", "once", "all", "calm")
BUSY_MS = 40


class Ship:
    def __init__(self, bench, name: str, x: int, armor: int, yaw: float):
        self.bench, self.name, self.owner = bench, name, N1
        self.top, self.cut = None, False
        self.grid = node(
            bench, N1, f"/changes-ship?x={x}&y=50000&z=0&armor={armor}", "POST"
        )["grid"]
        time.sleep(1)
        node(bench, N1, f"/rich-test-act?grid={self.grid}&action=top", "POST")
        time.sleep(1)
        self.yaw = yaw
        try:
            bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={N1}")
        except Exception as exception:  # noqa: BLE001 - the unit pass was faster
            if "already has an owner row" not in str(exception):
                raise
        wait_until(lambda: self.role(N1) == "sim", 60, f"{name}: node-1 owns the ship")

    def role(self, name: str) -> str:
        return units(self.bench, name, self.grid)["role"]

    def other(self) -> str:
        return N2 if self.owner == N1 else N1

    def whole(self, result: dict) -> bool:
        """The ship and its rotor's top are there, and what else its owner had is a block that the changes cut off: those
        may destroy the armor under a block. It stays where it was, and the unit pass takes it into the ship's unit.
        """
        file = f"{self.grid}-{result['stamp']}.json"
        path = self.bench.run_root / "changes" / file
        if not path.exists():
            return False
        # Each grid's blocks, and its header as block 0.
        grids = {
            int(key): len(value) - 1
            for key, value in json.loads(path.read_text()).items()
        }
        others = {key: count for key, count in grids.items() if key != self.grid}
        if self.top is None and len(others) == 1:
            self.top = next(iter(others))
        pieces = [count for key, count in others.items() if key != self.top]
        return (
            self.grid in grids
            and self.top in others
            and result["grids"] == len(grids)
            and (not pieces or self.cut and max(pieces) == 1)
        )

    def results(self, name: str) -> list[dict]:
        found = node(self.bench, name, "/changes-results")
        broken = [r for r in found if r["how"] == "change"]
        assert not broken, f"changes without their block: {broken[:5]}"
        return [r for r in found if r["unit"] == self.grid]

    def flip(self, mode: str, seed: int, skip: str) -> tuple[dict, dict]:
        source, target = self.owner, self.other()
        seen = len(self.results(target))

        def shadow() -> bool:
            if row(self.bench, self.grid)["Grant"] is None:
                self.bench.cluster.post(
                    f"/registry/units/grant?unit={self.grid}&target={target}"
                )
            return self.role(target) == "shadow"

        wait_until(shadow, 90, f"{self.name}: a shadow on {target}")
        if self.yaw:
            turn = f"/changes-turn?grid={self.grid}&yaw={self.yaw}"
            node(self.bench, source, turn, "POST")
        node(
            self.bench,
            source,
            f"/changes-run?grid={self.grid}&mode={mode}&every=5&seed={seed}&skip=CustomData,{skip}",
            "POST",
        )
        time.sleep(3 + seed % 3)
        asked = 0.0

        def done() -> bool:
            nonlocal asked
            now = row(self.bench, self.grid)
            if now["Owner"]["Node"] == target and now["Grant"] is None:
                return self.role(target) == "sim"
            if now["Owner"]["Node"] == source and now["Grant"] is None:
                shadow()  # a change of blocks gives the grant back when the unit pass has to look at the groups
                asked = 0.0
            elif now["Owner"]["Node"] == source and time.time() - asked > 20:
                try:
                    node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
                    asked = time.time()
                except Exception as exception:  # noqa: BLE001
                    if "no grant" not in str(exception):
                        raise
            return False

        wait_until(done, 120, f"{self.name}: {target} simulates the ship")
        made = node(self.bench, source, f"/changes-stop?grid={self.grid}", "POST")
        self.owner = target
        return self.last(target, seen, "flip"), made

    def built_again(self, name: str) -> list[str]:
        """Why this node built the ship again at its starts here."""
        log = (self.bench.run_root / f"{name}.log").read_text(errors="replace")
        return re.findall(
            rf"grid {self.grid} with \d+ blocks is built again from its shadow: (.*)",
            log,
        )

    def reload(self) -> dict:
        target = self.other()
        seen = len(self.results(target))
        self.bench.cluster.post(f"/registry/units/unload?unit={self.grid}")
        wait_until(
            lambda: row(self.bench, self.grid)["Offline"],
            60,
            f"{self.name}: the Registry takes the ship offline",
        )
        self.bench.cluster.post(f"/registry/units/load?unit={self.grid}&node={target}")
        wait_until(
            lambda: self.role(target) == "sim", 90, f"{self.name}: loaded on {target}"
        )
        self.owner = target
        return self.last(target, seen, "load")

    def last(self, name: str, seen: int, what: str) -> dict:
        wait_until(
            lambda: len(self.results(name)) > seen,
            30,
            f"{self.name}: the comparison of the {what}",
        )
        # A grid that is built again attaches its top some frames later, after the comparison.
        top = wait_until(
            lambda: [
                off
                for off in [
                    node(self.bench, name, f"/changes-top?grid={self.grid}")["off"]
                ]
                if off >= 0
            ],
            30,
            f"{self.name}: the rotor holds its top",
        )
        return {**self.results(name)[-1], "topOffLater": top[0]}


def show(result: dict) -> str:
    return json.dumps(
        {
            key: result[key]
            for key in "how grids blocks topOffInState topOff topOffLater wire wireFirst differs differsFirst".split()
        }
    )


def rounded(result: dict) -> bool:
    """Only the integrity of hit blocks is off, by 0.005 % at most: a ship that stays has what the damage left, which the
    state gives rounded. 0.4.54 did that as well (SE-3358)."""
    lines = result["differsFirst"]
    found = [re.search(r"/IntegrityPercent: (\S+) != (\S+)$", line) for line in lines]
    return 0 < result["differs"] == len(lines) and all(
        f and abs(float(f[1]) - float(f[2])) <= 5e-5 for f in found
    )


FARM = re.compile(
    r"/(ItemProductionRemainingFrames|ItemsPerMinute|TimeRemainingUntilNextBatch|Progress): (\S+) != (\S+)$"
)


def grown(result: dict) -> bool:
    """Only the farm is further, by exactly one of its updates (every 100th frame): that can come between a start and the
    comparison (SE-3184)."""
    found = [FARM.search(line) for line in result["differsFirst"]]
    if not 0 < result["differs"] == len(found) or not all(found):
        return False
    values = {f[1]: (float(f[2]), float(f[3])) for f in found}
    try:
        before, after = values["ItemProductionRemainingFrames"]
        output = after / (60 * values["TimeRemainingUntilNextBatch"][1])
    except (KeyError, ZeroDivisionError):
        return False
    return abs(before - after - 100 * output) < 0.1


def explained(result: dict, ship: int) -> list[str]:
    """Which of the known differences a comparison has, or none when it has any other one."""
    lines = result["differsFirst"]
    if result["differs"] != len(lines):
        return []
    parts = {"farm grown": [], "integrity rounded": [], "top aligned": []}
    for line in lines:
        name = (
            "farm grown"
            if FARM.search(line)
            else (
                "integrity rounded" if "/IntegrityPercent: " in line else "top aligned"
            )
        )
        parts[name].append(line)
    checks = {
        "farm grown": grown,
        "integrity rounded": rounded,
        "top aligned": lambda part: aligned(part, ship),
    }
    had = {
        name: {**result, "differs": len(part), "differsFirst": part}
        for name, part in parts.items()
        if part
    }
    return list(had) if all(checks[name](part) for name, part in had.items()) else []


def aligned(result: dict, ship: int) -> bool:
    """Only the rotor's top is elsewhere, by as much as the state itself has it off its rotor. The game puts a top that is
    more than 1 cm off back into place when it attaches it (MyMotorStator.AlignGridsForAttach), after a load as well as here,
    and the state has it off when the ship is turned by nearly 180 degrees (ChangesRoutes.TopOff).
    """
    lines = result["differsFirst"]
    if not 0 < result["differs"] == len(lines):
        return False
    for line in lines:
        # A ship at rest gives the top no velocity, which leaves the two fields out.
        found = re.search(
            r"EntityBase#(\d+)(: \d+ != \d+ child elements|/(Linear|Angular)Velocity: present on .*)$",
            line,
        )
        if found and int(found[1]) != ship:
            continue
        found = re.search(
            r"EntityBase#(\d+)/(PositionAndOrientation/Position|LinearVelocity|AngularVelocity)/@[xyz]: (\S+) != (\S+)$",
            line,
        )
        if not found or int(found[1]) == ship:
            return False
        # Putting it back also gives it the speed of the rotor's grid, which is another one 45 m off a ship that turns.
        limit = (
            max(0.02, result["topOffInState"] + 0.002)
            if found[2].endswith("Position")
            else 0.5 if result["topOffInState"] < 0.01 else math.inf
        )
        if abs(float(found[3]) - float(found[4])) > limit:
            return False
    return True


def scenario(
    bench,
    count: int,
    names: list[str],
    yaw: float,
    parts: str,
    order: list[str],
    skip: str,
) -> None:
    bench.start_cluster()
    # What a parked ship would have produced and charged is another test's (offline_reference.py).
    config = {**CONFIG, "offline.compensate": "false"}
    if parts:
        config["flip.keepParts"] = parts
    bench.cluster.handover_config(config)
    for name in (N1, N2):
        node(bench, name, f"/changes-watch?dir={bench.run_root / 'changes'}", "POST")
    time.sleep(10)
    ships = [
        Ship(bench, name, x, armor, yaw)
        for name, x, armor in (("small", 0, 576), ("big", 200000, 4500))
        if name in names
    ]
    kinds, modes, patched, bad, loads = Counter(), Counter(), Counter(), [], []
    again = {mode: [] for mode in MODES}
    for index in range(count):
        ship, mode = ships[index % len(ships)], order[index // len(ships) % len(order)]
        busy = ship.other() if ship.name == "big" else None
        if busy:
            node(bench, busy, f"/test-game-thread-load?ms={BUSY_MS}", "POST")
        # Some end markers have the whole state, and nothing to lose: the next one that has changes takes it.
        if index == count - 6:
            node(bench, ship.other(), "/unit-fault?loseBlock=1", "POST")
        target = ship.other()
        before = len(ship.built_again(target))
        try:
            result, made = ship.flip(mode, index + 1, skip)
        finally:
            if busy:
                node(bench, busy, "/test-game-thread-load?ms=0", "POST")
        kinds.update(made)
        ship.cut |= any(kind in made for kind in ("Raze", "Grind", "Damage"))
        modes[mode] += 1
        again[mode] += ship.built_again(target)[before:]
        patched[
            "in place" if result["rebuilt"] == 0 else "with a grid built again"
        ] += 1
        line = f"flip {index + 1} {ship.name} {mode} to {ship.owner}: {sum(made.values())} changes, {show(result)}"
        print("  " + line, flush=True)
        known = explained(result, ship.grid)
        patched.update(known)
        if result["wire"] or result["differs"] and not known or not ship.whole(result):
            bad.append(line)
        if index % 6 == 5:
            result = ship.reload()
            line = f"load after flip {index + 1} on {ship.owner}: {show(result)}"
            print("  " + line, flush=True)
            loads.append(result)
            # A load takes the integrity as the state has it: no rounding there.
            known = explained(result, ship.grid)
            if (
                result["differs"]
                and (not known or "integrity rounded" in known)
                or not ship.whole(result)
            ):
                bad.append(line)
    check_logs(bench)
    state = {name: flips(bench, name) for name in (N1, N2)}
    bench.check(
        f"{count} flips and {len(loads)} loads without a difference",
        not bad,
        "; ".join(bad)[:3000] or json.dumps({**modes, **patched}),
    )
    bench.check(
        "calm: only known causes had the ship built again",
        parts == "false"
        # The one lost block is added again, in whichever mode the next end marker with changes is.
        or set(again["calm"])
        <= {
            "outdated, armor block",
            "outdated, IsSurvivalModeForced",
            "outdated, block added",
        }
        and again["calm"].count("outdated, block added") <= 1
        and len(again["calm"]) < max(modes["calm"], 1),
        json.dumps({mode: dict(Counter(causes)) for mode, causes in again.items()})[
            :3000
        ],
    )
    bench.check(
        "every kind of change was made",
        len(kinds) == 33 or order != list(MODES) or bool(skip),
        json.dumps(dict(kinds)),
    )
    bench.check(
        "the checksum found the one lost block and no other difference",
        sum(s["stateMismatches"] for s in state.values()) == 1,
        json.dumps(
            {
                name: {k: v for k, v in s.items() if k.startswith("state")}
                for name, s in state.items()
            }
        ),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--flips", type=int, default=72)
    parser.add_argument("--ships", default="small,big")
    parser.add_argument("--yaw", type=float, default=0)
    parser.add_argument("--parts", default="", help="flip.keepParts; empty: default")
    parser.add_argument("--modes", default=",".join(MODES))
    parser.add_argument(
        "--skip", default="", help="calm: kinds of changes to leave out"
    )
    args = parser.parse_args()

    def run(bench):
        scenario(
            bench,
            args.flips,
            args.ships.split(","),
            args.yaw,
            args.parts,
            args.modes.split(","),
            args.skip,
        )

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-changes")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-CHANGES",
        "SE-3168: nothing that changes on a ship during a flip is lost",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ") + item.label + f" - {item.detail}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
