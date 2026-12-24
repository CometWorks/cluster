"""SE-3050: ships that fly themselves go on exactly where they were when their unit changes nodes.

    python Test/flight_handover_scenario.py [--flights script,dock,...] [--proxies]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Each flight is flown by four equal ships at the same time, 20 km apart:

  stay     never changes nodes: the reference
  again    never changes nodes either: how much two equal flights differ
  inplace  one grid, which the target node starts in place
  rebuilt  with a rotor and its top, which the target node builds again

and the two that move change nodes twice, in mid-flight, node-1 -> node-2 -> node-1. The flights:

  script    a programmable block flies out and back through four points, with thrust overrides, the dampeners off and
            its route, its leg and its mode only in memory: what the crashed miner did on live. A second script on
            it, a display, starts again each time and must not stop it
  dock      the same script flies the approach to the connector of a station with a safe zone, slows down and locks
  patrol    AI Flight and AI Basic, a patrol: one handover on the way out, one on the way back
  circle    the same in a circle, handed over on the third leg and on the way to the first point again
  recorder  AI Flight and an AI Recorder that repeats its path
  detour    a patrol with an asteroid across its second leg, handed over while the AI flies around it: vanilla saves no
            waypoint then, and the loaded ship starts its route again
  mine      the script drills 7 m into an asteroid at 0.5 m/s, backs out and flies home; handed over while it cuts
            and on the way out
  restart   the script flight with memory that can't be carried and the gyro overrides on: handed over once, the script
            starts again in mid-flight and the ship has to stop, with its overrides off and the dampeners on
  timers    a ship at rest with timer blocks: one counts down 25 s, one 3 s again and again, one triggers itself in
            every frame. Handed over twice while they count
  trigger   only the one that triggers itself, started and later stopped while the target already holds the shadow of
            the ship, just before each handover (not for --by rotation)

A flight passes when a ship that moved flew its points in the order of the ship that stayed, never went back, kept
within TOLERANCE of its path and within LATE seconds of its times, and lost no block.

How the unit changes nodes:

  --by flip      granted and flipped by the rig, twice (the default)
  --by rotation  node-1 is recycled 8 s into the flights. Nobody is near, so it unloads the ships; each is loaded on
                 the spare at once, and the time between is not counted. The ships that stay are
                 on node-2 from the start
  --by contact   only the dock flight: the station is pinned to node-2 and the Gateway's contact course grants the ship
                 to its node

A move to another region is the same with node-2 in the far region and its delay (flights: ``SE3050_FLIGHTS``):

    CLUSTER_MR_REGIONS=1 .venv/bin/python multiregion/rig.py --bed netns --delay on P2-FLIGHT-REGION

--proxies turns on the script scheduler, counter and proxies of the Performance plugin, as live runs it.
--off turns the carried state and the brake off (flip.scriptMemory, flip.autopilotState, flip.brakeRestarted): the red
arm.

More than BATCH flights run one batch after another, each in a cluster of its own.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import CONFIG, N1, N2, row
from scenarios_ai import _post_json

SPACING = 20_000.0
# m off the path of the ship that stayed. An AI Flight block turns the ship while it thrusts, and two flights with no
# node change differ by some meters after a turn; the script flies them within centimeters.
TOLERANCE = {"script": 2.0, "dock": 2.0, "mine": 2.0, "restart": 2.0, "detour": 40.0}
AI_TOLERANCE = 12.0
LATE = 4.0  # s, at each point
BATCH = 5  # flights in one cluster: with ten, 40 ships, the target acks a T too late and ships keep their node
TIMER_LATE = 1.5  # s: the timers stand still while the unit is stopped
HOP = 60.0  # m between two samples: a ship at 20 m/s covers this in 3 s without a node simulating it
PROXIES = """<?xml version="1.0" encoding="utf-8"?>
<PerformanceConfig>
  <FixScriptCounter>true</FixScriptCounter>
  <FixScriptScheduler>true</FixScriptScheduler>
  <FixScriptProxies>true</FixScriptProxies>
</PerformanceConfig>
"""
WATCHERS = [N1, N2]  # and the spare in a rotation
ARMS = ("stay", "again", "inplace", "rebuilt")

# Flies through the legs of its argument, "name,speed,x,y,z|...", and then parks with the dampeners on. A point
# named "dock" is flown to slowly, and the connector locks there. Nothing of the flight goes to Storage.
SCRIPT = """
enum Mode { Idle, Fly, Dock, Done }
class Leg { public Vector3D To; public double Speed; public string Name; }
Mode mode = Mode.Idle; readonly List<Leg> legs = new List<Leg>(); int at; int ticks; double empty = -1; Vector3D? cutFrom; readonly List<IMyShipDrill> drills = new List<IMyShipDrill>();
IMyRemoteControl rc; IMyShipConnector dock; readonly List<IMyThrust> thrusters = new List<IMyThrust>();
readonly Dictionary<Base6Directions.Direction, List<IMyThrust>> sides =
  new Dictionary<Base6Directions.Direction, List<IMyThrust>>();
public Program() {
  rc = GridTerminalSystem.GetBlockWithName("rc") as IMyRemoteControl;
  dock = GridTerminalSystem.GetBlockWithName("dock") as IMyShipConnector;
  GridTerminalSystem.GetBlocksOfType(thrusters, t => t.CubeGrid == Me.CubeGrid);
  foreach (var t in thrusters) {
    var push = Base6Directions.GetOppositeDirection(t.Orientation.Forward);
    if (!sides.ContainsKey(push)) sides[push] = new List<IMyThrust>();
    sides[push].Add(t);
  }
  GridTerminalSystem.GetBlocksOfType(drills);
  Me.CustomData = "idle";
}
void Push(Vector3D want) {
  foreach (var side in sides) {
    double part = Vector3D.Dot(want, Me.CubeGrid.WorldMatrix.GetDirectionVector(side.Key));
    double max = side.Value.Sum(t => t.MaxEffectiveThrust);
    foreach (var t in side.Value) t.ThrustOverridePercentage = part <= 0 ? 0.000001f : (float)Math.Min(1, part / max);
  }
}
public void Main(string argument, UpdateType source) {
  if (argument != "") {
    foreach (var part in argument.Split('|')) {
      var f = part.Split(',');
      legs.Add(new Leg { Name = f[0], Speed = double.Parse(f[1]),
        To = new Vector3D(double.Parse(f[2]), double.Parse(f[3]), double.Parse(f[4])) });
    }
    mode = Mode.Fly; at = 0; rc.DampenersOverride = false; Runtime.UpdateFrequency = UpdateFrequency.Update1;
  }
  ticks++;
  Echo(mode + " " + at + "/" + legs.Count + " ticks " + ticks);
  if (mode == Mode.Idle || mode == Mode.Done) return;
  var leg = legs[at];
  Vector3D off = leg.To - Me.CubeGrid.GetPosition();
  double far = off.Length();
  Vector3D speed = rc.GetShipVelocities().LinearVelocity;
  Vector3D want = far < 0.01 ? Vector3D.Zero : off / far * Math.Min(leg.Speed, far * 0.4 + 0.2);
  Push((want - speed) * rc.CalculateShipMass().PhysicalMass * 3);
  Me.CustomData = leg.Name;
  if (leg.Name == "mine") {
    foreach (var d in drills) d.Enabled = true;
    double load = drills.Sum(d => (double)d.GetInventory().CurrentMass);
    if (empty < 0) empty = load;
    if (cutFrom == null && load - empty > 500) { cutFrom = Me.CubeGrid.GetPosition(); leg.Speed = 0.5; }
    if (cutFrom != null) Me.CustomData = "cut";
    if (far > 1.5 && (cutFrom == null || Vector3D.Distance(cutFrom.Value, Me.CubeGrid.GetPosition()) < 7)) return;
    foreach (var d in drills) d.Enabled = false;
  } else if (leg.Name == "dock") {
    mode = Mode.Dock;
    if (dock.Status == MyShipConnectorStatus.Connectable) dock.Connect();
    if (dock.Status != MyShipConnectorStatus.Connected) return;
  } else if (far > 1.5) return;
  if (++at < legs.Count) return;
  mode = Mode.Done; Me.CustomData = "done";
  foreach (var t in thrusters) t.ThrustOverridePercentage = 0;
  rc.DampenersOverride = true;
}
"""

# Points relative to the ship's start. Each flight: what is flown, and the two aims in whose middle it changes nodes.
SQUARE = [(0, 0, -200), (150, 0, -200), (150, 100, 0)]
FLIGHTS = {
    "script": {
        "kind": "script",
        "legs": [
            ("out1", 20, *SQUARE[0]),
            ("out2", 20, *SQUARE[1]),
            ("out3", 20, *SQUARE[2]),
            ("back", 20, 0, 0, 0),
        ],
        "flips": ("out1", "out3"),
        "end": "done",
    },
    "dock": {
        "kind": "script",
        "legs": [
            ("near", 15, 40, 0, -200),
            ("line", 8, 40, 0, -280),
            ("dock", 1.5, 40, 0, -300),
        ],
        "flips": ("near", "dock"),
        "end": "done",
        "station": True,
    },
    "patrol": {
        "kind": "patrol",
        "route": SQUARE,
        "flips": ("wp3", "wp2"),
        "aims": 6,
    },
    "circle": {
        "kind": "circle",
        "route": SQUARE,
        "flips": ("wp3", "wp1"),
        "aims": 6,
    },
    "recorder": {
        "kind": "recorder",
        "route": SQUARE,
        "flips": ("Waypoint 2", "Waypoint 3"),
        "aims": 6,
    },
    "detour": {
        "kind": "patrol",
        "route": [(0, 0, -60), (0, 0, -400), (200, 0, -400)],
        "rock": (0, 0, -220),
        "flips": ("detour", "wp3"),
        "aims": 4,
    },
    "mine": {
        "kind": "script",
        "legs": [
            ("near", 15, 0, 0, -60),
            ("mine", 1.5, 0, 0, -140),
            ("out", 5, 0, 0, -50),
            ("home", 15, 0, 0, 0),
        ],
        "flips": ("cut", "out"),
        "end": "done",
        "rock": (0, 0, -150),
    },
}
FLIGHTS["script"]["display"] = True
FLIGHTS["restart"] = FLIGHTS["script"] | {"flips": ("out1",), "restart": True}
FLIGHTS["timers"] = {
    "kind": "timers",
    "timers": ("once", "loop", "tick"),
    "flips": ("6", "14"),
}
FLIGHTS["trigger"] = FLIGHTS["timers"] | {
    "timers": ("",),
    "switches": {"6": "go tick", "14": "stop tick"},
}
MOVING = ("inplace", "rebuilt")
TIMER_SECONDS = 40
# The counts are in the custom data, so they don't depend on the script's memory.
TIMER_SCRIPT = """
public void Main(string argument, UpdateType source)
{
    if (argument.StartsWith("go "))
    {
        if (Me.CustomData == "") Me.CustomData = "0 0 0";
        foreach (var name in argument.Substring(3).Split(' '))
        {
            if (name == "") continue;
            var timer = (IMyTimerBlock)GridTerminalSystem.GetBlockWithName(name);
            if (name == "tick") timer.Trigger(); else timer.StartCountdown();
        }
        return;
    }
    if (argument == "stop tick")
    {
        ((IMyTimerBlock)GridTerminalSystem.GetBlockWithName("tick")).StopCountdown();
        return;
    }
    var counts = Me.CustomData.Split(' ').Select(int.Parse).ToArray();
    counts[Array.IndexOf(new[] { "once", "loop", "tick" }, argument)]++;
    Me.CustomData = string.Join(" ", counts);
}
"""
# The script memory codec carries no ILookup.
RESTART_SCRIPT = SCRIPT.replace(
    "int ticks;",
    'int ticks; ILookup<int, string> odd = new[] { "a" }.ToLookup(n => 1);',
).replace(
    "mode = Mode.Fly;",
    "mode = Mode.Fly; var gyros = new List<IMyGyro>(); GridTerminalSystem.GetBlocksOfType(gyros);"
    " foreach (var g in gyros) g.GyroOverride = true;",
)
STOP_SECONDS = 20
# A script that flies nothing and always starts again: it must not stop the ship that the other script flies.
DISPLAY_SCRIPT = """
ILookup<int, string> odd = new[] { "a" }.ToLookup(n => 1);
int runs;
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update100; }
public void Main() { Echo("" + runs++); }
"""
FLIGHT_SECONDS = 150


def post(bench, name: str, path: str, body) -> dict:
    status, answer = _post_json(bench, name, path, body)
    if status != 200:
        raise RuntimeError(f"{path} on {name}: {status} {answer}")
    return answer


class Ship:
    """One ship of a flight and everything both nodes saw of it."""

    def __init__(self, bench, flight: str, arm: str, index: int):
        self.bench, self.flight, self.arm = bench, flight, arm
        self.spec = FLIGHTS[flight]
        self.name = f"{flight} {arm}"
        self.stops = bool(self.spec.get("restart"))  # its script restarts when it moves
        self.start = (index * SPACING, 0.0, 0.0)
        self.samples: list[tuple] = []
        self.read = dict.fromkeys(WATCHERS, 0)
        self.flips: list[dict] = []
        self.owner = N1
        if self.spec.get("station"):
            # Its connector takes the ship's, which is one cube to the right of the ship's origin and six ahead.
            end = self.spec["legs"][-1][2:]
            at = self.world((end[0] + 2.5, end[1], end[2] - 17.6))
            station = post(
                bench, N1, "/flight-test-station", {"at": at, "safeZone": True}
            )
            self.zone = bench.cluster.node(
                N1, f"/block-test-safezone-on?block={station['safezone']}", "POST"
            )
            self.station = station["grid"]
        if self.spec.get("rock"):
            x, y, z = self.world(self.spec["rock"])
            path = f"/voxel-test-spawn-asteroid?x={x}&y={y}&z={z}&radius=60&seed=7"
            self.rock = bench.cluster.node("wa-1", path, "POST")
        self.grid = post(
            bench,
            N1,
            "/flight-test-spawn",
            {
                "kind": self.spec["kind"],
                "at": self.start,
                "route": [self.world(p) for p in self.spec.get("route", [])],
                "program": self.program(),
                "display": (
                    DISPLAY_SCRIPT
                    if self.spec.get("display") and not self.stops
                    else ""
                ),
                "rotor": arm == "rebuilt",
                "drill": self.flight == "mine",
            },
        )["grid"]
        for name in WATCHERS:
            bench.cluster.node(name, f"/flight-test-watch?grid={self.grid}", "POST")

    def program(self) -> str:
        if "timers" in self.spec:
            return TIMER_SCRIPT
        return RESTART_SCRIPT if self.stops else SCRIPT

    def world(self, point) -> list[float]:
        return [a + b for a, b in zip(self.start, point)]

    def unit(self, grid: int) -> None:
        path = f"/registry/units/create?unit={grid}&node={N1}"
        try:
            self.bench.cluster.post(path)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - the unit pass may have been first
            if "already has an owner row" not in str(exception):
                raise
        wait_until(
            lambda: row(self.bench, grid)["Owner"]["Node"] == N1,
            30,
            f"{self.name}: a unit of node-1",
        )
        if self.arm == "rebuilt" and grid == self.grid:
            # The unit pass that adds the rotor's top gives a grant back.
            path = f"/lifecycle-test-state?ids={grid}"
            wait_until(
                lambda: len(
                    self.bench.cluster.node(N1, path)["entities"][0]["unitGrids"]
                )
                == 2,
                30,
                f"{self.name}: the unit holds the rotor's top",
            )

    def go(self) -> None:
        argument = "|".join(
            ",".join(str(v) for v in (leg[0], leg[1], *self.world(leg[2:])))
            for leg in self.spec.get("legs", [])
        )
        if "timers" in self.spec:
            argument = "go " + " ".join(self.spec["timers"])
        url = f"/flight-test-start?grid={self.grid}"
        post(self.bench, self.owner, url, argument)

    def poll(self) -> None:
        for name in WATCHERS:
            path = f"/flight-test-track?grid={self.grid}&from={self.read[name]}"
            try:
                answer = self.bench.cluster.node(name, path, timeout=5)
            except (
                Exception
            ):  # noqa: BLE001 - a recycled node is gone, its successor knows no track
                continue
            self.read[name] = answer["count"]
            self.info = answer["info"] or getattr(self, "info", None)
            self.samples += [
                (
                    s[0],
                    *(s[i + 1] - self.start[i] for i in range(3)),
                    s[4],
                    s[5],
                    s[6],
                    name,
                    s[7],
                )
                for s in answer["samples"]
            ]
        self.samples.sort(key=lambda s: s[0])

    def fired(self, timer: str) -> list[int]:
        """When each run of the timer was first seen, in ms since the timers were started."""
        index = ("once", "loop", "tick").index(timer)
        times, began = [], None
        for sample in self.samples:
            if not sample[5]:
                continue
            began = began or sample[0]
            count = int(sample[5].split()[index])
            times += [sample[0] - began] * (count - len(times))
        return times

    def ran(self) -> float:
        """Seconds since the timers were started."""
        began = next((s[0] for s in self.samples if s[5]), None)
        return (self.samples[-1][0] - began) / 1000 if began else 0

    def legs(self) -> list[tuple[str, int]]:
        """The aims in the order they were flown to, with the time each began. A detour belongs to the leg it leads to:
        after a turn the AI can name the next waypoint for one sample only, or not at all, before it flies its detour.
        """
        result = []
        if "timers" in self.spec:
            return result
        turned = None
        for sample in self.samples:
            aim = sample[5]
            if aim == "detour":
                turned = turned or sample[0]
            elif aim and aim != "idle":
                if not result or result[-1][0] != aim:
                    result.append((aim, turned or sample[0]))
                turned = None
        return result

    def moved(self) -> int | None:
        """When the unit was first seen on another node."""
        return next(
            (b[0] for a, b in zip(self.samples, self.samples[1:]) if a[7] != b[7]), None
        )

    def over(self) -> bool:
        if "timers" in self.spec:
            return self.ran() > TIMER_SECONDS
        if self.stops and self.arm in MOVING:
            moved = self.moved()
            return bool(moved) and self.samples[-1][0] > moved + STOP_SECONDS * 1000
        legs = self.legs()
        if "end" in self.spec:
            return bool(legs) and legs[-1][0] == self.spec["end"]
        return len(legs) > self.spec["aims"]

    def grant(self) -> tuple[str, int]:
        target = N2 if self.owner == N1 else N1
        path = f"/registry/units/grant?unit={self.grid}&target={target}"
        grant = self.bench.cluster.post(path)["grant"]
        time.sleep(2)  # the shadow and one delta
        return target, grant

    def flip(self, granted: tuple[str, int] | None = None) -> None:
        source = self.owner
        target, grant = granted or self.grant()
        self.bench.cluster.node(source, f"/unit-flip?unit={self.grid}", "POST")
        wait_until(
            lambda: row(self.bench, self.grid)["Owner"]["Node"] == target,
            30,
            f"{self.name}: {target} owns the unit",
        )
        self.owner = target
        self.flips.append({"grant": grant, "to": target, "at": int(time.time() * 1000)})

    def offline(self) -> bool:
        return bool(row(self.bench, self.grid).get("Offline"))

    def load(self, node: str) -> None:
        """Nobody is near, so the retiring node unloaded the unit. A player who comes by would have it loaded."""
        path = f"/registry/units/load?unit={self.grid}&node={node}"
        try:
            self.bench.cluster.post(path)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - asked again until the spare serves
            print(f"{self.name}: load on {node}: {exception}", flush=True)

    def away(self, until: int) -> int:
        """The milliseconds before a time that the unit spent unloaded in a rotation."""
        return sum(
            b[0] - a[0]
            for a, b in zip(self.samples, self.samples[1:])
            if a[7] != b[7] and b[0] <= until
        )

    def aim(self) -> tuple[str, float]:
        """What it flies to now, and for how many seconds."""
        if "timers" in self.spec:
            past = [at for at in self.spec["flips"] if self.ran() >= int(at)]
            return (past[-1], self.ran() - int(past[-1])) if past else ("", 0)
        last = self.samples[-1]
        since = next(
            (s for s in reversed(self.samples) if s[5] != last[5]), self.samples[0]
        )
        return last[5], (last[0] - since[0]) / 1000

    def fly(self, by: str) -> None:
        """Follows the flight to its end and has the unit change nodes 2 s into each of the flip legs."""
        waiting = (
            list(self.spec["flips"]) if by == "flip" and self.arm in MOVING else []
        )
        granted = None
        started = time.monotonic()
        switches = dict(self.spec.get("switches", {}))
        while time.monotonic() < started + FLIGHT_SECONDS:
            self.poll()
            if self.over():
                break
            aim, seconds = self.aim()
            if aim in switches:
                if aim in waiting:
                    granted = self.grant()
                    time.sleep(2)  # the target has the shadow
                url = f"/flight-test-start?grid={self.grid}"
                post(self.bench, self.owner, url, switches.pop(aim))
                if granted:
                    time.sleep(1)
            if by == "rotation" and self.arm in MOVING and self.offline():
                self.load("node-3")
            if waiting and waiting[0] == "detour" and not granted:
                granted = self.grant()  # a detour can be shorter than the grant takes
            if waiting and aim == waiting[0] and seconds > (0.3 if granted else 2):
                waiting.pop(0)
                self.flip(granted)
                granted = None
            time.sleep(0.2 if granted else 0.5)
        time.sleep(3)
        self.poll()
        if by != "flip":
            nodes = [s[7] for s in self.samples]
            self.flips = [
                {"to": b, "at": s[0]}
                for a, b, s in zip(nodes, nodes[1:], self.samples[1:])
                if a != b
            ]


def off_path(point, path) -> float:
    """The distance of a point to a track."""
    best = math.inf
    for a, b in zip(path, path[1:]):
        ab = [q - p for p, q in zip(a, b)]
        length = sum(c * c for c in ab)
        t = (
            0.0
            if length == 0
            else sum((x - p) * c for x, p, c in zip(point, a, ab)) / length
        )
        t = min(1.0, max(0.0, t))
        best = min(best, math.dist(point, [p + t * c for p, c in zip(a, ab)]))
    return best


def judge(bench, stay: Ship, ship: Ship, by: str) -> None:
    def check(label, ok, detail) -> None:
        bench.check(f"{ship.name}: {label}", bool(ok), str(detail))

    if ship.stops and ship.arm in MOVING:
        check("changed nodes once in flight", len(ship.flips) == 1, ship.flips)
        moved = ship.moved()
        if not moved:
            return
        before = [s for s in ship.samples if s[0] < moved][-1]
        after = [s for s in ship.samples if s[0] >= moved]
        end = after[-1]
        rest = [s for s in after if s[0] > end[0] - 5000]
        check("flew with overrides on before", before[4] > 5, (before[4], before[8]))
        check("its script started again", end[5] == "idle", end[5])
        check("overrides off and dampeners on", end[8] == "0/0/on", end[8])
        drift = math.dist(rest[0][1:4], end[1:4])
        check("stands still", end[4] < 0.1 and drift < 0.5, f"{end[4]:.2f} m/s")
        way = math.dist(before[1:4], end[1:4])
        check("stopped within 100 m", way < 100, f"{way:.1f} m")
        return
    if "timers" in ship.spec:
        if ship.arm in MOVING:
            times = 2 if by == "flip" else 1
            check(f"changed nodes {times} x", len(ship.flips) == times, ship.flips)
        began = next((s[0] for s in ship.samples if s[5]), 0)
        gap = ship.away if by == "rotation" else lambda _: 0
        if "switches" in ship.spec:
            runs = ship.fired("tick")
            between = sum(11_000 < at < 13_000 for at in runs)
            check("started, it runs in every frame", 108 < between < 132, between)
            after = sum(at > ship.ran() * 1000 - 15_000 for at in runs)
            check("stopped, it stays stopped", after == 0, after)
            return
        for timer in ship.spec["timers"]:
            if timer == "tick":
                last = [
                    sum(at > one.ran() * 1000 - 5000 for at in one.fired(timer))
                    for one in (stay, ship)
                ]
                check("tick still runs in every frame", last[1] > 0.9 * last[0], last)
                check("tick runs once a frame", last[1] < 1.1 * last[0], last)
                continue
            until = (TIMER_SECONDS - 4) * 1000
            want = [at for at in stay.fired(timer) if at < until]
            got = [at - gap(began + at) for at in ship.fired(timer)][: len(want)]
            late = [round((b - a) / 1000, 1) for a, b in zip(want, got)]
            check(
                f"{timer} went on counting",
                want and len(got) == len(want) and max(map(abs, late)) <= TIMER_LATE,
                late,
            )
        return
    count = len(stay.legs()) if "end" in ship.spec else ship.spec["aims"]
    want, got = stay.legs()[:count], ship.legs()[:count]
    if ship.arm in MOVING:
        times = 2 if by == "flip" else 1
        check(
            f"changed nodes {times} x in flight", len(ship.flips) == times, ship.flips
        )
    order = [name for name, _ in got] == [name for name, _ in want]
    check(
        "flew its points in the same order",
        order,
        f"{[n for n, _ in got]} instead of {[n for n, _ in want]}",
    )
    if not want or not got:
        return
    gap = ship.away if by == "rotation" else lambda _: 0
    late = [
        round((b[1] - gap(b[1]) - got[0][1] - a[1] + want[0][1]) / 1000, 1)
        for a, b in zip(want, got)
    ]
    check(f"on time within {LATE} s", order and max(map(abs, late)) <= LATE, late)
    until = got[-1][1]
    path = [s[1:4] for s in stay.samples[::3]] + [stay.samples[-1][1:4]]
    flown = [s for s in ship.samples if s[0] <= until]
    off = max(off_path(s[1:4], path) for s in flown[::3])
    near = TOLERANCE.get(ship.flight, AI_TOLERANCE)
    check(f"kept within {near} m of the path", off <= near, f"{off:.2f} m")
    hop = max((math.dist(a[1:4], b[1:4]) for a, b in zip(flown, flown[1:])), default=0)
    check(f"no jump over {HOP:.0f} m", hop <= HOP, f"{hop:.1f} m")
    if ship.spec.get("display"):
        # The script switches them off once, when it starts to fly: only a brake switches them on.
        legs = {name for name, _ in got if name != "done"}
        braked = [s[0] for s in flown if s[5] in legs and s[8].endswith("/on")]
        check("its dampeners stayed off in flight", not braked, len(braked))
    blocks = [s[6] for s in ship.samples]
    check("lost no block", min(blocks) == blocks[0], f"{blocks[0]} -> {min(blocks)}")


def with_proxies(bench) -> None:
    prepare = bench.cluster.prepare

    def prepared(*args, **kwargs):
        prepare(*args, **kwargs)
        for process in (N1, N2):
            folder = bench.run_root / f"{process}-data"
            folder.mkdir(parents=True, exist_ok=True)
            (folder / "Performance.cfg").write_text(PROXIES, encoding="utf-8")

    bench.cluster.prepare = prepared


def run(bench, flights: list[str], by: str, proxies: bool, off: bool = False) -> None:
    if proxies:
        with_proxies(bench)
    bench.start_cluster()
    config = dict(CONFIG)
    if off:
        config |= dict.fromkeys(
            ("flip.scriptMemory", "flip.autopilotState", "flip.brakeRestarted"), "false"
        )
    bench.record("config", bench.cluster.handover_config(config))
    ships = [
        Ship(bench, flight, arm, 1 + i * len(ARMS) + j)
        for i, flight in enumerate(flights)
        for j, arm in enumerate(ARMS)
    ]
    for ship in ships:
        ship.unit(ship.grid)
    if by == "rotation":
        for ship in ships:
            if ship.arm not in MOVING:
                ship.flip()
                ship.flips.clear()
    if (
        by != "flip"
    ):  # a drain and a contact course are placement's, which would undo the flips above
        placement = config | {
            "unit.placement": "true",
            "unit.spread": "false",
            "unit.idleSeconds": "3600",
            "offline.compensate": "false",  # its profiling holds an unload back for a minute
        }
        bench.record("placement", bench.cluster.handover_config(placement))
    if by == "contact":
        for ship in ships:
            ship.unit(ship.station)
            home = N2 if ship.arm in MOVING else N1
            bench.cluster.post(f"/registry/units/pin?unit={ship.station}&node={home}")
        for ship in ships:
            if ship.arm in MOVING:
                wait_until(
                    lambda: row(bench, ship.station)["Owner"]["Node"] == N2,
                    60,
                    f"{ship.name}: the station is on node-2",
                )
    time.sleep(5)
    for ship in ships:
        ship.go()
    with ThreadPoolExecutor(len(ships)) as pool:
        jobs = [(ship, pool.submit(ship.fly, by)) for ship in ships]
        if by == "rotation":
            time.sleep(8)
            stopped = bench.cluster.nodes_stop("recycle", N1, reason="SE-3050")
            bench.record("recycle", stopped)
            while not all(job.done() for _, job in jobs):
                try:
                    bench.cluster.actualize_step()
                except (
                    Exception
                ) as exception:  # noqa: BLE001 - a step can meet the node as it ends
                    print(f"actualize: {exception}", flush=True)
                time.sleep(1)
    for ship, job in jobs:
        error = job.exception()
        bench.record(
            ship.name.replace(" ", "-"),
            {
                "grid": ship.grid,
                "legs": ship.legs(),
                "flips": ship.flips,
                "info": getattr(ship, "info", None),
                "samples": ship.samples,
            },
        )
        bench.check(
            f"{ship.name}: flew to the end",
            error is None and ship.over(),
            str(error or ship.legs()),
        )
    for i in range(0, len(ships), len(ARMS)):
        for ship in ships[i + 1 : i + len(ARMS)]:
            judge(bench, ships[i], ship, by)


def p2_flight_region(bench) -> None:
    """The flights on the multi-region rig: node-1 and node-2 are in two regions, so each change is a region move."""
    names = os.environ.get("SE3050_FLIGHTS", "script,patrol,recorder").split(",")
    off = os.environ.get("SE3050_OFF") == "1"
    run(bench, names, "flip", proxies=False, off=off)


p2_flight_region.regular_nodes = 2

SCENARIOS_FLIGHT = {
    "P2-FLIGHT-REGION": (
        p2_flight_region,
        "SE-3050: ships that fly themselves across a move to another region",
        "2",
    ),
}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--flights", default=",".join(FLIGHTS))
    parser.add_argument("--by", default="flip", choices=("flip", "rotation", "contact"))
    parser.add_argument("--proxies", action="store_true")
    parser.add_argument("--off", action="store_true")
    args = parser.parse_args()
    flights = [name for name in args.flights.split(",") if name]
    unknown = [name for name in flights if name not in FLIGHTS]
    if unknown:
        parser.error(f"unknown flights {unknown}")
    if args.by == "contact":
        flights = ["dock"]
    results = bench_module.HOST.results / datetime.now(timezone.utc).strftime(
        "%Y%m%d-%H%M%SZ-flight"
    )
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, batch, args.by, args.proxies, args.off)

    scenario.regular_nodes = 2
    if args.by == "rotation":
        scenario.node_control = True
        scenario.spare_nodes = 1
        WATCHERS.append("node-3")
    outcomes = []
    for start in range(0, len(flights), BATCH):
        batch = flights[start : start + BATCH]
        outcomes.append(
            bench_module.run_scenario(
                scenario,
                "P2-FLIGHT-HANDOVER",
                f"SE-3050: ships that fly themselves across a node change ({', '.join(batch)})",
                "2",
                results,
                directory=f"P2-FLIGHT-HANDOVER-{start // BATCH + 1}",
            )
        )
    passed = all(outcome.passed for outcome in outcomes)
    checks = [item for outcome in outcomes for item in outcome.checks]
    errors = [outcome.error for outcome in outcomes if outcome.error]
    print(json.dumps({"passed": passed, "errors": errors, "results": str(results)}))
    print(f"{sum(c.passed for c in checks)}/{len(checks)} checks passed")
    for item in checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if passed else "FAIL")
    return 0 if passed else 1


if __name__ == "__main__":
    sys.exit(main())
