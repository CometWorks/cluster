"""SE-3335: a large base loads from its save without a long frame, and a switched tool doesn't make a handover build it again.

    MODS_SOURCE=folder python Test/first_build_scenario.py [--blocks 12000] [--loads 4] [--expect old|new] [--cases load,move,ship,undock,close,slow,overtaken,tool,hit,hurt,lost,fire,pilot]

WA + node-1 + node-2, no client. MODS_SOURCE holds the Workshop mods ToolCore (3040438530) and OmniArc (3412657089),
extracted, in a folder of their id (or id.sbm). A static base with a rotor, a piston, merge blocks, three counting scripts, two
ToolCore welders and blocks of two owners has a ship of a sixth of its size docked.

  load   unload and load on the other node, --loads times: longest frame and time until it runs, the base is unchanged
  pilot  the same twice for a base with a person in a seat
  move   the base changes the node there and back, twice. No grid is built again at the start (SE-2848), and the docked ship
         stays at its connector (SE-3343)
  ship   the same with the piston on the docked ship
  undock SE-3407: one of the two docked grids is built again at each change, and closed grids are swept every 2 s, so each
         start undocks what the last one docked. The links of the connectors stay whole, also when undocking throws
         (/unit-fault?failUndock=1). First with, then without unit.startOverFrames
  close  SE-3407: two docked ships that touch, and the base, are built again in turn. None loses a block, gets a dent or
         takes damage; prints in which frames after the start a ship was not held by its connector
  slow   SE-3407: the other node has applied a state and then builds the base again for longer than flip.queryMs
         (ghost.buildMs=1). While the owner sends, the move goes through with the same grant. With the link cut the
         other node asks the Registry in the middle of the build
  overtaken  SE-3431: the base stops while the other node is in the middle of building its ghost again. That build ends there,
         and the base stands still only for the one that its start needs
  tool   a base without a piston: its tools are switched while the other node shows it, then it changes the node; there and
         back, twice
  hit    a base that gets damage while the other node shows it, which gets the damage too. Then the base changes the node
         as soon as that one has its first state. The ghost still knows what it shows and isn't built again (SE-3414)
  hurt   the base changes the node four times while its armor and a container are hit ten times a second, so that each
         state and the ghost differ: the ghost is built once at most before the stop, and no grid after it (SE-3414)
  lost   the base loses a block before the other node builds its ghost again, and one more right after that build, before the
         first state. The ghost is built a second time while the base still runs, and no grid after the stop (SE-3414)
  fire   as hurt, but each hit destroys a block: the ghost is built once before the stop, as a second build would be
         outdated again by its end, and the other node does not wait for a moment without a hit (SE-3414)

--expect old is for a build without the change: the base must be whole there too, but the tool case expects a rebuild.
The last line starts with FIRST-BUILD and has the numbers as JSON.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, node, row, units

CASES = ("load", "move", "ship", "undock", "close", "slow", "overtaken", "tool", "hit", "hurt", "lost", "fire", "pilot")
MODS = ("3040438530", "3412657089")
SOURCE = Path(os.environ.get("MODS_SOURCE", ""))
# Optional: a folder with performance.cfg and mods.txt (one Workshop id per line, all in MODS_SOURCE), to measure with a
# live server's plugin settings and mods.
LIVE_SETUP = Path(os.environ.get("LIVE_SETUP", "none"))


def mods() -> list[str]:
    listed = LIVE_SETUP / "mods.txt"
    return listed.read_text().split() if listed.is_file() else list(MODS)


OTHER = {N1: N2, N2: N1}


class Base:
    def __init__(
        self,
        bench,
        name: str,
        index: int,
        blocks: int,
        pilot: int = 0,
        piston: int = 1,
        big: bool = False,
        pair: bool = False,
    ):
        self.bench, self.name, self.at = bench, name, N1
        made = node(
            bench,
            N1,
            f"/{'big-base' if big else 'first-build'}-spawn?x={index * 200000}&y=300000&z=0&blocks={blocks}&pilot={pilot}&piston={piston}&pair={int(pair)}",
            "POST",
        )
        self.grids = made["grids"] if big else 3 + (piston > 0) + pair
        self.grid = made["grid"]
        time.sleep(3)
        joined = {}

        def join() -> bool:
            joined.update(node(bench, N1, f"/first-build-join?grid={self.grid}", "POST"))
            return joined["docked"] and joined["geared"]

        try:
            wait_until(join, 60, f"{name}: the ships dock", 1)
        except Exception:
            print(joined, flush=True)
            raise
        try:
            bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={N1}")
        except Exception as exception:  # noqa: BLE001 - the unit pass was faster
            if "already has an owner row" not in str(exception):
                raise
        wait_until(
            lambda: units(bench, N1, self.grid)["role"] == "sim"
            and len(self.state(N1)["same"]["grids"]) == self.grids,
            90,
            f"{name}: node-1 owns a unit of {self.grids} grids",
        )
        time.sleep(10)
        state = self.state(N1)
        state["built"] = made["blocks"]
        self.check(
            "the base is what the test needs",
            all("Connected" in c for c in state["same"]["connectors"])
            and not any(t.endswith(">0") for t in state["same"]["tops"])
            and len(state["same"]["merges"]) == 2
            and all(m.endswith("True") for m in state["same"]["merges"])
            and len(state["same"]["tools"]) == 2
            and state["powered"] == 2
            and all("Locked" in g for g in state["same"]["gears"])
            and all(n > 0 for n in state["scripts"])
            and state["same"]["pilots"] == pilot
            and f"{self.grid}:{made['blocks']}:True" in state["same"]["grids"],
            state,
        )

    def state(self, name: str, light: bool = False) -> dict:
        return node(
            self.bench, name, f"/first-build-state?grid={self.grid}{'&light=true' if light else ''}"
        )

    def check(self, label: str, passed: bool, detail="") -> None:
        text = detail if isinstance(detail, str) else json.dumps(detail)
        self.bench.check(f"{self.name}: {label}", bool(passed), text)

    def log(self, name: str, size: int) -> list[str]:
        text = (self.bench.run_root / f"{name}.log").read_bytes()[size:]
        return text.decode(errors="replace").splitlines()

    def size(self, name: str) -> int:
        return (self.bench.run_root / f"{name}.log").stat().st_size

    def whole(self, label: str, before: dict) -> None:
        after = self.state(self.at)
        differs = {
            key: [value, after["same"][key]]
            for key, value in before["same"].items()
            if after["same"][key] != value
        }
        self.check(f"{label}: nothing on the base changed", not differs, differs)
        self.check(
            f"{label}: every grid has its physics",
            after["physics"] == self.grids,
            str(after["physics"]),
        )
        time.sleep(3)
        later = self.state(self.at)["scripts"]
        self.check(
            f"{label}: the scripts count on",
            all(b <= a < l for b, a, l in zip(before["scripts"], after["scripts"], later)),
            [before["scripts"], after["scripts"], later],
        )

    def load(self, label: str) -> dict:
        """Unloads the base, loads it on the other node and returns what that cost."""
        post, source, target = self.bench.cluster.post, self.at, OTHER[self.at]
        before = self.state(source)
        post(f"/registry/units/unload?unit={self.grid}")
        wait_until(lambda: row(self.bench, self.grid)["Offline"], 120, f"{label}: offline")
        time.sleep(5)
        size = self.size(target)
        node(self.bench, target, "/test-frames?reset=true")
        started = time.time()
        post(f"/registry/units/load?unit={self.grid}&node={target}")
        wait_until(
            lambda: (s := self.state(target, True))["present"] and s["physics"] == self.grids,
            120,
            f"{label}: loaded on {target}",
            0.1,
        )
        seconds = round(time.time() - started, 2)
        time.sleep(5)
        frames = node(self.bench, target, "/test-frames?reset=true")
        self.at = target
        made = [line for line in self.log(target, size) if "blocks ahead:" in line]
        found = re.search(r"slices=(\d+) slicedMs=(\d+) longestSliceMs=(\d+)", " ".join(made))
        self.whole(label, before)
        cost = {
            "seconds": seconds,
            "maxFrameMs": frames["maxMs"],
            "ahead": [int(x) for x in found.groups()] if found else None,
        }
        print(f"  {self.name} {label} {target} {json.dumps(cost)}", flush=True)
        return cost

    def hit(self) -> None:
        """Damages the base a little, and waits until the other node shows it."""
        other, whole = OTHER[self.at], self.state(self.at)["same"]["integrity"]
        node(
            self.bench,
            self.at,
            "/body-blast-test-explode?client=1&x=1000000&y=300000&z=0&radius=60&damage=100&blocks=true",
            "POST",
        )
        shown = {}

        def arrived() -> bool:
            last = shown.get(self.at)
            for name in (self.at, other):
                shown[name] = self.state(name)["same"]["integrity"]
            return shown[self.at] not in (whole, None) and shown[self.at] == shown[other] == last

        wait_until(arrived, 60, f"{self.name}: {other} shows the damage", 3)

    def flip(
        self, label: str, active: int | None, rebuilt: bool = False, at_once: bool = False
    ) -> dict:
        """Moves the base to the other node, after its tools were switched while that node showed it.
        at_once: with the first state that node has, as real moves do."""
        source, target = self.at, OTHER[self.at]
        before = self.state(source)

        def shadow() -> bool:
            if row(self.bench, self.grid)["Grant"] is None:
                self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
            return units(self.bench, target, self.grid)["role"] == "shadow"

        wait_until(shadow, 60, f"{label}: shadow on {target}", 0.1 if at_once else 1)
        # The ghosts of a base this large take a while.
        wait_until(lambda: self.state(target, True)["present"], 60, f"{label}: ghosts on {target}")
        if not at_once:
            time.sleep(6)
        if active is not None:
            switched = node(
                self.bench, source, f"/first-build-tools?grid={self.grid}&active={active}", "POST"
            )["active"]
            self.check(
                f"{label}: the tools were switched", switched == [bool(active)] * 2, switched
            )
            time.sleep(4)
        if not at_once:
            before, ghost = self.state(source), self.state(target)
        size = self.size(target)
        node(self.bench, target, "/test-frames?reset=true")
        asked = 0.0

        def done() -> bool:
            nonlocal asked
            now = row(self.bench, self.grid)
            if now["Owner"]["Node"] == target and now["Grant"] is None:
                return units(self.bench, target, self.grid)["role"] == "sim"
            if now["Grant"] is None:  # Given back, and the owner may not know the next one yet.
                shadow()
            elif now["Owner"]["Node"] == source and time.time() - asked > 20:
                asked = time.time()
                node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
            return False

        wait_until(done, 90, f"{label}: {target} simulates the base")
        time.sleep(4)
        frames = node(self.bench, target, "/test-frames?reset=true")
        self.at = target
        again = [
            line[:300] for line in self.log(target, size) if "built again from its shadow" in line
        ]
        # A ghost of the docked ship isn't linked to the base on every node.
        now = self.state(target)["entities"]
        kept = at_once or all(now.get(grid) == entity for grid, entity in ghost["entities"].items())
        print("\n".join("  " + line for line in again), flush=True)
        if active is None:
            self.check(f"{label}: no grid is built again at the start", not again, again)
        elif rebuilt:
            self.check(f"{label}: without the change the base is built again", again and not kept)
        else:
            self.check(
                f"{label}: {target} goes on with the ghosts' grids", kept and not again, again
            )
        self.whole(label, before)
        cost = {"maxFrameMs": frames["maxMs"], "rebuilt": len(again)}
        print(f"  {self.name} {label} {target} {json.dumps(cost)}", flush=True)
        return cost

    def undock(self, label: str, grid: int, fail: bool) -> bool:
        """Moves the base while the other node has to build one of its docked grids again. False when a new state of that
        grid came after the test marked its ghost as outdated: then the ghost follows again and is kept.
        """
        source, target = self.at, OTHER[self.at]
        before = self.state(source)

        def shadow() -> bool:
            if row(self.bench, self.grid)["Grant"] is None:
                self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
            return units(self.bench, target, self.grid)["role"] == "shadow"

        wait_until(shadow, 60, f"{label}: shadow on {target}", 1)
        wait_until(lambda: self.state(target, True)["present"], 60, f"{label}: ghosts on {target}")
        time.sleep(6)
        size = self.size(target)
        made = node(
            self.bench, target, f"/first-build-outdate?grid={grid}&unit={self.grid}", "POST"
        )
        self.check(f"{label}: the ghost of {grid} is outdated", made["outdated"], made)
        if fail:
            node(self.bench, target, "/unit-fault?failUndock=1", "POST")
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")

        def done() -> bool:
            now = row(self.bench, self.grid)
            return (
                now["Owner"]["Node"] == target
                and units(self.bench, target, self.grid)["role"] == "sim"
                # The role changes before the grids are built.
                and any("simulated here from" in line for line in self.log(target, size))
            )

        wait_until(done, 60, f"{label}: {target} simulates the base")
        self.at = target
        time.sleep(5)
        lines = self.log(target, size)
        ways = [line[:300] for line in lines if "simulated here from" in line]
        self.check(
            f"{label}: started from its shadow", len(ways) == 1 and "in place" in ways[0], ways
        )
        built = ", 1 built again" in ways[0]
        if fail:
            node(self.bench, target, "/unit-fault?failUndock=0", "POST")
        if fail and built:
            hit = any("did not let go cleanly" in line for line in lines)
            self.check(f"{label}: a connector threw while it let go", hit)
        elif not fail:
            errors = [line[:300] for line in lines if "NullReference" in line or "cleanly" in line]
            self.check(f"{label}: no connector threw", not errors, errors)
        self.whole(label, before)
        for name in (N1, N2):
            links = node(self.bench, name, "/first-build-links")
            torn, stuck = links["torn"], links["stuck"]
            self.check(f"{label}: the links of the connectors are whole on {name}", torn == 0, torn)
            self.check(f"{label}: no connector is stuck on {name}", stuck == 0, stuck)
        return built

    def slow(self, label: str, silent: bool) -> None:
        """The next node builds the base again for longer than flip.queryMs, after it applied a state of this grant."""
        source, target = self.at, OTHER[self.at]
        before = self.state(source)
        self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        wait_until(
            lambda: units(self.bench, target, self.grid)["role"] == "shadow",
            60,
            f"{label}: shadow on {target}",
        )
        time.sleep(6)
        grant = row(self.bench, self.grid)["Grant"]["Epoch"]
        size, gateway = self.size(target), self.size("gateway")
        self.bench.cluster.handover_config({"ghost.buildMs": "1", "flip.queryMs": "3000"})
        time.sleep(2)

        def at(text: str) -> int | None:
            """Where the target's log has it since the build was ordered."""
            lines = self.log(target, size)
            return next((i for i, line in enumerate(lines) if text in line), None)

        built, asks = f"built grid={self.grid} ", f"unit {self.grid} asks the Registry"
        made = node(
            self.bench, target, f"/first-build-outdate?grid={self.grid}&unit={self.grid}", "POST"
        )
        self.check(f"{label}: the ghost is outdated", made["outdated"], made)
        start = time.time()
        if silent:
            # The state that has the base built again still comes, the ones after it don't: a cut link drops them there.
            wait_until(
                lambda: at("waits for the end marker: test") is not None, 30, f"{label}: build", 0.1
            )
            start = time.time()
            for name in (N1, N2):
                node(self.bench, name, "/unit-fault?cut=1", "POST")
            try:
                wait_until(lambda: at(asks) is not None, 30, f"{label}: {target} asks", 0.2)
            finally:
                for name in (N1, N2):
                    node(self.bench, name, "/unit-fault?cut=0", "POST")
            took = round(time.time() - start, 1)
            self.check(f"{label}: {target} asked within 5 s", took < 5, took)
            self.check(f"{label}: it asked during the build", at(built) is None)
            wait_until(
                lambda: row(self.bench, self.grid)["Grant"] is None, 60, f"{label}: no grant"
            )
            role = units(self.bench, source, self.grid)["role"]
            self.check(f"{label}: {source} simulates on", role == "sim", role)
        else:
            wait_until(
                lambda: at(built) is not None or at(asks) is not None,
                180,
                f"{label}: {target} built it",
                0.2,
            )
            took = round(time.time() - start, 1)
            asked = at(asks) is not None
            self.check(f"{label}: {target} did not ask the Registry", not asked)
            if asked:
                raise RuntimeError(f"{label}: {target} takes the owner for silent after {took} s")
            self.check(f"{label}: the build took longer than flip.queryMs", took > 4, took)
            now = row(self.bench, self.grid)["Grant"]
            self.check(f"{label}: the grant is the same", now and now["Epoch"] == grant, now)
            node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
            wait_until(
                lambda: row(self.bench, self.grid)["Owner"]["Node"] == target
                and units(self.bench, target, self.grid)["role"] == "sim",
                60,
                f"{label}: {target} simulates the base",
            )
            self.at = target
            failed = [x for x in self.log("gateway", gateway) if "did not start it" in x]
            self.check(f"{label}: no move failed", not failed, failed)
        self.bench.cluster.handover_config({"ghost.buildMs": None, "flip.queryMs": None})
        time.sleep(5)
        self.whole(label, before)

    def overtaken(self, label: str) -> None:
        source, target = self.at, OTHER[self.at]
        before = self.state(source)
        self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        wait_until(
            lambda: units(self.bench, target, self.grid)["role"] == "shadow",
            60,
            f"{label}: shadow on {target}",
        )
        time.sleep(6)
        # The stop doesn't wait for the build, which takes some seconds.
        self.bench.cluster.handover_config({"ghost.buildMs": "2", "flip.readyWaitSeconds": "0"})
        time.sleep(2)
        size = self.size(target)
        path = f"/first-build-outdate?grid={self.grid}&unit={self.grid}"
        made = node(self.bench, target, path, "POST")
        self.check(f"{label}: the ghost is outdated", made["outdated"], made)
        time.sleep(2)
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
        wait_until(
            lambda: row(self.bench, self.grid)["Owner"]["Node"] == target
            and units(self.bench, target, self.grid)["role"] == "sim"
            and any("simulated here from" in line for line in self.log(target, size)),
            90,
            f"{label}: {target} simulates the base",
        )
        self.at = target
        lines = self.log(target, size)

        def at(text: str) -> datetime | None:
            line = next((x for x in lines if text in x), None)
            return line and datetime.fromisoformat(line[:23])

        begun = at(f"unit {self.grid} shadow -> sim")
        ended = at(f"ghost of grid {self.grid} was not built to its end")
        still = re.search(rf"unit {self.grid} stood still for (\d+) ms", "\n".join(lines))
        self.check(f"{label}: it was built again after the stop", still)
        print(f"  {label}: stood still for {still and still[1]} ms", flush=True)
        late = ended and begun and (ended - begun).total_seconds()
        # The rest of that build takes seconds.
        self.check(
            f"{label}: the build under way ended at once", late is not None and late < 1.5, late
        )
        self.bench.cluster.handover_config({"ghost.buildMs": None, "flip.readyWaitSeconds": None})
        time.sleep(5)
        self.whole(label, before)

    def hurt(self, label: str, old: bool, destroy: bool = False) -> dict:
        """Moves the base while something keeps hitting it, or destroys one block after the other."""
        source, target = self.at, OTHER[self.at]
        size, from_ = self.size(target), self.size(source)
        node(self.bench, target, "/test-frames?reset=true")
        self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        asked, hits = 0.0, 0
        hit = "destroy=true" if destroy else "armor=true"

        def done() -> bool:
            nonlocal asked, hits
            now = row(self.bench, self.grid)
            if now["Owner"]["Node"] == target:
                return (
                    now["Grant"] is None
                    and units(self.bench, target, self.grid)["role"] == "sim"
                    and len(self.state(target)["same"]["grids"]) == self.grids
                )
            # Scratches: a block that breaks off would be a grid of its own, and the unit would be grouped again.
            node(self.bench, source, f"/projector-base-damage?grid={self.grid}&{hit}", "POST")
            hits += 1
            role = units(self.bench, target, self.grid)["role"]
            if role == "shadow" and time.time() - asked > 20:
                asked = time.time()
                node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
            return False

        wait_until(done, 90, f"{label}: {target} simulates the base", 0.1)
        self.at = target
        time.sleep(4)

        def when(lines: list[str], text: str) -> datetime:
            line = [x for x in lines if f"unit {self.grid} {text}" in x][-1]
            return datetime.strptime(line[:23], "%Y-%m-%d %H:%M:%S.%f")

        lines = self.log(target, size)
        sent = self.log(source, from_)
        stopped = when(sent, "stopped at T ")
        stood = when(lines, "simulated here ") - stopped
        # How long the other node took to follow the base.
        begun = [x for x in sent if f"unit {self.grid} to {target} for grant" in x][-1]
        waited = when(lines, "ghost -> shadow") - when([begun], "to ")
        again = [line[:300] for line in lines if "built again from its shadow" in line]
        built = [line[:300] for line in lines if f"built grid={self.grid} " in line]
        cost = {
            "readyMs": round(waited.total_seconds() * 1000),
            "stoodMs": round(stood.total_seconds() * 1000),
            "maxFrameMs": node(self.bench, target, "/test-frames?reset=true")["maxMs"],
            "rebuilt": len(again),
            "built": len(built),
            "hits": hits,
        }
        print(f"  HURT {label} {target} {json.dumps(cost)}", flush=True)
        print("\n".join("  " + line for line in again), flush=True)
        if not old and destroy:
            counted = [x[:300] for x in lines if f"grid {self.grid} has" in x and "built again" in x]
            self.check(f"{label}: no build for the count of blocks", not counted, counted)
            self.check(
                f"{label}: the ghost is built once at most before the stop",
                len(built) <= 1 + len(again),
                built,
            )
        elif not old:
            self.check(f"{label}: no grid is built again at the start", not again, again)
            self.check(f"{label}: the ghost is built once at most", len(built) < 2, built)
        # The source's ghost is the base as it stopped.
        for key in ("blocks", "integrity"):
            shown = [self.state(name)["same"][key] for name in (source, target)]
            self.check(f"{label}: {target} goes on with the same {key}", shown[0] == shown[1], shown)
        return cost

    def lost(self, label: str) -> None:
        """The base loses a block once the other node has built its ghost again, before that node has a state."""
        source, target = self.at, OTHER[self.at]

        def lose() -> None:
            hit = node(
                self.bench, source, f"/projector-base-damage?grid={self.grid}&destroy=true", "POST"
            )
            self.check(f"{label}: the base loses a block", hit["hit"])

        def builds() -> list[str]:
            return [x[:300] for x in self.log(target, size) if f"built grid={self.grid} " in x]

        # The owner sends its state again only after this time, so the block is gone on the ghost first. The other node must
        # not take it for silent meanwhile.
        self.bench.cluster.handover_config({"shadow.intervalMs": "8000", "flip.queryMs": "30000"})
        time.sleep(2)
        lose()
        time.sleep(3)
        size = self.size(target)
        self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
        wait_until(builds, 60, f"{label}: {target} builds the ghost again", 0.1)
        lose()
        wait_until(
            lambda: units(self.bench, target, self.grid)["role"] == "shadow",
            60,
            f"{label}: shadow on {target}",
            0.1,
        )
        built = builds()
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")
        wait_until(
            lambda: row(self.bench, self.grid)["Owner"]["Node"] == target
            and any("simulated here from" in line for line in self.log(target, size)),
            60,
            f"{label}: {target} simulates the base",
        )
        self.at = target
        self.bench.cluster.handover_config(
            {key: CONFIG.get(key) for key in ("shadow.intervalMs", "flip.queryMs")}
        )
        time.sleep(4)
        again = [x[:300] for x in self.log(target, size) if "built again from its shadow" in x]
        self.check(f"{label}: the ghost is built twice before the stop", len(built) == 2, built)
        self.check(f"{label}: no grid is built again at the start", not again, again)
        shown = [self.state(name)["same"] for name in (source, target)]
        for key in ("blocks", "integrity", "owners"):
            pair = [one[key] for one in shown]
            self.check(f"{label}: both nodes have the same {key}", pair[0] == pair[1], pair)

    def close(self, label: str, ships: list[int], again: list[int], before: dict) -> bool:
        """Moves the base while the other node has to build some of its grids again. False when none of them was."""
        source, target = self.at, OTHER[self.at]

        def shadow() -> bool:
            if row(self.bench, self.grid)["Grant"] is None:
                self.bench.cluster.post(f"/registry/units/grant?unit={self.grid}&target={target}")
            return units(self.bench, target, self.grid)["role"] == "shadow"

        wait_until(shadow, 60, f"{label}: shadow on {target}", 1)
        wait_until(lambda: self.state(target, True)["present"], 60, f"{label}: ghosts on {target}")
        time.sleep(3)
        size = self.size(target)
        for grid in again:
            node(self.bench, target, f"/first-build-outdate?grid={grid}&unit={self.grid}", "POST")
        ids = ",".join(map(str, ships))
        node(self.bench, target, f"/dock-watch?base={self.grid}&ships={ids}", "POST")
        node(self.bench, source, f"/unit-flip?unit={self.grid}", "POST")

        def done() -> bool:
            now = row(self.bench, self.grid)
            return (
                now["Owner"]["Node"] == target
                and units(self.bench, target, self.grid)["role"] == "sim"
                # The role changes before the grids are built.
                and any("simulated here from" in line for line in self.log(target, size))
            )

        wait_until(done, 60, f"{label}: {target} simulates the base")
        self.at = target
        time.sleep(8)
        seen = node(self.bench, target, "/dock-watch")
        print(f"  {label} built again {again}: {json.dumps(seen)}", flush=True)
        ways = [line for line in self.log(target, size) if "simulated here from" in line]
        whole = {
            ship: [now["blocks"], now["bones"]] for ship, now in seen["ships"].items()
        } == before["ships"]
        self.check(f"{label}: no ship lost a block or was dented", whole, seen["ships"])
        self.check(f"{label}: nothing damaged a ship", not seen["damage"], seen["damage"])
        return len(ways) == 1 and ", 0 built again" not in ways[0]


def world(bench) -> Path:
    """Cluster-Simple with the two mods."""
    target = bench.run_root.parent / f"{bench.run_root.name}-templates" / "first-build"
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(bench_module.HOST.package / "examples/Cluster-Simple", target)
    items = "".join(
        f'<ModItem FriendlyName="{mod}"><Name>{mod}.sbm</Name><PublishedFileId>{mod}</PublishedFileId>'
        "<PublishedServiceName>Steam</PublishedServiceName></ModItem>"
        for mod in mods()
    )
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        if path.is_file():
            path.write_text(path.read_text().replace("<Mods />", f"<Mods>{items}</Mods>"))
    return target


def install_mods(bench, processes: list[str]) -> None:
    for process in processes:
        (bench.run_root / f"{process}-data").mkdir(parents=True, exist_ok=True)
        if (LIVE_SETUP / "performance.cfg").is_file():
            shutil.copy(
                LIVE_SETUP / "performance.cfg", bench.run_root / f"{process}-data/Performance.cfg"
            )
        # The bases are further out than the world edge of the Octahedron plugin, which would move the docked ship.
        (bench.run_root / f"{process}-data/Octahedron.cfg").write_text(
            "<OctahedronConfig><WorldEdgeEnabled>false</WorldEdgeEnabled></OctahedronConfig>"
        )
        for mod in mods():
            source = next(p for p in (SOURCE / mod, SOURCE / f"{mod}.sbm") if p.is_dir())
            shutil.copytree(
                source, bench.run_root / f"{process}-data/Mods/{mod}.sbm", dirs_exist_ok=True
            )


def scenario(bench, blocks: int, loads: int, old: bool, cases: list[str], moves: int = 16) -> None:
    processes = [N1, N2, "wa-1"]
    bench.cluster.config.world_template = world(bench)
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    install_mods(bench, processes)
    bench.cluster.start(processes)
    bench.cluster.wait_ready(nodes=processes)
    bench.cluster.handover_config(CONFIG)
    time.sleep(15)
    result = {"blocks": blocks, "expect": "old" if old else "new"}

    def done(base: Base) -> None:
        bench.cluster.post(f"/registry/units/unload?unit={base.grid}")

    if "load" in cases or "move" in cases:
        base = Base(bench, "base", 1, blocks)
        if "load" in cases:
            result["load"] = [base.load(f"load {i + 1}") for i in range(loads)]
            if not old:
                base.check(
                    "every load made the grids ahead", all(cost["ahead"] for cost in result["load"])
                )
        if "move" in cases:
            result["move"] = [base.flip(f"move {i + 1}", None) for i in range(4)]
        done(base)
    if "ship" in cases:
        base = Base(bench, "ship", 2, blocks, piston=2)
        result["ship"] = [base.flip(f"move {i + 1}", None) for i in range(4)]
        done(base)
    if "undock" in cases:
        rules = node(bench, N1, "/self-test?section=group-links")
        bench.check("the self-test of links between grids passes", rules.get("ok"), str(rules))
    for index, over in enumerate(("true", "false")) if "undock" in cases else ():
        bench.cluster.handover_config(CONFIG | {"unit.startOverFrames": over})
        base = Base(bench, f"undock, over frames {over}", 6 + index, blocks, piston=0)
        # The rotor's top is the third grid.
        loose = [g.split(":") for g in base.state(N1)["same"]["grids"] if g.endswith("False")]
        ship = int(max(loose, key=lambda g: int(g[1]))[0])
        for i in range(6):
            # Twice each, so that both nodes start over a link that the grid's last build left.
            grid = ship if i % 4 < 2 else base.grid
            built = any(
                base.undock(f"change {i + 1}{' again' * n}", grid, fail=i in (3, 4))
                for n in range(3)
            )
            base.check(f"change {i + 1}: one docked grid was built again", built)
        done(base)
    bench.cluster.handover_config(CONFIG | {"unit.startOverFrames": "true"})  # undock left it off
    if "close" in cases:
        base = Base(bench, "close", 8, blocks, piston=0, pair=True)
        loose = [g.split(":") for g in base.state(N1)["same"]["grids"] if g.endswith("False")]
        ships = [int(g[0]) for g in sorted(loose, key=lambda g: -int(g[1]))[:2]]
        ids = ",".join(map(str, ships))
        node(bench, N1, f"/dock-watch?base={base.grid}&ships={ids}", "POST")
        now = node(bench, N1, "/dock-watch")["ships"]
        before = {"ships": {ship: [one["blocks"], one["bones"]] for ship, one in now.items()}}
        print(f"  ships {before}", flush=True)
        ways = [ships[:1], ships, [base.grid], [base.grid, *ships]]
        built = sum(
            base.close(f"change {i + 1}", ships, ways[i // 2 % 4], before) for i in range(moves)
        )
        base.check("most changes built a grid again", built > moves / 2, built)
        done(base)
    if "slow" in cases:
        base = Base(bench, "slow", 9, blocks, piston=0)
        base.flip("so that a ghost stays behind", None)
        for i in range(2):
            base.slow(f"slow build {i + 1}", silent=False)
        base.slow("slow build, silent owner", silent=True)
        done(base)
    if "overtaken" in cases:
        base = Base(bench, "overtaken", 10, blocks, piston=0)
        base.flip("so that a ghost stays behind", None)
        for i in range(2):
            base.overtaken(f"change {i + 1}")
        done(base)
    if "tool" in cases:
        base = Base(bench, "tools", 3, blocks, piston=0)
        result["tool"] = [base.flip(f"change {i + 1}", (i + 1) % 2, old) for i in range(4)]
        done(base)
    if "hit" in cases:
        base = Base(bench, "hit", 5, blocks, piston=0)
        base.flip("so that a ghost stays behind", None)
        base.hit()
        target = OTHER[base.at]
        size = base.size(target)
        result["hit"] = base.flip("after the damage", None, at_once=True)
        # Whether the build after the stop takes long depends on the host. This line is there each time.
        late = [line[:300] for line in base.log(target, size) if "its builder is unknown" in line]
        base.check("the damaged ghost knows what it shows at its first state", not late, late)
        done(base)
    if "hurt" in cases:
        base = Base(bench, "hurt", 11, blocks, piston=0)
        base.flip("so that a ghost stays behind", None, old)
        result["hurt"] = [base.hurt(f"hurt {i + 1}", old) for i in range(4)]
        done(base)
    if "lost" in cases:
        base = Base(bench, "lost", 12, blocks, piston=0)
        base.flip("so that a ghost stays behind", None, old)
        for i in range(2):
            base.lost(f"lost block {i + 1}")
        done(base)
    if "fire" in cases:
        base = Base(bench, "fire", 13, blocks, piston=0)
        base.flip("so that a ghost stays behind", None, old)
        result["fire"] = [base.hurt(f"fire {i + 1}", old, destroy=True) for i in range(6)]
        done(base)
    if "pilot" in cases:
        base = Base(bench, "pilot", 4, blocks, pilot=1)
        result["pilot"] = [base.load(f"load {i + 1}") for i in range(2)]
    bench.record("first-build", result)
    print("FIRST-BUILD " + json.dumps(result), flush=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--blocks", type=int, default=12000)
    parser.add_argument("--loads", type=int, default=4)
    parser.add_argument("--moves", type=int, default=16, help="of the case close")
    parser.add_argument("--expect", choices=("old", "new"), default="new")
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()

    def run(bench):
        scenario(
            bench, args.blocks, args.loads, args.expect == "old", args.cases.split(","), args.moves
        )

    run.regular_nodes = 2
    if "undock" in args.cases or "close" in args.cases:
        os.environ["CLUSTER_GROUP_SCRUB_SECONDS"] = "2"
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-first-build")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run, "P2-FIRST-BUILD", "SE-3335: a large base loads and changes nodes", "2", results
    )
    for item in outcome.checks:
        print(("PASS " if item.passed else "FAILED ") + f"{item.label} - {str(item.detail)[:600]}")
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
