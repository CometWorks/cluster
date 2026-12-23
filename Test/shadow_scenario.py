"""SE-2851: the full-state shadow of a unit on the grant's target equals the source's state.

    python Test/shadow_scenario.py [--seconds 60]   (Test/'s virtualenv, host.env done)

WA + node-1 (the owner) + node-2 (the grant's target). No client. A station on node-1 runs a programmable block every 10
ticks that moves items between two cargo containers through a conveyor junction and writes its run count to Storage
and its custom data (ShadowTestHarness). The station is made a unit owned by node-1 and granted to node-2: node-1
streams its states to node-2 every shadow.intervalMs, and node-2 builds the shadow and applies each one in place.

After --seconds of activity, node-2 compares its shadow with the state node-1 last had acknowledged, with the handover
gate's comparison (GET /cluster/ghost-shadow-check), and the scenario reports the stream's bytes per second, the
source's game-thread cost per tick of taking the states and the target's cost of applying them. Then the unit's
auto-save is read back from the Registry, and the grant is withdrawn: node-1's stream stops and node-2's shadow is a
plain ghost again.

Prints the numbers and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

SOURCE, TARGET = "node-1", "node-2"
AT = (0.0, 0.0, 0.0)


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def shadow_of(bench, name: str) -> dict:
    return node(bench, name, "/ghosts")["shadow"]


def frames(bench, name: str) -> int:
    return node(bench, name, "/ghost-bench-sample")["frames"]


def run(bench, seconds: float) -> None:
    bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(
            {
                "offline.enabled": "false",
                # The grant is the rig's: placement (on by default since SE-2946) would move or unload the unit.
                "unit.placement": "false",
                "shadow.intervalMs": "1000",
                "unit.saveSeconds": "5",
                "unit.saveMaxSeconds": "5",
            }
        ),
    )
    spawned = node(
        bench,
        SOURCE,
        f"/shadow-test-spawn?x={AT[0]}&y={AT[1]}&z={AT[2]}&owner=0",
        "POST",
    )
    grid = spawned["grid"]
    bench.record("spawned", spawned)
    first = node(bench, SOURCE, f"/shadow-test-state?grid={grid}")
    wait_until(
        lambda: node(bench, SOURCE, f"/shadow-test-state?grid={grid}")["storage"]
        not in (None, "", first["storage"]),
        60,
        "the station's programmable block runs",
    )

    row = wait_until(
        lambda: next(
            (
                unit
                for unit in bench.cluster.get("/registry/units")
                if unit["Unit"] == grid and unit["Owner"]["Node"] == SOURCE
            ),
            None,
        ),
        30,
        "the station is a unit of the source",
    )
    grant = bench.cluster.post(f"/registry/units/grant?unit={grid}&target={TARGET}")[
        "grant"
    ]
    bench.record("unit", {"row": row, "grant": grant})
    wait_until(
        lambda: any(
            s["unit"] == grid and s["states"] > 0
            for s in shadow_of(bench, TARGET)["shadows"]
        ),
        60,
        "node-2 holds a shadow of the unit",
    )
    units = node(bench, TARGET, "/units")
    bench.check(
        "node-2 is the grant's shadow",
        any(
            u["unit"] == grid and u["role"] == "shadow" and u["epoch"] == grant
            for u in units
        ),
        json.dumps(units),
    )

    node(bench, SOURCE, "/ghosts?reset=true")
    node(bench, TARGET, "/ghosts?reset=true")
    node(bench, SOURCE, "/ghost-bench-sample?reset=true")
    node(bench, TARGET, "/ghost-bench-sample?reset=true")
    before = node(bench, SOURCE, f"/shadow-test-state?grid={grid}")
    time.sleep(seconds)
    after = node(bench, SOURCE, f"/shadow-test-state?grid={grid}")
    source = shadow_of(bench, SOURCE)
    target = shadow_of(bench, TARGET)
    source_frames = max(1, frames(bench, SOURCE))
    target_frames = max(1, frames(bench, TARGET))
    bench.record("stream", {"source": source, "target": target})
    shadow_state = node(bench, TARGET, f"/shadow-test-state?grid={grid}")
    bench.record(
        "activity", {"before": before, "after": after, "shadowView": shadow_state}
    )
    check = node(bench, TARGET, f"/ghost-shadow-check?unit={grid}")
    bench.record("check", check)

    moved = sum(
        abs(a["amount"] - b["amount"])
        for a, b in zip(before["containers"], after["containers"])
    )
    runs = int(after["storage"] or 0) - int(before["storage"] or 0)
    bench.check(
        "the programmable block ran", runs > 0, f"{runs} runs in {seconds:.0f} s"
    )
    bench.check("items moved through the conveyor", moved > 0, f"{moved:.1f} kg moved")
    bench.check(
        "the shadow equals the source's state (handover gate)",
        check["equal"],
        f"stamp {check['stamp']}, {check['blocks']} blocks, residuals {check['residuals'][:5]}",
    )
    bench.check(
        "the shadow follows by patches, not rebuilds",
        target["rebuilt"] == 0 and target["patched"] > 0,
        f"patched {target['patched']}, rebuilt {target['rebuilt']}, causes {target['rebuildCauses']}",
    )
    numbers = {
        "seconds": seconds,
        "states": target["statesIn"],
        "streamBytesPerSecond": source["bytesOut"] / seconds,
        "sourceCaptureUsPerTick": source["captureUs"] / source_frames,
        "sourceCaptureUsPerState": source["captureUs"] / max(1, source["captures"]),
        "sourceEncodeUsPerState": source["encodeUs"] / max(1, source["captures"]),
        "targetApplyUsPerTick": target["applyUs"] / target_frames,
        "targetApplyUsPerState": target["applyUs"] / max(1, target["statesIn"]),
        "blocks": check["blocks"],
        "patched": target["patched"],
        "rebuilt": target["rebuilt"],
    }
    bench.record("numbers", numbers)
    print(json.dumps(numbers, indent=2))

    save = wait_until(
        lambda: shadow_of(bench, SOURCE)["unitSaves"] > 0 or None,
        30,
        "node-1 writes the unit's auto-save",
    )
    bench.check(
        "the unit's auto-save is in the Registry",
        bool(save),
        json.dumps(shadow_of(bench, SOURCE)),
    )

    bench.check(
        "the grant is withdrawn",
        bench.cluster.post(f"/registry/units/withdraw?unit={grid}")["withdrawn"],
    )
    wait_until(
        lambda: not shadow_of(bench, TARGET)["shadows"]
        and not shadow_of(bench, SOURCE)["streams"],
        30,
        "the stream stops and the shadow is a ghost again",
    )
    ghosts = node(bench, TARGET, "/ghosts")["ghosts"]
    units = node(bench, TARGET, "/units")
    bench.check(
        "node-2 keeps the grid as a plain ghost",
        any(g["grid"] == grid for g in ghosts)
        and all(u["role"] == "ghost" for u in units if u["unit"] == grid),
        json.dumps({"ghosts": ghosts, "units": units}),
    )
    rows = bench.cluster.get("/registry/units")
    bench.record("rows", rows)
    bench.check(
        "node-1 keeps the unit at a new epoch",
        any(
            r["Unit"] == grid and r["Owner"]["Node"] == SOURCE and r["Epoch"] > grant
            for r in rows
        ),
        json.dumps(rows),
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=float, default=60)
    args = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-shadow")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, args.seconds)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-GHOST-SHADOW",
        "SE-2851: the full-state shadow of a unit equals the source's state",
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
