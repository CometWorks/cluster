"""SE-2860: missiles and explosions between two nodes.

    python Test/ghost_missiles_scenario.py [--kinds rocket,railgun,warhead]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Rockets, shells, railgun slugs and torpedoes are all MyMissile: they hit by Havok
contact, and a ghost has no body. For each weapon the rig builds the same shot twice, 300 m from a 5 x 5 armor wall
four blocks deep on node-1 (GhostHitTestHarness):

- reference: the gun on node-1 as well, so the game alone decides the damage;
- across: the gun on node-2, which shows the wall as a ghost. node-2 hands the missile to node-1 at launch.

Each gun fires one shot, without scatter: the harness sets the weapons' shot deviation to zero in this world, since a
blast's damage depends on where it is (two rockets of one node differed by 2 % to 29 % with the launcher's 0.1
degrees). Per weapon it checks that node-2 sent one missile and node-1 took it, that node-1 told
node-2 of its end, that the wall across took damage, that both walls lost the same blocks and their total integrity
differs by at most TOLERANCE (the blast and the penetration have no randomness at a square hit; the deformation of the
blocks around a destroyed one does), that node-1 saw as many explosions at the wall across as at the reference wall,
that node-2 got those explosions for its clients, and that the gun's grid on node-2 took no damage.

"warhead" detonates an armed large warhead 15 m in front of the wall, on node-2 and for the reference on node-1: the
blast reaches the wall on node-1 through the explosion relay, with the same damage; "close" does it with 5 m between
the faces. node-1 shows node-2's warhead as a ghost, inside the blast: that ghost must stay silent (an armed warhead
that a blast can't remove answers it with its own explosion up to half a second later), so node-1 has one explosion at
the wall, as at the reference, and neither node's game loop throws. "bare" does it at 8 m. "shield" and "sorted" do it
at 8 m with a plate of the warhead's node behind the wall: the ghost wall shields node-2's plate as the wall shields
the plate on one node. For the wall itself the stock game has two answers there, since it gives a block the damage of
the first chain of blocks that reaches it and takes the grids in its pruning tree's order: a plate taken before the
wall walks the wall from behind and the wall loses fewer blocks (44 against 73 measured). "shield" runs with that
order and accepts both answers for a wall whose node has the plate; "sorted" switches explosion.nearestGridFirst on,
with which the plate changes nothing for the wall: both walls lose the blocks of the "bare" walls. After every shot
node-2's ghost of the wall has to show the wall's blocks and integrities. "lock" fires a torpedo with a lock on the
wall from 600 m and 150 m to the side, so only a homing torpedo hits: it homes on node-1, and node-2 gets its turns
for its clients. "silent" has an armed warhead of each node 10 m apart, with explosion.relay off so node-2's survives:
node-1's goes off next to its ghost of node-2's, and that ghost neither explodes nor changes; then, with the relay on
again, node-2's real warhead is detonated and explodes once, on node-2 and by the relay on node-1. The last phases
switch missile.handover, explosion.relay and ghost.damageFeed off: the rocket stays on node-2, the warhead's blast
stays there too and the wall is untouched, as before SE-2860; without the feed the ghost stays as it was built.

--stall repeats the kinds of --stall-kinds with node-1 stopped (SIGSTOP) for STALL_S seconds while node-2 fires: the
reference shot is over by then, and the same checks have to hold, so each missile and each blast did its damage exactly
once although node-2 got no answer for seconds. --flood posts FLOOD batches without content to node-1 at once and asks
for its state meanwhile: the batches take a few frames together, not a frame each, and the control listener answers.

The plain torpedo is fired without a lock, so it flies straight: the harness switches the launcher's "require target
lock" off, with which a launcher loaded with seeking ammunition holds fire. A gun that can't fire fails the shoot call
with the game's reason. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import signal
import sys
import threading
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_hits_scenario import SHOOTER, TARGET, node, state, total, unit

KINDS = (
    "rocket",
    "artillery",
    "assault",
    "railgun",
    "torpedo",
    "warhead",
    "close",
    "bare",
    "shield",
    "sorted",
    "lock",
    "silent",
)
# What the harness builds for a kind, how far from the wall and how far to the side.
SETUP = {
    "warhead": ("warhead", 15, 0),
    # 5 m between the faces of the warhead and the wall.
    "close": ("warhead", 7.5, 0),
    "bare": ("warhead", 8, 0),
    "shield": ("warhead", 8, 0),
    "sorted": ("warhead", 8, 0),
    "lock": ("torpedo", 600, 150),
}
# The kinds that detonate a warhead: no missile, no gun.
BLASTS = ("warhead", "close", "bare", "shield", "sorted")
# The kinds with a plate behind the wall: "shield" with the game's order of the grids, "sorted" nearest first.
PLATED = ("shield", "sorted")
# With node-1 stopped. Not the lock: its hit point depends on where the turn ends, so it can't show a double.
STALL_KINDS = ("rocket", "artillery", "assault", "railgun", "torpedo", "warhead")
# Behind the wall and its battery, inside the blast of a warhead 8 m in front of the wall.
WITNESS_Z = -13
WALL_Z = 40000
DISTANCE = 300
DEPTH = 4
# Between the walls of two weapons, and between the reference and the shot across: far beyond every blast.
SPACING = 400
REFERENCE_Y = 2000
TOLERANCE = 0.02
# Longer than the 2 s after which the sender used to put a missile back, with the 2 s a railgun takes to fire.
STALL_S = 5.0
FLOOD = 600
NEAR_M = 60
CONFIG = {
    "offline.enabled": "false",
    "unit.placement": "false",
    "missile.handover": "true",
    "explosion.relay": "true",
    "explosion.ghostShield": "true",
    "ghost.damageFeed": "true",
    "explosion.nearestGridFirst": "false",
}


def missiles(bench, name: str, reset: bool = False) -> dict:
    return node(bench, name, "/ghost-missiles" + ("?reset=true" if reset else ""))


def explosions_near(bench, name: str, at: tuple[float, float, float]) -> list[dict]:
    """The explosions the node had near the point, without the effects of destroyed blocks: the game adds those
    on the node that destroys the block only."""
    seen = node(bench, name, "/ghost-hit-test-explosions")["explosions"]
    return [
        item
        for item in seen
        if not item["blockEffect"]
        and sum((a - b) ** 2 for a, b in zip(item["at"], at)) ** 0.5 <= NEAR_M
    ]


def thrown(bench) -> list[str]:
    """The exceptions that stopped a node's game loop."""
    found = []
    for name in (TARGET, SHOOTER):
        log = bench.run_root / f"{name}.log"
        if log.exists():
            found += [
                f"{name}: {line.strip()[:300]}"
                for line in log.read_text(errors="replace").splitlines()
                if "game loop exception" in line
            ]
    return found


def pair(bench, kind: str, index: int, gun_node: str, y: float, owners: dict) -> dict:
    """A wall on node-1 and a gun of the kind 300 m in front of it on gun_node."""
    x = index * SPACING
    build, distance, side = SETUP.get(kind, (kind, DISTANCE, 0))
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
        f"/ghost-hit-test-gun?x={x + side}&y={y}&z={WALL_Z + distance}&kind={build}&owner={owners[gun_node]}",
        "POST",
    )["grid"]
    unit(bench, gun_node, gun, f"the {kind}")
    made = {"wall": wall, "gun": gun, "at": (x, y, WALL_Z)}
    if kind in PLATED:
        # A plate of the warhead's node behind the wall: the wall is between it and the blast.
        made["witness"] = node(
            bench,
            gun_node,
            f"/ghost-hit-test-wall?x={x}&y={y}&z={WALL_Z + WITNESS_Z}&depth=1&owner={owners[gun_node]}",
            "POST",
        )["grid"]
        # On the wall's node the plate rests within unit.restJoinMeters of the wall's battery and joins the wall's
        # unit at once: there it never shows as a unit of its own.
        if gun_node != TARGET:
            unit(bench, gun_node, made["witness"], "the plate behind the wall")
    return made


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


def quiet(bench, kind: str) -> None:
    """Waits until the shot across left node-2, no missile flies on either node and every end was delivered. A shot
    leaves the barrel some time after the trigger (2 s for the large railgun). The reference gun was triggered first
    and has the same delay, so it has fired by then too.
    """
    left = "explosionsSent" if kind in BLASTS else "sent"
    wait_until(
        lambda: missiles(bench, SHOOTER)["counters"][left] >= 1,
        15,
        f"{kind}: the shot across left node-2",
    )

    def done():
        one, two = missiles(bench, TARGET), missiles(bench, SHOOTER)
        return (
            one["flying"] == 0
            and two["flying"] == 0
            and one["counters"]["endsSent"] <= two["counters"]["endsApplied"]
        )

    time.sleep(0.5)
    wait_until(done, 40, "the missiles ended")
    # A destroyed block deforms and damages its neighbors after the step.
    time.sleep(1.0)


def lost(before: dict, after: dict) -> set[str]:
    return set(before["blocks"]) - set(after["blocks"])


def pictured(bench, wall: int, seconds: float = 10) -> str | None:
    """Waits until node-2's ghost of the wall has the blocks and integrities of the wall on node-1. Returns what
    differs when it never gets there.
    """
    deadline = time.time() + seconds
    while True:
        real = state(bench, TARGET, wall)["blocks"]
        ghost = state(bench, SHOOTER, wall).get("blocks", {})
        off = sorted(
            cell
            for cell in set(real) | set(ghost)
            if abs(real.get(cell, -1) - ghost.get(cell, -1)) > 1
        )
        if not off:
            return None
        if time.time() > deadline:
            return (
                f"{len(off)} of {len(real)} cells differ, first {off[0]}: "
                f"node-1 {real.get(off[0])}, ghost {ghost.get(off[0])}"
            )
        time.sleep(0.5)


def stalled_shot(bench, reference: dict, shot: dict) -> dict:
    """The reference shot, and after it the shot across while node-1 stands still."""
    fired = {"reference": shoot(bench, TARGET, reference["gun"])}
    # The large railgun fires 2 s after the trigger, the slowest missile flies 300 m in 3 s.
    time.sleep(8.0)
    pid = bench.cluster._node_pid(TARGET)
    os.kill(pid, signal.SIGSTOP)
    try:
        fired["across"] = shoot(bench, SHOOTER, shot["gun"])
        time.sleep(STALL_S)
    finally:
        os.kill(pid, signal.SIGCONT)
    return fired


def weapon(bench, kind: str, index: int, owners: dict, stall: bool = False) -> None:
    reference = pair(bench, kind, index, TARGET, REFERENCE_Y, owners)
    shot = across(bench, kind, index, owners)
    time.sleep(2.0)  # the guns' power and the ghosts' first poses
    if kind == "lock":
        node(
            bench,
            TARGET,
            f"/ghost-hit-test-lock?grid={reference['gun']}&target={reference['wall']}",
            "POST",
        )
        node(
            bench,
            SHOOTER,
            f"/ghost-hit-test-lock?grid={shot['gun']}&target={shot['wall']}",
            "POST",
        )
    for name in (TARGET, SHOOTER):
        missiles(bench, name, reset=True)
        node(bench, name, "/ghost-hit-test-explosions?reset=true")
    before = {
        "reference": state(bench, TARGET, reference["wall"]),
        "across": state(bench, TARGET, shot["wall"]),
    }
    if kind not in BLASTS:
        before["gun"] = state(bench, SHOOTER, shot["gun"])
    if kind in PLATED:
        before["plate"] = state(bench, TARGET, reference["witness"])
        before["plate across"] = state(bench, SHOOTER, shot["witness"])
        # Whether node-1 shows node-2's plate as a ghost: only then it takes part in the blast on node-1.
        ghost_plate = state(bench, TARGET, shot["witness"]).get("present", False)
        bench.record(f"{kind}-plate-on-node-1", {"ghost": ghost_plate})
    walls = {"reference": reference, "across": shot}
    if stall:
        fired = stalled_shot(bench, reference, shot)
    else:
        fired = {
            "reference": shoot(bench, TARGET, reference["gun"]),
            "across": shoot(bench, SHOOTER, shot["gun"]),
        }
    quiet(bench, kind)
    if stall:
        # A missile put back on node-2 crosses again half a second later.
        time.sleep(3.0)
        quiet(bench, kind)
    after = {name: state(bench, TARGET, made["wall"]) for name, made in walls.items()}
    if kind not in BLASTS:
        after["gun"] = state(bench, SHOOTER, shot["gun"])
    if kind in PLATED:
        after["plate"] = state(bench, TARGET, reference["witness"])
        after["plate across"] = state(bench, SHOOTER, shot["witness"])
    blast = kind in BLASTS
    if stall:
        kind = f"stall-{kind}"
    sender, receiver = missiles(bench, SHOOTER), missiles(bench, TARGET)
    bench.record(
        f"{kind}",
        {"fired": fired, "node-2": sender, "node-1": receiver},
    )
    sent, got = sender["counters"], receiver["counters"]
    damage = {name: total(before[name]) - total(after[name]) for name in before}
    gone = {name: lost(before[name], after[name]) for name in walls}
    blasts = {
        "reference": explosions_near(bench, TARGET, reference["at"]),
        "across": explosions_near(bench, TARGET, shot["at"]),
        "node-2": explosions_near(bench, SHOOTER, shot["at"]),
    }
    bench.record(f"{kind}-explosions", blasts)
    if blast:
        bench.check(
            f"{kind}: node-2 sent its explosion and node-1 applied it",
            sent["explosionsSent"] >= 1
            and got["explosionsApplied"] >= 1
            and sent["explosionsLost"] + got["explosionsRefused"] == 0,
            json.dumps({"node-2": sent, "node-1": got}),
        )
        bench.check(
            f"{kind}: node-1 had one explosion at the wall across, as at the reference: its ghost of the warhead "
            "stayed silent",
            len(blasts["across"]) == len(blasts["reference"]) == 1,
            f"reference {len(blasts['reference'])}, across {len(blasts['across'])}",
        )
        bench.check(
            f"{kind}: no game loop exception on either node",
            not thrown(bench),
            "; ".join(thrown(bench)),
        )
    else:
        handed_over(bench, kind, sent, got, receiver)
        bench.check(
            f"{kind}: node-2 got the explosions at the wall for its clients",
            len(blasts["node-2"]) == len(blasts["across"])
            and got["explosionsSent"] >= len(blasts["across"])
            and sent["explosionsApplied"] >= len(blasts["across"]),
            f"on node-1 {len(blasts['across'])}, on node-2 {len(blasts['node-2'])}",
        )
        bench.check(
            f"{kind}: the gun's grid on node-2 took no damage",
            damage["gun"] == 0 and not lost(before["gun"], after["gun"]),
            f"integrity lost {damage['gun']:.0f}",
        )
    bench.check(
        f"{kind}: the reference on node-1 damaged its wall",
        damage["reference"] > 0,
        f"integrity lost {damage['reference']:.0f}",
    )
    bench.check(
        f"{kind}: the wall across took the damage on node-1",
        damage["across"] > 0,
        f"integrity lost {damage['across']:.0f}",
    )
    bench.check(
        f"{kind}: node-1 saw as many explosions at the wall across as at the reference wall",
        len(blasts["across"]) == len(blasts["reference"]),
        f"reference {len(blasts['reference'])}, across {len(blasts['across'])}",
    )
    difference = pictured(bench, shot["wall"])
    fed, shown = (missiles(bench, name)["counters"] for name in (TARGET, SHOOTER))
    bench.check(
        f"{kind}: node-2's ghost of the wall shows the damage",
        difference is None
        and shown["damageCellsApplied"] > 0
        and shown["damageRefused"] + fed["damageRefused"] == 0,
        difference
        or f"cells sent {fed['damageCellsSent']}, applied {shown['damageCellsApplied']}",
    )
    if kind in PLATED:
        plates = {
            name: lost(before[name], after[name]) for name in ("plate", "plate across")
        }
        bench.check(
            f"{kind}: on one node the wall shields the plate behind it (else the setup proves nothing)",
            len(plates["plate"]) < before["plate"]["count"],
            f"lost {len(plates['plate'])} of {before['plate']['count']} blocks",
        )
        bench.check(
            f"{kind}: node-2's plate behind the ghost wall lost the same blocks",
            plates["plate across"] == plates["plate"],
            f"one node {sorted(plates['plate'])}, behind the ghost {sorted(plates['plate across'])}",
        )
        bench.check(
            f"{kind}: and the same integrity within 2 % of the plate's",
            abs(damage["plate across"] - damage["plate"])
            <= TOLERANCE * total(before["plate"]),
            f"one node {damage['plate']:.0f}, behind the ghost {damage['plate across']:.0f}",
        )
    if kind == "lock":
        # A homing torpedo's hit point depends on where its turn ends: the walls are compared loosely.
        bench.check(
            "lock: node-2 got the torpedo's turns for its clients",
            sent["turnsApplied"] >= 1,
            f"turns applied on node-2 {sent['turnsApplied']}",
        )
        return
    if kind == "shield":
        either_order(bench, gone, {"reference": True, "across": ghost_plate})
        return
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
    if kind == "bare":
        weapon.bare = gone
    if kind == "sorted":
        bench.check(
            "sorted: nearest grid first, the plate behind the wall changes nothing in front of it: each wall lost "
            "the blocks of the wall without a plate",
            gone == weapon.bare,
            "; ".join(
                f"{name}: {len(weapon.bare[name])} without the plate, {len(gone[name])} with it"
                for name in walls
            ),
        )


# What the walls of "bare" lost, for "shield" and "sorted" to compare with.
weapon.bare = None


def either_order(bench, gone: dict, plate: dict) -> None:
    """The walls of "shield", with the game's order of the grids. A wall whose node has no plate behind it loses what
    the bare wall lost. With the plate there, real or ghost, the game has two answers: the bare wall's when it takes
    the wall first, and fewer blocks behind the front layer when it takes the plate first (the plate's chains reach
    the wall's blocks from behind, through more armor). Which one it is depends on the node's pruning tree.
    """
    front = {f"{x},{y},0" for x in range(-2, 3) for y in range(-2, 3)}
    for name, lost_ in gone.items():
        bare = weapon.bare[name]
        label = f"shield: the {name} wall lost what the bare wall lost"
        if plate[name]:
            label += (
                ", or its front layer and fewer blocks behind it: its node has the plate, and the game's result "
                "depends on whether its pruning tree returns the plate or the wall first "
                "(explosion.nearestGridFirst takes that out, see sorted)"
            )
        else:
            label += ": its node does not have the plate"
        detail = f"{len(bare)} without the plate, {len(lost_)} with it"
        if len(lost_) < len(bare):
            detail += ", the plate was taken first"
        elif lost_ != bare:
            detail += f", other blocks: {sorted(lost_ ^ bare)}"
        bench.check(
            label,
            lost_ == bare
            or (plate[name] and front <= lost_ and len(lost_) <= len(bare)),
            detail,
        )


def silent(bench, index: int, owners: dict) -> None:
    """An explosion of node-1 next to node-1's ghost of an armed warhead of node-2, then that warhead itself."""
    bench.cluster.handover_config({"explosion.relay": "false"})
    made = across(bench, "warhead", index, owners)
    theirs, at = made["gun"], made["at"]
    # 10 m behind node-2's warhead, seen from the wall: inside each other's blast (23 m).
    mine = node(
        bench,
        TARGET,
        f"/ghost-hit-test-gun?x={at[0]}&y={at[1]}&z={at[2] + 25}&kind=warhead&owner={owners[TARGET]}",
        "POST",
    )["grid"]
    unit(bench, TARGET, mine, "node-1's warhead")
    time.sleep(2.0)
    for name in (TARGET, SHOOTER):
        missiles(bench, name, reset=True)
        node(bench, name, "/ghost-hit-test-explosions?reset=true")
    ghost = state(bench, TARGET, theirs)
    shoot(bench, TARGET, mine)
    # An armed warhead that answers a blast goes off within half a second, and does its damage 40 ms later.
    time.sleep(2.0)
    blasts = explosions_near(bench, TARGET, at)
    bench.record("silent-explosions", blasts)
    after = state(bench, TARGET, theirs)
    bench.check(
        "silent: node-1 had its own warhead's explosion and no other",
        len(blasts) == 1,
        json.dumps(blasts),
    )
    bench.check(
        "silent: node-1's ghost of node-2's warhead is as it was",
        ghost.get("ghost") is True
        and after.get("ghost") is True
        and after["blocks"] == ghost["blocks"],
        json.dumps({"before": ghost.get("blocks"), "after": after.get("blocks")}),
    )
    real = state(bench, SHOOTER, theirs)
    bench.check(
        "silent: node-2's warhead is untouched (explosion.relay is off)",
        real["present"] and real.get("count") == 2 and real.get("damaged") == 0,
        json.dumps({key: real.get(key) for key in ("present", "count", "damaged")}),
    )
    bench.cluster.handover_config({"explosion.relay": "true"})
    for name in (TARGET, SHOOTER):
        missiles(bench, name, reset=True)
        node(bench, name, "/ghost-hit-test-explosions?reset=true")
    shoot(bench, SHOOTER, theirs)
    quiet(bench, "warhead")
    sent, got = (missiles(bench, name)["counters"] for name in (SHOOTER, TARGET))
    blasts = {name: explosions_near(bench, name, at) for name in (SHOOTER, TARGET)}
    bench.record("silent-detonated", {"node-2": sent, "node-1": got, "blasts": blasts})
    bench.check(
        "silent: node-2's real warhead explodes once when detonated, there and by the relay on node-1",
        sent["explosionsSent"] == 1
        and got["explosionsApplied"] == 1
        and got["explosionsSent"] == 0
        and len(blasts[SHOOTER]) == 1
        and len(blasts[TARGET]) == 1
        and not state(bench, SHOOTER, theirs)["present"],
        json.dumps({"node-2": sent, "node-1": got}),
    )
    bench.check(
        "silent: no game loop exception on either node",
        not thrown(bench),
        "; ".join(thrown(bench)),
    )


def handed_over(bench, kind: str, sent: dict, got: dict, receiver: dict) -> None:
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


def flood(bench) -> None:
    """FLOOD batches at once from a node that isn't there, and node-1's state asked for meanwhile."""
    control = next(n.control for n in bench.cluster.config.nodes if n.node_id == TARGET)
    first = time.time_ns()

    def post(number: int) -> None:
        request = urllib.request.Request(
            f"http://{control}/cluster/ghost-weapons",
            data=json.dumps({"Source": "rig", "Seq": first + number}).encode(),
            headers={"Content-Type": "application/json"},
        )
        urllib.request.urlopen(request, timeout=60).read()

    waits: list[float] = []
    over = threading.Event()

    def ask() -> None:
        while not over.is_set():
            asked = time.monotonic()
            node(bench, TARGET, "/node-state")
            waits.append(time.monotonic() - asked)
            time.sleep(0.02)

    asking = threading.Thread(target=ask)
    asking.start()
    started = time.monotonic()
    try:
        with ThreadPoolExecutor(100) as pool:
            list(pool.map(post, range(FLOOD)))
    finally:
        over.set()
        asking.join()
    took = time.monotonic() - started
    bench.record("flood", {"seconds": took, "node-state": waits})
    bench.check(
        f"flood: {FLOOD} batches take less than half the time of a frame each",
        took < FLOOD / 60 / 2,
        f"{took:.2f} s, {FLOOD / took:.0f} batches a second",
    )
    bench.check(
        "flood: node-1's control listener answers meanwhile within 0.5 s",
        max(waits) < 0.5,
        f"slowest of {len(waits)} answers {max(waits) * 1000:.0f} ms",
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
    bench.cluster.handover_config(
        {"missile.handover": "true", "explosion.relay": "false"}
    )
    blast = across(bench, "warhead", index + 1, owners)
    time.sleep(2.0)
    missiles(bench, SHOOTER, reset=True)
    before = state(bench, TARGET, blast["wall"])
    shoot(bench, SHOOTER, blast["gun"])
    time.sleep(3.0)
    after = state(bench, TARGET, blast["wall"])
    sent = missiles(bench, SHOOTER)
    bench.check(
        "explosion.relay off: the warhead's blast stays on node-2 and the wall is untouched",
        sent["counters"]["explosionsSent"] == 0
        and not sent["explosions"]
        and total(after) == total(before),
        json.dumps(sent["counters"]),
    )
    bench.cluster.handover_config(
        {"explosion.relay": "true", "ghost.damageFeed": "false"}
    )
    plain = across(bench, "rocket", index + 2, owners)
    time.sleep(2.0)
    # Both: quiet() compares the ends node-1 sent with the ones node-2 applied.
    for name in (TARGET, SHOOTER):
        missiles(bench, name, reset=True)
    before = state(bench, TARGET, plain["wall"])
    ghost = state(bench, SHOOTER, plain["wall"])
    shoot(bench, SHOOTER, plain["gun"])
    quiet(bench, "rocket")
    time.sleep(2.0)
    bench.check(
        "ghost.damageFeed off: the rocket damages the wall and node-2's ghost stays as it was",
        total(state(bench, TARGET, plain["wall"])) < total(before)
        and state(bench, SHOOTER, plain["wall"])["blocks"] == ghost["blocks"],
        json.dumps(missiles(bench, SHOOTER)["counters"]),
    )
    bench.cluster.handover_config({"ghost.damageFeed": "true"})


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
        if kind == "silent":
            silent(bench, index, owners)
        elif kind == "sorted":
            # The nodes read the switch once a second; the setup of the walls takes longer.
            bench.cluster.handover_config({"explosion.nearestGridFirst": "true"})
            weapon(bench, kind, index, owners)
            bench.cluster.handover_config({"explosion.nearestGridFirst": "false"})
        else:
            weapon(bench, kind, index, owners)
    if run.kinds:
        switched_off(bench, len(run.kinds), owners)
    for index, kind in enumerate(run.stall_kinds, len(run.kinds) + 3):
        weapon(bench, kind, index, owners, stall=True)
    if run.flood:
        flood(bench)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--kinds", default=",".join(KINDS))
    parser.add_argument("--stall", action="store_true")
    parser.add_argument("--stall-kinds", default=",".join(STALL_KINDS))
    parser.add_argument("--flood", action="store_true")
    arguments = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-missiles")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    run.kinds = [kind for kind in arguments.kinds.split(",") if kind]
    run.stall_kinds = (
        [kind for kind in arguments.stall_kinds.split(",") if kind]
        if arguments.stall
        else []
    )
    run.flood = arguments.flood
    # The kinds with a plate compare their walls with the bare ones.
    plated = [index for index, kind in enumerate(run.kinds) if kind in PLATED]
    if plated and "bare" not in run.kinds[: plated[0]]:
        run.kinds.insert(plated[0], "bare")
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
