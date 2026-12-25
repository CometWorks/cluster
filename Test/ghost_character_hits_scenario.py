"""SE-3032: is a player on foot of another node hurt as one of the shooter's own node?

    python Test/ghost_character_hits_scenario.py [rifle,kill,guns,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture, two stock clients. Client A is the victim: node-1 simulates its body, and
node-2 shows a ghost of it. Every weapon is fired twice at A: by node-1 at the body itself (the control: one node, no
relay) and by node-2 at the ghost. The test plugin records each `MyCharacter.DoDamage` on node-1's characters, which is
where both end, so the rows compare what the game got: the damage type, the ammunition, the damage of one call and the
health it cost. The recorder fills A's health up before each call and lets one call take 90 at most, so nothing kills.

Rows: a fixed gatling gun, a gatling and an interior turret that find A by themselves, the same turrets with A a
neutral and a faction mate, an assault cannon's shell (its contact damage; the blast is the explosion relay's), a ship that rams A at
25 m/s, a turret at a running A (refusals by the tolerance), client B's rifle and grinder, a faction with friendly fire
off, forged records, the relay off, and a kill by B's rifle with its credit.
"""

from __future__ import annotations

import json
import random
import sys
import threading
import time
import traceback
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from ghost_characters_scenario import (
    A,
    B,
    CONFIG,
    RIFLE,
    SOURCE,
    VIEWER,
    Site,
    add,
    gap,
    ghost,
    jetpack,
    land,
    seen,
    node,
    source_row,
    status,
    steers,
    teleport,
)
from scenarios_core import _character_rows, _move_unit, _unit_of
from scenarios_planet import _join_first, _poll, _start_client, _try, planet_template

GRINDER = "AngleGrinderItem"
# Over the feet: the chest, and up through the head.
HEIGHTS = (1.0, 1.4, 1.55, 1.7)
# What the game calls them in hand (HandItems.sbc).
IN_HAND = {RIFLE: "/RifleGun", GRINDER: "/AngleGrinder"}
RELAY = "/ghost-character-hits"
# Between the feet of the two: the grinder hit in every run up to 2.77 m, and in none from 3.19 m on.
GRINDER_REACH_M = 2.9


def relay(bench, name: str, reset: bool = False) -> dict:
    return node(bench, name, RELAY + ("?reset=true" if reset else ""))


def arm(bench, heal: bool = True) -> None:
    """Empties the damage recorder of node-1 and the relay counters of both nodes."""
    node(
        bench,
        SOURCE,
        f"/character-damage-test?heal={str(heal).lower()}",
        "POST",
    )
    for name in (SOURCE, VIEWER):
        relay(bench, name, reset=True)


def outcome(bench, victim: int) -> dict:
    """What A took since `arm`, by damage type, and the relay's counters of both nodes."""
    time.sleep(1)
    recorded = node(bench, SOURCE, "/character-damage-test")
    shown, truth = relay(bench, VIEWER), relay(bench, SOURCE)
    hits = [hit for hit in recorded["hits"] if hit["victim"] == victim]
    kinds = {}
    for hit in hits:
        kind = kinds.setdefault(
            hit["type"], {"calls": 0, "applied": 0, "damage": 0.0, "lost": 0.0}
        )
        kind["calls"] += 1
        kind["applied"] += hit["applied"]
        kind["damage"] = round(kind["damage"] + hit["damage"], 2)
        kind["lost"] = round(kind["lost"] + hit["before"] - hit["after"], 2)
    # One bullet's damage: a relayed record may hold two of one frame.
    counts = {
        (hit["type"], round(hit["damage"], 2)): hit["count"] for hit in truth["recent"]
    }
    each = sorted(
        {
            round(
                hit["damage"] / counts.get((hit["type"], round(hit["damage"], 2)), 1),
                2,
            )
            for hit in hits
            if hit["type"] != "Environment"
        }
    )
    return {
        "types": kinds,
        "each": each,
        "ammo": sorted({hit["ammo"] or "" for hit in hits}),
        "by": sorted({hit["by"] or "" for hit in hits}),
        "kills": recorded["kills"],
        "first": hits[:3],
        "series": [
            [hit["ms"] - hits[0]["ms"], hit["type"], round(hit["damage"], 1)]
            for hit in hits[:60]
        ],
        "records": truth["recent"][-10:],
        "sender": {key: value for key, value in shown.items() if key != "recent"},
        "receiver": {key: value for key, value in truth.items() if key != "recent"},
    }


def lost(result: dict, kind: str) -> float:
    return result["types"].get(kind, {}).get("lost", 0.0)


def calls(result: dict, kind: str) -> int:
    return result["types"].get(kind, {}).get("calls", 0)


def total(result: dict) -> float:
    return sum(damage for _, _, damage in result["series"])


def brief(control: dict, across: dict) -> str:
    keep = ("types", "each", "ammo")
    return json.dumps(
        {
            "control": {key: control[key] for key in keep},
            "across": {key: across[key] for key in keep},
            "refused": across["receiver"]["refused"],
            "notRelayed": across["sender"]["notRelayed"],
        }
    )


class Range:
    """A hovers 30 m over the ground, 40 m from B, and a gun of either node shoots at it."""

    def __init__(self, bench, api_a, site: Site):
        self.bench, self.api, self.site = bench, api_a, site
        self.center = site.at(0, -40, 30.0)

    def hover(self) -> list[float]:
        """A in the air near the range's center, each time 4 m or more from the last place, so no ghost is shot at
        where it was shot at before; returns the middle of its body."""
        self.hovers = getattr(self, "hovers", 0) + 1
        spot = add(self.center, [(0.0, 4.0, -4.0)[self.hovers % 3], 0.0, 0.0])
        jetpack(self.api, True)
        teleport(self.bench, SOURCE, A, spot)
        _poll(
            lambda: gap(self.api.get_character()["position"], spot) < 1.5,
            10,
            interval=0.3,
        )
        time.sleep(1.5)
        here = self.api.get_character()
        return add(here["position"], here.get("up") or [0.0, 1.0, 0.0])

    def gun(self, name: str, kind: str, at, owner: int, neutrals: bool = True) -> int:
        return int(
            node(
                self.bench,
                name,
                f"/ghost-hit-test-gun?x={at[0]}&y={at[1]}&z={at[2]}&kind={kind}&owner={owner}"
                f"&neutrals={str(neutrals).lower()}",
                "POST",
            )["grid"]
        )

    def close(self, name: str, grid: int) -> None:
        node(self.bench, name, f"/ghost-test-close?grids={grid}", "POST")

    def fire(self, name: str, grid: int, seconds: float) -> None:
        # A second "on" half way: a gun that was not working yet at the first has power by then.
        for _ in range(2):
            node(self.bench, name, f"/ghost-hit-test-fire?grid={grid}&on=true", "POST")
            time.sleep(seconds / 2)
        node(self.bench, name, f"/ghost-hit-test-fire?grid={grid}&on=false", "POST")

    def shoot(
        self,
        name: str,
        kind: str,
        owner: int,
        seconds: float = 3,
        neutrals: bool = True,
        moving: bool = False,
        heal: bool = True,
    ) -> dict:
        """One weapon of one node at A; returns what A took."""
        chest = self.hover()
        turret = kind in ("turret", "interior")
        grid = self.gun(
            name,
            kind,
            add(chest, [15.0, -1.0, 25.0] if turret else [0.0, 0.0, 20.0]),
            owner,
            neutrals,
        )
        try:
            time.sleep(2)
            arm(self.bench, heal)
            victim = self.api.get_character()["entityId"]
            if moving:
                self.weave(lambda: self.fire(name, grid, seconds))
                self.bench.record(f"path-{name}-{time.monotonic():.0f}", self.path)
            elif kind == "assault":
                node(self.bench, name, f"/ghost-hit-test-shoot?grid={grid}", "POST")
                time.sleep(seconds)
            else:
                self.fire(name, grid, seconds)
            return outcome(self.bench, victim)
        finally:
            self.close(name, grid)

    def weave(self, act) -> None:
        """A flies left and right, 12 m each way, while `act` runs; the ghost's path is kept in `path`."""
        here = self.api.get_character()["position"]
        stop = threading.Event()
        self.path = []

        def watch():
            while not stop.is_set():
                shown, row = ghost(self.bench) or {}, source_row(self.bench)
                self.path.append(
                    [shown.get("position"), shown.get("speed"), row.get("position")]
                )
                time.sleep(0.1)

        def fly():
            side = 6.0
            while not stop.is_set():
                self.api.character_move_to(
                    *add(here, [side, 0.0, 0.0]), speed="fly", timeout=2
                )
                side = -side

        pilot = threading.Thread(target=fly, daemon=True)
        pilot.start()
        watcher = threading.Thread(target=watch, daemon=True)
        watcher.start()
        try:
            act()
        finally:
            stop.set()
            pilot.join(timeout=10)
            watcher.join(timeout=10)

    def ram(self, name: str, owner: int, speed: float = 25) -> dict:
        """A ship flies into A. The game hurts nobody below 17 m/s of relative speed."""
        chest = self.hover()
        victim = self.api.get_character()["entityId"]
        arm(self.bench)
        grid = int(
            node(
                self.bench,
                name,
                f"/ghost-hit-test-wall?x={chest[0]}&y={chest[1]}&z={chest[2] + 15}&owner={owner}&static=false",
                "POST",
            )["grid"]
        )
        try:
            node(
                self.bench,
                name,
                f"/ghost-hit-test-velocity?grid={grid}&vx=0&vy=0&vz={-speed}",
                "POST",
            )
            # Not longer: a ship A stands on moves to B's node with A when their players meet.
            time.sleep(1.2)
            self.close(name, grid)
            return outcome(self.bench, victim)
        finally:
            self.close(name, grid)


def both(bench, label: str, act) -> tuple[dict, dict]:
    """`act(node)` on node-1 at the body itself, then on node-2 at its ghost."""
    control = act(SOURCE)
    across = act(VIEWER)
    bench.record(label, {"control": control, "across": across})
    print(f"  {label}: {brief(control, across)}", flush=True)
    return control, across


def hand(bench, api_b, target, tool: str, seconds: float) -> None:
    """B aims its hand weapon or tool at a point and uses it: a tool is held, a rifle clicked, aimed anew each time."""
    clicks = round(seconds / 0.4) if tool == RIFLE else 1
    for _ in range(clicks):
        api_b.character_look_at(*target, tolerance=0.7)
        time.sleep(0.1)
        api_b.character_primary_action(True)
        time.sleep(0.2 if tool == RIFLE else seconds)
        api_b.character_primary_action(False)
        time.sleep(0.2)


def equip(bench, name: str, api, client: int, subtype: str) -> None:
    held = lambda: IN_HAND[subtype] in str(  # noqa: E731
        (api.get_character().get("weapon") or {}).get("definition")
    )
    if held():
        return
    _try(
        lambda: node(
            bench,
            name,
            f"/test/character-item?client={client}&subtype={subtype}&amount=1",
            "POST",
        )
    )
    for _ in range(4):
        time.sleep(2)
        _try(lambda: api.character_equip(subtype))
        if _poll(held, 5, interval=0.5):
            return
    raise ClusterError(f"client {client} does not hold a {subtype}")


def forged(
    bench, hit: dict, source: str = VIEWER, seq: int | None = None
) -> str | None:
    """Posts one record to node-1 as `source` would; returns the reason of the refusal."""
    control = next(n.control for n in bench.cluster.config.nodes if n.node_id == SOURCE)
    answer = bench.cluster.post(
        "/cluster/ghost-weapons",
        control,
        body={
            "Source": source,
            "Seq": seq or random.getrandbits(48),
            "CharacterHits": [hit],
        },
    )
    results = answer.get("CharacterHits") or []
    return results[0].get("Refused") if results else None


def ticks() -> int:
    """DateTime.UtcNow.Ticks."""
    return int(time.time() * 10_000_000) + 621_355_968_000_000_000


def run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    site = Site(bench)

    # ---- A alone on node-1, B aboard a station that is moved between the nodes
    api_a, _ = _join_first(bench)
    for _ in range(3):
        if _poll(lambda: steers(bench), 15, interval=1):
            break
        api_a, _ = _join_first(bench)
    api_b = _start_client(bench, B, 24159)
    bench.wait_spawned(B)
    bench.ensure_gameplay_focus(B)
    rows = _character_rows(bench)
    a_identity, b_identity = (rows[c].get("Identity") or 0 for c in (A, B))
    bench.check(
        "A's body is on node-1 and takes its controls",
        rows[A]["Node"] == SOURCE and steers(bench),
        json.dumps(rows[A]),
    )
    home, b_node = site.at(0, 0, 1.0), rows[B]["Node"]
    teleport(bench, b_node, B, home)
    station = int(
        node(
            bench,
            b_node,
            f"/trash-test-spawn?x={home[0] + 3}&y={home[1]}&z={home[2]}&static=true&owner={b_identity}",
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

    def b_on(name: str) -> None:
        _move_unit(bench, carrier, name)
        wait_until(
            lambda: (_character_rows(bench).get(B) or {}).get("Node") == name,
            75,
            f"B's body on {name}",
        )
        time.sleep(3)

    def shown() -> dict | None:
        """The ghost of A on node-2; the Registry's list builds it, a watch is the fallback."""
        entry = _poll(lambda: ghost(bench), 25, interval=0.3)
        if not entry:
            character = api_a.get_character()["entityId"]
            node(
                bench,
                VIEWER,
                f"/ghost-character-watch?source={SOURCE}&character={character}",
                "POST",
            )
            entry = _poll(lambda: ghost(bench), 15, interval=0.3)
        return entry

    def by_hand(name: str, tool: str, distance: float, heights, seconds) -> list[dict]:
        """B's hand weapon at A standing in front of it, one result per height aimed at."""
        equip(bench, name, api_b, B, tool)
        for attempt in range(4):
            # Nearer each time: A may slide away from B while it lands on the slope.
            spot = site.at(0, -distance + 0.3 * attempt, 0.5)
            land(bench, api_a, spot)
            time.sleep(1.5)
            place = source_row(bench).get("position")
            shooter = api_b.get_character()["position"]
            if (
                place
                and gap(place, spot) < 6
                and (tool != GRINDER or gap(place, shooter) < GRINDER_REACH_M)
            ):
                break
            # Seen after the weaving row: A fell through the terrain, and B's tool had nothing in reach.
            falls.append(
                {
                    "node": name,
                    "tool": tool,
                    "spot": spot,
                    "body": place,
                    "shooter": shooter,
                }
            )
            bench.record("falls", falls)
            print(f"  A not in place: {falls[-1]}", flush=True)
        else:
            bench.check(f"setup: A stands in reach of B's {tool} on {name}", False)
        victim, results = api_a.get_character()["entityId"], []
        for height in heights:
            arm(bench)
            feet = api_a.get_character()["position"]
            hand(bench, api_b, add(feet, [0.0, height, 0.0]), tool, seconds)
            results.append(outcome(bench, victim))
            results[-1]["places"] = {
                "body": source_row(bench).get("position"),
                "ghost": (ghost(bench) or {}).get("position"),
                "shooter": api_b.get_character()["position"],
            }
        return results

    controls, falls = {}, []
    lane = Range(bench, api_a, site)
    # Rows by name on the command line, all without.
    wanted = lambda stage: (  # noqa: E731
        not sys.argv[1:] or stage.__name__ in sys.argv[1].split(",")
    )

    def hand_controls() -> None:
        """B's rifle and grinder at A, both on node-1."""
        b_on(SOURCE)
        arm(bench)
        controls["rifle"] = by_hand(SOURCE, RIFLE, 4, HEIGHTS, 3)
        controls["grinder"] = by_hand(SOURCE, GRINDER, 1.6, (1.2,), 2)
        print(json.dumps({k: [r["types"] for r in v] for k, v in controls.items()}))

    def revive() -> None:
        """A alive on node-1. The body it respawned in may be on either node; the rows need it on node-1."""
        nonlocal api_a
        _try(lambda: bench.wait_spawned(A, 120))
        for _ in range(3):
            if source_row(bench) and _poll(lambda: steers(bench), 15, interval=1):
                break
            api_a, _ = _join_first(bench)
        lane.api = api_a
        shown()

    def rifle() -> None:
        """Body and head, B on node-2."""
        rifle_control = controls["rifle"]
        rifle_across = by_hand(VIEWER, RIFLE, 4, HEIGHTS, 3)
        bench.record("rifle", {"control": rifle_control, "across": rifle_across})
        each = lambda results: sorted(  # noqa: E731
            {value for result in results for value in result["each"]}
        )
        bench.check(
            "B's rifle hurts A across nodes as on one, body and head",
            len(each(rifle_control)) == 2 and each(rifle_across) == each(rifle_control),
            json.dumps(
                {
                    "control": [r["types"] for r in rifle_control],
                    "across": [r["types"] for r in rifle_across],
                    "each": [each(rifle_control), each(rifle_across)],
                    "refused": [r["receiver"]["refused"] for r in rifle_across],
                }
            ),
        )

    def kill() -> None:
        """B's rifle until A is dead, then A's respawn."""
        land(bench, api_a, site.at(0, -4, 0.5))
        equip(bench, VIEWER, api_b, B, RIFLE)
        victim = api_a.get_character()["entityId"]
        arm(bench, heal=False)
        feet = api_a.get_character()["position"]
        is_dead = lambda: (ghost(bench) or {}).get("dead")  # noqa: E731
        for _ in range(15):
            hand(bench, api_b, add(feet, [0.0, 1.0, 0.0]), RIFLE, 0.8)
            if is_dead():
                break
        dead = _poll(is_dead, 10, interval=0.2)
        client = _try(api_a.get_character) or {}
        shown_to_b = seen(api_b, api_b.get_character()["entityId"], feet)
        bench.screenshot(B, "kill-as-b-sees-it")
        killed = outcome(bench, victim)
        bench.record("kill", killed | {"client": client, "shownToB": shown_to_b})
        bench.check(
            "B's rifle kills A across nodes: dead on node-1, on A's client and on the ghost B sees",
            bool(dead) and client.get("state") == "dead",
            json.dumps(
                {
                    "ghost": bool(dead),
                    "client": client.get("state"),
                    "shownToB": shown_to_b,
                }
            )[:600],
        )
        bench.check(
            "the kill is B's: node-1's factions hear of a kill by B, once, and node-2 credits it",
            killed["kills"] == [{"victim": a_identity, "killer": b_identity}]
            and killed["sender"]["killsCredited"] == 1,
            json.dumps(
                {
                    "kills": killed["kills"],
                    "credited": killed["sender"]["killsCredited"],
                    "types": killed["types"],
                }
            ),
        )
        bench.check(
            "A respawns after it",
            bool(_try(lambda: bench.wait_spawned(A, 120))),
        )

    def guns() -> None:
        """Ship weapons, at the body and at the ghost."""
        for kind, label in (
            ("fixed", "a fixed gatling gun"),
            ("turret", "a gatling turret"),
            ("interior", "an interior turret"),
        ):
            control, across = both(
                bench, kind, lambda name: lane.shoot(name, kind, b_identity)
            )
            bench.check(
                f"{label} hurts A across nodes as on one: the same damage per bullet",
                lost(control, "Bullet") > 0
                and lost(across, "Bullet") > 0
                and set(across["each"]) <= set(control["each"])
                and across["ammo"] == control["ammo"]
                and not across["receiver"]["refused"],
                brief(control, across),
            )

    def forgeries() -> None:
        """Records no honest node sends."""
        arm(bench)
        lane.hover()
        # The body's own place: the client's may be a step off after the teleport.
        here = source_row(bench)["position"]
        victim = api_a.get_character()["entityId"]

        def hit(**changes) -> dict:
            return {
                "Victim": victim,
                "Type": "Bullet",
                "Damage": 30,
                "Count": 1,
                "Attacker": 0,
                "Grid": 0,
                "Player": b_identity,
                "Ammo": "SmallCaliber",
                "From": add(here, [0.0, 0.0, 20.0]),
                "Shown": here,
                "WallTicks": ticks(),
            } | changes

        answers = {
            "plain": forged(bench, hit()),
            "wrong node": forged(bench, hit(), "node-3"),
            "out of range": forged(bench, hit(From=add(here, [0.0, 0.0, 5000.0]))),
            "too much damage": forged(bench, hit(Damage=3000)),
            "shown elsewhere": forged(bench, hit(Shown=add(here, [0.0, 5.0, 0.0]))),
            "explosion": forged(bench, hit(Type="Explosion")),
            "suicide": forged(bench, hit(Type="Suicide")),
            "no such character": forged(bench, hit(Victim=42)),
            "too many": forged(bench, hit(Count=1001, Damage=1001)),
        }
        bench.record("forged", answers)
        arm(bench)
        seq = random.getrandbits(48)
        for _ in range(3):
            forged(bench, hit(), seq=seq)
        repeated = outcome(bench, victim)
        bench.record("repeated", repeated)
        bench.check(
            "a batch that comes three times hurts A once",
            calls(repeated, "Bullet") == 1 and repeated["receiver"]["received"] == 1,
            json.dumps([repeated["types"], repeated["receiver"]["received"]]),
        )
        bench.check(
            "node-1 takes a plain record and refuses the forged ones, each with its reason",
            answers
            == {
                "plain": None,
                "wrong node": "attacker not on the sender",
                "out of range": "out of range",
                "too much damage": "damage above the weapon's",
                "shown elsewhere": "beyond the tolerance",
                "explosion": "type not relayed",
                "suicide": "type not relayed",
                "no such character": "not simulated here",
                "too many": "rate",
            },
            json.dumps(answers),
        )

    def relay_off() -> None:
        """The off switch."""
        bench.cluster.handover_config({"ghostCharacter.hitRelay": "false"})
        time.sleep(1)
        try:
            off = lane.shoot(VIEWER, "fixed", b_identity)
        finally:
            bench.cluster.handover_config({"ghostCharacter.hitRelay": "true"})
        bench.record("relay-off", off)
        bench.check(
            "ghostCharacter.hitRelay=false: the ghost is hit, A takes nothing and nothing is sent",
            off["sender"]["calls"] > 0
            and off["sender"]["recordsSent"] == 0
            and not off["types"].get("Bullet"),
            json.dumps({"sender": off["sender"], "types": off["types"]}),
        )

    def ram() -> None:
        """A ship flies into A, just above the speed that hurts and well above, judged by the worst of three on one node."""
        for speed in (21, 50):
            control, across = (
                [lane.ram(name, b_identity, speed) for _ in range(3)]
                for name in (SOURCE, VIEWER)
            )
            bench.record(f"ram-{speed}", {"control": control, "across": across})
            most = max(total(run) for run in control)
            bench.check(
                f"a ship that rams A at {speed} m/s hurts it across nodes, never more than on one",
                # One more for the rounding of the series; the weakest call is 16.
                all(0 < total(run) <= most + 1 for run in across),
                json.dumps(
                    {
                        "control": [total(run) for run in control],
                        "across": [total(run) for run in across],
                        "controlSeries": [run["series"] for run in control],
                        "records": [
                            [[hit["count"], hit["damage"]] for hit in run["records"]]
                            for run in across
                        ],
                        "notRelayed": [run["sender"]["notRelayed"] for run in across],
                    }
                ),
            )

    def grinder() -> None:
        """B's grinder, B on node-2."""
        grinder_control = controls["grinder"]
        grinder_across = by_hand(VIEWER, GRINDER, 1.6, (1.2,), 2)
        bench.record("grinder", {"control": grinder_control, "across": grinder_across})
        bench.check(
            "B's grinder hurts A across nodes as on one",
            calls(grinder_control[0], "Grind") > 0
            and 0.5
            < lost(grinder_across[0], "Grind")
            / max(1, lost(grinder_control[0], "Grind"))
            < 2,
            brief(grinder_control[0], grinder_across[0]),
        )

    def rocket() -> None:
        """One shell each, without the refill: the game gives a shell a damage of at most the health it meets."""
        control = lane.shoot(SOURCE, "assault", b_identity, heal=False)
        revive()
        across = lane.shoot(VIEWER, "assault", b_identity, heal=False)
        bench.record("shell", {"control": control, "across": across})
        revive()
        bench.check(
            "one shell's contact kills A across nodes as on one, for the same health",
            lost(control, "Rocket") > 0
            and lost(across, "Rocket") == lost(control, "Rocket")
            # The game reports a kill for every call on the body, on one node too.
            and 0 < len(across["kills"]) <= len(control["kills"]),
            json.dumps(
                {
                    "control": [control["series"], control["types"], control["kills"]],
                    "across": [across["series"], across["types"], across["kills"]],
                }
            ),
        )

    def weaving() -> None:
        """A turret at a flying A, three times from each node: the hits of one run differ by a third on one node too."""
        arms = {}
        for name in (SOURCE, VIEWER):
            arms[name] = []
            for _ in range(3):
                result = lane.shoot(name, "turret", b_identity, 6, moving=True)
                gaps = [
                    gap(shown, real) for shown, _, real in lane.path if shown and real
                ]
                result["ghostGap"] = [
                    round(sum(gaps) / max(1, len(gaps)), 2),
                    round(max(gaps, default=0), 2),
                ]
                arms[name].append(result)
        control, across = arms[SOURCE], arms[VIEWER]
        bench.record("weaving", {"control": control, "across": across})
        hits = {
            name: [calls(run, "Bullet") for run in runs] for name, runs in arms.items()
        }
        refused = sum(sum(run["receiver"]["refused"].values()) for run in across)
        received = sum(run["receiver"]["recordsReceived"] for run in across)
        detail = json.dumps(
            {
                "hits": hits,
                "ghostGap": [run["ghostGap"] for run in across],
                "sent": [run["sender"]["calls"] for run in across],
                "refused": refused,
            }
        )
        print(f"  weaving: {detail}", flush=True)
        bench.check(
            "a weaving A is hit across nodes, few hits are refused",
            all(hits[VIEWER]) and refused <= 0.1 * max(1, received),
            detail,
        )

    def warhead_credit() -> None:
        """A warhead of B's kills A with both on node-1: the game names no killer, so none is expected across nodes."""
        b_on(SOURCE)
        chest = lane.hover()
        grid = lane.gun(SOURCE, "warhead", add(chest, [0.0, 0.0, 10.5]), b_identity)
        try:
            time.sleep(2)
            arm(bench, heal=False)
            victim = api_a.get_character()["entityId"]
            node(bench, SOURCE, f"/ghost-hit-test-shoot?grid={grid}", "POST")
            time.sleep(3)
            result = outcome(bench, victim)
        finally:
            lane.close(SOURCE, grid)
        bench.record("warhead-credit", result)
        bench.check(
            "a warhead's kill counts for nobody on one node",
            bool(result["kills"]) and all(k["killer"] == 0 for k in result["kills"]),
            json.dumps({"kills": result["kills"], "types": result["types"]}),
        )
        revive()

    def factions() -> None:
        """A neutral, a faction mate, and friendly fire off."""
        faction = {}
        for tag, founder in (("GHA", a_identity), ("GHB", b_identity)):
            node(
                bench,
                SOURCE,
                f"/faction-test-create?founderId={founder}&tag={tag}&name=Hits-{tag}",
                "POST",
            )
            faction[tag] = wait_until(
                lambda: all(
                    (
                        _try(lambda: node(bench, n, f"/faction-test-status?tag={tag}"))
                        or {}
                    ).get("exists")
                    for n in (SOURCE, VIEWER)
                )
                and node(bench, SOURCE, f"/faction-test-status?tag={tag}")["factionId"],
                30,
                f"faction {tag} on both nodes",
            )
        node(
            bench,
            SOURCE,
            f"/faction-test-relation?fromFactionId={faction['GHA']}&toFactionId={faction['GHB']}&reputation=0",
            "POST",
        )
        relation = lambda name: node(  # noqa: E731
            bench, name, "/faction-test-status?tag=GHA&otherTag=GHB"
        ).get("relation")
        _poll(lambda: {relation(SOURCE), relation(VIEWER)} == {"Neutral"}, 20)
        bench.record("relation", [relation(SOURCE), relation(VIEWER)])

        def spared(label: str) -> None:
            for kind in ("turret", "interior"):
                control, across = both(
                    bench,
                    f"{label}-{kind}",
                    lambda name: lane.shoot(name, kind, b_identity, neutrals=False),
                )
                bench.check(
                    f"an {kind} turret leaves a {label} alone on both nodes",
                    not control["types"].get("Bullet")
                    and across["sender"]["calls"] == 0
                    and not across["types"].get("Bullet"),
                    brief(control, across),
                )

        spared("neutral")
        node(bench, SOURCE, f"/faction-test-remove?factionId={faction['GHA']}", "POST")
        joined = node(
            bench,
            SOURCE,
            f"/character-damage-test-join?factionId={faction['GHB']}&identityId={a_identity}",
            "POST",
        )
        mates = lambda name: a_identity in node(  # noqa: E731
            bench, name, "/faction-test-status?tag=GHB"
        ).get("members")
        bench.record("joined", joined)
        bench.check(
            "A joined B's faction on both nodes",
            bool(_poll(lambda: mates(SOURCE) and mates(VIEWER), 20)),
            json.dumps(joined),
        )
        spared("faction mate")

        for name in (SOURCE, VIEWER):
            node(
                bench,
                name,
                f"/character-damage-test-friendly-fire?factionId={faction['GHB']}&on=false",
                "POST",
            )
        mate = by_hand(VIEWER, RIFLE, 4, (1.0,), 1.2)[0]
        bench.record("friendly-fire-off", mate)
        bench.check(
            "the faction's friendly fire off: B's shots reach node-1 and hurt nobody",
            mate["receiver"]["friendlyFire"] > 0
            and mate["receiver"]["applied"] == 0
            and not mate["types"].get("Bullet"),
            json.dumps(mate["receiver"]),
        )
        for name in (SOURCE, VIEWER):
            node(
                bench,
                name,
                f"/character-damage-test-friendly-fire?factionId={faction['GHB']}&on=true",
                "POST",
            )

    def attempt(stage) -> None:
        """A row that breaks is a failed check, and the rows after it still run."""
        print(f"== {stage.__name__}", flush=True)
        try:
            stage()
        except Exception as error:
            bench.record(f"broken-{stage.__name__}", traceback.format_exc())
            bench.check(f"{stage.__name__} ran to its end", False, repr(error)[:600])

    attempt(hand_controls)
    bench.record("hand-controls", controls)
    # Off B's station, which takes the bodies beside it along to node-2.
    land(bench, api_a, site.at(0, -40, 1.0))
    time.sleep(2)
    b_on(VIEWER)
    entry = shown()
    bench.check("node-2 shows a ghost of A", bool(entry), json.dumps(entry)[:300])
    if not entry:
        bench.record("status", status(bench))
        return
    for stage in (rifle, kill):
        if wanted(stage):
            attempt(stage)
    if wanted(kill):
        revive()
    bench.check(
        "the new body has its ghost on node-2",
        bool(shown()),
        json.dumps({"row": source_row(bench), "status": status(bench)})[:600],
    )
    for stage in (
        guns,
        forgeries,
        relay_off,
        weaving,
        grinder,
        factions,
        ram,
        rocket,
        # Moves B to node-1.
        warhead_credit,
    ):
        if wanted(stage):
            attempt(stage)
    bench.exercised(a=a_identity, b=b_identity)


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-character-hits")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    result = bench_module.run_scenario(
        run,
        "P2-GHOST-CHARACTER-HITS",
        "SE-3032: a player on foot is hurt by another node's weapons as by its own node's",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": result.passed, "error": result.error, "results": str(results)}
        )
    )
    print(f"{sum(c.passed for c in result.checks)}/{len(result.checks)} checks passed")
    for item in result.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    print("PASS" if result.passed else "FAIL")
    return 0 if result.passed else 1


if __name__ == "__main__":
    sys.exit(main())
