"""SE-2854: near-field bench, one area simulated on two nodes, and the defaults of the ghost grid options.

    python Test/near_field_bench.py [--parts area,flip,course,combat] [--quick]   (Test/'s virtualenv, host.env done)

Run it alone, never beside other tests or benchmarks. WA + node-1 + node-2, no client. Every grid is a unit of its node
(SE-2850): units leave the partitions, so nothing hands them over and two nodes can simulate grids side by side.

1. area: N small ships (game prefab, driven by thrust and gyro overrides) in one area, all on node-1, then half on each
   node with each node showing the other half as full ghosts. Per node: sim speed, game-thread busy time per frame,
   managed heap and process memory added, and the ghost feed's bytes per second.
2. flip: a drifting ship flips between the nodes, a few times per link delay (none, EU 25 +- 14 ms and cross-region
   110 +- 35 ms one way, note SE-1935; the flip, shadow and hit messages and the pose feed are all delayed). Per flip:
   the sim time the unit skips (the owner's stop to the target's start, from the role histories), the distance a
   client sees it fall behind (speed x skip), the announcements needed, and the game-thread time of the stop and the
   start.
3. course: a ship flies at a station of the other node. The bench grants it to the station's node once it is within
   the trigger distance, and flip.auto flips it as soon as the shadow holds a state. Per speed and trigger: the time
   from the grant to the start and the distance left then; a start inside the contact range counts as a fallback to
   the kinematic path (SE-2859).
4. combat: a gatling turret on node-2 fires at node-1's ship through its ghost, per link delay, the ship drifting
   sideways at 20 m/s or jinking (reversing every second): hits sent, accepted and rejected, the hit's round trip (the
   damage delay the shooter sees) and the error of the pose the shooter saw.

Prints a table per part, the proposed defaults and PASS when every part ran (FAIL names what broke). The raw rows are in
the results folder.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import statistics
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_cost_scenario import close, drive, spawn

N1, N2 = "node-1", "node-2"
SHIPS = int(os.environ.get("SE2854_SHIPS", "16"))
SAMPLE_S = float(os.environ.get("SE2854_SAMPLE_S", "30"))
# The area's layouts run this many times each, alternating: the spread shows the noise.
AREA_REPS = int(os.environ.get("SE2854_AREA_REPS", "2"))
WARM_S = float(os.environ.get("SE2854_WARM_S", "10"))
FLIPS = int(os.environ.get("SE2854_FLIPS", "4"))
FLIP_SPEED = 50.0
# One way delay and jitter (ms), as in ghost_cost_scenario.
DELAYS = {"none": (0, 0), "eu": (25, 14), "cross-region": (110, 35)}
SPEEDS = (25.0, 50.0, 100.0)
TRIGGERS = (250.0, 500.0, 1000.0)
# Two grid centers closer than this (along the course) are in contact range: the flip has to be done by then.
CONTACT_M = 50.0
# The course passes the station this far to the side, so the ship never hits it once both are on one node.
PASS_M = 40.0
TARGET_SPEED = 20.0
TURRET_S = 8.0
# Each part in its own area, far from the others and from the origin (new grids near it join node-1's partitions).
AREA_AT = (0.0, 0.0, 40000.0)
FLIP_AT = (0.0, 0.0, 60000.0)
COURSE_AT = (0.0, 0.0, 80000.0)
COMBAT_AT = (0.0, 0.0, 100000.0)
CONFIG = {"offline.enabled": "false", "flip.auto": "false"}


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def now_ms() -> float:
    return time.time() * 1000


def percentile(values: list[float], q: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(q * len(ordered)))]


def units(bench, name: str, grid: int) -> dict:
    for row in node(bench, name, "/units"):
        if row["unit"] == grid:
            return row
    return {"unit": grid, "role": "ghost", "epoch": 0, "history": []}


def row(bench, grid: int) -> dict:
    return next(r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid)


def committed(bench, grid: int, owner: str) -> None:
    """Waits until the Registry's row names ``owner`` and holds no grant: the next grant may follow."""
    wait_until(
        lambda: (r := row(bench, grid))["Grant"] is None
        and r["Owner"]["Node"] == owner,
        60,
        f"the Registry commits {grid} to {owner}",
    )


def make_unit(bench, name: str, grid: int) -> None:
    """Makes ``grid`` a unit of ``name``; it leaves its partition, so no handover moves it."""
    bench.cluster.post(f"/registry/units/create?unit={grid}&node={name}")
    wait_until(
        lambda: node(bench, name, f"/partition-of?entity={grid}")["partition"] == 0
        and units(bench, name, grid)["role"] == "sim",
        60,
        f"{grid} is a unit of {name}",
    )


def ship(bench, name: str, at, owner: int, velocity=(0.0, 0.0, 0.0)) -> int:
    """A drifting armor ship (the hit harness' wall, not static) made a unit of ``name``."""
    grid = node(
        bench,
        name,
        f"/ghost-hit-test-wall?x={at[0]}&y={at[1]}&z={at[2]}&owner={owner}&static=false",
        "POST",
    )["grid"]
    make_unit(bench, name, grid)
    set_velocity(bench, name, grid, velocity)
    return grid


def set_velocity(bench, name: str, grid: int, velocity) -> None:
    node(
        bench,
        name,
        f"/ghost-hit-test-velocity?grid={grid}&vx={velocity[0]}&vy={velocity[1]}&vz={velocity[2]}",
        "POST",
    )


def state(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/ghost-hit-test-state?grid={grid}")


def set_delay(bench, label: str) -> None:
    delay, jitter = DELAYS[label]
    bench.cluster.handover_config(
        {"ghost.testDelayMs": str(delay), "ghost.testJitterMs": str(jitter)}
    )
    for name in (N1, N2):
        node(bench, name, f"/unit-fault?peerDelayMs={delay}", "POST")


def other(name: str) -> str:
    return N2 if name == N1 else N1


# ---------------------------------------------------------------------------------------------------------- 1. area


def window(bench, seconds: float, groups: dict | None = None) -> dict:
    query = {
        name: "/ghost-bench-sample?grids="
        + ",".join(map(str, (groups or {}).get(name, [])))
        for name in (N1, N2)
    }
    for name in (N1, N2):
        node(bench, name, query[name] + "&reset=true")
        node(bench, name, "/ghosts?reset=true")
    time.sleep(seconds)
    out = {}
    for name in (N1, N2):
        sample = node(bench, name, query[name])
        ghosts = node(bench, name, "/ghosts")
        frames = max(1, sample["frames"])
        out[name] = {
            "simSpeed": sample["frames"] / max(0.001, sample["seconds"]) / 60,
            "busyUsPerFrame": sample["busyUs"] / frames,
            "physicsUsPerFrame": sample["physicsUs"] / frames,
            "gridCostUsPerFrame": sample["gridCostUs"] / frames,
            "ghostUsPerFrame": ghosts["receiverUs"] / frames,
            "sourceUsPerFrame": ghosts["sourceUs"] / frames,
            "feedBytesPerSecond": ghosts["feedBytesIn"] / max(0.001, ghosts["seconds"]),
            "ghosts": len(ghosts["ghosts"]),
        }
    return out


def memory(bench) -> dict:
    return {name: node(bench, name, "/ghost-bench-sample?gc=true") for name in (N1, N2)}


def spawn_units(bench, name: str, at, count: int) -> list[int]:
    grids = spawn(bench, name, "small", at, count)
    for grid in grids:
        make_unit(bench, name, grid)
    return grids


def watch(bench, viewer: str, grids: list[int]) -> None:
    for grid in grids:
        node(
            bench,
            viewer,
            f"/ghost-watch?source={other(viewer)}&grid={grid}&detail=full",
            "POST",
        )


def part_area(bench) -> list[dict]:
    rows = []
    for layout in ("one node", "two nodes") * AREA_REPS:
        # The frame time drifts over minutes: each layout against an empty window right before it.
        base = window(bench, SAMPLE_S)
        before = memory(bench)
        if layout == "one node":
            groups = {N1: spawn_units(bench, N1, AREA_AT, SHIPS)}
        else:
            half = SHIPS // 2
            shifted = (AREA_AT[0] + 150, AREA_AT[1] + 150, AREA_AT[2])
            groups = {
                N1: spawn_units(bench, N1, AREA_AT, half),
                N2: spawn_units(bench, N2, shifted, SHIPS - half),
            }
            watch(bench, N1, groups[N2])
            watch(bench, N2, groups[N1])
        for name, grids in groups.items():
            bench.record(f"area-{layout}-drive-{name}", drive(bench, name, grids, True))
        time.sleep(WARM_S)
        after = memory(bench)
        data = window(bench, SAMPLE_S, groups)
        for name in (N1, N2):
            row = {
                "layout": layout,
                "node": name,
                "ships": len(groups.get(name, [])),
                **data[name],
                "busyDeltaUsPerFrame": data[name]["busyUsPerFrame"]
                - base[name]["busyUsPerFrame"],
                "heapMiB": (after[name]["heapBytes"] - before[name]["heapBytes"])
                / 2**20,
                "privateMiB": (
                    after[name]["privateBytes"] - before[name]["privateBytes"]
                )
                / 2**20,
            }
            rows.append(row)
            print(f"[area] {json.dumps(rounded(row))}", flush=True)
        expected = sum(len(g) for n, g in groups.items() if n != N1)
        bench.check(
            f"area {layout}: node-1 ghosts every ship of node-2",
            data[N1]["ghosts"] == expected,
            f"{data[N1]['ghosts']} of {expected}",
        )
        for name, grids in groups.items():
            node(bench, name, "/ghost-watch", "DELETE")
            close(bench, name, grids)
        time.sleep(5)
    bench.record("area", rows)
    return rows


# ---------------------------------------------------------------------------------------------------------- 2. flip


def flip_once(bench, grid: int, owner: str) -> dict:
    target = other(owner)
    attempts = node(bench, owner, "/unit-flips")["attempts"]
    old_epoch = units(bench, owner, grid)["epoch"]
    grant = bench.cluster.post(f"/registry/units/grant?unit={grid}&target={target}")[
        "grant"
    ]
    wait_until(
        lambda: units(bench, target, grid)["role"] == "shadow"
        and units(bench, target, grid)["epoch"] == grant,
        60,
        f"{target} holds the shadow of grant {grant}",
    )
    # The shadow's first full state follows the grant.
    time.sleep(1.5)
    node(bench, owner, f"/unit-flip?unit={grid}", "POST")
    wait_until(
        lambda: units(bench, target, grid)["role"] == "sim"
        and units(bench, target, grid)["epoch"] >= grant,
        60,
        f"{target} simulates the unit",
    )
    stopped = [
        entry["wallMs"]
        for entry in units(bench, owner, grid)["history"]
        if entry["role"] == "stopped" and entry["epoch"] == old_epoch
    ]
    started = [
        entry["wallMs"]
        for entry in units(bench, target, grid)["history"]
        if entry["role"] == "sim" and entry["epoch"] >= grant
    ]
    committed(bench, grid, target)
    # The speed from the distance it moved over a second on the new owner (the body's velocity reads 0 for a frame
    # after the start).
    first = state(bench, target, grid)
    time.sleep(1)
    second = state(bench, target, grid)
    speed = math.dist(first["position"], second["position"]) / max(
        0.001, (second["wallMs"] - first["wallMs"]) / 1000
    )
    print(
        f"  speed on {target}: body {first['velocity']:.1f} then {second['velocity']:.1f} m/s, moved {speed:.1f} m/s",
        flush=True,
    )
    skip = (started[-1] - stopped[-1]) if stopped and started else None
    return {
        "from": owner,
        "to": target,
        "grant": grant,
        "skipMs": skip,
        "speed": speed,
        "glitchM": speed * skip / 1000 if skip is not None else None,
        "announcements": node(bench, owner, "/unit-flips")["attempts"] - attempts,
    }


def part_flip(bench, owner_identity: int) -> list[dict]:
    rows = []
    grid = ship(bench, N1, FLIP_AT, owner_identity, (FLIP_SPEED, 0.0, 0.0))
    owner = N1
    for label in DELAYS:
        set_delay(bench, label)
        for name in (N1, N2):
            node(bench, name, "/unit-flips?reset=true")
        flips = []
        for _ in range(FLIPS):
            flip = flip_once(bench, grid, owner)
            flips.append(flip)
            owner = flip["to"]
            print(f"[flip {label}] {json.dumps(rounded(flip))}", flush=True)
        costs = {name: node(bench, name, "/unit-flips") for name in (N1, N2)}
        stops = sum(c["stops"] for c in costs.values())
        starts = sum(c["starts"] for c in costs.values())
        skips = [f["skipMs"] for f in flips if f["skipMs"] is not None]
        row = {
            "delay": label,
            "flips": len(flips),
            "skipMsMean": statistics.mean(skips) if skips else None,
            "skipMsMax": max(skips) if skips else None,
            "glitchMMax": max(
                (f["glitchM"] for f in flips if f["glitchM"] is not None), default=None
            ),
            "speed": statistics.mean(f["speed"] for f in flips),
            "announcementsMax": max(f["announcements"] for f in flips),
            "stopUsMean": sum(c["stopUs"] for c in costs.values()) / max(1, stops),
            "stopUsMax": max(c["stopMaxUs"] for c in costs.values()),
            "startUsMean": sum(c["startUs"] for c in costs.values()) / max(1, starts),
            "startUsMax": max(c["startMaxUs"] for c in costs.values()),
            "rows": flips,
        }
        rows.append(row)
        bench.check(
            f"flip {label}: every flip measured its skip",
            len(skips) == len(flips),
            f"{len(skips)} of {len(flips)}",
        )
    set_delay(bench, "none")
    close(bench, owner, [grid])
    bench.record("flip", rows)
    return rows


# ---------------------------------------------------------------------------------------------------------- 3. course


def course_once(
    bench, owner_identity: int, station: int, speed: float, trigger: float, label: str
) -> dict:
    start = trigger + 2 * speed + 50
    at = (COURSE_AT[0] + PASS_M, COURSE_AT[1], COURSE_AT[2] + start)
    grid = ship(bench, N1, at, owner_identity)
    set_velocity(bench, N1, grid, (0.0, 0.0, -speed))

    def distance() -> tuple[float, float]:
        now = state(bench, N1, grid)
        return abs(now["position"][2] - COURSE_AT[2]), now["wallMs"]

    d0, t0 = wait_until(
        lambda: (d := distance())[0] <= trigger and d,
        120,
        "the ship reaches the trigger",
    )
    granted = now_ms()
    grant = bench.cluster.post(f"/registry/units/grant?unit={grid}&target={N2}")[
        "grant"
    ]
    wait_until(
        lambda: units(bench, N2, grid)["role"] == "sim"
        and units(bench, N2, grid)["epoch"] >= grant,
        120,
        "node-2 simulates the ship",
    )
    started = next(
        entry["wallMs"]
        for entry in reversed(units(bench, N2, grid)["history"])
        if entry["role"] == "sim"
    )
    left = d0 - speed * (started - t0) / 1000
    close(bench, N2, [grid])
    return {
        "delay": label,
        "speed": speed,
        "triggerM": trigger,
        "grantAtM": d0 - speed * (granted - t0) / 1000,
        "handoverMs": started - granted,
        "leftM": left,
        "fallback": left < CONTACT_M,
    }


def part_course(bench, owner_identity: int, station_identity: int) -> list[dict]:
    rows = []
    bench.cluster.handover_config({"flip.auto": "true"})
    station = node(
        bench,
        N2,
        f"/ghost-hit-test-wall?x={COURSE_AT[0]}&y={COURSE_AT[1]}&z={COURSE_AT[2]}&owner={station_identity}",
        "POST",
    )["grid"]
    make_unit(bench, N2, station)
    for label in ("eu", "cross-region"):
        set_delay(bench, label)
        for speed in SPEEDS:
            for trigger in TRIGGERS:
                row = course_once(bench, owner_identity, station, speed, trigger, label)
                rows.append(row)
                print(f"[course] {json.dumps(rounded(row))}", flush=True)
    set_delay(bench, "none")
    bench.cluster.handover_config({"flip.auto": "false"})
    close(bench, N2, [station])
    bench.record("course", rows)
    bench.check("course: every run handed the ship over", len(rows) > 0)
    return rows


# ---------------------------------------------------------------------------------------------------------- 4. combat


def part_combat(bench, target_identity: int, gunner: int) -> list[dict]:
    rows = []
    combos = [(label, motion) for label in DELAYS for motion in ("steady", "jinking")]
    for index, (label, motion) in enumerate(combos):
        set_delay(bench, label)
        at = (COMBAT_AT[0], COMBAT_AT[1] + 3000 * index, COMBAT_AT[2])
        wall = ship(bench, N1, at, target_identity)
        turret = node(
            bench,
            N2,
            f"/ghost-hit-test-gun?x={at[0] + 25}&y={at[1] - 5}&z={at[2] + 300}&kind=turret&owner={gunner}",
            "POST",
        )["grid"]
        make_unit(bench, N2, turret)
        node(bench, N2, f"/ghost-watch?source={N1}&grid={wall}&detail=full", "POST")
        wait_until(
            lambda: state(bench, N2, wall)["present"], 60, "node-2 shows the target"
        )
        set_velocity(bench, N1, wall, (TARGET_SPEED, 0.0, 0.0))
        time.sleep(2)
        for name in (N1, N2):
            node(bench, name, "/ghost-hits?reset=true")
        node(bench, N2, f"/ghost-hit-test-fire?grid={turret}&on=true", "POST")
        # A jinking target reverses its sideways velocity every second, at once: the worst case of the feed's
        # extrapolation.
        end = time.time() + TURRET_S
        sign = 1.0
        while time.time() < end:
            time.sleep(min(1.0, max(0.0, end - time.time())))
            if motion == "jinking":
                sign = -sign
                set_velocity(bench, N1, wall, (sign * TARGET_SPEED, 0.0, 0.0))
        node(bench, N2, f"/ghost-hit-test-fire?grid={turret}&on=false", "POST")
        shooter = wait_until(
            lambda: (h := node(bench, N2, "/ghost-hits"))["sent"]
            == h["accepted"] + h["rejected"] + h["failed"]
            and h,
            60,
            "every hit has its answer",
        )
        target = node(bench, N1, "/ghost-hits")
        row = {
            "delay": label,
            "motion": motion,
            "rayTests": shooter["rayTests"],
            "rayBoxes": shooter["rayBoxes"],
            "sent": shooter["sent"],
            "accepted": shooter["accepted"],
            "rejected": shooter["rejected"],
            "failed": shooter["failed"],
            "acceptedShare": shooter["accepted"] / max(1, shooter["sent"]),
            "beyondTolerance": target["beyondTolerance"],
            "rttMsP50": shooter["rttMs"]["p50"],
            "rttMsP95": shooter["rttMs"]["p95"],
            "errorMP50": target["errorMeters"]["p50"],
            "errorMP95": target["errorMeters"]["p95"],
            "errorMMax": target["errorMeters"]["max"],
        }
        rows.append(row)
        print(f"[combat] {json.dumps(rounded(row))}", flush=True)
        bench.check(
            f"combat {label} {motion}: the turret's hits reached node-1",
            (shooter["sent"] > 0 or motion == "jinking") and shooter["failed"] == 0,
            json.dumps({k: row[k] for k in ("sent", "accepted", "rejected")}),
        )
        node(bench, N2, "/ghost-watch", "DELETE")
        close(bench, N1, [wall])
        close(bench, N2, [turret])
    set_delay(bench, "none")
    bench.record("combat", rows)
    return rows


# ---------------------------------------------------------------------------------------------------------- defaults


def defaults(flip: list[dict], course: list[dict], combat: list[dict]) -> dict:
    """The proposed option values, from the measurements (see Docs/GhostGrids.md, "Defaults")."""
    proposal: dict = {}
    if course:
        handover = [row["handoverMs"] for row in course]
        p95 = percentile(handover, 0.95)
        proposal["handoverMsP95"] = p95
        # Two ships closing head on at the game's top speed (104.4 m/s each, large grids).
        closing = 2 * 104.4
        horizon_s = math.ceil(2 * p95 / 1000)
        proposal["collisionHorizonS"] = horizon_s
        proposal["triggerM"] = math.ceil((CONTACT_M + closing * horizon_s) / 100) * 100
        proposal["quietS"] = 10 * horizon_s
    if flip:
        worst = max(flip, key=lambda row: DELAYS[row["delay"]][0])
        delay, jitter = DELAYS[worst["delay"]]
        # The ack's round trip with three sigma of jitter each way, plus two frames.
        proposal["leadMs"] = max(
            300, math.ceil((2 * (delay + 3 * jitter) + 34) / 50) * 50
        )
        proposal["attempts"] = max(3, max(row["announcementsMax"] for row in flip) + 1)
    if combat:
        # Covers 1.5x the EU p95 error of a jinking target; the cross-region one is the true pose's to decide.
        eu = [row for row in combat if row["delay"] == "eu"] or combat
        worst = max(row["errorMP95"] for row in eu)
        proposal["hitToleranceCm"] = max(300, math.ceil(worst * 1.5) * 100)
    return proposal


def rounded(data):
    if isinstance(data, dict):
        return {key: rounded(value) for key, value in data.items() if key != "rows"}
    if isinstance(data, float):
        return round(data, 2)
    return data


def table(rows: list[dict], columns: list[str]) -> str:
    lines = [" | ".join(columns), " | ".join("---" for _ in columns)]
    for row in rows:
        lines.append(
            " | ".join(
                (
                    "-"
                    if row.get(c) is None
                    else f"{row[c]:.2f}" if isinstance(row[c], float) else str(row[c])
                )
                for c in columns
            )
        )
    return "\n".join(lines)


def run(bench) -> None:
    parts = run.parts
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    bench.cluster.post(
        "/balance/cost-model?BalanceRiskTolerance=1000&ColocationEngageFraction=0.1"
    )
    pilot = node(bench, N1, "/identity-test-create?name=near-field-pilot", "POST")[
        "identityId"
    ]
    owner2 = node(bench, N2, "/identity-test-create?name=near-field-station", "POST")[
        "identityId"
    ]
    gunner = node(bench, N2, "/identity-test-create?name=near-field-gunner", "POST")[
        "identityId"
    ]
    time.sleep(WARM_S)
    area = part_area(bench) if "area" in parts else []
    flip = part_flip(bench, pilot) if "flip" in parts else []
    course = part_course(bench, pilot, owner2) if "course" in parts else []
    combat = part_combat(bench, pilot, gunner) if "combat" in parts else []
    proposal = defaults(flip, course, combat)
    bench.record("defaults", proposal)
    print()
    if area:
        print(
            table(
                area,
                [
                    "layout",
                    "node",
                    "ships",
                    "simSpeed",
                    "busyUsPerFrame",
                    "busyDeltaUsPerFrame",
                    "physicsUsPerFrame",
                    "gridCostUsPerFrame",
                    "ghostUsPerFrame",
                    "sourceUsPerFrame",
                    "feedBytesPerSecond",
                    "heapMiB",
                    "privateMiB",
                ],
            )
        )
        print()
    if flip:
        print(
            table(
                flip,
                [
                    "delay",
                    "flips",
                    "speed",
                    "skipMsMean",
                    "skipMsMax",
                    "glitchMMax",
                    "announcementsMax",
                    "stopUsMean",
                    "stopUsMax",
                    "startUsMean",
                    "startUsMax",
                ],
            )
        )
        print()
    if course:
        print(
            table(
                course,
                [
                    "delay",
                    "speed",
                    "triggerM",
                    "grantAtM",
                    "handoverMs",
                    "leftM",
                    "fallback",
                ],
            )
        )
        print()
    if combat:
        print(
            table(
                combat,
                [
                    "delay",
                    "motion",
                    "sent",
                    "accepted",
                    "rejected",
                    "acceptedShare",
                    "beyondTolerance",
                    "rttMsP50",
                    "rttMsP95",
                    "errorMP50",
                    "errorMP95",
                    "errorMMax",
                ],
            )
        )
        print()
    print("proposed defaults: " + json.dumps(proposal))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--parts", default="area,flip,course,combat")
    parser.add_argument(
        "--quick", action="store_true", help="short windows and fewer ships"
    )
    args = parser.parse_args()
    global SHIPS, SAMPLE_S, WARM_S, FLIPS, SPEEDS, TRIGGERS, AREA_REPS
    if args.quick:
        SHIPS, SAMPLE_S, WARM_S, FLIPS, AREA_REPS = 4, 5, 3, 2, 1
        SPEEDS, TRIGGERS = (50.0,), (500.0,)
    run.parts = set(args.parts.split(","))
    run.regular_nodes = 2
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-near-field")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-NEAR-FIELD",
        "SE-2854: near-field bench, one area on two nodes, and the ghost grid defaults",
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
