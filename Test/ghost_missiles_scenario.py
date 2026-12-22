"""SE-2860: missiles at a ghost, handed to the node that simulates the grid.

    python Test/ghost_missiles_scenario.py [--kinds rocket,railgun]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Rockets, shells, railgun slugs and torpedoes are all MyMissile: they hit by Havok
contact, and a ghost has no body. For each weapon the rig builds the same shot twice, 300 m from a 5 x 5 armor wall
four blocks deep on node-1 (GhostHitTestHarness):

- reference: the gun on node-1 as well, so the game alone decides the damage;
- across: the gun on node-2, which shows the wall as a ghost. node-2 hands the missile to node-1 at launch.

Each gun fires one shot. Per weapon it checks that node-2 sent one missile and node-1 took it, that node-1 told
node-2 of its end, that the wall across took damage, that both walls lost the same blocks and their total integrity
differs by at most TOLERANCE (the blast and the penetration have no randomness at a square hit; the deformation of the
blocks around a destroyed one does), that node-1 saw as many explosions at the wall across as at the reference wall,
and that the gun's grid on node-2 took no damage. The last phase switches missile.handover off: the rocket stays on
node-2 and the wall is untouched, as before SE-2860.

The torpedo is fired without a lock, so it flies straight. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_hits_scenario import SHOOTER, TARGET, node, state, total, unit

KINDS = ("rocket", "artillery", "assault", "railgun", "torpedo")
WALL_Z = 40000
DISTANCE = 300
DEPTH = 4
# Between the walls of two weapons, and between the reference and the shot across: far beyond every blast.
SPACING = 400
REFERENCE_Y = 2000
TOLERANCE = 0.02
NEAR_M = 60
CONFIG = {
    "offline.enabled": "false",
    "unit.placement": "false",
    "missile.handover": "true",
}


def missiles(bench, name: str, reset: bool = False) -> dict:
    return node(bench, name, "/ghost-missiles" + ("?reset=true" if reset else ""))


def explosions_near(bench, name: str, at: tuple[float, float, float]) -> list[dict]:
    seen = node(bench, name, "/ghost-hit-test-explosions")["explosions"]
    return [
        item
        for item in seen
        if sum((a - b) ** 2 for a, b in zip(item["at"], at)) ** 0.5 <= NEAR_M
    ]


def pair(bench, kind: str, index: int, gun_node: str, y: float, owners: dict) -> dict:
    """A wall on node-1 and a gun of the kind 300 m in front of it on gun_node."""
    x = index * SPACING
    wall = node(
        bench,
        TARGET,
        f"/ghost-hit-test-wall?x={x}&y={y}&z={WALL_Z}&depth={DEPTH}&owner={owners[TARGET]}",
        "POST",
    )["grid"]
    unit(bench, TARGET, wall, f"the {kind} wall")
    gun = node(
        bench,
        gun_node,
        f"/ghost-hit-test-gun?x={x}&y={y}&z={WALL_Z + DISTANCE}&kind={kind}&owner={owners[gun_node]}",
        "POST",
    )["grid"]
    unit(bench, gun_node, gun, f"the {kind}")
    return {"wall": wall, "gun": gun, "at": (x, y, WALL_Z)}


def across(bench, kind: str, index: int, owners: dict) -> dict:
    """The pair with the gun on node-2: each node shows the other's grid as a ghost, with the source's ids, as the
    ghosts of units have them, so node-1 finds the launcher block by the missile's launcher id.
    """
    made = pair(bench, kind, index, SHOOTER, 0, owners)
    node(
        bench,
        SHOOTER,
        f"/ghost-watch?source={TARGET}&grid={made['wall']}&detail=full&keepIds=true",
        "POST",
    )
    node(
        bench,
        TARGET,
        f"/ghost-watch?source={SHOOTER}&grid={made['gun']}&detail=full&keepIds=true",
        "POST",
    )
    wait_until(
        lambda: state(bench, SHOOTER, made["wall"])["present"]
        and state(bench, TARGET, made["gun"])["present"],
        60,
        f"{kind}: both nodes show the other's grid as a ghost",
    )
    return made


def shoot(bench, name: str, gun: int) -> dict:
    return node(bench, name, f"/ghost-hit-test-shoot?grid={gun}", "POST")


def quiet(bench) -> None:
    """Waits until no missile flies on either node and every end was delivered."""

    def done():
        one, two = missiles(bench, TARGET), missiles(bench, SHOOTER)
        return (
            one["flying"] == 0
            and two["flying"] == 0
            and one["counters"]["endsSent"] <= two["counters"]["endsApplied"]
        )

    time.sleep(1.0)
    wait_until(done, 40, "the missiles ended")
    # A destroyed block deforms and damages its neighbors after the step.
    time.sleep(1.0)


def lost(before: dict, after: dict) -> set[str]:
    return set(before["blocks"]) - set(after["blocks"])


def weapon(bench, kind: str, index: int, owners: dict) -> None:
    reference = pair(bench, kind, index, TARGET, REFERENCE_Y, owners)
    shot = across(bench, kind, index, owners)
    time.sleep(2.0)  # the guns' power and the ghosts' first poses
    for name in (TARGET, SHOOTER):
        missiles(bench, name, reset=True)
        node(bench, name, "/ghost-hit-test-explosions?reset=true")
    before = {
        "reference": state(bench, TARGET, reference["wall"]),
        "across": state(bench, TARGET, shot["wall"]),
        "gun": state(bench, SHOOTER, shot["gun"]),
    }
    fired = {
        "reference": shoot(bench, TARGET, reference["gun"]),
        "across": shoot(bench, SHOOTER, shot["gun"]),
    }
    quiet(bench)
    after = {
        "reference": state(bench, TARGET, reference["wall"]),
        "across": state(bench, TARGET, shot["wall"]),
        "gun": state(bench, SHOOTER, shot["gun"]),
    }
    sender, receiver = missiles(bench, SHOOTER), missiles(bench, TARGET)
    bench.record(
        f"{kind}",
        {"fired": fired, "node-2": sender, "node-1": receiver},
    )
    sent, got = sender["counters"], receiver["counters"]
    bench.check(
        f"{kind}: node-2 handed one missile to node-1",
        sent["sent"] == 1
        and sent["accepted"] == 1
        and sent["refused"] + sent["failed"] + sent["putBack"] == 0,
        json.dumps(sent),
    )
    arrival = next((entry for entry in receiver["recent"] if entry.get("placed")), {})
    bench.check(
        f"{kind}: node-1 built it and raised the launcher's event on its ghost of the gun",
        got["arrived"] == 1 and got["turnedAway"] == 0 and arrival.get("shown") is True,
        json.dumps({"counters": got, "arrival": arrival}),
    )
    bench.check(
        f"{kind}: node-1 told node-2 of the missile's end",
        got["endsSent"] == 1 and sent["endsApplied"] == 1,
        f"ends sent {got['endsSent']}, applied {sent['endsApplied']}",
    )
    damage = {name: total(before[name]) - total(after[name]) for name in before}
    bench.check(
        f"{kind}: the reference shot on node-1 damaged its wall",
        damage["reference"] > 0,
        f"integrity lost {damage['reference']:.0f}",
    )
    bench.check(
        f"{kind}: the wall across took the damage on node-1",
        damage["across"] > 0,
        f"integrity lost {damage['across']:.0f}",
    )
    gone = {name: lost(before[name], after[name]) for name in ("reference", "across")}
    bench.check(
        f"{kind}: both walls lost the same blocks",
        gone["reference"] == gone["across"],
        f"reference {sorted(gone['reference'])}, across {sorted(gone['across'])}",
    )
    spread = abs(damage["across"] - damage["reference"]) / max(damage["reference"], 1)
    bench.check(
        f"{kind}: the damage is equal within {TOLERANCE:.0%} (a double would be twice)",
        spread <= TOLERANCE,
        f"reference {damage['reference']:.0f}, across {damage['across']:.0f}, off by {spread:.1%}",
    )
    blasts = {
        "reference": explosions_near(bench, TARGET, reference["at"]),
        "across": explosions_near(bench, TARGET, shot["at"]),
        "node-2": explosions_near(bench, SHOOTER, shot["at"]),
    }
    bench.record(f"{kind}-explosions", blasts)
    bench.check(
        f"{kind}: node-1 saw as many explosions at the wall across as at the reference wall",
        len(blasts["across"]) == len(blasts["reference"]),
        f"reference {len(blasts['reference'])}, across {len(blasts['across'])}, on node-2 {len(blasts['node-2'])}",
    )
    bench.check(
        f"{kind}: the gun's grid on node-2 took no damage",
        damage["gun"] == 0 and not lost(before["gun"], after["gun"]),
        f"integrity lost {damage['gun']:.0f}",
    )


def switched_off(bench, index: int, owners: dict) -> None:
    bench.cluster.handover_config({"missile.handover": "false"})
    shot = across(bench, "rocket", index, owners)
    time.sleep(2.0)
    missiles(bench, SHOOTER, reset=True)
    before = state(bench, TARGET, shot["wall"])
    shoot(bench, SHOOTER, shot["gun"])
    time.sleep(8.0)  # a rocket's lifetime is 6 s
    after = state(bench, TARGET, shot["wall"])
    sent = missiles(bench, SHOOTER)
    bench.check(
        "missile.handover off: the rocket stays on node-2 and the wall is untouched",
        sent["counters"]["sent"] == 0
        and not sent["enabled"]
        and total(after) == total(before),
        json.dumps(sent["counters"]),
    )
    bench.cluster.handover_config({"missile.handover": "true"})


def run(bench) -> None:
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    owners = {
        SHOOTER: node(
            bench, SHOOTER, "/identity-test-create?name=ghost-missile-gunner", "POST"
        )["identityId"],
        TARGET: node(
            bench, TARGET, "/identity-test-create?name=ghost-missile-target", "POST"
        )["identityId"],
    }
    for index, kind in enumerate(run.kinds):
        weapon(bench, kind, index, owners)
    switched_off(bench, len(run.kinds), owners)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--kinds", default=",".join(KINDS))
    arguments = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-missiles")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    run.kinds = [kind for kind in arguments.kinds.split(",") if kind]
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-MISSILES",
        "SE-2860: missiles at a ghost, handed to the node that simulates the grid",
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
