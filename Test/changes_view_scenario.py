"""SE-3168: the players near a ship that starts in place on another node keep seeing what is there.

    python Test/changes_view_scenario.py [--rounds 3 | --stacks 5]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, three stock clients with KeepViewProbe. Three units fly there and back in space:

  main    the ship of the change round (ChangesRoutes): a rotor with its top, a door, texts, sounds, cargo, production. Client
          A sits in it and travels along, an NPC sits in another seat. While it has a shadow, its values change
  geared  a ship with a moving piston whose landing gear holds on to a plate with a rotor
  docked  a floor with a rotor and a ship on its connector

Client B stands on a station of node-2, client C on one of node-1. So at each flip one of them has had the ship as a ghost
and then sees it simulated on its own node, and the other one the other way round. After each start every client's copies are
compared with the nodes', then again after one change of every kind on the new owner; at the end the NPC gets up, and the gear
and the connector open and close.

A value (KeepViewProbe/Source/GridView.cs) is right when it is the owner's, or what the client's own node shows: a ghost
follows its owner with a delay. The grids' whole builders are compared with those of the client's own node as well. What a
client shows otherwise on the ship's first node already, before any flip, says nothing about a start in place: these kinds
of fields are listed and left out.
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
from pathlib import Path

import bench as bench_module
from cluster import wait_until
from flip_scenario import check_logs
from keep_view_scenario import A, B, C, CONFIG, N1, N2, PROBE, Probe, Rig
from scenarios_core import _character
from scenarios_wa_ops import _try

NAMES = {A: "A aboard", B: "B at node-2", C: "C at node-1"}
CONFIG = {
    **CONFIG,
    "npc.sweepSeconds": "0",
    # The bodies stay on the nodes of their stations, next to another node's ships.
    "character.hopMeters": "0",
    "character.hopAtMeters": "0",
    "unit.contactSeconds": "0",
}
# How much a value that moves on its own may differ between two readings.
LOOSE = {
    "angle": 20,
    "extended": 0.3,
    "ratio": 0.3,
    "charge": 0.1,
    "filled": 0.05,
    "m_countdownMs": 1000,
}

# The view has these with a tolerance, or nobody sees them: where a pilot gets out, a timer's frames, the id a server gives
# the next item, how a body's stats are computed. A client's builder of a rotor always has the angle 0 (the view has the
# real one), and the songs of a jukebox are put into the node's list without the event that tells the clients, so they are
# missing on the owner's node as well. An empty storage of
# custom data (the view has the text), a production queue, items and the charge
# (the view has them), a timer's and a landing gear's frame flags. Each client turns a searchlight by itself.
POSE = re.compile(
    r"CubeGrid/(PositionAndOrientation|LinearVelocity|AngularVelocity)\b"
    r"|.*CubeBlock/(Rotation|Elevation): -?N != -?N$"
    r"|.*CubeBlock/(CurrentAngle: N != N|SelectedSounds: N != N child elements)$"
    r"|.*ComponentContainer/Components(: N != N child elements|/ComponentData#MyModStorageComponent: absent .*)$"
    r"|.*CubeBlock/ComponentContainer: absent on the source side, present on the target side$"
    r"|.*(PilotRelativeWorld|PilotJetpackEnabled|MyTimerComponent|FramesFromLastTrigger|NextItemId|ScriptNames.*|AutoenableJetpackDelay|Queue|CurrentStoredPower|Inventories/.*Items.*|TimerEnabled|FirstLockAttempt)\b"
)


# Where the piston's and rotors' tops are for a client that has the ship as a ghost, or had until the start (SE-3185).
GHOST = re.compile(
    r"(MyExtendedPistonBase|MyMotorStator) (extended|angle|top off): |grid [xyz]: geared "
)
# A door of a ghost stays where the last state had it, and a client moves its own to the end. Only for a client that has the
# ship as a ghost: on the owner's node a door that stays half open is wrong (SE-3414).
GHOST_DOOR = re.compile(
    r"\w*Door\w* ratio: |.*CubeBlock/(CurrOpening|Opening): N != N$"
)
# SE-3184: a bystander's copy of a toolbar isn't renewed when the target builds the grid again.
TOOLBAR = "CubeGrid/CubeBlocks/CubeBlock/Toolbar/Slots/Slot: present on "


# Where a pilot last looked, how fast a searchlight turns, and the speed, which the place's tolerance needs.
UNSEEN = re.compile(r" sync (m_camera|m_rotationVelocitySync)|^grid speed$")


GHOST_ITEMS = (
    "SE-3248, a ghost's containers show the items they had when the ghost was built"
)

MINUS_ZERO = re.compile(r"(?<=:)-0(?![.\d])")


def same(key: str, a: str | None, b: str | None, speed: float = 0) -> bool:
    # A vector's zero may have a sign: {X:0 Y:-0 Z:0}.
    if a == b or (a and b and MINUS_ZERO.sub("0", a) == MINUS_ZERO.sub("0", b)):
        return True
    try:
        one, two = float(a), float(b)
    except (TypeError, ValueError):
        return False
    field = key.rsplit(" ", 1)[-1]
    off = abs(one - two)
    if field == "angle":
        off = min(off % 360, 360 - off % 360)
    if field in "xyz":  # the two readings are up to a second apart
        return off <= 3 + speed
    if field == "mass":
        return off <= max(1, 0.03 * max(one, two))
    if field == "off":  # a rotor's or piston's top from its place
        return max(one, two) < 0.3
    return off <= LOOSE.get(field, 0.02)


def kind(key: str) -> str:
    """A key without the block's place: "1,1,1 MyReactor on" -> "MyReactor on"."""
    return re.sub(r"^-?\d+,-?\d+,-?\d+ |(?<=^group ).*", "", key)


def items_of(text: str | None) -> dict[str, float]:
    found: Counter = Counter()
    for item in (text or "").split():
        name, amount = item.rsplit(":", 1)
        found[name] += round(float(amount), 1)
    return {name: amount for name, amount in found.items() if amount}


# After these the next start builds the ship again, with flip.keepParts too (SE-3184).
REBUILDS = (
    "Raze,Grind,Damage,AddBlock,AddLight,Bar,Paint,Group,CustomData,"
    "Filter,AssemblerMode,Projection,Image,Watched,Tools,Countdown"
)

# Left out during a move as well. A new owner or sharing right after the ghost was built makes it forget the state it
# shows, and after the stop the start may then build the ship again. The round after each move makes both.
LOOKS = "NewOwner,Share"

# The number of stacks in a container.
STACKS = re.compile(r"/Component/Items: \w+ != \w+ child elements$")


class Views(Rig):
    def __init__(self, bench):
        super().__init__(bench, "default")
        self.clients = [A, B, C]
        # By whether the client is on the owner's node: a client of another node sees a ghost.
        self.plain: dict[bool, dict[str, set[str]]] = {
            near: {"values": set(), "fields": set()} for near in (True, False)
        }
        self.lagging: Counter = Counter()
        self.compared = 0
        self.built_again = False
        self.flips: list[dict] = []
        self.is_open = False  # A's terminal
        self.late = False  # at the first change A leaves the docked floor's node before the floor does

    def owner(self, grid: int) -> str:
        """The Registry can miss a request on a busy host."""
        return wait_until(lambda: super(Views, self).owner(grid), 20, f"{grid}'s owner")

    # -- the scene

    def units(self) -> dict[str, int]:
        return {
            "main": self.main["grid"],
            "geared": self.geared["plate"],
            "docked": self.docked["grid"],
        }

    def grids(self) -> list[int]:
        return [
            self.main["grid"],
            *self.tops,
            self.geared["plate"],
            self.geared["ship"],
            self.docked["grid"],
            self.docked["docked"],
            self.docked["top"],
        ]

    def act(self, grid: int, action: str) -> dict:
        return self.node(
            self.owner(self.unit_of(grid)),
            f"/rich-test-act?grid={grid}&action={action}",
            "POST",
        )

    def unit_of(self, grid: int) -> int:
        if grid == self.geared["ship"]:
            return self.geared["plate"]
        return grid

    def build(self) -> None:
        x, y, z = _character(self.bench.apis[A])["position"]
        y += 400
        self.main = self.node(N1, f"/changes-ship?x={x}&y={y}&z={z}&armor=576", "POST")
        self.geared = self.node(N1, f"/changes-geared?x={x + 110}&y={y}&z={z}", "POST")
        for unit in (self.main["grid"], self.geared["plate"]):
            wait_until(lambda: self.owner(unit), 30, f"{unit} is a unit")
        self.act(self.main["grid"], "top")
        self.act(self.geared["plate"], "top")
        self.act(self.geared["ship"], "top")
        time.sleep(1)
        locked = self.act(self.geared["ship"], "gear-lock")
        self.bench.check("the gear locks", locked["lockMode"] == "Locked", str(locked))
        self.docked = self.spawn("docked", (x + 30, y, z + 130), docked=True)
        for unit in (self.main["grid"], self.geared["plate"]):
            self.pin(unit, N1)
        views = [
            self.node(N1, f"/changes-view?grid={grid}")
            for grid in (
                self.main["grid"],
                self.geared["plate"],
                self.geared["ship"],
            )
        ]
        self.tops = [
            int(value)
            for view in views
            for key, value in view.items()
            if key.endswith(" top grid") and value != "0"
        ]
        self.bench.check("three tops", len(self.tops) == 3, str(self.tops))
        self.homes = {}
        for client, node, side in ((B, N2, -1), (C, N1, 1)):
            home = self.spawn(
                f"home-{node}",
                (x + 30, y + side * 130, z + 30),
                gravity=True,
                static=True,
            )
            self.homes[client] = home["grid"]
            self.stand(client, home["grid"], z=0.5)
            self.pin(home["grid"], node)
            self.follow(client, node)
        crew = self.node(N1, f"/changes-crew?grid={self.main['grid']}", "POST")
        self.npc, self.seat = crew["npc"], crew["passenger"]
        time.sleep(6)
        self.node(N1, f"/changes-sit?body={crew['body']}&block={crew['npc']}", "POST")
        self.node(N1, f"/teleport?client={A}&x={x + 12}&y={y + 8}&z={z + 32}", "POST")
        time.sleep(3)
        self.node(N1, f"/pilot-test-seat?client={A}&block={self.seat}", "POST")
        for name in (N1, N2):
            self.node(
                name, f"/changes-watch?dir={self.bench.run_root / 'changes'}", "POST"
            )
        self.bench.record(
            "scene",
            {
                "main": self.main,
                "geared": self.geared,
                "docked": self.docked,
                "tops": self.tops,
                "homes": self.homes,
            },
        )
        time.sleep(15)

    # -- the comparison

    def path(self, client: int) -> str:
        return str(self.bench.clients[client].data / "keep-view-probe.jsonl")

    def shown(self, client: int, grids: list[int] | None = None) -> dict[str, dict]:
        """What the client shows of every grid, or only of these, by the grid's id."""
        path = self.path(client)
        answer = Path(path + ".view.json")
        answer.unlink(missing_ok=True)
        ask = Path(path + ".view.new")
        ask.write_text(" ".join(str(grid) for grid in grids or self.grids()))
        ask.rename(path + ".view")
        wait_until(answer.exists, 20, f"{NAMES[client]} answers", interval=0.05)
        return json.loads(answer.read_text())

    def differs(self, client: int) -> tuple[list[str], list[str]]:
        """(values, fields): "grid key: client / owner / own node", and the builders' differing fields."""
        there = self.shown(client)
        near = self.session(client)
        values, fields = [], []
        self.raw: list[str] = []
        self.stacks: list[str] = []
        self.gaps: dict[str, str] = {}  # the values about items, as "grid block: gap"
        self.counts: list[str] = []  # the lines about a container's number of stacks
        self.total = 0
        for name, unit in self.units().items():
            owner = self.owner(unit)
            for grid in self.grids_of(name):
                theirs = there.get(str(grid))
                if theirs is None:
                    values.append(f"{name} {grid} is missing")
                    continue
                ours = self.node(owner, f"/changes-view?grid={grid}")
                nears = (
                    ours
                    if near == owner
                    else _try(self.node, near, f"/changes-view?grid={grid}") or {}
                )
                # A ship that spins has no speed, but its origin moves: 37 m from the center it made 4 m between the
                # client's reading and the node's.
                asked = time.time()
                again = self.node(owner, f"/changes-view?grid={grid}")
                moved = math.dist(
                    *(
                        [float(v[f"grid {axis}"]) for axis in "xyz"]
                        for v in (ours, again)
                    )
                )
                pace = moved / max(time.time() - asked, 0.05)
                speed = max(float(ours.get("grid speed", 0)), pace / 4)
                for key in {*theirs, *ours}:
                    mine = theirs.get(key)
                    if re.search(r" items\d$", key) and mine != nears.get(key):
                        self.stacks.append(
                            f"{name} {key}: {mine!r} / {ours.get(key)!r} / {nears.get(key)!r}"
                        )
                    if UNSEEN.search(key) or same(key, mine, ours.get(key), speed):
                        continue
                    if same(key, mine, nears.get(key), speed):
                        self.lagging[kind(key)] += 1
                        continue
                    values.append(
                        f"{kind(key)}: {name} {key}: {mine!r} / {ours.get(key)!r} / {nears.get(key)!r}"[
                            :300
                        ]
                    )
                # An inventory's items follow once the client opens it, as the difference to what the node takes for the
                # client's. So the node may be wrong about nothing the client shows.
                taken = self.node(near, f"/changes-items?grid={grid}&client={client}")
                recorded = {tuple(key.split(" ")) for key in taken}
                self.stacks += [
                    f"{name} {key}: shows {shows!r}, {near} has no record"
                    for key, shows in theirs.items()
                    if re.search(r" items\d$", key)
                    and (key.split(" ")[0], key.split(" ")[-1]) not in recorded
                ]
                for key, items in taken.items():
                    place, field = key.split(" ")
                    shows = next(
                        (
                            v
                            for k, v in theirs.items()
                            if k.startswith(place + " ") and k.endswith(" " + field)
                        ),
                        None,
                    )
                    has, takes = items_of(shows), items_of(items)
                    if has != takes:
                        line = f"opened {kind(key)}: {name} {key}: shows {shows!r}, {near} takes {items!r}"
                        gap = {
                            item: round(has.get(item, 0) - takes.get(item, 0), 1)
                            for item in sorted({*has, *takes})
                            if has.get(item) != takes.get(item)
                        }
                        self.gaps[line] = f"{name} {key}: {gap}"
                        values.append(line)
                values = [
                    v
                    for v in values
                    if v.startswith("opened ") or not re.match(r"\S+ items\d: ", v)
                ]
                file = f"{self.path(client)}.{grid}.xml"
                found = self.node(near, f"/changes-compare?grid={grid}&file={file}")
                self.total += len(found["differs"])
                self.counts += [
                    line for line in found["differs"] if STACKS.search(line)
                ]
                # The blocks themselves first: what is deeper in them is mostly named already.
                self.raw += sorted(
                    (line for line in found["differs"] if "child elements" in line),
                    key=lambda line: line.split(": ")[0].count("/"),
                )[:6]
                # A field that is only there with a value changes its parent's count as well.
                named = {
                    line.split(": ")[0].rsplit("/", 1)[0]
                    for line in found["shape"]
                    if ": present on " in line or ": absent on " in line
                }
                fields += [
                    re.sub(r"\[\d+\]", "[n]", line)
                    for line in found["shape"]
                    if not POSE.match(line)
                    and not (
                        line.endswith(" child elements")
                        and line.split(": ")[0] in named
                    )
                ]
        return values, sorted(set(fields))

    def grids_of(self, name: str) -> list[int]:
        if name == "main":
            return [self.main["grid"], self.tops[0]]
        if name == "geared":
            return [self.geared["plate"], self.geared["ship"], *self.tops[1:]]
        return [self.docked["grid"], self.docked["docked"], self.docked["top"]]

    def compare(self, label: str, learn: bool = False) -> None:
        """Every client's copies, up to 15 s each: updates need their time. learn: before any flip."""
        for client in self.clients:
            plain = self.plain[self.session(client) == self.owner(self.main["grid"])]
            if learn:
                time.sleep(8)
                values, fields = self.differs(client)
                plain["values"] |= {
                    line.split(":")[0] for line in values if line not in self.gaps
                }
                plain["fields"] |= {f for f in fields if not STACKS.search(f)}
                print(f"  {label}, {NAMES[client]}: {values[:40]}", flush=True)
                items = [*self.gaps.values(), *self.counts]
                self.bench.check(
                    f"{label}: {NAMES[client]} has the items that are there",
                    not items,
                    json.dumps(items),
                )
                continue
            begun, values, fields = time.time(), [], []
            while True:
                values, fields, known = self.left(client)
                if not (values or fields) or time.time() - begun > 15:
                    break
                time.sleep(1)
            self.compared += 1
            print(
                f"  {label}: {NAMES[client]}, {self.total} differences, left {json.dumps(fields)}",
                flush=True,
            )
            self.bench.check(
                f"{label}: {NAMES[client]} sees what is there",
                not values and not fields,
                (
                    json.dumps(
                        {
                            "values": values[:12],
                            "fields": fields[:12],
                            "stacks": self.stacks[:6] if fields else [],
                            "lines": self.raw[:12] if fields else [],
                        }
                    )[:2500]
                    if values or fields
                    else f"after {time.time() - begun:.1f} s"
                    + (f", known: {known}" if known else "")
                ),
            )

    def left(self, client: int) -> tuple[list[str], list[str], list[str]]:
        """What differs now, without what differs before any node change as well: values, fields, and the known ones."""
        near = self.session(client) == self.owner(self.main["grid"])
        plain = self.plain[near]
        values, fields = self.differs(client)
        values = [line for line in values if line.split(":")[0] not in plain["values"]]
        fields = [f for f in fields if f not in plain["fields"]]
        known = [line for line in values if GHOST.match(line)]
        values = [line for line in values if line not in known]
        if not near:
            known += [line for line in [*values, *fields] if GHOST_DOOR.match(line)]
            values = [line for line in values if line not in known]
        if self.built_again:
            known += [f for f in fields if f.startswith(TOOLBAR)]
        fields = [f for f in fields if f not in known]
        return values, fields, known

    def reports(self) -> None:
        """The comparison has to report an amount and a stack that are wrong on purpose, and nothing once they are right
        again."""
        main = self.main["grid"]
        self.node(N1, f"/changes-stacks?grid={main}&what=iron", "POST")
        time.sleep(5)

        def items() -> dict:
            values, fields, _ = self.left(A)
            return {
                "amount": [line for line in values if line in self.gaps],
                "stack": [f for f in fields if STACKS.search(f)],
            }

        seen = {"before": items()}
        for what in ("amount", "stack"):
            path = f"/changes-wrong?grid={main}&client={A}&what={what}&on="
            self.node(N1, path + "true", "POST")
            seen[what] = items()
            self.node(N1, path + "false", "POST")
        seen["after"] = items()
        print("WRONG " + json.dumps(seen), flush=True)
        self.bench.check(
            "the comparison reports a wrong amount and a wrong number of stacks",
            bool(seen["amount"]["amount"] and seen["stack"]["stack"])
            and not any([*seen["before"].values(), *seen["after"].values()]),
            json.dumps(seen),
        )

    # -- the steps

    def each(self, seed: int, hurt: bool = False) -> None:
        """One change of every kind on the units' owner. hurt: with those after which the next start builds the ship
        again, with flip.keepParts too."""
        main, floor = self.main["grid"], self.docked["grid"]
        owner = self.owner(main)
        skip = "" if hurt else REBUILDS
        self.node(
            owner,
            f"/changes-run?grid={main}&mode=each&every=6&seed={seed}&skip={skip}",
            "POST",
        )
        self.step += 1
        self.node(
            owner,
            f"/keep-view-change?grid={floor}&step={self.step}&calm={str(not hurt).lower()}",
            "POST",
        )
        time.sleep(8)
        made = self.node(owner, f"/changes-stop?grid={main}", "POST")
        self.bench.check(
            f"round {seed}: every kind of change was made",
            len(made) == (40 - len(skip.split(",")) * (not hurt)),
            str(made),
        )

    def flip(self, number: int, hurt: bool = False) -> None:
        units = self.units()
        main = units["main"]
        source = self.owner(main)
        target = N2 if source == N1 else N1
        log = self.bench.run_root / f"{target}.log"
        size = log.stat().st_size
        self.node(
            source,
            f"/changes-run?grid={main}&mode=calm&every=10&seed={number}&skip={REBUILDS},{LOOKS}",
            "POST",
        )
        for name, unit in units.items():
            if self.late and number == 1 and name == "docked":
                self.follow(A, target)
                time.sleep(3)
            self.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")
        wait_until(
            lambda: all(self.owner(unit) == target for unit in units.values()),
            90,
            f"the units on {target}",
        )
        self.node(source, f"/changes-stop?grid={main}", "POST")
        self.follow(A, target)
        with log.open("rb") as file:
            file.seek(size)
            text = file.read().decode(errors="replace")
        starts = {}
        for name, unit in units.items():
            found = re.search(
                rf"unit {unit} simulated here .*?in place \(stamp \d+, (\d+) of (\d+) grids.*? (\d+) built again",
                text,
            )
            starts[name] = [int(n) for n in found.groups()] if found else None
        # The target may also have built the whole ghost again before the start, which then has nothing left to build.
        anew = f"grid-add entity={self.main['grid']} " in text
        self.built_again = self.built_again or starts["main"][2] > 0 or anew
        starts["causes"] = re.findall(
            r"grid (\d+) with \d+ blocks is built again from its shadow: ([^\r\n]{0,200})",
            text,
        )
        print(
            f"  flip {number} to {target}: {json.dumps(starts)}"
            + (", main built again before the start" if anew else ""),
            flush=True,
        )
        self.flips.append(starts)
        self.compare(f"flip {number} to {target}")
        self.each(number, hurt)
        self.compare(f"flip {number} to {target}, a change of each kind later")

    def tell_probe(self, what: str, text: str, event: str, client: int = A) -> dict:
        """Has the client's probe do it, and gives its answer: for a block's items the one about this block."""
        probe, asked = Probe(Path(self.path(client))), time.time() * 1000
        ask = Path(f"{self.path(client)}.{what}.new")
        ask.write_text(text)
        ask.rename(ask.with_suffix(""))
        found: list[dict] = []
        wait_until(
            lambda: found.extend(
                row
                for row in probe.events()
                if row["e"] == event
                and row["t"] >= asked - 100
                and row.get("block", 0) in (0, int(text.split()[0] if text else 0))
            )
            or found,
            20,
            f"{NAMES[client]}'s probe answers {what} {text}",
            interval=0.05,
        )
        return found[-1]

    def terminal(self, block: int | None) -> None:
        """A opens the block's inventory, or closes the terminal."""
        if self.is_open == bool(block):
            return
        self.is_open = bool(block)
        self.tell_probe("open", str(block or ""), "terminal")
        # The node has to hear of it.
        time.sleep(0 if block else 1)

    def old_ghosts(self, rounds: int) -> None:
        """A container gets items while the node that A goes to still has a ghost of its grid with the old ones. A leaves
        its grid's node first and the grid follows: A has to show the items once, as they are. B goes the same way and only
        looks on.
        """
        x, y, z = _character(self.bench.apis[A])["position"]
        main, seen = self.main["grid"], {}

        def moved(units, target: str) -> None:
            for unit in units:
                self.bench.cluster.post(
                    f"/registry/units/pin?unit={unit}&node={target}"
                )
            wait_until(
                lambda: all(self.owner(unit) == target for unit in units),
                90,
                f"{len(units)} units on {target}",
            )

        def box(node: str, grid: int, what: str = "", body: int = 0) -> dict:
            return self.node(
                node, f"/changes-stacks?grid={grid}&what={what}&body={body}", "POST"
            )

        def lists(grid: int, node: str, near: str) -> dict:
            """The items on the grid's node, what A's node takes for A's, and what A shows."""
            real = box(node, grid)
            taken = self.node(near, f"/changes-items?grid={grid}&client={A}&ids=true")
            return {
                "node": real["ids"],
                "taken": taken.get(f"{real['at']} items0"),
                **{
                    NAMES[client][0]: self.tell_probe(
                        "box", str(real["block"]), "box", client
                    )["items"]
                    for client in (A, B)
                },
            }

        def right(row: dict) -> bool:
            node = sorted(row["node"].split())
            return all(sorted(row[name].split()) == node for name in "AB")

        def go(target: str) -> None:
            self.follow(A, target)
            self.follow(B, target)

        # What happens to each floor's items on N1, and what is tried after the node change.
        kinds = {
            "opened": "more",
            "taken": "more",
            "changed again": "more",
            "split": "split",
            "split and merged": "split",
            "first items": "more",  # its ghost has none at all
            "nothing": "",
        }
        ships = [*self.units().values(), self.homes[B]]
        if rounds:
            # C stays on N2, which has ghosts only near one of its own.
            moved([self.homes[C]], N2)
            self.follow(C, N2)
            moved(ships, N1)
            go(N1)
            time.sleep(6)
        for number in range(1, rounds + 1):
            # Every other round A and the grids go at once, but not in the last one, whose stacks A takes.
            together, made, rows = number % 2 == 0 and number < rounds, {}, {}
            for place, kind in enumerate(kinds):
                floor = self.node(
                    N1,
                    f"/keep-view-spawn?x={x + 150 + 45 * place}&y={y + 60 * number}&z={z}&name=box-{number}-{place}",
                    "POST",
                )["grid"]
                if kind != "first items":
                    box(N1, floor, "one")
                made[kind] = floor
            floors = list(made.values())
            wait_until(
                lambda: all(self.owner(floor) for floor in floors),
                60,
                "the floors are units",
            )
            moved(floors, N1)
            wait_until(
                lambda: all(
                    (_try(box, N2, floor) or {}).get("items")
                    == ("" if kind == "first items" else "Iron:40")
                    for kind, floor in made.items()
                ),
                60,
                f"{N2} has ghosts of the floors with their iron",
            )
            wait_until(
                lambda: all(right(lists(floor, N1, N1)) for floor in floors),
                60,
                "A sees the floors",
            )
            for kind, what in kinds.items():
                box(N1, made[kind], what)
            time.sleep(6)
            for kind, floor in made.items():
                rows[kind] = {
                    "round": number,
                    "kind": kind,
                    "together": together,
                    "before": lists(floor, N1, N1),
                    "ghost": box(N2, floor)["ids"],
                }
            moved([*ships, *(floors if together else [])], N2)
            go(N2)
            time.sleep(6)
            if not together:
                for kind, floor in made.items():
                    rows[kind]["A changed"] = lists(floor, N1, N2)
                    rows[kind]["ghost then"] = box(N2, floor)["ids"]
                box(N1, made["split and merged"], "merge")
                time.sleep(2)
            moved(floors, N2)
            time.sleep(8)
            for kind, floor in made.items():
                rows[kind]["grid changed"] = lists(floor, N2, N2)
            self.terminal(box(N2, made["opened"])["block"])
            time.sleep(5)
            rows["opened"]["opened"] = lists(made["opened"], N2, N2)
            self.terminal(None)
            box(N2, made["changed again"], "more")
            for kind in ("split", "split and merged", "first items"):
                box(N2, made[kind], "iron")
            time.sleep(4)
            for kind in ("changed again", "split", "split and merged", "first items"):
                rows[kind]["added"] = lists(made[kind], N2, N2)
            for target in (N1, N2):
                moved(
                    [*ships, made["split"], made["split and merged"]],
                    target,
                )
                go(target)
                time.sleep(6)
                for kind in ("split", "split and merged"):
                    rows[kind][f"then on {target}"] = lists(made[kind], target, target)
            if number == rounds:
                for kind in ("taken", "split", "split and merged", "first items"):
                    rows[kind]["taken"] = self.take(kind, made[kind], box, lists)
            for kind, row in rows.items():
                print("GHOST " + json.dumps(row), flush=True)
                self.bench.check(
                    f"old ghost {number}, {'at once, ' if together else ''}{kind}: A and B show the items as they are",
                    all(
                        right(there)
                        for step, there in row.items()
                        if isinstance(there, dict)
                        and "node" in there
                        and step != "A changed"
                    ),
                    json.dumps(row),
                )
                if there := row.get("A changed"):
                    # Their node has the ghost only: they see what that has.
                    old = sorted(row["ghost then"].split())
                    now = sorted(there["node"].split())
                    show = [sorted(there[name].split()) for name in "AB"]
                    known = "" if right(there) else f" known: {GHOST_ITEMS}"
                    self.bench.check(
                        f"old ghost {number}, {kind}: A and B show the items while the grid is a ghost on their node",
                        all(items in (now, old) for items in show),
                        json.dumps(there | {"ghost": row["ghost then"]}) + known,
                    )
                seen[made[kind]] = kind
            if number < rounds:
                moved(ships, N1)
                go(N1)
                time.sleep(3)
        # A new login, on the node that has the grids.
        self.bench.launch_client(A, 24158, dev_plugins=(PROBE,))
        self.bench.attach_api(A)
        self.bench.wait_spawned(A)
        time.sleep(30)
        near = self.session(A)
        for floor, kind in seen.items():
            row = {"kind": kind, "near": near} | lists(floor, N2, near)
            if kind == "opened":
                box(N2, floor, "more")
                time.sleep(4)
                row["added"] = lists(floor, N2, near)
            print("LOGIN " + json.dumps(row), flush=True)
            self.bench.check(
                f"{floor} after a new login: A shows the items as they are",
                right(row) and right(row.get("added", row)),
                json.dumps(row),
            )

    def loads(self, logins: int, moves: int) -> None:
        """A container that gets items while A gets its ship: at a login beside it, and when A goes to the other node, where
        the ship is a ghost with items of another moment. Then the ship follows. A container without changes in the same
        ship has to be right each time."""
        x, y, z = _character(self.bench.apis[A])["position"]
        ship = self.node(
            N1, f"/changes-ship?x={x + 100}&y={y + 150}&z={z}&armor=30000", "POST"
        )["grid"]
        wait_until(lambda: self.owner(ship), 60, "the ship is a unit")
        self.pin(ship, N1)
        boxes: dict = {}

        def feed(on: str, every: int = 1) -> dict:
            path = f"/changes-feed?grid={ship}&on={on}&every={every}"
            return self.node(self.owner(ship), path, "POST")

        def amounts(which: str) -> dict:
            """What is there, what A's node has itself and takes for A's, and what A has."""

            def of(view: dict) -> str | None:
                at = boxes[which] + " "
                return next(
                    (
                        v
                        for k, v in view.items()
                        if k.startswith(at) and k.endswith(" items0")
                    ),
                    None,
                )

            near = self.session(A)
            view = f"/changes-view?grid={ship}"
            return {
                "node": of(self.node(self.owner(ship), view)),
                "A's node": of(self.node(near, view)),
                "taken": of(
                    self.node(near, f"/changes-items?grid={ship}&client={A}")
                    | {"": None}
                ),
                **{
                    NAMES[client][0]: of(
                        self.shown(client, [ship]).get(str(ship)) or {}
                    )
                    for client in self.clients
                },
            }

        def iron(text: str | None) -> float:
            return items_of(text).get("Iron", 0)

        def short(row: dict) -> float:
            return sum(
                abs(iron(row["node"]) - iron(row[NAMES[client][0]]))
                for client in self.clients
            )

        def opened() -> dict:
            self.is_open = False
            self.terminal(boxes["block"])
            time.sleep(5)
            row = amounts("fed")
            self.terminal(None)
            return row

        def still(label: str) -> None:
            row = amounts("still")
            self.bench.check(
                f"{label}: the players have the items of the container without changes",
                all(row[NAMES[client][0]] == row["node"] for client in self.clients),
                json.dumps(row),
            )

        for number in range(1, logins + 1):
            boxes = feed("true")
            self.bench.launch_client(A, 24158, dev_plugins=(PROBE,))
            self.bench.attach_api(A)
            self.bench.wait_spawned(A)
            wait_until(
                lambda: (_try(self.shown, A, [ship]) or {}).get(str(ship)),
                90,
                "A shows the ship",
            )
            time.sleep(5)
            row = {"login": number, "near": self.session(A)}
            row["added"] = feed("false")["added"]
            time.sleep(3)
            row |= {"then": amounts("fed"), "opened": opened()}
            print("LOAD " + json.dumps(row), flush=True)
            still(f"login {number}")
            self.bench.check(
                f"login {number}: A has the items added meanwhile",
                short(row["opened"]) == 0,
                json.dumps(row),
            )
        if not moves:
            return
        home = self.spawn("home", (x + 30, y + 60, z), gravity=True, static=True)[
            "grid"
        ]
        for client in self.clients:
            self.stand(client, home, z=0.5)
        for number in range(1, moves + 1):
            for unit in (ship, home):
                self.pin(unit, N1)
            for client in self.clients:
                self.follow(client, N1)
            time.sleep(4)
            # New stacks, so the round before is over for A as well. About as often as a refinery's steps.
            boxes = feed("true", 20)
            time.sleep(6)
            row = {"move": number, "before": amounts("fed")}
            self.pin(home, N2)
            for client in self.clients:
                self.follow(client, N2)
            time.sleep(6)
            row["A changed"] = amounts("fed")
            still(f"move {number}, A")
            self.pin(ship, N2)
            time.sleep(6)
            row |= {"ship changed": amounts("fed"), "opened": opened()}
            row["short"] = short(row["opened"])
            print("MOVE " + json.dumps(row), flush=True)
            still(f"move {number}, the ship")
            self.bench.check(
                f"move {number}: the players have the items added meanwhile",
                row["short"] == 0,
                json.dumps(row),
            )

    def take(self, kind: str, floor: int, box, lists) -> dict:
        """A stands next to the container and takes every stack it sees, the last one first. Together the container and
        the suit have to hold what they held before."""
        self.stand(A, floor, x=5, z=-5)
        body, node = self.body(A)["Character"], self.owner(floor)
        before = box(node, floor, body=body)
        shown = lists(floor, node, node)["A"].split()
        for index in reversed(range(len(shown))):
            self.tell_probe("box", f"{before['block']} {index}", "box")
            time.sleep(2)
        after = box(node, floor, body=body)
        total = [items_of(f"{row['items']} {row['suit']}") for row in (before, after)]
        self.bench.check(
            f"{kind}: A takes every stack it sees, and there is as much as before",
            total[0] == total[1] and before["items"] != after["items"],
            json.dumps({"shown": shown, "before": before, "after": after}),
        )
        return {
            "shown": shown,
            "box before": before["items"],
            "suit before": before["suit"],
            "box": after["items"],
            "suit": after["suit"],
            "as much": total[0] == total[1],
            "then": lists(floor, node, node),
        }

    def stacks(self, rounds: int) -> None:
        """A container that A has closed while its stacks change: a client gets the items once it opens it. Then A has the
        node's list within 5 s, also when the ship has changed its node in between."""
        from pathlib import Path

        main = self.main["grid"]

        def box(what: str = "") -> dict:
            return self.node(
                self.owner(main), f"/changes-stacks?grid={main}&what={what}", "POST"
            )

        def theirs() -> str | None:
            view = self.shown(A, [main]).get(str(main), {})
            return next(
                (
                    v
                    for k, v in view.items()
                    if k.startswith(at + " ") and k.endswith(" items0")
                ),
                None,
            )

        turn = self.terminal

        def opened() -> tuple[bool, float, str | None]:
            """Whether A has the node's list within 5 s of opening, after how long, and what it has."""
            turn(block)
            begun = time.time()
            while (has := theirs()) != box()["items"] and time.time() - begun < 5:
                time.sleep(0.1)
            return has == box()["items"], round(time.time() - begun, 1), has

        at, block = (box("one")[key] for key in ("at", "block"))
        for number in range(1, rounds + 1):
            for moves in (False, True):
                for what in ("split", "merge"):
                    turn(None)
                    box("one")
                    if what == "merge":
                        box("split")
                    ready = opened()
                    turn(None)
                    before = box()["items"]
                    after = box(what)["items"]
                    time.sleep(3)
                    row = {
                        "round": number,
                        "what": what,
                        "node change": moves,
                        "before": before,
                        "node": after,
                        "ready": ready,
                        "closed": theirs(),
                    }
                    if moves:
                        target = N2 if self.owner(main) == N1 else N1
                        for unit in self.units().values():
                            self.bench.cluster.post(
                                f"/registry/units/pin?unit={unit}&node={target}"
                            )
                        wait_until(
                            lambda: self.owner(main) == target,
                            90,
                            f"the ship on {target}",
                        )
                        self.follow(A, target)
                        time.sleep(5)
                        row |= {
                            "node after": box()["items"],
                            "closed after": theirs(),
                            "taken": self.node(
                                target, f"/changes-items?grid={main}&client={A}"
                            ).get(f"{at} items0"),
                        }
                    good, seconds, has = opened()
                    row |= {"opened": has, "after": seconds}
                    print("STACKS " + json.dumps(row), flush=True)
                    self.bench.check(
                        f"stacks {number}, {what}{' and a node change' if moves else ''}: A opens the container and has "
                        "the node's list",
                        ready[0] and good and before != after,
                        json.dumps(row),
                    )
        turn(None)

    def last(self) -> None:
        owner = self.owner(self.main["grid"])
        self.node(owner, f"/pilot-test-leave?block={self.npc}", "POST")
        self.compare("the NPC has left its seat")
        for grid, off, on, what in (
            (self.geared["ship"], "gear-unlock", "gear-lock", "landing gear"),
            (self.docked["grid"], "disconnect", "connect", "connector"),
        ):
            print(f"  {what}: {self.act(grid, off)}", flush=True)
            self.compare(f"the {what} is open")
            print(f"  {what}: {self.act(grid, on)}", flush=True)
            self.compare(f"the {what} is closed again")
        for name, unit in self.units().items():
            for grid in self.grids_of(name):
                kept = self.node(self.owner(unit), f"/changes-storage?grid={grid}")
                print(f"  storage of {name} {grid}: {json.dumps(kept)}", flush=True)


def scenario(
    bench,
    rounds: int,
    parts: str,
    stacks: int = 0,
    ghosts: int = 0,
    late: bool = False,
    logins: int = 0,
    moves: int = 0,
) -> None:
    rig = Views(bench)
    if logins or moves:
        rig.clients = [A] if logins else [A, B]
    rig.late = late
    bench.start_cluster(nodes=[N1, N2, "wa-1"])
    config = dict(CONFIG)
    if parts:
        config["flip.keepParts"] = parts
    bench.record("config", bench.cluster.handover_config(config))
    for number, client in enumerate(rig.clients):
        bench.launch_client(client, 24158 + number, dev_plugins=(PROBE,))
    for client in rig.clients:
        bench.attach_api(client)
        bench.wait_spawned(client)
        bench.ensure_gameplay_focus(client)
        wait_until(lambda: rig.body(client).get("Character"), 60, "the body's row")
        if rig.session(client) != N1:
            bench.cluster.post(
                f"/registry/character-units/follow?client={client}&source={N2}&target={N1}&unit=0&grant=-1"
            )
            rig.follow(client, N1)
    rig.no_trash()
    if logins or moves:
        rig.loads(logins, moves)
        check_logs(bench)
        return
    rig.build()
    if stacks or ghosts:
        rig.old_ghosts(ghosts)
        rig.stacks(stacks)
        check_logs(bench)
        return
    rig.compare("before any flip", learn=True)
    rig.each(100)
    rig.compare("before any flip, changed", learn=True)
    rig.reports()
    left = {
        "owner's node" if near else "other node": {k: sorted(v) for k, v in one.items()}
        for near, one in rig.plain.items()
    }
    bench.record("left-out", left)
    print(f"  left out: {json.dumps(left)}", flush=True)
    # The last one builds the ships again: blocks came and went before it. The others start in place.
    for number in range(1, 2 * rounds + 2):
        rig.flip(number, hurt=number == 2 * rounds)
    rig.last()
    between = rig.flips[:-1]
    whole = [f for f in between if f["main"] and f["main"][2] == 0]
    bench.check(
        "the ship started in place each time",
        len(whole) == len(between) or parts != "true",
        json.dumps(rig.flips)[:1500],
    )
    check_logs(bench)
    bench.check(
        "what a client's own node shows later than the owner (information)",
        True,
        json.dumps(rig.lagging.most_common(20)),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--rounds", type=int, default=3)
    parser.add_argument(
        "--parts",
        default="true",
        help="flip.keepParts; false: every start builds again; empty: a build without it",
    )
    parser.add_argument(
        "--stacks",
        type=int,
        default=0,
        help="only a closed container whose stacks change, this many rounds",
    )
    parser.add_argument(
        "--ghosts",
        type=int,
        default=0,
        help="only containers whose items change while the next node has an old ghost, this many rounds",
    )
    parser.add_argument(
        "--logins",
        type=int,
        default=0,
        help="only a container that gets items while A logs in, this many times",
    )
    parser.add_argument(
        "--moves",
        type=int,
        default=0,
        help="only a container that gets items while A and then its ship change the node, this many times",
    )
    parser.add_argument(
        "--late",
        action="store_true",
        help="the docked floor's first change comes after A's",
    )
    args = parser.parse_args()

    def run(bench):
        scenario(
            bench,
            args.rounds,
            args.parts,
            args.stacks,
            args.ghosts,
            args.late,
            args.logins,
            args.moves,
        )

    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-changes-view")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-CHANGES-VIEW",
        "SE-3168: the players near a ship that starts in place see what is there",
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
