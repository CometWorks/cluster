"""SE-2849: what a ghost grid costs the node that shows it, against the same grid simulated there for real.

    python Test/ghost_cost_scenario.py [--classes small,large,station] [--quick]   (Test/'s virtualenv, host.env done)

The go/no-go bench of the ghost grids chain (SE-2837): a ghost has to cost at least 50x less than a real grid. Run it
alone, never beside other tests or benchmarks.

WA + node-1 (the source, which simulates) + node-2 (the viewer, which shows). No client: the numbers are the server's.
Balancing and offline transitions are off, so every grid stays where it was spawned. For each grid class (a small ship,
a large ship and a station, game prefabs) it spawns N copies and measures on node-2, over SE2849_SAMPLE_S seconds each:

1. real, at rest and moving: the N grids spawned on node-2 itself, ships driven by real thrust and gyro overrides
   (full thrust one way, then the other, yawing, every 6 s);
2. ghost full and ghost shell, at rest and moving: the N grids spawned on node-1 instead, node-2 ghosting all of them.

Per phase: the game thread's busy time per frame against an empty node-2 (whole-frame cost), the cost charged to the
grids (their update ticks and their share of the Havok step; for ghosts the ghost service's own frame time), the managed
heap and process memory added, and the feed bytes per second on the node link. The ratios real/ghost are per class and
state. Then the position error: one ghosted ship of each moving class is sampled every frame on both nodes while the feed
is held back by 0, 25 ± 14 and 110 ± 35 ms one way (EU and cross-region, note SE-1935), and the ghost's distance from
the true position at the same wall time is reported.

Prints a table per class, the error table and a PASS line when every ratio holds 50x (FAIL names the misses). The
raw samples are in the results folder.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import statistics
import sys
import time
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module

SOURCE, VIEWER = "node-1", "node-2"
GOAL = 50.0
SAMPLE_S = float(os.environ.get("SE2849_SAMPLE_S", "30"))
WARM_S = float(os.environ.get("SE2849_WARM_S", "10"))
ERROR_S = float(os.environ.get("SE2849_ERROR_S", "30"))
# The ghost phases use this many times the real copies: a ghost's whole-frame cost is near the frame's noise, and more
# copies divide that noise.
GHOST_FACTOR = int(os.environ.get("SE2849_GHOST_FACTOR", "4"))
# Class, prefab under Content/Data/Prefabs, copies, spacing (m), moves
CLASSES = {
    "small": ("Economy/Sales/Eco_Ship_TIon.sbc", 16, 300, True),
    "large": ("Economy/Sales/Eco_Ship_B60BulkFreighter.sbc", 8, 600, True),
    "station": ("Economy/Stations/Economy_SpaceStation_12.sbc", 4, 1000, False),
}
# Where the source's copies and the viewer's real copies sit: far apart, so nothing co-locates.
SOURCE_AT = (0.0, 0.0, 0.0)
VIEWER_AT = (0.0, 0.0, 80000.0)
# One way delay and jitter (ms): none, EU (half of 50 ms RTT, sigma 20/sqrt 2), cross-region (SE-2837's 110 ms).
DELAYS = {"none": (0, 0), "eu": (25, 14), "cross-region": (110, 35)}


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def spawn(bench, name: str, cls: str, at, count: int) -> list[int]:
    """count copies in a square, spacing apart."""
    prefab, _, spacing, _ = CLASSES[cls]
    path = bench_module.HOST.server / "Content" / "Data" / "Prefabs" / prefab
    side = math.ceil(math.sqrt(count))
    grids = []
    for i in range(count):
        x = at[0] + (i % side - side / 2) * spacing
        y = at[1] + (i // side - side / 2) * spacing
        reply = node(
            bench,
            name,
            f"/blueprint-test-spawn?path={urllib.parse.quote(str(path))}&x={x}&y={y}&z={at[2]}"
            f"&static={'true' if cls == 'station' else 'false'}&name=se2849-{cls}-{i}",
            "POST",
        )
        grids.extend(reply["grids"])
    return grids


def close(bench, name: str, grids: list[int]) -> None:
    node(bench, name, "/ghost-test-close?grids=" + ",".join(map(str, grids)), "POST")


def drive(bench, name: str, grids: list[int], on: bool) -> list[dict]:
    query = "thrust=1&yaw=0.3&period=6" if on else "thrust=0&yaw=0&period=0"
    return [
        node(bench, name, f"/ghost-test-drive?grid={g}&{query}", "POST") for g in grids
    ]


def memory(bench, name: str) -> dict:
    return node(bench, name, "/ghost-bench-sample?gc=true")


def sample(bench, name: str, grids: list[int], seconds: float | None = None) -> dict:
    """Per-second reads over the window: the means per frame, and the standard error of the busy time per frame."""
    query = "/ghost-bench-sample?grids=" + ",".join(map(str, grids))
    node(bench, name, query + "&reset=true")
    node(bench, name, "/ghosts?reset=true")
    node(bench, SOURCE, "/ghosts?reset=true")
    busy, previous = [], {"busyUs": 0, "frames": 0}
    end = time.time() + (seconds or SAMPLE_S)
    while time.time() < end:
        time.sleep(1)
        now = node(bench, name, query)
        frames = now["frames"] - previous["frames"]
        if frames > 0:
            busy.append((now["busyUs"] - previous["busyUs"]) / frames)
        previous = now
    final = node(bench, name, query)
    ghosts = node(bench, name, "/ghosts")
    source = node(bench, SOURCE, "/ghosts")
    frames = max(1, final["frames"])
    return {
        "seconds": final["seconds"],
        "frames": final["frames"],
        "busyUsPerFrame": final["busyUs"] / frames,
        "busyStderr": (
            statistics.stdev(busy) / math.sqrt(len(busy)) if len(busy) > 1 else 0.0
        ),
        "physicsUsPerFrame": final["physicsUs"] / frames,
        "gcPauseUsPerFrame": final["gcPauseUs"] / frames,
        "gcGen0": final["gcGen0"],
        "gcGen1": final["gcGen1"],
        "gcGen2": final["gcGen2"],
        "replicationUsPerFrame": final["replicationUs"] / frames,
        "gridCostUsPerFrame": final["gridCostUs"] / frames,
        "ghostUsPerFrame": ghosts["receiverUs"] / frames,
        "sourceUsPerFrame": source["sourceUs"] / frames,
        "feedBytesPerSecond": ghosts["feedBytesIn"] / max(0.001, ghosts["seconds"]),
        "feedPostsPerSecond": ghosts["feedPostsIn"] / max(0.001, ghosts["seconds"]),
        "feedRecordsPerSecond": ghosts["feedRecordsIn"] / max(0.001, ghosts["seconds"]),
        "placements": ghosts["placements"],
        "ghostUsPerPlacement": ghosts["receiverUs"] / max(1, ghosts["placements"]),
        "ghosts": len(ghosts["ghosts"]),
        "blocks": final["blocks"] or sum(g["blocks"] for g in ghosts["ghosts"]),
    }


def watch(bench, grids: list[int], detail: str) -> list[dict]:
    return [
        node(
            bench,
            VIEWER,
            f"/ghost-watch?source={SOURCE}&grid={g}&detail={detail}",
            "POST",
        )
        for g in grids
    ]


def unwatch(bench) -> None:
    node(bench, VIEWER, "/ghost-watch", "DELETE")


def placed(bench, name: str, grids: list[int]) -> bool:
    return all(
        node(bench, name, f"/partition-of?entity={g}").get("partition") for g in grids
    )


def settle(seconds: float) -> None:
    time.sleep(seconds)


def measure_class(bench, cls: str) -> dict:
    """Each phase against an empty window of the viewer right before it: the frame time drifts over minutes."""
    prefab, count, _, moves = CLASSES[cls]
    out: dict = {
        "class": cls,
        "prefab": prefab,
        "count": count,
        "ghosts": count * GHOST_FACTOR,
        "phases": {},
    }

    def phase(
        key: str,
        data: dict,
        base: dict,
        mem_before: dict | None = None,
        mem_after: dict | None = None,
    ):
        data["baseBusyUsPerFrame"] = base["busyUsPerFrame"]
        data["baseStderr"] = base["busyStderr"]
        data["busyDeltaUsPerFrame"] = data["busyUsPerFrame"] - base["busyUsPerFrame"]
        data["physicsDeltaUsPerFrame"] = (
            data["physicsUsPerFrame"] - base["physicsUsPerFrame"]
        )
        data["gcDeltaUsPerFrame"] = (
            data["gcPauseUsPerFrame"] - base["gcPauseUsPerFrame"]
        )
        if mem_before and mem_after:
            data["heapBytes"] = mem_after["heapBytes"] - mem_before["heapBytes"]
            data["privateBytes"] = (
                mem_after["privateBytes"] - mem_before["privateBytes"]
            )
        out["phases"][key] = data
        bench.record(f"{cls}-{key}", data)
        print(
            f"[{cls}] {key}: {json.dumps({k: round(v, 2) if isinstance(v, float) else v for k, v in data.items()})}",
            flush=True,
        )

    # 1. Real grids on the viewer
    base = sample(bench, VIEWER, [])
    before = memory(bench, VIEWER)
    real = spawn(bench, VIEWER, cls, VIEWER_AT, count)
    settle(WARM_S)
    after = memory(bench, VIEWER)
    phase("real-rest", sample(bench, VIEWER, real), base, before, after)
    if moves:
        bench.record(f"{cls}-drive-real", drive(bench, VIEWER, real, True))
        settle(WARM_S)
        phase("real-moving", sample(bench, VIEWER, real), base)
    bench.check(
        f"{cls}: the real grids stayed on {VIEWER}", placed(bench, VIEWER, real)
    )
    close(bench, VIEWER, real)
    settle(5)

    # 2. The same grids on the source, ghosted on the viewer
    source = spawn(bench, SOURCE, cls, SOURCE_AT, count * GHOST_FACTOR)
    settle(WARM_S)
    for state in ("rest", "moving") if moves else ("rest",):
        if state == "moving":
            bench.record(f"{cls}-drive-source", drive(bench, SOURCE, source, True))
            settle(WARM_S)
        for detail in ("full", "shell"):
            base = sample(bench, VIEWER, [])
            before = memory(bench, VIEWER)
            installed = watch(bench, source, detail)
            bench.record(f"{cls}-watch-{detail}-{state}", installed)
            settle(5)
            after = memory(bench, VIEWER)
            data = sample(bench, VIEWER, [])
            data["snapshotBytes"] = sum(
                item["snapshotBytes"] for item in installed
            ) / len(installed)
            data["blocks"] = sum(item["blocks"] for item in installed)
            phase(f"ghost-{detail}-{state}", data, base, before, after)
            bench.check(
                f"{cls} {state} {detail}: every grid is ghosted",
                data["ghosts"] == len(source),
                f"{data['ghosts']} of {len(source)}",
            )
            unwatch(bench)
            settle(3)
    bench.check(
        f"{cls}: the source grids stayed on {SOURCE}", placed(bench, SOURCE, source)
    )
    out["source"] = source
    close(bench, SOURCE, source)
    settle(5)
    return out


def ratios(result: dict) -> list[dict]:
    rows = []
    phases = result["phases"]
    count, ghosts = result["count"], result["ghosts"]
    for state in ("rest", "moving"):
        real = phases.get(f"real-{state}")
        if real is None:
            continue
        real_frame = real["busyDeltaUsPerFrame"] / count
        real_attr = (
            real["gridCostUsPerFrame"] + max(0.0, real["physicsDeltaUsPerFrame"])
        ) / count
        for detail in ("full", "shell"):
            ghost = phases.get(f"ghost-{detail}-{state}")
            if ghost is None:
                continue
            ghost_frame = ghost["busyDeltaUsPerFrame"] / ghosts
            # The whole-frame delta of a cheap ghost drowns in the frame's noise: the ratio's lower bound takes the
            # ghost's cost as at least two standard errors of the two windows.
            noise = 2 * math.hypot(
                math.hypot(ghost["busyStderr"], ghost["baseStderr"]) / ghosts,
                math.hypot(real["busyStderr"], real["baseStderr"]) / count,
            )
            ghost_attr = ghost["ghostUsPerFrame"] / ghosts
            rows.append(
                {
                    "class": result["class"],
                    "state": state,
                    "detail": detail,
                    "realUsPerTick": real_frame,
                    "realAttributedUsPerTick": real_attr,
                    "ghostUsPerTick": ghost_frame,
                    "ghostAttributedUsPerTick": ghost_attr,
                    "noiseUsPerTick": noise,
                    "frameRatioLowerBound": real_frame / max(ghost_frame, noise, 1e-9),
                    "attributedRatio": real_attr / max(ghost_attr, 1e-9),
                    "realHeapKiB": phases["real-rest"]["heapBytes"] / count / 1024,
                    "ghostHeapKiB": ghost.get("heapBytes", 0) / ghosts / 1024,
                    "realPrivateKiB": phases["real-rest"]["privateBytes"]
                    / count
                    / 1024,
                    "ghostPrivateKiB": ghost.get("privateBytes", 0) / ghosts / 1024,
                    "realGcUsPerTick": real["gcDeltaUsPerFrame"] / count,
                    "ghostGcUsPerTick": ghost["gcDeltaUsPerFrame"] / ghosts,
                    "sourceUsPerTick": ghost["sourceUsPerFrame"] / ghosts,
                    "feedBytesPerSecondPerGrid": ghost["feedBytesPerSecond"] / ghosts,
                    "feedRecordsPerSecondPerGrid": ghost["feedRecordsPerSecond"]
                    / ghosts,
                    "snapshotKiB": ghost["snapshotBytes"] / 1024,
                    "ghostBlocks": ghost["blocks"] / ghosts,
                }
            )
    return rows


def position_error(bench, cls: str) -> list[dict]:
    """One ghosted ship of the class, driven, sampled every frame on both nodes at each delay."""
    rows = []
    grid = spawn_one(bench, cls)
    drive(bench, SOURCE, [grid], True)
    settle(WARM_S)
    watch(bench, [grid], "full")
    bench.cluster.handover_config({"ghost.sampleGrid": str(grid)})
    for label, (delay, jitter) in DELAYS.items():
        bench.cluster.handover_config(
            {"ghost.testDelayMs": str(delay), "ghost.testJitterMs": str(jitter)}
        )
        settle(3)
        node(bench, VIEWER, "/ghosts?reset=true")
        node(bench, SOURCE, "/ghosts?reset=true")
        settle(ERROR_S)
        ghost = node(bench, VIEWER, "/ghosts?samples=true")
        truth = node(bench, SOURCE, "/ghosts?samples=true")
        bench.record(f"error-{cls}-{label}", {"ghost": ghost, "truth": truth})
        errors = compare(truth["truthSamples"] or [], ghost["ghostSamples"] or [])
        row = {
            "class": cls,
            "delay": label,
            "oneWayMs": delay,
            "jitterMs": jitter,
            "samples": len(errors),
            "feedRecordsPerSecond": ghost["feedRecordsIn"]
            / max(0.001, ghost["seconds"]),
            "feedBytesPerSecond": ghost["feedBytesIn"] / max(0.001, ghost["seconds"]),
        }
        if errors:
            errors.sort()
            row.update(
                meanM=statistics.fmean(errors),
                p50M=errors[len(errors) // 2],
                p95M=errors[int(len(errors) * 0.95)],
                maxM=errors[-1],
            )
        rows.append(row)
        print(
            f"[error] {json.dumps({k: round(v, 3) if isinstance(v, float) else v for k, v in row.items()})}",
            flush=True,
        )
    bench.cluster.handover_config(
        {"ghost.sampleGrid": "0", "ghost.testDelayMs": "0", "ghost.testJitterMs": "0"}
    )
    unwatch(bench)
    close(bench, SOURCE, [grid])
    settle(3)
    return rows


def spawn_one(bench, cls: str) -> int:
    prefab, _, _, _ = CLASSES[cls]
    path = bench_module.HOST.server / "Content" / "Data" / "Prefabs" / prefab
    reply = node(
        bench,
        SOURCE,
        f"/blueprint-test-spawn?path={urllib.parse.quote(str(path))}"
        f"&x={SOURCE_AT[0]}&y={SOURCE_AT[1] + 3000}&z={SOURCE_AT[2]}&name=se2849-error-{cls}",
        "POST",
    )
    return reply["grids"][0]


def compare(truth: list, ghost: list) -> list[float]:
    """The ghost's distance from the true position at the ghost sample's wall time (the truth interpolated)."""
    errors = []
    j = 0
    for t, x, y, z in ghost:
        while j + 1 < len(truth) and truth[j + 1][0] < t:
            j += 1
        if j + 1 >= len(truth) or truth[j][0] > t:
            continue
        t0, x0, y0, z0 = truth[j]
        t1, x1, y1, z1 = truth[j + 1]
        k = (t - t0) / (t1 - t0) if t1 > t0 else 0.0
        errors.append(
            math.dist(
                (x, y, z), (x0 + k * (x1 - x0), y0 + k * (y1 - y0), z0 + k * (z1 - z0))
            )
        )
    return errors


def table(rows: list[dict], columns: list[tuple[str, str, str]]) -> str:
    head = " | ".join(title for title, _, _ in columns)
    lines = [head, " | ".join("---" for _ in columns)]
    for row in rows:
        cells = []
        for _, key, fmt in columns:
            value = row.get(key)
            cells.append(
                "-" if value is None else format(value, fmt) if fmt else str(value)
            )
        lines.append(" | ".join(cells))
    return "\n".join(lines)


def run(bench, classes: list[str], error: bool = True) -> None:
    bench.start_cluster()
    # Every grid stays where it was spawned: placement (on by default since SE-2946) would move or unload them.
    bench.record(
        "config",
        bench.cluster.handover_config(
            {"offline.enabled": "false", "unit.placement": "false"}
        ),
    )
    model = bench.cluster.post(
        "/balance/cost-model?BalanceRiskTolerance=1000&ColocationEngageFraction=0.1"
    )
    bench.record("cost-model", model)
    settle(WARM_S)
    results = [measure_class(bench, cls) for cls in classes]
    rows = [row for result in results for row in ratios(result)]
    errors = [
        row
        for cls in classes
        if error and CLASSES[cls][3]
        for row in position_error(bench, cls)
    ]
    bench.record("ratios", rows)
    bench.record("errors", errors)
    print()
    print(
        table(
            rows,
            [
                ("class", "class", ""),
                ("state", "state", ""),
                ("detail", "detail", ""),
                ("real us/tick", "realUsPerTick", ".1f"),
                ("ghost us/tick", "ghostUsPerTick", ".2f"),
                ("noise", "noiseUsPerTick", ".2f"),
                ("frame ratio >=", "frameRatioLowerBound", ".0f"),
                ("real attr us/tick", "realAttributedUsPerTick", ".1f"),
                ("ghost attr us/tick", "ghostAttributedUsPerTick", ".3f"),
                ("attr ratio", "attributedRatio", ".0f"),
                ("real heap KiB", "realHeapKiB", ".0f"),
                ("ghost heap KiB", "ghostHeapKiB", ".0f"),
                ("real private KiB", "realPrivateKiB", ".0f"),
                ("ghost private KiB", "ghostPrivateKiB", ".0f"),
                ("real gc us/tick", "realGcUsPerTick", ".2f"),
                ("ghost gc us/tick", "ghostGcUsPerTick", ".2f"),
                ("source us/tick", "sourceUsPerTick", ".3f"),
                ("feed B/s", "feedBytesPerSecondPerGrid", ".0f"),
                ("records/s", "feedRecordsPerSecondPerGrid", ".2f"),
                ("snapshot KiB", "snapshotKiB", ".1f"),
                ("blocks", "ghostBlocks", ".0f"),
            ],
        )
    )
    print()
    print(
        table(
            errors,
            [
                ("class", "class", ""),
                ("delay", "delay", ""),
                ("one way ms", "oneWayMs", ""),
                ("jitter ms", "jitterMs", ""),
                ("samples", "samples", ""),
                ("mean m", "meanM", ".3f"),
                ("p50 m", "p50M", ".3f"),
                ("p95 m", "p95M", ".3f"),
                ("max m", "maxM", ".3f"),
                ("records/s", "feedRecordsPerSecond", ".2f"),
                ("feed B/s", "feedBytesPerSecond", ".0f"),
            ],
        )
    )
    print()
    for row in rows:
        # The ghost service's own time is precise; the whole frame catches costs it misses (replication, the scene,
        # Havok). Within the frame's noise, the ghost may add no more than the goal allows.
        hidden = (
            row["ghostUsPerTick"] <= row["realUsPerTick"] / GOAL + row["noiseUsPerTick"]
        )
        bench.check(
            f"{row['class']} {row['state']} {row['detail']}: a ghost costs {GOAL:.0f}x less per tick than the real grid",
            row["attributedRatio"] >= GOAL and hidden,
            f"attributed {row['attributedRatio']:.0f}x, frame >= {row['frameRatioLowerBound']:.0f}x"
            f" (ghost {row['ghostUsPerTick']:.3f} us/tick, noise {row['noiseUsPerTick']:.3f})",
        )
    for row in errors:
        if row["delay"] == "none":
            bench.check(
                f"{row['class']}: the ghost follows the ship (p95 under 1 m with no delay)",
                row.get("p95M", 1e9) < 1.0,
                f"p95 {row.get('p95M')}",
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--classes", default="small,large,station")
    parser.add_argument(
        "--skip-error", action="store_true", help="the cost phases only"
    )
    parser.add_argument(
        "--quick", action="store_true", help="short windows, for checking the rig"
    )
    args = parser.parse_args()
    global SAMPLE_S, WARM_S, ERROR_S
    if args.quick:
        SAMPLE_S, WARM_S, ERROR_S = 8, 5, 8
    classes = [c for c in args.classes.split(",") if c]
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-cost")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, classes, not args.skip_error)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GHOST-COST",
        "SE-2849: a ghost grid against the same grid simulated for real",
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
