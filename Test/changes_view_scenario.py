"""SE-3168: the players near a ship that starts in place on another node keep seeing what is there.

    python Test/changes_view_scenario.py [--rounds 3]   (Test/'s virtualenv, host.env done)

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
import re
import sys
import time
from collections import Counter
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import check_logs
from keep_view_scenario import A, B, C, CONFIG, N1, N2, PROBE, Rig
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
}

# The view has these with a tolerance, or nobody sees them: where a pilot gets out, a timer's frames, the id a server gives
# the next item, how a body's stats are computed, an empty storage of
# custom data (the view has the text), a production queue, items and the charge
# (the view has them), a timer's and a landing gear's frame flags.
POSE = re.compile(
    r"CubeGrid/(PositionAndOrientation|LinearVelocity|AngularVelocity)\b"
    r"|.*ComponentContainer/Components(: N != N child elements|/ComponentData#MyModStorageComponent: absent .*)$"
    r"|.*CubeBlock/ComponentContainer: absent on the source side, present on the target side$"
    r"|.*(PilotRelativeWorld|PilotJetpackEnabled|MyTimerComponent|FramesFromLastTrigger|NextItemId|ScriptNames.*|AutoenableJetpackDelay|Queue|CurrentStoredPower|Inventories/.*Items.*|TimerEnabled|FirstLockAttempt)\b"
)


# Where the piston's and rotors' tops are for a client that has the ship as a ghost, or had until the start (SE-3185).
GHOST = re.compile(
    r"(MyExtendedPistonBase|MyMotorStator) (extended|angle|top off): |grid [xyz]: geared "
)
# SE-3184: a bystander's copy of a toolbar isn't renewed when the target builds the grid again.
TOOLBAR = "CubeGrid/CubeBlocks/CubeBlock/Toolbar/Slots/Slot: present on "


# Where a pilot last looked, and the speed, which the place's tolerance needs.
UNSEEN = re.compile(r" sync m_camera|^grid speed$")


def same(key: str, a: str | None, b: str | None, speed: float = 0) -> bool:
    if a == b:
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
REBUILDS = "Raze,Grind,Damage,AddBlock,AddLight,Bar,Paint,Group,Door,CustomData"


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

    def shown(self, client: int) -> dict[str, dict]:
        """What the client shows of every grid, by the grid's id."""
        from pathlib import Path

        path = self.path(client)
        answer = Path(path + ".view.json")
        answer.unlink(missing_ok=True)
        ask = Path(path + ".view.new")
        ask.write_text(" ".join(str(grid) for grid in self.grids()))
        ask.rename(path + ".view")
        wait_until(answer.exists, 20, f"{NAMES[client]} answers", interval=0.05)
        return json.loads(answer.read_text())

    def differs(self, client: int) -> tuple[list[str], list[str]]:
        """(values, fields): "grid key: client / owner / own node", and the builders' differing fields."""
        there = self.shown(client)
        near = self.session(client)
        values, fields = [], []
        self.raw: list[str] = []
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
                speed = float(ours.get("grid speed", 0))
                for key in {*theirs, *ours}:
                    mine = theirs.get(key)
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
                for key, items in self.node(
                    near, f"/changes-items?grid={grid}&client={client}"
                ).items():
                    place, field = key.split(" ")
                    shows = next(
                        (
                            v
                            for k, v in theirs.items()
                            if k.startswith(place + " ") and k.endswith(" " + field)
                        ),
                        None,
                    )
                    if items_of(shows) != items_of(items):
                        values.append(
                            f"opened {kind(key)}: {name} {key}: shows {shows!r}, {near} takes {items!r}"
                        )
                values = [v for v in values if not re.match(r"\S+ items\d: ", v)]
                file = f"{self.path(client)}.{grid}.xml"
                found = self.node(near, f"/changes-compare?grid={grid}&file={file}")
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
                plain["values"] |= {line.split(":")[0] for line in values}
                plain["fields"] |= set(fields)
                print(f"  {label}, {NAMES[client]}: {values[:40]}", flush=True)
                continue
            begun, values, fields = time.time(), [], []
            while True:
                values, fields = self.differs(client)
                values = [
                    line for line in values if line.split(":")[0] not in plain["values"]
                ]
                fields = [f for f in fields if f not in plain["fields"]]
                known = [line for line in values if GHOST.match(line)]
                values = [line for line in values if line not in known]
                if self.built_again:
                    known += [f for f in fields if f.startswith(TOOLBAR)]
                    fields = [f for f in fields if f not in known]
                if not (values or fields) or time.time() - begun > 15:
                    break
                time.sleep(1)
            self.compared += 1
            self.bench.check(
                f"{label}: {NAMES[client]} sees what is there",
                not values and not fields,
                (
                    json.dumps(
                        {
                            "values": values[:12],
                            "fields": fields[:12],
                            "lines": self.raw[:12] if fields else [],
                        }
                    )[:2500]
                    if values or fields
                    else f"after {time.time() - begun:.1f} s"
                    + (f", known: {known}" if known else "")
                ),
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
            len(made) == (27 - len(skip.split(",")) * (not hurt)),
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
            f"/changes-run?grid={main}&mode=calm&every=10&seed={number}&skip={REBUILDS}",
            "POST",
        )
        for unit in units.values():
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
        self.built_again = self.built_again or starts["main"][2] > 0
        starts["causes"] = re.findall(
            r"grid (\d+) with \d+ blocks is built again from its shadow: ([^\r\n]{0,200})",
            text,
        )
        print(f"  flip {number} to {target}: {json.dumps(starts)}", flush=True)
        self.flips.append(starts)
        self.compare(f"flip {number} to {target}")
        self.each(number, hurt)
        self.compare(f"flip {number} to {target}, a change of each kind later")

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


def scenario(bench, rounds: int, parts: str) -> None:
    rig = Views(bench)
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
    rig.build()
    rig.compare("before any flip", learn=True)
    rig.each(100)
    rig.compare("before any flip, changed", learn=True)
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
    args = parser.parse_args()

    def run(bench):
        scenario(bench, args.rounds, args.parts)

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
