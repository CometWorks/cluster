"""SE-2943: units resting on each other end up on one node, lock or no lock, so a ship never falls through its pad.

    python Test/unit_rest_pair_scenario.py [--cases online,offline,falling,rover,subgrid]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth planet world (PLANET_WORLD_ARCHIVE), no client, unit.placement
on. Each rest case builds, above the surface in gravity, a static one-block pad and a dynamic one-block ship that
falls 0.1 m onto it. With unit.lifecycle paused, the rig creates separate units for the pad and ship.
The ship rests on the pad with no lock.

  online    both on node-2; the pad is pinned to node-2 and the ship to node-1, so the ship flips to node-1 and rests
            there over the pad's ghost (unit.keepAsleep keeps it asleep). Then unit.lifecycle resumes and
            the ship is unpinned: placement grants it to the pad's node (the static pad keeps), and node-2's unit pass
            merges the two into one unit.
  offline   both on node-1, unloaded idle (each row keeps its Box, GridBoxes, AtRest and Static). Then unit.lifecycle
            resumes and only the ship is pinned to node-2. Its load brings the pad along, onto node-2, in the same
            pass and before it, and node-2 merges the two.

  falling   a ship in free fall flips to node-1. It must keep falling at its incoming speed or faster.
  rover     SE-3033: a rover (the game's Scrap_Car prefab, with a reactor) stands on the ground, then drives at up to
            10 m/s, flips from node-1 to node-2 on the way and drives on. The node that doesn't simulate it has its
            ghost, and the ghost's movement is sent at high priority only while the speed changes, not for the gravity.
  subgrid   the same for a ship that hovers on its thrusters with a rotor and a bar of armor on it. In the end its
            dampeners go off and it falls: now its ghosts are sent at high priority.

Both rest cases check that the two end up one unit on one node and that the ship's height above the pad stays at about
2.5 m (one block) at every sample, from the split to the merge: the ship never falls through the pad.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
import time
import urllib.parse
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from scenarios_planet import _earthlike, planet_template
from unit_lifecycle_scenario import node, result, rows

N1, N2 = "node-1", "node-2"
CASES = ["online", "offline", "falling", "rover", "subgrid"]
CONFIG = {
    "offline.enabled": "false",
    "offline.observeSeconds": "5",
    "unit.lifecycle": "false",
    "unit.lifecycleMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "unit.spread": "false",
    "unit.idleSeconds": "3600",
}
BLOCK = 2.5
# How far the ship's height above the pad may stray from one block.
HEIGHT_TOLERANCE = 0.3
ABOVE_SURFACE = 60.0


def unit_row(bench, unit: int) -> dict | None:
    return rows(bench).get(unit)


def pin(bench, unit: int, target: str = "") -> None:
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")


def position(bench, grid: int, name: str) -> list[float] | None:
    try:
        entry = node(bench, name, f"/lifecycle-test-state?ids={grid}", timeout=15)[
            "entities"
        ][0]
    except Exception:  # noqa: BLE001 - a read during a flip that fails is "not now"
        return None
    return entry["position"] if entry["exists"] else None


def owner_of_grid(bench, grid: int) -> str | None:
    """The node simulating the grid: the owner of the unit that holds it."""
    for name in (N1, N2):
        try:
            entry = node(bench, name, f"/lifecycle-test-state?ids={grid}", timeout=15)[
                "entities"
            ][0]
        except Exception:  # noqa: BLE001
            continue
        row = unit_row(bench, entry["unit"]) if entry["unit"] else None
        if row and not row["Offline"] and row["Owner"]["Node"] == name:
            return name
    return None


class Case:
    def __init__(self, bench, name: str, index: int, center: list[float], site):
        self.bench = bench
        self.name = name
        x, y, z = site
        # Keep new grids beyond the 3 km automatic handover range of previous cases.
        shift = 4000.0 * index
        at = (x + shift, y, z)
        up = [a - c for a, c in zip(at, center)]
        length = math.sqrt(sum(v * v for v in up))
        self.up = [v / length for v in up]
        self.pad_at = [a + u * ABOVE_SURFACE for a, u in zip(at, self.up)]
        self.ship_at = [p + u * (BLOCK + 0.1) for p, u in zip(self.pad_at, self.up)]
        self.heights: list[float] = []

    def check(self, label: str, ok: bool, detail: str = "") -> bool:
        self.bench.check(f"{self.name}: {label}", ok, detail)
        return ok

    def record(self, label: str, data) -> None:
        self.bench.record(f"{self.name}-{label}", data)

    def build(self, name: str, at: list[float], static: bool) -> int:
        x, y, z = at
        token = node(
            self.bench,
            name,
            f"/lifecycle-test-build?x={x}&y={y}&z={z}&static={str(static).lower()}",
            "POST",
        )["token"]
        (grid,) = result_on(self.bench, name, token)
        self.bench.cluster.post(f"/registry/units/create?unit={grid}&node={name}")
        return grid

    def height(self, pad: int, ship: int) -> float | None:
        """The ship's height above the pad along the local up, each read on the node simulating it."""
        pad_node, ship_node = owner_of_grid(self.bench, pad), owner_of_grid(
            self.bench, ship
        )
        if not pad_node or not ship_node:
            return None
        a, b = position(self.bench, pad, pad_node), position(
            self.bench, ship, ship_node
        )
        if not a or not b:
            return None
        h = sum((s - p) * u for s, p, u in zip(b, a, self.up))
        self.heights.append(h)
        return h

    def merged(self, pad: int, ship: int) -> str | None:
        """The node that simulates the pad and the ship in one unit, or None."""
        for name in (N1, N2):
            try:
                entries = node(
                    self.bench,
                    name,
                    f"/lifecycle-test-state?ids={pad},{ship}",
                    timeout=15,
                )["entities"]
            except Exception:  # noqa: BLE001
                continue
            p, s = entries
            row = unit_row(self.bench, p["unit"]) if p["unit"] else None
            if (
                p["exists"]
                and s["exists"]
                and p["unit"]
                and p["unit"] == s["unit"]
                and row
                and row["Owner"]["Node"] == name
            ):
                return name
        return None

    def watch_until_merged(self, pad: int, ship: int, timeout: float) -> str | None:
        """Samples the ship's height every half second until the two are one unit on one node."""
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            self.height(pad, ship)
            where = self.merged(pad, ship)
            if where:
                return where
            time.sleep(0.5)
        return None

    def check_heights(self) -> None:
        worst = max((abs(h - BLOCK) for h in self.heights), default=math.inf)
        self.record("heights", self.heights)
        self.check(
            f"the ship stays one block above the pad at every sample ({len(self.heights)} samples)",
            worst <= HEIGHT_TOLERANCE,
            f"worst {worst:.2f} m off {BLOCK} m; lowest {min(self.heights, default=math.nan):.2f} m",
        )

    def settle(self, name: str) -> tuple[int, int]:
        """The pad and the ship built on node `name`, two units of that node, the ship at rest on the pad."""
        pad = self.build(name, self.pad_at, True)
        ship = self.build(name, self.ship_at, False)
        wait_until(
            lambda: all(
                (r := unit_row(self.bench, g)) and r["Owner"]["Node"] == name
                for g in (pad, ship)
            )
            or None,
            60,
            f"{self.name}: the pad and the ship are units of {name}",
        )
        last = [None]

        def resting():
            h = self.height(pad, ship)
            done = (
                h is not None
                and last[0] is not None
                and abs(h - last[0]) < 0.01
                and abs(h - BLOCK) <= HEIGHT_TOLERANCE
            )
            last[0] = h
            return done or None

        wait_until(resting, 60, f"{self.name}: the ship rests on the pad")
        self.check(
            "the pad and the ship are two units resting on each other",
            pad != ship and self.merged(pad, ship) is None,
        )
        return pad, ship


def result_on(bench, name: str, token: str, timeout: float = 30) -> list[int]:
    if name == N1:
        return result(bench, token, timeout)
    grids = wait_until(
        lambda: (r := node(bench, name, f"/lifecycle-test-result?token={token}"))[
            "done"
        ]
        and r["grids"],
        timeout,
        f"the grids of {token} on {name}",
    )
    return [g for g in grids if g]


# ---------------------------------------------------------------------------- cases


def case_online(bench, case: Case) -> None:
    pad, ship = case.settle(N2)
    pin(bench, pad, N2)
    pin(bench, ship, N1)
    try:
        wait_until(
            lambda: (r := unit_row(bench, ship))
            and r["Owner"]["Node"] == N1
            and r["Grant"] is None
            or None,
            120,
            "online: the ship flips to node-1",
        )
        for _ in range(10):
            case.height(pad, ship)
            time.sleep(0.5)
        height = case.height(pad, ship)
        case.check(
            "the ship rests on node-1 over the pad of node-2",
            owner_of_grid(bench, pad) == N2
            and owner_of_grid(bench, ship) == N1
            and height is not None
            and abs(height - BLOCK) <= HEIGHT_TOLERANCE,
            f"height {height} m",
        )
        bench.cluster.handover_config({"unit.lifecycle": "true"})
        pin(bench, ship)
        where = case.watch_until_merged(pad, ship, 120)
        case.check(
            "placement brings the ship to the pad's node and the two become one unit",
            where == N2,
            json.dumps(
                {
                    "where": where,
                    "pad": unit_row(bench, pad),
                    "ship": unit_row(bench, ship),
                }
            )[:600],
        )
        for _ in range(10):
            case.height(pad, ship)
            time.sleep(0.5)
        case.check_heights()
    finally:
        pin(bench, pad)
        pin(bench, ship)
        bench.cluster.handover_config({"unit.lifecycle": "false"})


def case_offline(bench, case: Case) -> None:
    pad, ship = case.settle(N1)
    # Keep support under the ship until it parks. Unloading the pad first wakes the ship.
    pin(bench, pad, N1)
    try:
        bench.cluster.handover_config({"unit.idleSeconds": "5"})
        wait_until(
            lambda: (r := unit_row(bench, ship)) and r["Offline"] or None,
            30,
            "offline: the ship unloads idle",
        )
        pin(bench, pad)
        parked = wait_until(
            lambda: all((r := unit_row(bench, g)) and r["Offline"] for g in (pad, ship))
            and {g: unit_row(bench, g) for g in (pad, ship)}
            or None,
            120,
            "offline: both unload idle",
        )
        case.record("parked", parked)
        case.check(
            "each offline row keeps its box and grid box, at rest, the pad static",
            all(
                len(parked[g].get("Box") or []) == 6
                and len(parked[g].get("GridBoxes") or []) == 1
                and parked[g].get("AtRest")
                for g in (pad, ship)
            )
            and parked[pad].get("Static")
            and not parked[ship].get("Static"),
            json.dumps(
                {
                    g: {
                        k: parked[g].get(k)
                        for k in ("Box", "GridBoxes", "AtRest", "Static")
                    }
                    for g in (pad, ship)
                }
            ),
        )
        bench.cluster.handover_config(
            {"unit.idleSeconds": "3600", "unit.lifecycle": "true"}
        )
        pin(bench, ship, N2)
        wait_until(
            lambda: all(
                (r := unit_row(bench, g)) is None
                or not r["Offline"]
                and r["Owner"]["Node"] == N2
                for g in (pad, ship)
            )
            or None,
            120,
            "offline: the ship loads on node-2",
        )
        case.check(
            "the pad, not pinned, loads with the ship on node-2",
            (r := unit_row(bench, pad)) is None or r["Owner"]["Node"] == N2,
            json.dumps(unit_row(bench, pad))[:300],
        )
        where = case.watch_until_merged(pad, ship, 120)
        case.check("node-2 merges the two into one unit", where == N2, str(where))
        for _ in range(10):
            case.height(pad, ship)
            time.sleep(0.5)
        case.check_heights()
    finally:
        pin(bench, pad)
        pin(bench, ship)
        bench.cluster.handover_config(
            {"unit.idleSeconds": "3600", "unit.lifecycle": "false"}
        )


def case_falling(bench, case: Case) -> None:
    # SpawnDynamicGrid needs a static grid as the builder, even when run alone.
    case.build(N2, case.pad_at, True)
    at = [p + 2000 * u for p, u in zip(case.ship_at, case.up)]
    ship = case.build(N2, at, False)

    def speed(name):
        return node(bench, name, f"/lifecycle-test-state?ids={ship}")["entities"][0][
            "speed"
        ]

    wait_until(lambda: speed(N2) > 5, 15, "the ship is falling", interval=0.1)
    before = speed(N2)
    pin(bench, ship, N1)
    try:
        wait_until(
            lambda: owner_of_grid(bench, ship) == N1,
            30,
            "the falling ship flips to node-1",
            interval=0.1,
        )
        time.sleep(0.5)
        after = speed(N1)
        case.check(
            "a moving ship keeps falling across a flip",
            after >= before,
            f"{before:.2f} -> {after:.2f} m/s",
        )
    finally:
        pin(bench, ship)


# ---------------------------------------------------------------------------- SE-3033: gravity is no acceleration

XSI = "http://www.w3.org/2001/XMLSchema-instance"
ROVER_PREFAB = "Content/Data/Prefabs/Scenarios/Scrap/Scrap_Car.sbc"
SPEED = 10.0
# The share of samples at high priority a steady drive may have: the ground is not even.
STEADY_SHARE = 0.25


def place(grid, at, forward, up) -> None:
    pose = grid.find("PositionAndOrientation")
    if pose is None:
        pose = ET.SubElement(grid, "PositionAndOrientation")
    pose.clear()
    for tag, vector in (("Position", at), ("Forward", forward), ("Up", up)):
        ET.SubElement(pose, tag, dict(zip("xyz", map(str, vector))))


def rover_file(bench) -> str:
    """The prefab level and heading for -z, its wheels straight, and a reactor for its small empty battery."""
    tree = ET.parse(bench_module.HOST.server / ROVER_PREFAB)
    body, *wheels = tree.getroot().findall(".//CubeGrids/CubeGrid")
    place(body, (0, 0, 0), (0, 0, -1), (0, 1, 0))
    tops = {
        wheel.findtext("CubeBlocks/MyObjectBuilder_CubeBlock/EntityId"): wheel
        for wheel in wheels
    }
    kind = f"{{{XSI}}}type"
    for block in body.findall("CubeBlocks/*"):
        if block.get(kind) == "MyObjectBuilder_BatteryBlock":
            block.set(kind, "MyObjectBuilder_Reactor")
            block.find("SubtypeName").text = "SmallBlockSmallGenerator"
            for child in list(block)[3:]:
                block.remove(child)
        elif block.get(kind) == "MyObjectBuilder_MotorSuspension":
            side = 1 if block.find("BlockOrientation").get("Up") == "Right" else -1
            z = int(block.find("Min").get("z")) * 0.5
            y = int(block.find("Min").get("y")) * 0.5
            place(
                tops[block.findtext("TopBlockId")],
                (side * 1.4, y - 0.1, z),
                (0, 0, -1),
                (side, 0, 0),
            )
    path = bench.run_root / "rover.sbc"
    tree.write(path, encoding="utf-8", xml_declaration=True)
    return str(path)


def hover_file(bench) -> str:
    """A bar of armor with a reactor, a gyro, lift thrusters and a rotor, and a second bar on the rotor. It has no
    thruster to the sides, so its dampeners hold its height and leave its speed."""

    def block(kind: str, subtype: str, at, extra: str = "") -> str:
        x, y, z = at
        return (
            f'<MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_{kind}"><SubtypeName>{subtype}</SubtypeName>'
            f'<Min x="{x}" y="{y}" z="{z}" />{extra}</MyObjectBuilder_CubeBlock>'
        )

    def bar(y: int) -> str:
        return "".join(
            block("CubeBlock", "LargeBlockArmorBlock", (x, y, 0)) for x in range(-2, 3)
        )

    def grid(at_y: float, blocks: str) -> str:
        return (
            f"<CubeGrid><EntityId>{3033100 + int(at_y)}</EntityId><PersistentFlags>CastShadows InScene</PersistentFlags><PositionAndOrientation>"
            f'<Position x="0" y="{at_y}" z="0" /><Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" />'
            f"</PositionAndOrientation><GridSizeEnum>Large</GridSizeEnum><CubeBlocks>{blocks}</CubeBlocks>"
            "<DisplayName>hover</DisplayName><DampenersEnabled>true</DampenersEnabled></CubeGrid>"
        )

    down = '<BlockOrientation Forward="Down" Up="Forward" />'
    ship = (
        bar(0)
        + block("Reactor", "LargeBlockSmallGenerator", (-1, -1, 0))
        + block("Gyro", "LargeBlockGyro", (1, -1, 0))
        + "".join(
            block("Thrust", "LargeBlockSmallAtmosphericThrust", (x, -3, 0), down)
            for x in (-2, 2)
        )
        + block(
            "MotorStator",
            "LargeStator",
            (0, 1, 0),
            "<EntityId>3033001</EntityId><TopBlockId>3033002</TopBlockId>",
        )
    )
    head = block(
        "MotorRotor", "LargeRotor", (0, 0, 0), "<EntityId>3033002</EntityId>"
    ) + bar(1)
    path = bench.run_root / "hover.sbc"
    path.write_text(
        f'<?xml version="1.0"?><Definitions xmlns:xsi="{XSI}"><Prefabs><Prefab xsi:type="MyObjectBuilder_PrefabDefinition">'
        '<Id Type="MyObjectBuilder_PrefabDefinition" Subtype="Hover" /><CubeGrids>'
        + grid(0, ship)
        + grid(2.5 * 1.17, head)
        + "</CubeGrids></Prefab></Prefabs></Definitions>"
    )
    return str(path)


class Mover:
    """A unit of several grids on node-1 whose movement the other node shows as ghosts."""

    def __init__(self, case: Case, path: str, at: list[float]):
        self.case, self.bench = case, case.bench
        x, y, z = at
        self.grids = node(
            self.bench,
            N1,
            f"/blueprint-test-spawn?path={urllib.parse.quote(path)}&x={x}&y={y}&z={z}",
            "POST",
        )["grids"]
        self.main = self.grids[0]
        time.sleep(3)
        self.bench.cluster.post(f"/registry/units/create?unit={self.main}&node={N1}")
        wait_until(
            lambda: len(self.state(N1)["unitGrids"]) == len(self.grids) or None,
            60,
            f"{case.name}: the unit has its {len(self.grids)} grids",
        )
        pin(self.bench, self.main, N1)
        self.watch(N2, N1)

    def state(self, name: str, grid: int = 0) -> dict:
        return node(self.bench, name, f"/lifecycle-test-state?ids={grid or self.main}")[
            "entities"
        ][0]

    def watch(self, viewer: str, source: str) -> None:
        for grid in self.grids:
            node(
                self.bench,
                viewer,
                f"/ghost-watch?source={source}&grid={grid}&detail=full&keepIds=true",
                "POST",
            )

    def sample(self, label: str, viewer: str, source: str, seconds: float) -> dict:
        """What the viewer's ghosts of the big grids (over 10 m) say about 5 times a second."""
        ghosts: dict[int, list] = {}
        speeds = []
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            started = time.monotonic()
            for row in node(self.bench, viewer, "/ghosts")["ghosts"]:
                if row["grid"] in self.grids:
                    ghosts.setdefault(self.grids.index(row["grid"]), []).append(row)
            speeds.append(self.state(source)["speed"])
            time.sleep(max(0.0, 0.2 - (time.monotonic() - started)))
        result = {
            "viewer": viewer,
            "speed": [
                round(v, 1)
                for v in (min(speeds), sum(speeds) / len(speeds), max(speeds))
            ],
            "samples": len(speeds),
            "high": {
                index: round(sum(r["highPriority"] for r in rows) / len(rows), 3)
                for index, rows in sorted(ghosts.items())
            },
            "moving": {
                index: round(sum(r["moving"] for r in rows) / len(rows), 3)
                for index, rows in sorted(ghosts.items())
            },
        }
        print(f"SAMPLE {self.case.name} {label} {json.dumps(result)}", flush=True)
        self.case.record(label, {**result, "speeds": speeds})
        return result

    def take_over(self) -> None:
        pin(self.bench, self.main, N2)
        wait_until(
            lambda: owner_of_grid(self.bench, self.main) == N2 or None,
            60,
            f"{self.case.name}: node-2 takes the unit over",
            interval=0.2,
        )
        self.watch(N1, N2)

    def check_steady(self, label: str, result: dict, big: list[int]) -> None:
        self.case.check(
            f"{label}: it moves, and so do its ghosts",
            result["speed"][1] > SPEED / 2
            and all(result["moving"].get(g, 0) > 0.9 for g in big),
            json.dumps(result),
        )
        self.case.check(
            f"{label}: gravity does not send the ghosts at high priority",
            all(result["high"].get(g, 1) <= STEADY_SHARE for g in big),
            json.dumps(result),
        )


def ground(case: Case) -> list[float]:
    """The planet's surface under the case's place."""
    storage, center, _ = _earthlike(case.bench)
    dx, dy, dz = (a - c for a, c in zip(case.pad_at, center))
    return node(
        case.bench,
        N1,
        f"/voxel-fence-test-site?storage={storage}&depth=0&size=4&dx={dx}&dy={dy}&dz={dz}",
    )["surface"]


def case_rover(bench, case: Case) -> None:
    at = [s + u for s, u in zip(ground(case), case.up)]
    rover = Mover(case, rover_file(bench), at)
    node(bench, N1, f"/rover-test-drive?grid={rover.main}&propulsion=0", "POST")
    time.sleep(8)
    standing = rover.sample("standing", N2, N1, 8)
    case.check(
        "standing: no high priority",
        standing["high"].get(0, 1) <= STEADY_SHARE and standing["speed"][1] < 1,
        json.dumps(standing),
    )
    drive = node(
        bench,
        N1,
        f"/rover-test-drive?grid={rover.main}&propulsion=0.5&speed={SPEED}",
        "POST",
    )
    case.record("drive", drive)
    time.sleep(8)  # up to speed, and past ghost.replaceBoostFrames of the start
    rover.check_steady("driving", rover.sample("driving", N2, N1, 15), [0])
    rover.take_over()
    time.sleep(4)
    rover.check_steady(
        "driving after the takeover", rover.sample("driving-after", N1, N2, 15), [0]
    )


def case_subgrid(bench, case: Case) -> None:
    ship = Mover(
        case, hover_file(bench), [s + 1500 * u for s, u in zip(ground(case), case.up)]
    )
    # Small steps on both grids: a jerk through the rotor would tilt the ship.
    for step in range(1, 21):
        for grid in ship.grids:
            node(
                bench,
                N1,
                f"/fast-test-velocity?entity={grid}&vx=0&vy=0&vz={-SPEED * step / 20}",
                "POST",
            )
    time.sleep(8)
    ship.check_steady("flying", ship.sample("flying", N2, N1, 15), [0, 1])
    ship.take_over()
    time.sleep(4)
    ship.check_steady(
        "flying after the takeover", ship.sample("flying-after", N1, N2, 15), [0, 1]
    )
    # A tilted ship is at the world's top speed by now, and a fall would not change its speed.
    for grid in ship.grids:
        node(bench, N2, f"/fast-test-velocity?entity={grid}&vx=0&vy=0&vz=0", "POST")
    node(bench, N2, f"/fast-test-dampeners?grid={ship.main}&enabled=false", "POST")
    time.sleep(0.5)
    falling = ship.sample("falling", N1, N2, 4)
    # The fall gains about 6 m/s a second and counts from 5 on, so the bar on its rotor drops out for some records.
    case.check(
        "falling: the ghosts are sent at high priority",
        falling["speed"][2] > falling["speed"][0] + 20
        and falling["high"].get(0, 0) >= 0.9
        and falling["high"].get(1, 0) > STEADY_SHARE,
        json.dumps(falling),
    )


def run(bench, selected: list[str]) -> None:
    planet_template(bench)
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    storage, center, _ = _earthlike(bench)
    site = node(
        bench,
        N1,
        f"/voxel-fence-test-site?storage={storage}&depth=0&size=4&dx=0&dy=1&dz=0",
    )
    bench.record("site", site)
    for index, name in enumerate(selected):
        print(f"--- case {name}", flush=True)
        case = Case(bench, name, index, center, site["spawn"])
        try:
            globals()["case_" + name](bench, case)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
    bench.record("registry-units", bench.cluster.get("/registry/units"))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-rest-pair")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-REST-PAIR",
        "SE-2943: units resting on each other end up on one node",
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
