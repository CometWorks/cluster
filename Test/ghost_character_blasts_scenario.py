"""SE-3032: does an explosion hurt a player on foot whom another node simulates, as it does on one node?

    python Test/ghost_character_blasts_scenario.py [--kinds dose,near,direct,warhead,rules,off,pilot,kill,shell]
    (Test/'s virtualenv, host.env done; needs PLANET_WORLD_ARCHIVE)

WA + node-1 + node-2 on the Earth fixture, two stock clients. A hovers 30 m over the pole; its body is on node-1. B
rides a station on node-2, 40 m away. No grid of node-1 is near, so only A's ghost can bring a blast of node-2 to
node-1. Every blast happens twice: on node-2 ("across") and, as the control, on node-1 with the same setup.

The loss of health is measured on node-1 and compared with the game's own figure for the explosion node-1 had:
damage x (1 - (distance / radius)^2), by the distance from the center to the body's box. A blast that counted twice
loses twice that. The body takes a fraction of the damage (CharacterGeneralDamageModifier), so a deadly blast can be
measured without a death.

dose     a blast of 100 with a radius of 10 m, 5 m from A
near     a rocket into a wall, 3 m beside A
direct   a rocket at A: it explodes at the ghost. On one node its contact with the body does damage as well
warhead  a large warhead 10 m from A
rules    the dose from B under the friendly fire settings: none to an ally with the world's or the faction's switched
         off, the full loss to a stranger
off      explosion.relay=false: the dose and the warhead across cost nothing
pilot    A in an open cockpit of node-1, a warhead's damage 3 m in front of it from each node: the same loss. The
         puppet node-2 may show in the ghost's seat must not add to it.
kill     full damage: a direct rocket kills across and on one node, across it counts for B; a warhead kills and
         counts for nobody
shell    an artillery shell at the ghost flies on without exploding, as a shell does through the body it kills. The
         death itself needs the hit relay (GET /cluster/ghost-character-hits answers);
         without it A must stay unharmed.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_characters_scenario import (
    A,
    B,
    CONFIG,
    SOURCE,
    VIEWER,
    Site,
    add,
    gap,
    ghost,
    jetpack,
    node,
    source_row,
    status,
    steers,
    teleport,
)
from scenarios_core import _character_rows, _move_unit, _unit_of
from scenarios_planet import (
    _join_first,
    _poll,
    _start_client,
    _try,
    planet_template,
)

KINDS = (
    "dose",
    "near",
    "direct",
    "warhead",
    "rules",
    "off",
    "pilot",
    "kill",
    "shell",
)
# What fires, and the share of the damage A takes so that it lives.
WEAPONS = {
    "dose": (None, 1.0),
    "near": ("rocket", 0.2),
    "direct": ("rocket", 0.1),
    "warhead": ("warhead", 0.004),
    "shell": ("artillery", 1.0),
}
DOSE, DOSE_RADIUS, DOSE_METERS = 100, 10, 5
NEAR_M = 30
# Health points: a body that hovers moves by some centimeters, and a rocket's blast changes by 2.4 per centimeter
# at full damage 3.8 m away.
TOLERANCE = 5
ARMS = (("across", VIEWER), ("one node", SOURCE))


def body(bench) -> dict:
    return node(bench, SOURCE, f"/body-blast-test-state?client={A}")


def counters(bench, name: str) -> dict:
    return node(bench, name, "/ghost-missiles")["counters"]


def near(bench, name: str, at) -> list[dict]:
    seen = node(bench, name, "/ghost-hit-test-explosions")["explosions"]
    return [e for e in seen if not e["blockEffect"] and gap(e["at"], at) < NEAR_M]


def expected(explosion: dict, box: dict, share: float) -> float:
    """MyExplosion.ApplyVolumetricExplosionOnEntities for a character on foot."""
    apart = math.dist(
        explosion["at"],
        [
            min(max(v, low), high)
            for v, low, high in zip(explosion["at"], box["min"], box["max"])
        ],
    )
    part = apart / explosion["radius"]
    return 0.0 if part > 1 else explosion["damage"] * (1 - part * part) * share


def place(bench, at) -> dict:
    """A hovers at the point, at rest, and node-2 shows its ghost there. A dead A respawns first. Returns its state on node-1."""
    state = body(bench)
    if state.get("dead") or not state["present"]:
        respawn(bench)
    jetpack(bench.apis[A], True)
    teleport(bench, SOURCE, A, at)
    time.sleep(2)

    def still():
        first = body(bench)
        time.sleep(0.5)
        then, shown = body(bench), ghost(bench)
        return (
            then["present"]
            and gap(first["position"], then["position"]) < 0.02
            and shown
            and gap(shown["position"], then["position"]) < 0.1
            and then
        )

    return wait_until(still, 40, "A at rest in the air, with its ghost on node-2")


def setup(bench, kind: str, arm: str, owner: int, box: dict) -> list[int]:
    """The weapon of a kind on a node, in line with A. Returns its grids, the weapon first."""
    build = WEAPONS[kind][0]
    if build is None:
        return []
    x, y = ((box["min"][i] + box["max"][i]) / 2 for i in (0, 1))
    front = box["max"][2]
    grids = []

    def spawn(route: str, at_x: float, at_z: float, more: str) -> None:
        grids.append(
            node(
                bench,
                arm,
                f"/ghost-hit-test-{route}?x={at_x}&y={y}&z={at_z}&owner={owner}&{more}",
                "POST",
            )["grid"]
        )

    if kind == "warhead":
        spawn("gun", x, front + 10, "kind=warhead")
        return grids
    if kind == "near":
        x = box["max"][0] + 3
    spawn("gun", x, front + 20, f"kind={build}")
    if kind == "near":
        # Its front face is 1 m behind A.
        spawn("wall", x, box["min"][2] - 1 - 1.25, "static=true")
    node(bench, arm, f"/body-blast-test-aim?grid={grids[0]}&x={x}&y={y}", "POST")
    time.sleep(2)
    return grids


def blast(bench, at, kind: str, arm: str, owner: int, share=None, arrives=True) -> dict:
    """One explosion of the kind on a node, and what it did to A on node-1."""
    share = WEAPONS[kind][1] if share is None else share
    place(bench, at)
    grids = setup(bench, kind, arm, owner, body(bench))
    for name in (SOURCE, VIEWER):
        node(bench, name, "/ghost-hit-test-explosions?reset=true")
        node(bench, name, "/ghost-missiles?reset=true")
    survival(bench, True)
    before = node(
        bench, SOURCE, f"/body-blast-test-ready?client={A}&modifier={share}", "POST"
    )
    if before["dead"]:
        raise RuntimeError("A is dead before the blast")
    if grids:
        node(bench, arm, f"/ghost-hit-test-shoot?grid={grids[0]}", "POST")
    else:
        x, y = ((before["min"][i] + before["max"][i]) / 2 for i in (0, 1))
        node(
            bench,
            arm,
            f"/body-blast-test-explode?x={x}&y={y}&z={before['max'][2] + DOSE_METERS}"
            f"&radius={DOSE_RADIUS}&damage={DOSE}&client={B}",
            "POST",
        )
    if arrives:
        _poll(lambda: near(bench, SOURCE, before["position"]), 10, interval=0.1)
    else:
        time.sleep(4)
    # The game does the damage some frames after it adds the explosion, and a second one would follow by now.
    time.sleep(1.5)
    after = body(bench)
    survival(bench, False)
    seen = near(bench, SOURCE, before["position"])
    result = {
        "kind": kind,
        "node": arm,
        "loss": round(before["health"] - after["health"], 2),
        "expected": round(sum(expected(e, before, share) for e in seen), 2),
        "dead": after["dead"],
        "explosions": seen,
        "explosionsOnNode2": near(bench, VIEWER, before["position"]),
        "source": counters(bench, SOURCE)["bodyBlasts"],
        "viewer": counters(bench, VIEWER)["bodyBlasts"],
        "moved": round(gap(before["position"], after["position"]), 2),
    }
    bench.record(f"{kind}-{arm}-{time.monotonic():.0f}", result)
    print(f"  {kind} on {arm}: {json.dumps(result)}", flush=True)
    if grids:
        ids = ",".join(str(grid) for grid in grids)
        node(bench, arm, f"/ghost-test-close?grids={ids}", "POST")
        time.sleep(1)
    return result


def once(result: dict) -> bool:
    """One explosion on A's node, which cost what the game takes for it."""
    return (
        len(result["explosions"]) == 1
        and result["expected"] > 2 * TOLERANCE
        and abs(result["loss"] - result["expected"]) <= TOLERANCE
    )


def watch(bench) -> None:
    character = _poll(lambda: body(bench).get("character"), 30)
    node(
        bench,
        VIEWER,
        f"/ghost-character-watch?source={SOURCE}&character={character}",
        "POST",
    )


def survival(bench, on: bool) -> None:
    """The world is creative, where no player takes damage. node-1 is in survival only for a measurement, so A's
    jetpack doesn't run dry in between."""
    node(bench, SOURCE, f"/body-blast-test-mode?survival={str(on).lower()}", "POST")


def rules(bench, world: bool, faction: bool, allies: bool) -> None:
    for name in (SOURCE, VIEWER):
        node(
            bench,
            name,
            f"/body-blast-test-rules?a={A}&b={B}&world={world}&faction={faction}&allies={allies}".lower(),
            "POST",
        )


def respawn(bench) -> None:
    """A comes back after a death, with its body on node-1 and a ghost of it on node-2."""
    bench.wait_spawned(A)
    bench.ensure_gameplay_focus(A)
    for _ in range(3):
        # The dead body keeps its name for a while, and the new one may be on node-2.
        if _poll(
            lambda: body(bench).get("present")
            and not body(bench)["dead"]
            and source_row(bench)
            and steers(bench),
            20,
            interval=1,
        ):
            watch(bench)
            return
        _join_first(bench)
    raise RuntimeError("A has no living body on node-1 after its death")


def check_rules(bench, at, owner: int) -> None:
    for label, world, faction, allies in (
        ("the world's friendly fire off, B an ally", False, True, True),
        ("the faction's friendly fire off, B a member", True, False, True),
        ("the world's friendly fire off, B a stranger", False, True, False),
    ):
        rules(bench, world, faction, allies)
        result = blast(bench, at, "dose", VIEWER, owner)
        good = (
            len(result["explosions"]) == 1
            and abs(result["loss"]) < 0.5
            and result["source"]["spared"] == 1
            if allies
            else once(result) and result["source"]["spared"] == 0
        )
        bench.check(
            f"rules: {label}: {'no loss' if allies else 'the full loss'}",
            good,
            json.dumps(result)[:400],
        )
    rules(bench, True, True, False)


def check_pilot(bench, at, owner: int) -> None:
    # The game gives a pilot what is left of the damage when the cockpit is gone, so it takes a warhead's.
    losses = {}
    for label, arm in ARMS:
        place(bench, add(at, [0.0, 6.0, 0.0]))
        made = node(
            bench,
            SOURCE,
            f"/body-blast-test-seat?x={at[0]}&y={at[1]}&z={at[2]}&owner={owner}",
            "POST",
        )
        # Without unit.placement no node gets a list of the units to show: node-2 is told, once node-1 has the unit.
        wait_until(
            lambda: _unit_of(bench, SOURCE, made["grid"]), 30, "the cockpit's unit"
        )
        node(
            bench,
            VIEWER,
            f"/ghost-watch?source={SOURCE}&grid={made['grid']}&detail=full",
            "POST",
        )
        wait_until(
            lambda: node(bench, VIEWER, f"/ghost-hit-test-state?grid={made['grid']}")[
                "present"
            ],
            40,
            "node-2 shows the cockpit's grid as a ghost",
        )
        # A's client needs the whole grid before it controls it.
        time.sleep(3)
        node(
            bench,
            SOURCE,
            f"/body-blast-test-sit?client={A}&seat={made['seat']}",
            "POST",
        )
        wait_until(
            lambda: bench.apis[A].get_character().get("state") == "sitting",
            20,
            "A's client sits in the cockpit",
        )
        # The puppet comes a moment later, in a build that has puppets.
        time.sleep(3)
        for name in (SOURCE, VIEWER):
            node(bench, name, "/ghost-hit-test-explosions?reset=true")
        survival(bench, True)
        before = node(
            bench, SOURCE, f"/body-blast-test-ready?client={A}&modifier=0.004", "POST"
        )
        node(
            bench,
            arm,
            f"/body-blast-test-explode?x={at[0]}&y={at[1]}&z={at[2] + 3}"
            f"&radius=10&damage=15000&client={B}&blocks=true",
            "POST",
        )
        time.sleep(4)
        after = body(bench)
        survival(bench, False)
        result = {
            "loss": round(before["health"] - after["health"], 2),
            "seated": [before["seated"], after["seated"]],
            "explosions": len(near(bench, SOURCE, at)),
            "puppets": status(bench).get("pilots"),
        }
        bench.record(f"pilot-{arm}", result)
        print(f"  pilot on {arm}: {json.dumps(result)}", flush=True)
        losses[label] = result
        node(bench, VIEWER, "/ghost-watch", "DELETE")
        node(bench, SOURCE, f"/ghost-test-close?grids={made['grid']}", "POST")
        time.sleep(2)
    one, across = losses["one node"], losses["across"]
    bench.check(
        "pilot: a blast at a cockpit costs the pilot the same across as on one node, once",
        one["loss"] > 2 * TOLERANCE
        and abs(one["loss"] - across["loss"]) <= TOLERANCE
        and one["explosions"] == across["explosions"] == 1
        and one["seated"][0]
        and one["seated"] == across["seated"],
        json.dumps(losses)[:500],
    )


def check_kill(bench, at, owner: int) -> None:
    for kind, arm, credits in (
        ("direct", VIEWER, 1),
        ("warhead", VIEWER, 0),
        # On one node the shooter would have to be on node-1 as well: only the death is compared.
        ("direct", SOURCE, 0),
    ):
        result = blast(bench, at, kind, arm, owner, share=1.0)
        bench.check(
            f"kill: {kind} on {arm}: A dies, {'the kill counts for B' if credits else 'no told player gets the kill'}",
            result["dead"] and result["source"]["credits"] == credits,
            json.dumps(result)[:400],
        )


def check_shell(bench, at, owner: int) -> None:
    # The hit relay's own route, which a build without it does not have.
    relayed = _try(lambda: node(bench, SOURCE, "/ghost-character-hits")) is not None
    result = blast(bench, at, "shell", VIEWER, owner, arrives=False)
    bench.check(
        "shell: it goes through the ghost without exploding",
        result["viewer"]["ghostsPassed"] == 1
        and not result["explosions"]
        and not result["explosionsOnNode2"],
        json.dumps(result)[:400],
    )
    bench.check(
        (
            "shell: A dies by the hit relay"
            if relayed
            else "shell: no hit relay in this build, A is unharmed"
        ),
        result["dead"] if relayed else abs(result["loss"]) < 0.5,
        json.dumps(result)[:400],
    )
    control = blast(bench, at, "shell", SOURCE, owner, arrives=False)
    bench.check(
        "shell: on one node it kills A and does not explode",
        control["dead"] and not control["explosions"],
        json.dumps(control)[:400],
    )


def run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.record(
        "config",
        bench.cluster.handover_config({**CONFIG, "explosion.relay": "true"}),
    )
    site = Site(bench)
    _join_first(bench)
    # As in ghost_characters_scenario.py: a rejoin gives back a control assignment lost at the spawn.
    for attempt in range(3):
        if _poll(lambda: steers(bench), 15, interval=1):
            break
        bench.record(f"a-rejoin-{attempt}", source_row(bench))
        _join_first(bench)
    bench.check("node-1 applies the controls of A's client", steers(bench))
    _start_client(bench, B, 24159)
    bench.wait_spawned(B)
    bench.ensure_gameplay_focus(B)
    rows = _character_rows(bench)
    bench.check("A's body is on node-1", rows[A]["Node"] == SOURCE, json.dumps(rows[A]))

    # B onto a station of its own at the pole, pinned to node-2.
    home, b_node = site.at(0, 0, 1.0), rows[B]["Node"]
    owner = rows[B].get("Identity") or 0
    teleport(bench, b_node, B, home)
    station = int(
        node(
            bench,
            b_node,
            f"/trash-test-spawn?x={home[0] + 3}&y={home[1]}&z={home[2]}&static=true&owner={owner}",
            "POST",
        )["grid"]
    )
    carrier = wait_until(
        lambda: (unit := _unit_of(bench, b_node, station))
        and (_character_rows(bench).get(B) or {}).get("Carrier") == unit
        and unit,
        75,
        "B aboard its station",
    )
    _move_unit(bench, carrier, VIEWER)
    wait_until(
        lambda: (_character_rows(bench).get(B) or {}).get("Node") == VIEWER,
        75,
        "B's body on node-2",
    )
    # The weapons stay on the node that built them, however near they are to A.
    bench.cluster.handover_config({"unit.placement": "false"})
    watch(bench)

    at = site.at(0, -40, 30.0)
    for kind in ("dose", "near", "direct", "warhead"):
        if kind not in run.kinds:
            continue
        for label, arm in ARMS:
            result = blast(bench, at, kind, arm, owner)
            # The rocket's own contact with the body does damage as well, before it explodes; the damage relay
            # takes it across.
            contact = kind == "direct"
            bench.check(
                f"{kind}, {label}: one explosion on A's node, which costs A what the game takes for it"
                + (", and the contact's damage" if contact else ""),
                (
                    len(result["explosions"]) == 1
                    and result["loss"] >= result["expected"] - TOLERANCE
                    if contact
                    else once(result)
                ),
                json.dumps(result)[:400],
            )
    if "rules" in run.kinds:
        check_rules(bench, at, owner)
    if "off" in run.kinds:
        bench.cluster.handover_config({"explosion.relay": "false"})
        time.sleep(1)
        for kind in ("dose", "warhead"):
            result = blast(bench, at, kind, VIEWER, owner, arrives=False)
            bench.check(
                f"off: {kind} across with explosion.relay=false costs A nothing",
                not result["explosions"]
                and len(result["explosionsOnNode2"]) == 1
                and abs(result["loss"]) < 0.5,
                json.dumps(result)[:400],
            )
        bench.cluster.handover_config({"explosion.relay": "true"})
        time.sleep(1)
    if "pilot" in run.kinds:
        check_pilot(bench, at, owner)
    if "kill" in run.kinds:
        check_kill(bench, at, owner)
    if "shell" in run.kinds:
        check_shell(bench, at, owner)

    stopped = [
        f"{name}: {line.strip()[:300]}"
        for name in (SOURCE, VIEWER)
        if (log := bench.run_root / f"{name}.log").exists()
        for line in log.read_text(errors="replace").splitlines()
        if "game loop exception" in line or "not applied: malformed" in line
    ]
    bench.check(
        "no game loop exception and no refused explosion",
        not stopped,
        "; ".join(stopped)[:400],
    )
    bench.exercised(kinds=list(run.kinds))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--kinds", default=",".join(KINDS))
    arguments = parser.parse_args()
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-character-blasts")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    run.kinds = [kind for kind in arguments.kinds.split(",") if kind]
    if unknown := set(run.kinds) - set(KINDS):
        parser.error("unknown kinds: " + ", ".join(sorted(unknown)))
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-CHARACTER-BLASTS",
        "SE-3032: explosions at a player on foot whom another node simulates",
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
