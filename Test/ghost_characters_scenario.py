"""SE-3032: is a ghost character a workable picture of a player another node simulates, and does it come and go
by itself?

    python Test/ghost_characters_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture, two stock clients. Client A's body is simulated by node-1; client B (the
viewer, rendering) rides a station pinned to node-2. The Registry lists A's character for node-2 while it is within
ghostCharacter.rangeMeters (800 m here) of a player or unit of node-2, so node-2 shows B a ghost of it: a real
character entity that never runs, moved by node-1's samples (Shared/Cluster/GhostCharacters.cs). The scenario works
near the planet's +Y pole, where world X and Z are level.

What it measures, from B's stock client (Remote API) and node-2's GET /cluster/ghost-characters:

0. outpost: a lone block of node-2 near A's respawn ship is enough for a ghost (no player of node-2 there).
1. shown: A arrives at the pole and node-2 builds the ghost without any watch call. At 10, 50, 200 and 500 m B's
   client lists the ghost where A is, and follows it while A runs, sprints, crouches and flies; screenshots of each
   at 10 m, with a rifle in hand as well. Then A sits down in a seat of node-1: the ghost closes (reason Seated) and
   node-2 knows the seat; A leaves it: the ghost is back.
2. range: A goes 1,500 m away; the ghost closes after the lease (LeftRange); A comes back, so does the ghost.
   Then a station with an NPC in its seat, 1,500 m from B: the Registry knows neither the NPC nor a player there,
   and node-2 still learns who sits in the seat of the ghost it shows.
3. hit: a fixed gatling gun and a turret of node-2 fire at the ghost, and a drifting ship rams it. The damage calls
   on the ghost are counted by type; A's health on node-1 stays as it was (this scenario applies none of it).
4. stays put: A stands on a block node-1 simulates, which node-2 shows as a ghost grid with no body. The ghost's
   height must not change.
5. name tag: B's HUD markers and how its client names the ghost entity.
6. feed stop: node-2's samples are held back for longer than ghostCharacter.lostMs; the ghost closes and comes back.
7. hop: with the hop rule on, A goes to B's station. Its body moves to node-2: the ghost makes way, B's client has
   the body under its own id, once. While both are on node-2, B's client follows A at 200 and 500 m: the same
   measurement with no ghost in between (the control for stage 1's gaps). A goes back onto node-1's block: the
   body hops back and node-2 shows a new ghost.
8. death: A dies; what node-2 and B's client do with the ghost.
9. node loss: node-1 is killed while node-2 shows its characters.

Between 6 and 7: the off switch, and a crowd of 15 bodies per node, each shown on the other node, for the cost per
frame.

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
from flip_scenario import restart
from scenarios_core import (
    _character_rows,
    _lines,
    _move_unit,
    _unit_of,
)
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
    "ghostCharacter.rangeMeters": "800",
}
HOP_ON = {"character.hopMeters": "50", "character.hopAtMeters": "10"}
HOP_OFF = {"character.hopMeters": "0", "character.hopAtMeters": "0"}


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


def body(bench, character: int) -> dict | None:
    """A's real body on node-2 in the shape of a ghost's entry: the control for `track`."""
    rows = node(bench, VIEWER, "/characters")["characters"]
    row = next((row for row in rows if row.get("entityId") == character), None)
    return row and {
        "fed": row["position"],
        "position": row["position"],
        "state": row["movementState"],
        "speed": row["speed"],
        "ageMs": 0,
    }


def track(
    bench, api_b, own: int, at, seconds: float, radius: float = 60, truth=None
) -> dict:
    """Polls what node-2 was fed, where its ghost is and where B's client has it. `truth` replaces the ghost's
    entry (the control: a body node-2 simulates itself)."""
    rows, started = [], time.monotonic()
    while time.monotonic() - started < seconds:
        entry = truth() if truth else ghost(bench)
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


def during(
    bench, api_b, own, at, seconds, action, label, shots: int = 0, truth=None
) -> dict:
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
    result = track(bench, api_b, own, at, seconds, truth=truth)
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


def source_row(bench, name: str = SOURCE) -> dict:
    """A's character as its node has it (GET /cluster/characters)."""
    rows = node(bench, name, "/characters")["characters"]
    return next((row for row in rows if row.get("controllingSteamId") == A), {})


def closed(bench) -> list[str]:
    """Why node-2 closed its last ghosts, oldest first."""
    return [row["reason"] for row in status(bench).get("recentClosed") or []]


def steers(bench, name: str = SOURCE) -> bool:
    """Whether A's node applies the controls A's client sends. A client that lost its control assignment keeps
    its character and camera and reports that it controls nothing, so the server never moves the body.
    """
    return "gate=applied" in str(source_row(bench, name).get("clientGate"))


def fly_to(bench, api_a, at, name: str = SOURCE) -> None:
    """A at a point, on the jetpack: there the server places the body (on foot the client simulates its own)."""
    jetpack(api_a, True)
    teleport(bench, name, A, at)
    _poll(lambda: gap(api_a.get_character()["position"], at) < 3, 10, interval=0.5)


def land(bench, api_a, at, name: str = SOURCE) -> dict:
    """A on foot at a point: flown there, then the jetpack goes off. Returns its row on its node."""
    fly_to(bench, api_a, at, name)
    jetpack(api_a, False)
    row = _poll(
        lambda: (
            source_row(bench, name)
            if source_row(bench, name).get("movementState") == "Standing"
            else None
        ),
        15,
        interval=0.5,
    )
    if not row:
        bench.record(f"not-standing-{time.monotonic():.0f}", source_row(bench, name))
    return row or {}


class OwnView:
    """What A's own client has of A: while the block runs, ten times a second, the characters the client lists near
    itself and the ghosts of A on both nodes. None of the former may be one of the latter.
    """

    def __init__(self, bench, api_a, character: int):
        self.bench, self.api, self.character = bench, api_a, character
        self.ghosts: set[int] = set()
        self.listed: set[int] = set()
        self.samples = 0
        self.stop = threading.Event()
        self.thread = threading.Thread(target=self.watch, daemon=True)

    def look(self) -> None:
        for name in (SOURCE, VIEWER):
            rows = (
                _try(lambda: node(self.bench, name, "/ghost-characters")) or {}
            ).get("ghosts") or []
            self.ghosts |= {
                row["entity"] for row in rows if row["character"] == self.character
            }
        at = self.api.get_character()["position"]
        rows = self.api.get_entities(*at, 1000).get("entities") or []
        self.listed |= {
            row["entityId"] for row in rows if "Character" in str(row.get("type"))
        }
        self.samples += 1

    def watch(self) -> None:
        while not self.stop.wait(0.1):
            _try(self.look)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        self.thread.join(timeout=20)


def outpost_stage(bench, api_a) -> None:
    """Stage 0: a unit of node-2 with no player near gets a ghost of A."""
    here = api_a.get_character()
    character = here["entityId"]
    post = add(here["position"], [60.0, 0.0, 0.0])
    block = int(
        node(
            bench,
            VIEWER,
            f"/trash-test-spawn?x={post[0]}&y={post[1]}&z={post[2]}&static=true",
            "POST",
        )["grid"]
    )
    unit = wait_until(
        lambda: _unit_of(bench, VIEWER, block), 30, "the outpost block's unit"
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={VIEWER}")
    started = time.monotonic()
    entry = _poll(lambda: ghost(bench), 30, interval=0.3)
    watch = status(bench)["watched"].get(str(character)) or {}
    bench.check(
        "a lone block of node-2 near A is enough: node-2 builds a ghost of A, listed by the Registry",
        bool(entry)
        and entry["character"] == character
        and watch.get("manual") is False,
        f"{time.monotonic() - started:.1f} s after the block; watch {json.dumps(watch)}",
    )


def seat_stage(bench, api_a, site) -> None:
    """A sits down in a seat of node-1 near B: the ghost closes; A leaves it: the ghost is back."""
    character = api_a.get_character()["entityId"]
    land(bench, api_a, site.at(0, -20, 1.0))
    spot = site.at(4, -20, -1.0)
    seat = node(
        bench,
        SOURCE,
        f"/ghost-character-test-seat?x={spot[0]}&y={spot[1]}&z={spot[2]}",
        "POST",
    )
    unit = wait_until(
        lambda: _unit_of(bench, SOURCE, seat["grid"]), 30, "the seat's unit"
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={SOURCE}")
    sit = f"/ghost-character-test-sit?block={seat['block']}"
    node(bench, SOURCE, f"{sit}&client={A}", "POST")
    sits = _poll(lambda: api_a.get_character().get("state") == "sitting", 15)
    bench.check("A's client sits in the seat", bool(sits), str(sits))
    gone = _poll(lambda: not status(bench)["ghosts"], 10, interval=0.2)
    # The world also has a player who left the game in a seat.
    seats = lambda: [  # noqa: E731
        (row["Grid"], row["Block"])
        for row in status(bench).get("seats") or []
        if row["Character"] == character
    ]
    taken = seats()
    bench.record("seated", {"seat": seat, "status": status(bench)})
    bench.check(
        "A sits: the ghost closes and node-2 knows the seat",
        bool(gone)
        and closed(bench)[-1:] == ["Seated"]
        and taken == [(seat["grid"], seat["block"])],
        json.dumps({"closed": closed(bench), "seats": taken}),
    )
    node(bench, SOURCE, sit, "POST")
    back = _poll(lambda: ghost(bench), 20, interval=0.2)
    bench.check(
        "A leaves the seat: the ghost is back and the seat is forgotten",
        bool(back) and not seats(),
        json.dumps({"ghost": bool(back), "seats": seats()}),
    )


def busy(bench, seconds: float = 12) -> dict:
    """What both nodes spend on their game threads per frame over a window, and the ghost characters' part."""
    for name in (SOURCE, VIEWER):
        node(bench, name, "/ghost-bench-sample?reset=true")
        node(bench, name, "/ghost-characters?reset=true")
    time.sleep(seconds)
    result = {}
    for name in (SOURCE, VIEWER):
        sample = node(bench, name, "/ghost-bench-sample")
        own = node(bench, name, "/ghost-characters")
        frames = max(1, sample["frames"])
        result[name] = {
            "frames": frames,
            "busyUs": round(sample["busyUs"] / frames, 1),
            "replicationUs": round(sample["replicationUs"] / frames, 1),
            "physicsUs": round(sample["physicsUs"] / frames, 1),
            "ghosts": len(own["ghosts"]),
            "ownUs": own["usPerFrame"],
            "ownWorstUs": own["usWorstFrame"],
            "samplesOutPerSecond": round(own["samplesOut"] / seconds),
        }
    return result


def crowd_stage(bench, site, each: int = 15) -> None:
    """30 characters in view of each other on two nodes: what they cost per frame, and that the ghosts go with the
    bodies. The bodies are nobody's, so the test asks for the ghosts by the watch route.
    """
    before = busy(bench)
    spots = {SOURCE: site.at(-15, -30, 1.0), VIEWER: site.at(-15, -34, 1.0)}
    crowd = {
        name: node(
            bench,
            name,
            f"/ghost-character-test-crowd?x={at[0]}&y={at[1]}&z={at[2]}&count={each}",
            "POST",
        )["characters"]
        for name, at in spots.items()
    }
    time.sleep(2)
    bodies = busy(bench)
    for shows, simulates in ((VIEWER, SOURCE), (SOURCE, VIEWER)):
        for character in crowd[simulates]:
            node(
                bench,
                shows,
                f"/ghost-character-watch?source={simulates}&character={character}",
                "POST",
            )

    def shown(name: str) -> int:
        ids = set(crowd[SOURCE] + crowd[VIEWER])
        return sum(
            row["character"] in ids
            for row in node(bench, name, "/ghost-characters")["ghosts"]
        )

    full = _poll(lambda: shown(SOURCE) == shown(VIEWER) == each, 30, interval=0.5)
    after = busy(bench)
    result = {"empty": before, "bodies": bodies, "bodiesAndGhosts": after}
    bench.record("crowd", result)
    print(f"  crowd: {json.dumps(result)}", flush=True)
    worst = max(after[name]["ownUs"] for name in (SOURCE, VIEWER))
    bench.check(
        f"{each} ghosts on each of two nodes cost under 0.5 ms per frame",
        bool(full) and worst < 500,
        json.dumps({name: after[name] for name in (SOURCE, VIEWER)}),
    )
    for name in (SOURCE, VIEWER):
        ids = ",".join(map(str, crowd[name]))
        node(bench, name, f"/ghost-character-test-crowd?ids={ids}", "DELETE")
    started = time.monotonic()
    gone = _poll(lambda: shown(SOURCE) == shown(VIEWER) == 0, 15, interval=0.1)
    bench.check(
        "the bodies go, and their ghosts with them",
        bool(gone),
        f"{time.monotonic() - started:.1f} s; {json.dumps(closed(bench)[-3:])}",
    )
    for shows, simulates in ((VIEWER, SOURCE), (SOURCE, VIEWER)):
        for character in crowd[simulates]:
            node(
                bench, shows, f"/ghost-character-watch?character={character}", "DELETE"
            )
    # Players joining and leaving: bodies that go while their ghosts are being built, or right after.
    status(bench, reset=True)
    passing: set[int] = set()
    at = spots[SOURCE]
    for stay in (0.0, 0.2, 0.5, 1.0, 2.0):
        ids = node(
            bench,
            SOURCE,
            f"/ghost-character-test-crowd?x={at[0]}&y={at[1]}&z={at[2]}&count={each}",
            "POST",
        )["characters"]
        passing |= set(ids)
        for character in ids:
            node(
                bench,
                VIEWER,
                f"/ghost-character-watch?source={SOURCE}&character={character}",
                "POST",
            )
        time.sleep(stay)
        gone_ids = ",".join(map(str, ids))
        node(bench, SOURCE, f"/ghost-character-test-crowd?ids={gone_ids}", "DELETE")
    left = lambda: [  # noqa: E731
        row["character"]
        for row in status(bench)["ghosts"]
        if row["character"] in passing
    ]
    time.sleep(3)
    empty = _poll(lambda: not left(), 15, interval=0.5)
    after = status(bench)
    for character in passing:
        node(bench, VIEWER, f"/ghost-character-watch?character={character}", "DELETE")
    bench.check(
        f"five times {each} bodies come and go at once: no ghost of them is left, A's is",
        bool(empty) and after["built"] > 0 and bool(ghost(bench)),
        json.dumps(
            {"built": after["built"], "closed": after["closed"], "left": left()}
        ),
    )


def node_loss_stage(bench, site, home, own_b: int) -> None:
    """Node-1 is killed while node-2 shows its characters: the ghosts close, and node-1 feeds again once it is back.
    Node-1 also shows node-2's player B: after the restart it does so again, by the Registry's list.
    """

    def crowd() -> list[int]:
        at = site.at(-15, -30, 1.0)
        ids = node(
            bench,
            SOURCE,
            f"/ghost-character-test-crowd?x={at[0]}&y={at[1]}&z={at[2]}&count=5",
            "POST",
        )["characters"]
        for character in ids:
            node(
                bench,
                VIEWER,
                f"/ghost-character-watch?source={SOURCE}&character={character}",
                "POST",
            )
        return ids

    def shown(ids: list[int]) -> int:
        return sum(row["character"] in ids for row in status(bench)["ghosts"])

    def of_b() -> dict | None:
        rows = node(bench, SOURCE, "/ghost-characters")["ghosts"]
        return next((row for row in rows if row["character"] == own_b), None)

    b_before = _try(of_b)
    first = crowd()
    up = _poll(lambda: shown(first) == 5, 20, interval=0.2)
    restarted = threading.Thread(target=restart, args=(bench, SOURCE), daemon=True)
    started = time.monotonic()
    restarted.start()
    gone = _poll(lambda: shown(first) == 0, 40, interval=0.1)
    took = time.monotonic() - started
    restarted.join(timeout=400)
    node(bench, VIEWER, "/ghost-character-watch", "DELETE")
    second = crowd()
    again = _poll(lambda: shown(second) == 5, 40, interval=0.2)
    bench.check(
        "node-1 is killed: its ghosts close on node-2; restarted, it feeds new ones",
        bool(up) and bool(gone) and bool(again),
        f"closed {took:.1f} s after the restart call; {json.dumps(closed(bench)[-3:])}; again {bool(again)}",
    )
    post = add(home, [60.0, 10.0, 0.0])
    node(
        bench,
        SOURCE,
        f"/trash-test-spawn?x={post[0]}&y={post[1]}&z={post[2]}&static=true",
        "POST",
    )
    b_after = _poll(of_b, 45, interval=0.5)
    watch = node(bench, SOURCE, "/ghost-characters")["watched"].get(str(own_b)) or {}
    bench.check(
        "the showing node is restarted: node-1 has a new ghost of node-2's player, listed by the Registry",
        bool(b_before) and bool(b_after) and watch.get("manual") is False,
        json.dumps({"before": bool(b_before), "after": bool(b_after), "watch": watch}),
    )


def run(bench) -> None:
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for name in (SOURCE, VIEWER):
        result = node(bench, name, "/self-test?section=ghost-character-feed")
        bench.check(
            f"{name}: a character feed of another version is read",
            bool(result.get("ok"))
            and "ghost-character-feed" in (result.get("ran") or []),
            json.dumps(result)[:300],
        )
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
    outpost_stage(bench, api_a)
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

    # A to the first lane: the Registry lists its character for node-2, which builds the ghost.
    lane = {d: (site.at(-15, -d, 1.0), site.at(15, -d, 1.0)) for d in DISTANCES}
    character = api_a.get_character()["entityId"]
    fly_to(bench, api_a, lane[10][0])
    started = time.monotonic()
    entry = _poll(
        lambda: (
            (found := ghost(bench)) and gap(found["fed"], lane[10][0]) < 20 and found
        ),
        30,
        interval=0.2,
    )
    built = time.monotonic() - started
    watch = status(bench)["watched"].get(str(character)) or {}
    bench.record("discovered", {"ghost": entry, "watch": watch, "seconds": built})
    bench.check(
        "node-2 built a ghost of A's character by the Registry's list, with no watch call",
        bool(entry) and watch.get("manual") is False,
        f"{built:.1f} s after A arrived; watch {json.dumps(watch)}",
    )
    if not entry:
        bench.record("status", status(bench))
        return
    bench.check(
        "A stands on the ground at the first lane",
        bool(land(bench, api_a, lane[10][0])),
    )
    view = _poll(
        lambda: _try(lambda: seen(api_b, own_b, lane[10][0])), 30, interval=0.2
    )
    bench.check(
        "B's stock client has the ghost",
        bool(view) and view["entityId"] == entry["entity"],
        f"{time.monotonic() - started:.1f} s after A arrived; {json.dumps(view)[:300]}",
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

    try:
        seat_stage(bench, api_a, site)
    except Exception as error:  # the later stages do not need the seat
        bench.check("the seat stage ran", False, repr(error)[:300])

    # ---- 2. range: 1,500 m out the Registry stops listing A; back at 500 m the ghost is a fresh one.
    fly_to(bench, api_a, site.at(0, -1500, 30.0))
    started = time.monotonic()
    left = _poll(lambda: not status(bench)["ghosts"], 40, interval=0.3)
    left_after = time.monotonic() - started
    gone = _poll(
        lambda: not _try(lambda: seen(api_b, own_b, lane[500][1], 80)), 15, interval=0.3
    )
    reasons = closed(bench)
    fly_to(bench, api_a, add(lane[500][1], [0.0, 12.0, 0.0]))
    started = time.monotonic()
    back = _poll(
        lambda: _try(lambda: seen(api_b, own_b, lane[500][1], 80)), 40, interval=0.2
    )
    bench.check(
        "out of range the ghost closes after the lease and leaves B's client; back at 500 m, it returns",
        bool(left) and bool(gone) and reasons[-1:] == ["LeftRange"] and bool(back),
        f"closed {left_after:.1f} s after A left ({reasons[-1:]}), "
        f"on B's client {time.monotonic() - started:.1f} s after A came back",
    )

    # A pilot the Registry does not list: no player, and further away than the characters' range.
    spot = site.at(0, -1500, 40.0)
    seat = node(
        bench,
        SOURCE,
        f"/ghost-character-test-seat?x={spot[0]}&y={spot[1]}&z={spot[2]}&npc=true",
        "POST",
    )
    unit = wait_until(
        lambda: _unit_of(bench, SOURCE, seat["grid"]), 30, "the seat's unit"
    )
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={SOURCE}")
    started = time.monotonic()
    known = _poll(
        lambda: next(
            (
                row
                for row in status(bench).get("seats") or []
                if row["Character"] == seat["pilot"]
            ),
            None,
        ),
        40,
        interval=0.2,
    )
    bench.record("npc-seat", {"seat": seat, "known": known, "status": status(bench)})
    bench.check(
        "an NPC in the seat of a station node-2 shows is known there, out of the characters' range",
        bool(known)
        and (known["Grid"], known["Block"]) == (seat["grid"], seat["block"]),
        f"{time.monotonic() - started:.1f} s after its spawn; {json.dumps(known)}",
    )

    # ---- 3. hit: A hovers 30 m up, 40 m from B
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
        "A's body on node-1 took none of it (no damage is applied here)",
        now.get("health") == health and gap(now["position"], hover) < 1,
        f"health {health} -> {now.get('health')}, moved {gap(now['position'], hover):.2f} m",
    )

    # ---- 4. stays put on a ghost floor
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

    # ---- 5. name tag
    names = {
        "hud": _try(api_b.get_hud_signals),
        "entity": _try(lambda: seen(api_b, own_b, floor)),
        "ghost": ghost(bench),
        "a": _character_rows(bench)[A],
    }
    bench.record("name-tag", names)
    print(f"  name tag: {json.dumps(names)[:900]}", flush=True)

    # ---- 6. feed stop: samples held back for 8 s, the ghost is lost after ghostCharacter.lostMs
    before = status(bench)
    bench.cluster.handover_config({"ghost.testDelayMs": "8000"})
    started = time.monotonic()
    lost = _poll(lambda: not status(bench)["ghosts"], 12, interval=0.1)
    closed_after = time.monotonic() - started
    reasons = closed(bench)
    left = _poll(lambda: not _try(lambda: seen(api_b, own_b, floor)), 12, interval=0.2)
    left_after = time.monotonic() - started
    bench.cluster.handover_config({"ghost.testDelayMs": "0"})
    again = _poll(lambda: ghost(bench), 25, interval=0.2)
    back = _poll(lambda: _try(lambda: seen(api_b, own_b, floor)), 25, interval=0.2)
    bench.check(
        "the feed stops: node-2 closes the ghost and B's client loses it; fed again, it is back",
        bool(lost)
        and reasons[-1:] == ["FeedStale"]
        and bool(left)
        and bool(again)
        and bool(back),
        f"closed after {closed_after:.1f} s ({reasons[-1:]}), off B's client after {left_after:.1f} s, "
        f"closed {before['closed']} -> {status(bench)['closed']}, back {bool(back)}",
    )

    # The off switch: nothing of it is left, and it comes back.
    bench.cluster.handover_config({"ghostCharacter.enabled": "false"})
    off = _poll(
        lambda: not (now := status(bench))["ghosts"] and not now["watched"],
        15,
        interval=0.2,
    )
    reasons = closed(bench)
    time.sleep(4)
    status(bench, reset=True)
    node(bench, SOURCE, "/ghost-characters?reset=true")
    time.sleep(4)
    fed = node(bench, SOURCE, "/ghost-characters")["samplesOut"]
    taken = status(bench)["samplesIn"]
    bench.cluster.handover_config({"ghostCharacter.enabled": "true"})
    on = _poll(lambda: ghost(bench), 25, interval=0.2)
    bench.check(
        "ghostCharacter.enabled=false closes the ghost and ends the feed; true brings it back",
        bool(off) and reasons[-1:] == ["Disabled"] and fed == taken == 0 and bool(on),
        json.dumps({"closed": reasons[-1:], "samplesOut": fed, "samplesIn": taken}),
    )

    crowd_stage(bench, site)

    # ---- 7. hop: A's body moves to node-2 and back
    old = ghost(bench)
    deck = add(home, [3.0, 2.5, 0.0])
    own_view = OwnView(bench, api_a, character)
    own_view.__enter__()
    bench.cluster.handover_config(HOP_ON)
    fly_to(bench, api_a, deck)
    started = time.monotonic()
    hopped = _poll(
        lambda: (_character_rows(bench).get(A) or {}).get("Node") == VIEWER,
        45,
        interval=0.5,
    )
    hop_after = time.monotonic() - started
    bench.cluster.handover_config(HOP_OFF)
    made_way = _poll(lambda: not status(bench)["ghosts"], 10, interval=0.2)
    real = _poll(
        lambda: (
            (found := _try(lambda: seen(api_b, own_b, deck, 30)))
            and found["entityId"] == character
            and found
        ),
        20,
        interval=0.3,
    )
    near = [
        row["entityId"]
        for row in api_b.get_entities(*deck, 30).get("entities") or []
        if "Character" in str(row.get("type")) and row.get("entityId") != own_b
    ]
    bench.record(
        "hop-there",
        {"seconds": hop_after, "near": near, "closed": closed(bench), "old": old},
    )
    bench.check(
        "A at B's station: its body hops to node-2, the ghost makes way, B's client has the one body under its own id",
        bool(hopped)
        and bool(made_way)
        and closed(bench)[-1:] == ["Hopped"]
        and bool(real)
        and near == [character],
        f"hop {hop_after:.1f} s; closed {closed(bench)[-1:]}; near B: {near}, the body is {character}",
    )
    bench.check(
        "node-2 applies the controls of A's client after the hop",
        bool(_poll(lambda: steers(bench, VIEWER), 20, interval=1)),
        str(source_row(bench, VIEWER).get("clientGate")),
    )
    # The control: both bodies on node-2, no ghost in between. The same lanes, the same tracker.
    for distance in (200, 500):
        start, end = lane[distance]
        middle = site.at(0, -distance, 1.0)
        land(bench, api_a, start, VIEWER)
        api_b.character_look_at(*middle)
        truth = lambda: body(bench, character)  # noqa: E731
        during(
            bench,
            api_b,
            own_b,
            middle,
            9,
            lambda: api_a.character_move_to(*end, speed="walk", timeout=12),
            f"d{distance}-run-control",
            truth=truth,
        )
        during(
            bench,
            api_b,
            own_b,
            middle,
            8,
            lambda: api_a.character_move_to(
                *add(middle, [0.0, 12.0, 0.0]), speed="fly", timeout=10
            ),
            f"d{distance}-fly-control",
            truth=truth,
        )
    bench.cluster.handover_config(HOP_ON)
    fly_to(bench, api_a, add(floor, [0.0, 1.4, 0.0]), VIEWER)
    jetpack(api_a, False)
    started = time.monotonic()
    home_again = _poll(
        lambda: (_character_rows(bench).get(A) or {}).get("Node") == SOURCE,
        45,
        interval=0.5,
    )
    hop_after = time.monotonic() - started
    bench.cluster.handover_config(HOP_OFF)
    fresh = _poll(lambda: ghost(bench), 30, interval=0.2)
    shown_again = fresh and _poll(
        lambda: (
            (found := _try(lambda: seen(api_b, own_b, floor)))
            and found["entityId"] == fresh["entity"]
        ),
        20,
        interval=0.3,
    )
    bench.record("hop-back", {"seconds": hop_after, "ghost": fresh, "old": old})
    bench.check(
        "A back on node-1's block: its body hops back and node-2 shows B a new ghost",
        bool(home_again)
        and bool(fresh)
        and fresh["entity"] not in (character, (old or {}).get("entity"))
        and bool(shown_again),
        f"hop {hop_after:.1f} s; ghost {fresh and fresh['entity']} (was {old and old['entity']})",
    )

    time.sleep(5)
    own_view.__exit__()
    bench.check(
        "over both hops A's own client never lists a ghost of A",
        character in own_view.listed
        and len(own_view.ghosts) >= 2
        and own_view.samples > 100
        and not own_view.ghosts & own_view.listed,
        json.dumps(
            {
                "samples": own_view.samples,
                "ghostsOfA": sorted(own_view.ghosts),
                "listed": sorted(own_view.listed),
            }
        ),
    )

    # ---- 8. death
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
    bench.check(
        "the dead body lies there as long as on node-1 (22 s), then its ghost closes as dead",
        closed(bench)[-1:] == ["Dead"]
        and max((row["t"] for row in timeline if row["client"]), default=0) > 12,
        json.dumps(closed(bench)),
    )

    # ---- 9. node loss
    node_loss_stage(bench, site, home, own_b)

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
