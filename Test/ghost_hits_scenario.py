"""SE-2853: weapon hits on a ghost, applied by the node that simulates the grid.

    python Test/ghost_hits_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. node-1 simulates an armor wall (GhostHitTestHarness); node-2 shows it as a full ghost
and has two static gun grids 300 m in front of it: a small grid with a fixed gatling gun aimed at the wall and a
station with a gatling turret that picks its own target. Three phases:

1. fixed gun: it fires for a few seconds. The hits on the ghost go to node-1, which applies them; node-2 copies the
   damage back to its ghost.
2. turret: node-2 builds the ghost again, then the turret is switched on, targets the ghost (it has no body in the
   Havok world) and fires. Its Target Neutrals is off and the wall belongs to an enemy, so it only fires when the new
   ghost has its owners (SE-3437). Before that the wall is given to the turret's owner on node-1 while node-2 shows
   it: the turret must hold its fire. Given back, it is the enemy's again.
3. beyond the tolerance: node-2's pose feed is held back and node-1 moves the wall 30 m sideways. The fixed gun fires at
   the ghost where node-2 still shows it; the displayed pose is 30 m from the truth, more than ghost.hitToleranceCm,
   so the true pose decides and the shots miss it: node-1 rejects every hit and the wall takes no damage.

Per phase it checks that hits were sent and answered as expected, that the wall on node-1 took (or did not take)
damage, and that every block's integrity is the same on node-1's wall and node-2's ghost. Prints a line per check and
PASS or FAIL.
"""

from __future__ import annotations

import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until

N1, N2 = "node-1", "node-2"
# The node that simulates the wall and the node that shoots at its ghost. Each grid is made a unit of its node right
# away, so it stays there.
TARGET, SHOOTER = N1, N2
WALL_Z = 40000
FIRE_S = 3.0
TURRET_S = 8.0
# The rig places its units itself: placement (on by default since SE-2946) would move or unload them.
CONFIG = {
    "offline.enabled": "false",
    "unit.placement": "false",
    "ghost.hitToleranceCm": "300",
}


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def hits(bench, name: str, reset: bool = False) -> dict:
    return node(bench, name, "/ghost-hits" + ("?reset=true" if reset else ""))


def state(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/ghost-hit-test-state?grid={grid}")


def unit(bench, name: str, grid: int, what: str) -> None:
    """Wait until the spawning node simulates the new grid as a unit."""
    wait_until(
        lambda: any(
            row["unit"] == grid and row["role"] == "sim"
            for row in node(bench, name, "/units")
        ),
        30,
        f"{what} is a unit of {name}",
    )


def watch(bench, wall: int) -> None:
    node(
        bench, SHOOTER, f"/ghost-watch?source={TARGET}&grid={wall}&detail=full", "POST"
    )
    wait_until(
        lambda: state(bench, SHOOTER, wall)["present"],
        60,
        "node-2 shows the wall as a ghost",
    )


def give(bench, wall: int, owner: int) -> None:
    node(bench, TARGET, f"/bot-ship-test-owner?grid={wall}&owner={owner}", "POST")
    time.sleep(1.0)  # the next message of the damage feed


def fire(bench, grid: int, seconds: float) -> None:
    started = node(bench, SHOOTER, f"/ghost-hit-test-fire?grid={grid}&on=true", "POST")
    time.sleep(seconds / 2)
    firing = node(bench, SHOOTER, f"/ghost-hit-test-fire?grid={grid}&on=true", "POST")
    time.sleep(seconds / 2)
    node(bench, SHOOTER, f"/ghost-hit-test-fire?grid={grid}&on=false", "POST")
    print(f"  fire {grid}: {json.dumps(started)} then {json.dumps(firing)}", flush=True)
    print(f"  hits: {json.dumps(hits(bench, SHOOTER))}", flush=True)


def settled(bench) -> dict:
    """Waits until every hit node-2 sent has its answer, then returns node-2's counters."""

    def done():
        counters = hits(bench, SHOOTER)
        answered = counters["accepted"] + counters["rejected"] + counters["failed"]
        return counters if answered >= counters["sent"] else None

    time.sleep(1.0)
    return wait_until(done, 30, "every hit answered")


def compare(bench, wall: int) -> tuple[bool, str]:
    """The wall's block integrities on node-1 against node-2's ghost, after the copies landed."""
    real, ghost = state(bench, TARGET, wall), state(bench, SHOOTER, wall)
    if not real["present"] or not ghost["present"] or not ghost["ghost"]:
        return False, json.dumps({"real": real, "ghost": ghost})
    differ = {
        key: (value, ghost["blocks"].get(key))
        for key, value in real["blocks"].items()
        if ghost["blocks"].get(key) is None or abs(ghost["blocks"][key] - value) > 0.01
    }
    extra = sorted(set(ghost["blocks"]) - set(real["blocks"]))
    detail = f"{real['damaged']} damaged blocks on node-1, {ghost['damaged']} on node-2's ghost"
    if differ or extra:
        detail += f"; differ {differ}, only on the ghost {extra}"
    return not differ and not extra, detail


def total(state_: dict) -> float:
    return sum(state_["blocks"].values())


def phase(bench, wall: int, gun: int, label: str, seconds: float) -> tuple[dict, dict]:
    hits(bench, SHOOTER, reset=True)
    hits(bench, TARGET, reset=True)
    before = state(bench, TARGET, wall)
    fire(bench, gun, seconds)
    counters = settled(bench)
    target = hits(bench, TARGET)
    after = state(bench, TARGET, wall)
    bench.record(f"{label}-hits", {"node-2": counters, "node-1": target})
    bench.check(
        f"{label}: node-2 sent hits on the ghost and node-1 accepted them",
        counters["sent"] > 0 and counters["accepted"] > 0 and counters["failed"] == 0,
        json.dumps(
            {key: counters[key] for key in ("sent", "accepted", "rejected", "failed")}
        ),
    )
    bench.check(
        f"{label}: node-1 applied every accepted hit",
        target["applied"] == counters["accepted"],
        f"applied {target['applied']}, accepted {counters['accepted']}",
    )
    bench.check(
        f"{label}: the wall on node-1 took the damage",
        total(after) < total(before),
        f"integrity {total(before):.0f} -> {total(after):.0f}",
    )
    try:
        equal, detail = wait_until(
            lambda: (result := compare(bench, wall))[0] and result,
            10,
            "the ghost catches up",
        )
    except Exception:  # noqa: BLE001 - the check below reports what differs
        equal, detail = compare(bench, wall)
    bench.check(f"{label}: the block damage is equal on both nodes", equal, detail)
    return counters, target


def run(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    gunner = node(
        bench, SHOOTER, "/identity-test-create?name=ghost-hit-gunner", "POST"
    )["identityId"]
    target = node(bench, TARGET, "/identity-test-create?name=ghost-hit-target", "POST")[
        "identityId"
    ]
    wall = node(
        bench, TARGET, f"/ghost-hit-test-wall?x=0&y=0&z={WALL_Z}&owner={target}", "POST"
    )["grid"]
    unit(bench, TARGET, wall, "the wall")
    fixed = node(
        bench,
        SHOOTER,
        f"/ghost-hit-test-gun?x=0&y=0&z={WALL_Z + 300}&kind=fixed&owner={gunner}",
        "POST",
    )["grid"]
    turret = node(
        bench,
        SHOOTER,
        f"/ghost-hit-test-gun?x=25&y=-5&z={WALL_Z + 300}&kind=turret&neutrals=false&owner={gunner}",
        "POST",
    )["grid"]
    for grid, name in ((fixed, "the fixed gun"), (turret, "the turret")):
        unit(bench, SHOOTER, grid, name)
    watch(bench, wall)
    ghost = state(bench, SHOOTER, wall)
    bench.check(
        "node-2 shows the wall as a ghost",
        ghost["ghost"],
        json.dumps({k: ghost[k] for k in ("ghost", "count")}),
    )

    phase(bench, wall, fixed, "fixed gun", FIRE_S)
    # A new ghost: the shots at the old one have made the game work out its owners.
    node(bench, SHOOTER, f"/ghost-watch?grid={wall}", "DELETE")
    wait_until(
        lambda: not state(bench, SHOOTER, wall)["present"],
        60,
        "node-2 drops the ghost of the wall",
    )
    watch(bench, wall)
    give(bench, wall, gunner)
    hits(bench, SHOOTER, reset=True)
    fire(bench, turret, TURRET_S)
    counters = settled(bench)
    bench.check(
        "own wall: the turret holds its fire",
        counters["sent"] == 0,
        json.dumps({"sent": counters["sent"]}),
    )
    give(bench, wall, target)
    phase(bench, wall, turret, "turret", TURRET_S)

    # Beyond the tolerance: node-2 keeps showing the wall where it was, node-1 moves it out of the line of fire.
    bench.cluster.handover_config({"ghost.testDelayMs": "600000"})
    time.sleep(1.0)
    node(bench, TARGET, f"/ghost-hit-test-move?grid={wall}&dx=30&dy=0&dz=0", "POST")
    # The first phase shot the wall's center block away: the fixed gun aims one block to the side.
    node(bench, SHOOTER, f"/ghost-hit-test-move?grid={fixed}&dx=-2.5&dy=0&dz=0", "POST")
    time.sleep(1.0)
    hits(bench, SHOOTER, reset=True)
    hits(bench, TARGET, reset=True)
    before = state(bench, TARGET, wall)
    fire(bench, fixed, FIRE_S)
    counters = settled(bench)
    after = state(bench, TARGET, wall)
    target_hits = hits(bench, TARGET)
    bench.record("beyond-tolerance-hits", {"node-2": counters, "node-1": target_hits})
    bench.check(
        "beyond the tolerance: node-1 rejects every hit",
        counters["sent"] > 0
        and counters["rejected"] == counters["sent"]
        and counters["accepted"] == 0,
        json.dumps(
            {key: counters[key] for key in ("sent", "accepted", "rejected", "failed")}
        ),
    )
    errors = [entry.get("errorMeters", 0) for entry in target_hits["recent"]]
    bench.check(
        "beyond the tolerance: the displayed pose was off by the move",
        bool(errors)
        and min(errors) > 25
        and target_hits["beyondTolerance"] == counters["sent"],
        f"error {min(errors, default=0):.1f} to {max(errors, default=0):.1f} m, {target_hits['beyondTolerance']} beyond",
    )
    bench.check(
        "beyond the tolerance: the wall on node-1 took no damage",
        total(after) == total(before),
        f"integrity {total(before):.0f} -> {total(after):.0f}",
    )
    bench.cluster.handover_config({"ghost.testDelayMs": "0"})


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-hits")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-HITS",
        "SE-2853: weapon hits on a ghost, applied by the node that simulates the grid",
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
