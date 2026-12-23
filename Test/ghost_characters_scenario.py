"""SE-3032 step 0: is a ghost character a workable picture of a player another node simulates?

    python Test/ghost_characters_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture, two stock clients. Client A's body is simulated by node-1; client B (the
viewer, rendering) rides a station pinned to node-2. node-2 watches A's character, so it shows B a ghost of it: a real
character entity that never runs, moved by node-1's samples (Shared/Cluster/GhostCharacters.cs). The scenario works
near the planet's +Y pole, where world X and Z are level.

What it measures, all from B's stock client (Remote API) and node-2's GET /cluster/ghost-characters:

1. shown: at 10, 50, 200 and 500 m B's client lists the ghost where A is, and follows it while A runs, sprints,
   crouches and flies; screenshots of each at 10 m, with a rifle in hand as well.
2. hit: a fixed gatling gun and a turret of node-2 fire at the ghost, and a drifting ship rams it. The damage calls on
   the ghost are counted by type; A's health on node-1 stays as it was (step 0 applies none of it).
3. stays put: A stands on a block node-1 simulates, which node-2 shows as a ghost grid with no body. The ghost's
   height must not change.
4. name tag: B's HUD markers and how its client names the ghost entity.
5. feed stop: node-2's samples are held back for longer than ghostCharacter.lostMs; the ghost closes and comes back.
6. death: A dies; what node-2 and B's client do with the ghost.

The numbers go to the results folder (one JSON per stage); the checks are the verdict.
"""

from __future__ import annotations

import json
import math
import sys
import threading
import time
import urllib.parse
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import commit_suicide
from cluster import wait_until
from scenarios_core import _character_rows, _lines, _move_unit, _unit_of
from scenarios_planet import (
    CLIENT2_ID,
    CLIENT_ID,
    _earthlike,
    _join_first,
    _poll,
    _start_client,
    _try,
    planet_template,
)

A, B = CLIENT_ID, CLIENT2_ID
SOURCE, VIEWER = "node-1", "node-2"
DISTANCES = (10, 50, 200, 500)
RIFLE = "AutomaticRifleItem"
CONFIG = {
    # A stays alone on node-1: no hop to the node of a unit it stands near (the co-location of step 5).
    "character.hopMeters": "0",
    "character.hopAtMeters": "0",
    "ghostCharacter.enabled": "true",
}


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method)


def add(a, b):
    return [a[0] + b[0], a[1] + b[1], a[2] + b[2]]


def gap(a, b) -> float:
    return math.dist(a, b)


def status(bench, reset: bool = False) -> dict:
    return node(bench, VIEWER, "/ghost-characters" + ("?reset=true" if reset else ""))


def ghost(bench) -> dict | None:
    return next(iter(status(bench)["ghosts"]), None)


def seen(api, own: int, at, radius: float = 40) -> dict | None:
    """The nearest character B's client has near a point, its own aside."""
    rows = api.get_entities(at[0], at[1], at[2], radius).get("entities") or []
    return next(
        (
            row
            for row in rows
            if "Character" in str(row.get("type")) and row.get("entityId") != own
        ),
        None,
    )


class Site:
    """The level frame at the pole: `at(dx, dz, up)` is a point `up` meters above the terrain."""

    def __init__(self, bench):
        self.bench = bench
        self.storage, self.center, _ = _earthlike(bench)
        self.origin = self.surface([0.0, 1.0, 0.0])

    def surface(self, direction) -> list[float]:
        x, y, z = direction
        site = node(
            self.bench,
            SOURCE,
            f"/voxel-fence-test-site?storage={urllib.parse.quote(self.storage, safe='')}"
            f"&depth=0&size=2&dx={x}&dy={y}&dz={z}",
        )
        return list(site["surface"])

    def at(self, dx: float, dz: float, up: float = 0.0) -> list[float]:
        offset = [
            self.origin[0] + dx - self.center[0],
            self.origin[1] - self.center[1],
            self.origin[2] + dz - self.center[2],
        ]
        length = math.sqrt(sum(v * v for v in offset))
        ground = self.surface([v / length for v in offset])
        return add(ground, [0.0, up, 0.0])


def teleport(bench, name: str, client: int, at) -> None:
    node(
        bench, name, f"/teleport?client={client}&x={at[0]}&y={at[1]}&z={at[2]}", "POST"
    )


def track(bench, api_b, own: int, at, seconds: float, radius: float = 60) -> dict:
    """Polls what node-2 was fed, where its ghost is and where B's client has it."""
    rows, started = [], time.monotonic()
    while time.monotonic() - started < seconds:
        entry = ghost(bench)
        view = _try(lambda: seen(api_b, own, at, radius))
        if entry:
            rows.append(
                {
                    "t": round(time.monotonic() - started, 2),
                    "fed": entry["fed"],
                    "ghost": entry["position"],
                    "client": view and view["position"],
                    "state": entry["state"],
                    "speed": round(entry["speed"], 2),
                    "ageMs": entry["ageMs"],
                }
            )
        time.sleep(0.15)
    both = [row for row in rows if row["client"]]
    path = lambda key: sum(  # noqa: E731
        gap(a[key], b[key]) for a, b in zip(both, both[1:])
    )
    return {
        "samples": len(rows),
        "clientSamples": len(both),
        "clientUpdates": sum(
            a["client"] != b["client"] for a, b in zip(both, both[1:])
        ),
        "seconds": round(seconds, 1),
        "fedPath": round(path("fed"), 2),
        "clientPath": round(path("client"), 2),
        "ghostGapMax": round(
            max((gap(r["fed"], r["ghost"]) for r in rows), default=-1), 3
        ),
        "clientGapMean": round(
            sum(gap(r["fed"], r["client"]) for r in both) / max(1, len(both)), 2
        ),
        "clientGapMax": round(
            max((gap(r["fed"], r["client"]) for r in both), default=-1), 2
        ),
        "clientHeight": [
            round(min((r["client"][1] for r in both), default=0), 3),
            round(max((r["client"][1] for r in both), default=0), 3),
        ],
        "states": sorted({row["state"] for row in rows}),
        "speedMax": max((row["speed"] for row in rows), default=0),
        "rows": rows,
    }


def during(bench, api_b, own, at, seconds, action, label, shots: int = 0) -> dict:
    """Runs A's action in a thread and tracks the ghost meanwhile; `shots` screenshots from B, spread out."""
    done = {}
    worker = threading.Thread(
        target=lambda: done.update(action=_try(action, "failed")), daemon=True
    )
    worker.start()

    def shoot():
        for index in range(shots):
            time.sleep(1.0)
            bench.screenshot(B, f"{label}-{index + 1}")

    camera = threading.Thread(target=shoot, daemon=True)
    camera.start()
    result = track(bench, api_b, own, at, seconds)
    worker.join(timeout=60)
    camera.join(timeout=30)
    result["action"] = done.get("action")
    bench.record(label, result)
    summary = {key: value for key, value in result.items() if key != "rows"}
    print(f"  {label}: {json.dumps(summary)}", flush=True)
    return result


def keys(api, held: list[str], seconds: float) -> None:
    api.set_input_state(keys=held, mode="override")
    time.sleep(seconds)
    api.clear_input_state()


def tap(api, key: str) -> None:
    api.set_input_state(keys=[key], mode="enqueue")
    time.sleep(0.5)


def jetpack(api, on: bool) -> None:
    """Switches A's jetpack with its key, as a player does, until the client reports it."""
    for _ in range(3):
        if bool(api.get_character().get("jetpack")) == on:
            return
        tap(api, "X")
        time.sleep(1)


def source_row(bench) -> dict:
    """A's character as node-1 has it (GET /cluster/characters)."""
    rows = node(bench, SOURCE, "/characters")["characters"]
    return next((row for row in rows if row.get("controllingSteamId") == A), {})


def steers(bench) -> bool:
    """Whether node-1 applies the controls A's client sends. A client that lost its control assignment keeps
    its character and camera and reports that it controls nothing, so the server never moves the body.
    """
    return "gate=applied" in str(source_row(bench).get("clientGate"))


def land(bench, api_a, at) -> dict:
    """A on foot at a point. The move is made on the jetpack, where the server places the body, and the jetpack
    goes off once the client is there: on foot the client simulates its own body. Returns its row on node-1.
    """
    jetpack(api_a, True)
    teleport(bench, SOURCE, A, at)
    _poll(lambda: gap(api_a.get_character()["position"], at) < 3, 10, interval=0.5)
    jetpack(api_a, False)
    row = _poll(
        lambda: (
            source_row(bench)
            if source_row(bench).get("movementState") == "Standing"
            else None
        ),
        15,
        interval=0.5,
    )
    if not row:
        bench.record(f"not-standing-{time.monotonic():.0f}", source_row(bench))
    return row or {}


def run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    site = Site(bench)
    bench.record("site", {"center": site.center, "origin": site.origin})

    api_a, _ = _join_first(bench)
    # A client whose respawn grid had to be brought to node-1 first can come out of the spawn without its
    # control assignment (seen in three of four runs). A rejoin gives it back.
    for attempt in range(3):
        if _poll(lambda: steers(bench), 15, interval=1):
            break
        bench.record(f"a-rejoin-{attempt}", source_row(bench))
        api_a, _ = _join_first(bench)
    bench.check(
        "node-1 applies the controls of A's client",
        steers(bench),
        str(source_row(bench).get("clientGate")),
    )
    api_b = _start_client(bench, B, 24159, render=True, resolution="1280x720")
    bench.wait_spawned(B)
    bench.ensure_gameplay_focus(B)
    rows = _character_rows(bench)
    bench.check("A's body is on node-1", rows[A]["Node"] == SOURCE, json.dumps(rows[A]))

    # B onto a station of its own at the pole, pinned to node-2.
    home = site.at(0, 0, 1.0)
    b_node = rows[B]["Node"]
    teleport(bench, b_node, B, home)
    station = int(
        node(
            bench,
            b_node,
            f"/trash-test-spawn?x={home[0] + 3}&y={home[1]}&z={home[2]}&static=true"
            f"&owner={rows[B].get('Identity') or 0}",
            "POST",
        )["grid"]
    )
    if b_node == SOURCE:
        # Both bodies on one node, 10 m apart: what B's HUD shows of a player without any ghost.
        teleport(bench, SOURCE, A, site.at(-6, -10, 1.0))
        time.sleep(6)
        bench.record(
            "baseline-hud",
            {
                "hud": _try(api_b.get_hud_signals),
                "entity": _try(
                    lambda: seen(api_b, api_b.get_character()["entityId"], home)
                ),
            },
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
    own_b = api_b.get_character()["entityId"]
    # B's camera starts behind its own body, which covers what stands in front of it: first person.
    tap(api_b, "V")
    bench.record("view", api_b.get_view())

    # A to the first lane; node-2 watches its character.
    lane = {d: (site.at(-15, -d, 1.0), site.at(15, -d, 1.0)) for d in DISTANCES}
    bench.check(
        "A stands on the ground at the first lane",
        bool(land(bench, api_a, lane[10][0])),
    )
    character = api_a.get_character()["entityId"]
    started = time.monotonic()
    bench.record(
        "watch",
        node(
            bench,
            VIEWER,
            f"/ghost-character-watch?source={SOURCE}&character={character}",
            "POST",
        ),
    )
    entry = _poll(lambda: ghost(bench), 20, interval=0.2)
    built = time.monotonic() - started
    bench.check("node-2 built a ghost of A's character", bool(entry), f"{built:.1f} s")
    if not entry:
        bench.record("status", status(bench))
        return
    view = _poll(
        lambda: _try(lambda: seen(api_b, own_b, lane[10][0])), 30, interval=0.2
    )
    bench.check(
        "B's stock client has the ghost",
        bool(view) and view["entityId"] == entry["entity"],
        f"{time.monotonic() - started:.1f} s after the watch; {json.dumps(view)[:300]}",
    )
    bench.record("first-view", {"ghost": entry, "client": view})
    rows = _character_rows(bench)
    bench.check(
        "the Registry still has A's body on node-1 under its own id",
        rows[A]["Node"] == SOURCE and rows[A]["Character"] == character,
        json.dumps(rows[A]),
    )

    # ---- 1. shown, at each distance
    for distance in DISTANCES:
        start, end = lane[distance]
        middle = site.at(0, -distance, 1.0)
        if distance != 10:
            land(bench, api_a, start)
        api_b.character_look_at(*middle)
        label = f"d{distance}"
        moved = during(
            bench,
            api_b,
            own_b,
            middle,
            9,
            lambda: api_a.character_move_to(*end, speed="walk", timeout=12),
            f"{label}-run",
            shots=2,
        )
        bench.check(
            f"{distance} m: B's client has the ghost where A is, and it follows A's run",
            moved["clientSamples"] > 0
            and moved["fedPath"] > 3
            and moved["clientPath"] > 0.5 * moved["fedPath"]
            and moved["clientGapMean"] < 3,
            json.dumps({k: v for k, v in moved.items() if k != "rows"}),
        )
        if distance == 10:
            sprint = during(
                bench,
                api_b,
                own_b,
                middle,
                4,
                lambda: (
                    api_a.character_look_at(*start),
                    keys(api_a, ["W", "LeftShift"], 3),
                ),
                f"{label}-sprint",
                shots=2,
            )
            tap(api_a, "C")
            crouch = during(
                bench,
                api_b,
                own_b,
                middle,
                5,
                lambda: keys(api_a, ["W"], 3),
                f"{label}-crouch",
                shots=2,
            )
            tap(api_a, "C")
            bench.check(
                "the ghost is fed A's run, sprint and crouch states",
                any("Run" in state or "Walk" in state for state in moved["states"])
                and "Sprinting" in sprint["states"]
                and any("Crouch" in state for state in crouch["states"]),
                json.dumps([moved["states"], sprint["states"], crouch["states"]]),
            )
            node(
                bench,
                SOURCE,
                f"/test/character-item?client={A}&subtype={RIFLE}&amount=1",
                "POST",
            )
            time.sleep(2)
            bench.record("equip", _try(lambda: api_a.character_equip(RIFLE)))
            held = _poll(lambda: (ghost(bench) or {}).get("weapon"), 10, interval=0.3)
            bench.check("the ghost holds A's rifle on node-2", bool(held), str(held))
            land(bench, api_a, site.at(0, -8, 1.0))
            api_b.character_look_at(*site.at(0, -8, 1.5))
            bench.screenshot(B, f"{label}-rifle")
            tap(api_b, "V")
            bench.screenshot(B, f"{label}-rifle-other-view")
            tap(api_b, "V")
            bench.record(f"{label}-hud", _try(api_b.get_hud_signals))
        up = add(middle, [0.0, 12.0, 0.0])
        flown = during(
            bench,
            api_b,
            own_b,
            middle,
            8,
            lambda: api_a.character_move_to(*up, speed="fly", timeout=10),
            f"{label}-fly",
            shots=1,
        )
        bench.check(
            f"{distance} m: the ghost flies with A",
            "Flying" in flown["states"]
            and flown["clientPath"] > 0.5 * flown["fedPath"] > 1,
            json.dumps({k: v for k, v in flown.items() if k != "rows"}),
        )

    # A fresh ghost at 500 m: how long until a client that never had it lists it.
    node(bench, VIEWER, "/ghost-character-watch", "DELETE")
    _poll(lambda: not status(bench)["ghosts"], 10, interval=0.2)
    gone = _poll(
        lambda: not _try(lambda: seen(api_b, own_b, lane[500][1], 80)), 15, interval=0.3
    )
    started = time.monotonic()
    node(
        bench,
        VIEWER,
        f"/ghost-character-watch?source={SOURCE}&character={character}",
        "POST",
    )
    back = _poll(
        lambda: _try(lambda: seen(api_b, own_b, lane[500][1], 80)), 30, interval=0.2
    )
    bench.check(
        "unwatched, the ghost leaves B's client; watched again at 500 m, it is back",
        bool(gone) and bool(back),
        f"back {time.monotonic() - started:.1f} s after the watch",
    )

    # ---- 2. hit: A hovers 30 m up, 40 m from B
    hover = site.at(0, -40, 30.0)
    jetpack(api_a, True)
    teleport(bench, SOURCE, A, hover)
    time.sleep(4)
    here = api_a.get_character()
    bench.record("hover", here)
    hover = here["position"]
    health = here.get("health")
    owner = _character_rows(bench)[B].get("Identity") or 0
    # On the jetpack the body turns freely: its middle is 1 m along its own up, wherever that points.
    chest = add(hover, here.get("up") or [0.0, 1.0, 0.0])
    fixed = node(
        bench,
        VIEWER,
        f"/ghost-hit-test-gun?x={chest[0]}&y={chest[1]}&z={chest[2] + 20}&kind=fixed&owner={owner}",
        "POST",
    )["grid"]
    turret = node(
        bench,
        VIEWER,
        f"/ghost-hit-test-gun?x={hover[0] + 15}&y={hover[1]}&z={hover[2] + 25}&kind=turret&owner={owner}",
        "POST",
    )["grid"]
    time.sleep(2)
    damage = {}
    for name, grid in (("fixed", fixed), ("turret", turret)):
        status(bench, reset=True)
        node(bench, VIEWER, f"/ghost-hit-test-fire?grid={grid}&on=true", "POST")
        time.sleep(2.5)
        node(bench, VIEWER, f"/ghost-hit-test-fire?grid={grid}&on=true", "POST")
        time.sleep(2.5)
        node(bench, VIEWER, f"/ghost-hit-test-fire?grid={grid}&on=false", "POST")
        time.sleep(1)
        after = status(bench)
        damage[name] = {"calls": after["damage"], "recent": after["recentDamage"][-3:]}
    status(bench, reset=True)
    ram = node(
        bench,
        VIEWER,
        f"/ghost-hit-test-wall?x={hover[0]}&y={hover[1] + 1}&z={hover[2] + 16}&owner={owner}&static=false",
        "POST",
    )["grid"]
    node(bench, VIEWER, f"/ghost-hit-test-velocity?grid={ram}&vx=0&vy=0&vz=-30", "POST")
    time.sleep(3)
    after = status(bench)
    damage["ram"] = {"calls": after["damage"], "recent": after["recentDamage"][-3:]}
    bench.record("damage", damage)
    bench.check(
        "a fixed gun's bullets reach the ghost's DoDamage",
        damage["fixed"]["calls"] > 0,
        json.dumps(damage["fixed"])[:300],
    )
    bench.check(
        "a turret of node-2 targets the ghost and its bullets reach DoDamage",
        damage["turret"]["calls"] > 0,
        json.dumps(damage["turret"])[:300],
    )
    bench.check(
        "a ship that rams the ghost reaches DoDamage (contact)",
        damage["ram"]["calls"] > 0,
        json.dumps(damage["ram"])[:300],
    )
    now = api_a.get_character()
    bench.check(
        "A's body on node-1 took none of it (step 0 applies no damage)",
        now.get("health") == health and gap(now["position"], hover) < 1,
        f"health {health} -> {now.get('health')}, moved {gap(now['position'], hover):.2f} m",
    )

    # ---- 3. stays put on a ghost floor
    floor = site.at(0, -25, 6.0)
    block = int(
        node(
            bench,
            SOURCE,
            f"/trash-test-spawn?x={floor[0]}&y={floor[1]}&z={floor[2]}&static=true",
            "POST",
        )["grid"]
    )
    unit = wait_until(
        lambda: _unit_of(bench, SOURCE, block), 30, "the floor block's unit"
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={SOURCE}")
    jetpack(api_a, False)
    teleport(bench, SOURCE, A, add(floor, [0.0, 1.4, 0.0]))
    time.sleep(5)
    standing = api_a.get_character()
    shown = _try(lambda: node(bench, VIEWER, f"/ghost-hit-test-state?grid={block}"))
    api_b.character_look_at(*add(floor, [0.0, 2.0, 0.0]))
    still = during(bench, api_b, own_b, floor, 10, lambda: None, "floor", shots=1)
    low, high = still["clientHeight"]
    bench.check(
        "A stands on a block node-2 shows as a ghost; its ghost keeps its height there",
        standing.get("state") == "standing"
        and bool(shown and shown.get("ghost"))
        and still["ghostGapMax"] < 0.05
        and high - low < 0.1,
        json.dumps(
            {
                "a": standing.get("state"),
                "floorIsGhost": shown and shown.get("ghost"),
                "ghostGapMax": still["ghostGapMax"],
                "clientHeight": still["clientHeight"],
            }
        ),
    )

    # ---- 4. name tag
    names = {
        "hud": _try(api_b.get_hud_signals),
        "entity": _try(lambda: seen(api_b, own_b, floor)),
        "ghost": ghost(bench),
        "a": _character_rows(bench)[A],
    }
    bench.record("name-tag", names)
    print(f"  name tag: {json.dumps(names)[:900]}", flush=True)

    # ---- 5. feed stop: samples held back for 8 s, the ghost is lost after ghostCharacter.lostMs
    before = status(bench)
    bench.cluster.handover_config({"ghost.testDelayMs": "8000"})
    started = time.monotonic()
    closed = _poll(lambda: not status(bench)["ghosts"], 12, interval=0.1)
    closed_after = time.monotonic() - started
    left = _poll(lambda: not _try(lambda: seen(api_b, own_b, floor)), 12, interval=0.2)
    left_after = time.monotonic() - started
    bench.cluster.handover_config({"ghost.testDelayMs": "0"})
    again = _poll(lambda: ghost(bench), 25, interval=0.2)
    back = _poll(lambda: _try(lambda: seen(api_b, own_b, floor)), 25, interval=0.2)
    bench.check(
        "the feed stops: node-2 closes the ghost and B's client loses it; fed again, it is back",
        bool(closed) and bool(left) and bool(again) and bool(back),
        f"closed after {closed_after:.1f} s, off B's client after {left_after:.1f} s, "
        f"closed {before['closed']} -> {status(bench)['closed']}, back {bool(back)}",
    )

    # ---- 6. death
    api_b.character_look_at(*add(floor, [0.0, 2.0, 0.0]))
    bench.screenshot(B, "death-0-before")
    commit_suicide(api_a)
    dead = _poll(lambda: (ghost(bench) or {}).get("dead"), 15, interval=0.2)
    bench.check("A dies: node-2's ghost is told", bool(dead))
    time.sleep(2)
    bench.screenshot(B, "death-1-after")
    time.sleep(4)
    bench.screenshot(B, "death-2-later")
    timeline, started = [], time.monotonic()
    while time.monotonic() - started < 40:
        timeline.append(
            {
                "t": round(time.monotonic() - started, 1),
                "ghost": bool(ghost(bench)),
                "client": bool(_try(lambda: seen(api_b, own_b, floor))),
                "a": (_character_rows(bench).get(A) or {}).get("Dead"),
            }
        )
        time.sleep(2)
    bench.record("death", timeline)
    print(f"  death: {json.dumps(timeline)}", flush=True)

    # ---- the ghost was never taken for a body
    strays = [
        line
        for name in ("gateway", SOURCE, VIEWER)
        for line in _lines(
            bench, name, r"duplicate_character|ghost characters?: .*failed"
        )
    ]
    bench.check(
        "no node took the ghost for a second body of A",
        not strays,
        "; ".join(strays)[:400],
    )
    bench.record("final-status", status(bench))
    bench.exercised(
        distances=list(DISTANCES), ghost=entry["entity"], character=character
    )


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-characters")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-CHARACTERS",
        "SE-3032: a ghost character, shown to and hit by another node's players",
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
