"""SE-2848: how long a node stands still when a base of 31,000 blocks in 77 grids loads or changes the node.

    MODS_SOURCE=folder python Test/base_build_scenario.py [--blocks 31000] [--loads 2] [--moves 4] [--pilot] [--trace] [--breaks]
        [--set key=value] [--old]

WA + node-1 + node-2, no client. The base (/big-base-spawn) has 50 ships at its connectors, 7 on their landing gears, 10
rotors, 9 pistons, merge blocks, scripts, ToolCore tools, a safe zone block and, with --pilot, somebody in a cockpit. It loads
from its save on the other node, then changes the node there and back, and must be the same after each step. MODS_SOURCE is as
in first_build_scenario.py.

For each step: the longest frame, the frames over 50 ms with their parts (/build-phases) and the seconds until the base runs.
--trace also samples the target's stacks (dotnet-trace). --limit fails the run on a longer frame. The last line starts with
BASE-BUILD and has the numbers as JSON.

--breaks then disturbs the builds, slowed down for it (ghost.buildMs=1): the link between the nodes is cut while the target
builds the grids again that ran there; the target dies while the base stands still and is built after the end marker, and while
it loads; and it gets the order to move back in the middle of that build. An explosion, a save and an order to move meet the
base when some of its grids are loaded. A start that throws, and a mod's logic that fails in it, cost the base nothing. Ghosts
that got damage are built again before the base stops. The base is whole after each. --old is for a build that makes the base
in one frame.
"""

from __future__ import annotations

import argparse
import json
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
import first_build_scenario as first
from cluster import ClusterError
from flip_scenario import CONFIG, N1, N2, fault, node, restart, row

PROCESSES = [N1, N2, "wa-1"]
BLAST = "/body-blast-test-explode?client=1&x=200000&y=300000&z=0&radius=60&damage=9000&blocks=true"


class BigBase(first.Base):
    limit = 0
    traced = False
    old = False

    def measured(self, label: str, target: str, act) -> dict:
        """Runs act() and says what it cost the target and the source."""
        other = first.OTHER[target]
        for name in (target, other):
            node(self.bench, name, "/build-phases?reset=true")
        tracer = None
        if self.traced:
            import ghost_profile

            pid = self.bench.cluster._node_pid(target)
            tracer = threading.Thread(
                target=ghost_profile.trace, args=(self.bench, pid, label.replace(" ", "-"), 45)
            )
            tracer.start()
            time.sleep(3)
        started = time.time()
        act()
        seconds = round(time.time() - started, 1)
        if tracer:
            tracer.join()
        cost = {"seconds": seconds}
        for role, name in (("target", target), ("source", other)):
            result = node(self.bench, name, "/build-phases?reset=true")
            frames = sorted(result["long"], key=lambda frame: -frame["ms"])
            cost[role] = {
                "longest": frames[0]["ms"] if frames else 0,
                "over100": sum(f["ms"] >= 100 for f in frames),
                "stoodMs": sum(f["ms"] for f in frames),
                "gcMs": sum(f["gc"] for f in frames),
                "jitMs": result["jitMs"],
                "sliceMs": result["sliceMs"],
            }
            for frame in frames[:4]:
                print(f"    {label} {role} {json.dumps(frame)}", flush=True)
        print(f"  {label} -> {target} {json.dumps(cost)}", flush=True)
        if self.limit:
            self.check(
                f"{label}: no frame over {self.limit} ms",
                cost["target"]["longest"] <= self.limit,
                cost,
            )
        return cost

    def run_load(self, label: str) -> dict:
        return self.measured(label, first.OTHER[self.at], lambda: self.load(label))

    def run_move(self, label: str) -> dict:
        source, target = self.at, first.OTHER[self.at]
        sizes = {
            name: (self.bench.run_root / f"{name}.log").stat().st_size for name in (source, target)
        }

        def when(name: str, text: str) -> datetime:
            line = [line for line in self.log(name, sizes[name]) if text in line][-1]
            return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f")

        def move() -> None:
            before = self.state(source)

            def shadow() -> bool:
                if row(self.bench, self.grid)["Grant"] is None:
                    self.bench.cluster.post(
                        f"/registry/units/grant?unit={self.grid}&target={target}"
                    )
                return first.units(self.bench, target, self.grid)["role"] == "shadow"

            first.wait_until(shadow, 60, f"{label}: shadow on {target}", 0.5)
            first.wait_until(
                lambda: self.state(target, True)["present"], 60, f"{label}: ghosts on {target}", 0.5
            )
            time.sleep(5)
            asked = 0.0

            def done() -> bool:
                nonlocal asked
                now = row(self.bench, self.grid)
                if now["Owner"]["Node"] == target and now["Grant"] is None:
                    state = self.state(target, True)
                    return state["present"] and state["physics"] == self.grids
                if now["Grant"] is None:  # Given back, and the owner may not know the next one yet.
                    shadow()
                elif now["Owner"]["Node"] == source and time.time() - asked > 20:
                    asked = time.time()
                    node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
                return False

            first.wait_until(done, 180, f"{label}: {target} simulates the base", 0.5)
            self.at = target
            time.sleep(5)
            self.whole(label, before)

        cost = self.measured(label, target, move)
        stood = when(target, " simulated here from ") - when(source, " sim -> stopped ")
        cost["baseStoodMs"] = round(stood.total_seconds() * 1000)
        print(f"    {label}: the base stood still for {cost['baseStoodMs']} ms", flush=True)
        return cost

    def config(self, **values: str) -> None:
        # None removes what an earlier break set.
        self.bench.cluster.handover_config(
            {"ghost.buildMs": None, "flip.readyWaitSeconds": None}
            | self.settings
            | {key.replace("_", "."): value for key, value in values.items()}
        )
        time.sleep(3)

    def settled(self, label: str, before: dict, seconds: int = 240) -> None:
        """Waits until one node simulates the whole base, and compares it."""

        def there() -> bool:
            try:
                return owned()
            except (OSError, ClusterError):  # The owner is the node that was killed, for now.
                return False

        def owned() -> bool:
            now = row(self.bench, self.grid)
            if now["Grant"] is not None or now["Offline"]:
                return False
            self.at = now["Owner"]["Node"]
            state = self.state(self.at, True)
            return (
                state["present"]
                and state["physics"] == self.grids
                and first.units(self.bench, self.at, self.grid)["role"] == "sim"
            )

        first.wait_until(there, seconds, f"{label}: a node simulates the base", 1)
        time.sleep(8)
        self.whole(label, before)

    def building(self, target: str) -> bool:
        """The target owns the base and doesn't simulate it yet."""
        now = row(self.bench, self.grid)
        if now["Owner"]["Node"] != target or now["Offline"]:
            return False
        # A build that makes the base in one frame gets the same faults right after its start.
        return self.old or self.state(target, True).get("physics", 0) < self.grids

    def shadow_on(self, target: str) -> None:
        if row(self.bench, self.grid)["Grant"] is None:
            self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        first.wait_until(
            lambda: first.units(self.bench, target, self.grid)["role"] == "shadow",
            60,
            f"shadow on {target}",
            0.2,
        )

    def flip_until_building(self, label: str, target: str) -> None:
        # At once: with more time the target would build its ghosts again before the end marker.
        self.shadow_on(target)
        node(self.bench, self.at, f"/unit-flip?unit={self.grid}", "POST")
        first.wait_until(
            lambda: self.building(target), 60, f"{label}: {target} builds the base", 0.05
        )

    def send_on(self, label: str, source: str, target: str, then=lambda: None) -> None:
        """A move ordered while source still builds the base; the flip itself has to wait until it runs."""
        try:
            self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        except Exception as refusal:  # noqa: BLE001 - it may say no until the base runs
            print(f"  {label}: the grant: {refusal}", flush=True)
            then()
            return
        then()
        first.wait_until(
            lambda: first.units(self.bench, source, self.grid)["role"] == "sim"
            and self.state(source, True).get("physics", 0) == self.grids,
            120,
            f"{label}: {source} runs the base",
        )
        self.shadow_on(target)
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")

    def failed(self, label: str, target: str) -> None:
        left = node(self.bench, target, "/unit-fault", "POST")
        self.check(f"{label}: both did fail", left["failLogic"] == left["failStarted"] == 0)
        held = node(self.bench, target, "/ghosts")["kept"].get("held", 0)
        self.check(f"{label}: no grid counts as held any more", held == 0, str(held))

    def run_breaks(self) -> None:
        slow = {"ghost_buildMs": "1"}

        # What fails in the frame of the start costs the base nothing.
        label = "a mod's logic and the start of a load throw"
        source, target = self.at, first.OTHER[self.at]
        before = self.state(source)
        fault(self.bench, target, failLogic=1, failStarted=1)
        self.bench.cluster.post(f"/registry/units/unload?unit={self.grid}")
        first.wait_until(lambda: row(self.bench, self.grid)["Offline"], 120, f"{label}: offline")
        self.bench.cluster.post(f"/registry/units/load?unit={self.grid}&node={target}")
        self.settled(label, before)
        self.failed(label, target)

        label = "a mod's logic and the start of a move throw"
        self.run_move("back to a node that ran it")
        self.config(flip_readyWaitSeconds="0", **slow)
        source, target = self.at, first.OTHER[self.at]
        before = self.state(source)
        fault(self.bench, target, failLogic=1, failStarted=1)
        self.flip_until_building(label, target)
        self.settled(label, before)
        self.failed(label, target)

        label = "the link is cut while the ghosts are built again"
        self.config(**slow)
        source, target = self.at, first.OTHER[self.at]
        before = self.state(source)
        self.shadow_on(target)
        for name in (N1, N2):
            fault(self.bench, name, cut=1)
        time.sleep(20)
        for name in (N1, N2):
            fault(self.bench, name, cut=0)
        self.settled(label, before)

        # Without the wait for the target the grids are built after the end marker.
        for label, act in (
            ("the target dies during the build of a move", "kill"),
            ("the base is sent back during the build of a move", "back"),
        ):
            # The target must have run the base before: only then something is left to build after the end marker.
            self.config()
            self.run_move("there")
            self.run_move("and back")
            self.config(flip_readyWaitSeconds="0", **slow)
            source, target = self.at, first.OTHER[self.at]
            before = self.state(source)
            self.flip_until_building(label, target)
            if act == "kill":
                self.bench.cluster.kill(slot=target)
            else:
                self.send_on(label, target, source)
            self.settled(label, before)
            if act == "kill":
                restart(self.bench, target)
                time.sleep(10)

        # What meets a base that is half there: it is as whole afterwards.
        label = "an explosion, a save and a move during a load"
        self.config(**slow)
        source, target = self.at, first.OTHER[self.at]
        before = self.state(source)
        self.bench.cluster.post(f"/registry/units/unload?unit={self.grid}")
        first.wait_until(lambda: row(self.bench, self.grid)["Offline"], 120, f"{label}: offline")
        self.bench.cluster.post(f"/registry/units/load?unit={self.grid}&node={target}")
        first.wait_until(
            lambda: self.building(target) and self.state(target, True)["present"],
            60,
            f"{label}: {target} has some of the base's grids",
            0.05,
        )
        node(self.bench, target, BLAST, "POST")
        node(self.bench, target, "/trigger/save", "POST")
        self.send_on(
            label,
            target,
            source,
            lambda: self.check(
                f"{label}: it all came while the base was built", self.building(target)
            ),
        )
        self.settled(label, before)

        label = "the target dies during a load"
        self.config(**slow)
        source, target = self.at, first.OTHER[self.at]
        before = self.state(source)
        self.bench.cluster.post(f"/registry/units/unload?unit={self.grid}")
        first.wait_until(lambda: row(self.bench, self.grid)["Offline"], 120, f"{label}: offline")
        self.bench.cluster.post(f"/registry/units/load?unit={self.grid}&node={target}")
        first.wait_until(
            lambda: self.building(target), 60, f"{label}: {target} builds the base", 0.05
        )
        time.sleep(1)
        self.bench.cluster.kill(slot=target)
        self.settled(label, before)
        restart(self.bench, target)
        time.sleep(10)
        self.config()

        # The ghosts there got the damage too, and nobody knows what they show. The flip comes with the first state.
        label = "a base that was hit moves at once"
        self.run_move("so that ghosts stay behind")
        source, target = self.at, first.OTHER[self.at]
        node(self.bench, source, BLAST.replace("9000", "100"), "POST")
        time.sleep(5)
        before = self.state(source)
        size = (self.bench.run_root / f"{target}.log").stat().st_size
        self.shadow_on(target)
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
        self.settled(label, before)
        late = [
            line
            for line in self.log(target, size)
            if "is built again from its shadow" in line and "builder is unknown" in line
        ]
        self.check(f"{label}: they are built again before it stops", not late, str(len(late)))

        # The same blast does hit the base once it runs.
        node(self.bench, self.at, BLAST, "POST")
        time.sleep(5)
        after = self.state(self.at)["same"]["grids"]
        self.check("the blast hits a base that runs", after != before["same"]["grids"], after[:2])


def scenario(bench, args) -> None:
    bench.cluster.config.world_template = first.world(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    first.install_mods(bench, PROCESSES)
    bench.cluster.start(PROCESSES)
    bench.cluster.wait_ready(nodes=PROCESSES)
    # Dormant nodes run at 4 Hz: every frame of theirs would count as a long one.
    BigBase.settings = (
        CONFIG | {"dormant.enabled": "false"} | dict(pair.split("=", 1) for pair in args.set)
    )
    bench.cluster.handover_config(BigBase.settings)
    time.sleep(10)
    for name in (N1, N2):
        missing = node(bench, name, "/build-phases")["missing"]
        bench.check(f"{name}: every part is timed", not missing, str(missing))
    BigBase.limit, BigBase.traced, BigBase.old = args.limit, args.trace, args.old
    base = BigBase(bench, "base", 1, args.blocks, pilot=int(args.pilot), big=True)
    result = {
        "blocks": args.blocks,
        "grids": base.grids,
        "loads": [base.run_load(f"load {i + 1}") for i in range(args.loads)],
        "moves": [base.run_move(f"move {i + 1}") for i in range(args.moves)],
    }
    if args.breaks:
        base.run_breaks()
    bench.record("base-build", result)
    print("BASE-BUILD " + json.dumps(result), flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--blocks", type=int, default=31000)
    parser.add_argument("--loads", type=int, default=2)
    parser.add_argument("--moves", type=int, default=4)
    parser.add_argument("--limit", type=int, default=0)
    parser.add_argument("--pilot", action="store_true")
    parser.add_argument("--trace", action="store_true")
    parser.add_argument("--breaks", action="store_true")
    parser.add_argument("--old", action="store_true", help="a build without unit.startOverFrames")
    parser.add_argument("--set", action="append", default=[], metavar="KEY=VALUE")
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args)

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-base-build")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-BASE-BUILD", "SE-2848: a base of 77 grids loads and changes nodes", "2", results
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} - {str(item.detail)[:600]}")
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
