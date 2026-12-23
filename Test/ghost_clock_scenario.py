"""SE-3033: the wall clock offset between two nodes, measured and corrected (NodeClock).

    python Test/ghost_clock_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, one host. node-1 simulates an armor ship that flies at 100 m/s back and forth across
the line of fire of a fixed gatling gun of node-2, 300 m away; node-2 shows the ship as a full ghost. A second host
with a wrong clock is played by node.testClockSkewMs, which moves node-2's wall clock for the ghost messages. Three
runs, each with a new ship and gun:

1. no skew: the reference. The ghost is where the ship is, and node-1 accepts the hits on it.
2. node-2 800 ms ahead, node.clockOffset=false (as before SE-3033): node-2 predicts every movement record 800 ms too
   far, so the ghost flies about 80 m ahead of the ship. The gun hits the ghost while the ship is 80 m from the line:
   node-1 finds the displayed pose beyond the tolerance, judges the shots by the true pose and rejects them.
3. the same skew, node.clockOffset=true: both nodes measure the 800 ms (GET /cluster/ghosts, "clock"), the ghost is
   back within the first run's distance of the ship, and node-1 accepts the hits again.

The displacement is the ghost's distance from the ship's true position at the same moment of the host's clock
(ghost.sampleGrid, as in ghost_cost_scenario), its median over the run: the moments the ship reverses are a few frames
of feed delay at 200 m/s of velocity change and not what is measured here. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import statistics
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_cost_scenario import close, compare
from near_field_bench import make_unit, node, set_velocity, ship, state

N1, N2 = "node-1", "node-2"
AT = (0.0, 0.0, 40000.0)
SPEED = 100.0
SKEW_MS = 800
# The ship turns this far on either side of the gun's line, and crosses the line this often.
LEG_M = 150.0
PASSES = 6
# The rig places its units itself: placement (on by default since SE-2946) would move or unload them.
CONFIG = {
    "offline.enabled": "false",
    "unit.placement": "false",
    "ghost.hitToleranceCm": "300",
}
RUNS = (
    ("no skew", None, True),
    ("skew, correction off", f"{N2}:{SKEW_MS}", False),
    ("skew, correction on", f"{N2}:{SKEW_MS}", True),
)


def links(bench, name: str) -> dict:
    clock = node(bench, name, "/ghosts")["clock"]
    return {link["node"]: link for link in clock["links"]} | {
        "enabled": clock["enabled"]
    }


def measured(bench, expect: dict[str, float]) -> dict | None:
    """Both nodes' estimates of the other once each has three answers and is within 20 ms of what is expected."""
    out = {}
    for name, other in ((N1, N2), (N2, N1)):
        link = links(bench, name).get(other)
        if not link or link["samples"] < 3 or abs(link["offsetMs"] - expect[name]) > 20:
            return None
        out[name] = link
    return out


def run_case(
    bench, index: int, label: str, skew: str | None, correct: bool, owners
) -> dict:
    target, gunner = owners
    bench.cluster.handover_config(
        {
            "node.testClockSkewMs": skew,
            "node.clockOffset": "true" if correct else "false",
        }
    )
    at = (AT[0], AT[1] + 3000 * index, AT[2])
    wall = ship(bench, N1, (at[0] - LEG_M, at[1], at[2]), target)
    gun = node(
        bench,
        N2,
        f"/ghost-hit-test-gun?x={at[0]}&y={at[1]}&z={at[2] + 300}&kind=fixed&owner={gunner}",
        "POST",
    )["grid"]
    make_unit(bench, N2, gun)
    node(bench, N2, f"/ghost-watch?source={N1}&grid={wall}&detail=full", "POST")
    wait_until(lambda: state(bench, N2, wall)["present"], 60, "node-2 shows the ship")
    skew_ms = SKEW_MS if skew else 0
    clock = None
    if correct:
        # node-1 sees node-2's clock ahead by the skew, node-2 sees node-1's behind by it.
        clock = wait_until(
            lambda: measured(bench, {N1: skew_ms, N2: -skew_ms}),
            30,
            "both nodes measured the link",
        )
        bench.check(
            f"{label}: both nodes measured the offset of the link",
            True,
            json.dumps({name: link["offsetMs"] for name, link in clock.items()}),
        )
    else:
        time.sleep(3)
        off = {name: links(bench, name) for name in (N1, N2)}
        bench.check(
            f"{label}: no link is measured",
            all(row == {"enabled": False} for row in off.values()),
            json.dumps(off),
        )
    bench.cluster.handover_config({"ghost.sampleGrid": str(wall)})
    time.sleep(1.5)  # the nodes read the knobs once a second
    for name in (N1, N2):
        node(bench, name, "/ghosts?reset=true")
        node(bench, name, "/ghost-hits?reset=true")
    node(bench, N2, f"/ghost-hit-test-fire?grid={gun}&on=true", "POST")
    sign = 1.0
    for _ in range(PASSES):
        set_velocity(bench, N1, wall, (sign * SPEED, 0.0, 0.0))
        time.sleep(2 * LEG_M / SPEED)
        sign = -sign
    set_velocity(bench, N1, wall, (0.0, 0.0, 0.0))
    node(bench, N2, f"/ghost-hit-test-fire?grid={gun}&on=false", "POST")
    ghost = node(bench, N2, "/ghosts?samples=true")
    truth = node(bench, N1, "/ghosts?samples=true")
    shooter = wait_until(
        lambda: (h := node(bench, N2, "/ghost-hits"))["sent"]
        == h["accepted"] + h["rejected"] + h["failed"]
        and h,
        60,
        "every hit has its answer",
    )
    judged = node(bench, N1, "/ghost-hits")
    errors = compare(truth["truthSamples"] or [], ghost["ghostSamples"] or [])
    row = {
        "run": label,
        "samples": len(errors),
        "displacementP50": statistics.median(errors) if errors else None,
        "displacementMax": max(errors, default=None),
        "sent": shooter["sent"],
        "accepted": shooter["accepted"],
        "rejected": shooter["rejected"],
        "failed": shooter["failed"],
        "beyondTolerance": judged["beyondTolerance"],
        "poseErrorP50": judged["errorMeters"]["p50"],
        "clock": clock,
    }
    bench.record(
        f"clock-{index}",
        row | {"shooter": shooter, "judged": judged, "ghostClock": ghost["clock"]},
    )
    print(f"[clock] {json.dumps(row)}", flush=True)
    bench.cluster.handover_config({"ghost.sampleGrid": "0"})
    node(bench, N2, "/ghost-watch", "DELETE")
    close(bench, N1, [wall])
    close(bench, N2, [gun])
    return row


def run(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    owners = tuple(
        node(bench, name, f"/identity-test-create?name=ghost-clock-{who}", "POST")[
            "identityId"
        ]
        for name, who in ((N1, "target"), (N2, "gunner"))
    )
    try:
        rows = [
            run_case(bench, index, label, skew, correct, owners)
            for index, (label, skew, correct) in enumerate(RUNS)
        ]
    finally:
        bench.cluster.handover_config(
            {"node.testClockSkewMs": None, "node.clockOffset": None}
        )
    plain, uncorrected, corrected = rows
    bench.check(
        "every run sampled the ghost and sent hits",
        all(row["samples"] > 50 and row["sent"] > 0 for row in rows),
        json.dumps([(row["samples"], row["sent"]) for row in rows]),
    )
    if any(row["displacementP50"] is None for row in rows):
        return
    bench.check(
        "no skew: the ghost is at the ship, and node-1 accepts the hits",
        plain["displacementP50"] < 3 and plain["accepted"] > 0 and plain["failed"] == 0,
        f"{plain['displacementP50']:.2f} m, {plain['accepted']} of {plain['sent']} accepted",
    )
    expected = SPEED * SKEW_MS / 1000
    bench.check(
        "skew without the correction: the ghost is the skew times the speed from the ship",
        0.9 * expected < uncorrected["displacementP50"] < 1.1 * expected,
        f"{uncorrected['displacementP50']:.1f} m, expected about {expected:.0f} m",
    )
    bench.check(
        "skew without the correction: node-1 judges the hits by the true pose and rejects them",
        uncorrected["accepted"] == 0
        and uncorrected["beyondTolerance"] == uncorrected["sent"],
        json.dumps(
            {
                key: uncorrected[key]
                for key in ("sent", "accepted", "rejected", "beyondTolerance")
            }
        ),
    )
    bench.check(
        "skew with the correction: the ghost is back within the first run's distance",
        corrected["displacementP50"] <= plain["displacementP50"] + 0.5,
        f"{corrected['displacementP50']:.2f} m against {plain['displacementP50']:.2f} m",
    )
    bench.check(
        "skew with the correction: node-1 accepts the hits as in the first run",
        corrected["accepted"] > 0
        and corrected["failed"] == 0
        and corrected["beyondTolerance"] <= plain["beyondTolerance"],
        json.dumps(
            {
                key: corrected[key]
                for key in ("sent", "accepted", "rejected", "beyondTolerance")
            }
        ),
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-clock")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-CLOCK",
        "SE-3033: the wall clock offset between two nodes, measured and corrected",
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
