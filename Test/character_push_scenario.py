"""SE-3032: is a player on foot pushed through the terrain by another player who stands close by?

    python Test/character_push_scenario.py [ROWS] [REPEATS]   (Test/'s virtualenv, host.env done)

As character_fall_scenario.py, with client B aboard a one-block station. ROWS are KIND@NODE: B's node is node-2 (A
meets B's ghost, B meets A's) or node-1 (two real bodies, the control). A and B are watched ten times a second.

land-close    A hovers 30 m up, is put on the ground 1.6 m from B, jetpack off: what the hits scenario did
walk-into     A walks from 6 m away to the place where B stands and goes on walking for a while
walked-into   B walks to the place where A stands, 5 m from the station, and goes on walking for a while
fly-close     A flies down with its own controls to 1.6 m from B, jetpack off
"""

from __future__ import annotations

import json
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from ghost_characters_scenario import (
    A,
    B,
    CONFIG,
    VIEWER,
    SOURCE,
    Site,
    ghost,
    node,
    add,
    gap,
    jetpack,
    source_row,
    steers,
    teleport,
)
from cluster import wait_until
from scenarios_core import _character_rows, _move_unit, _unit_of
from scenarios_planet import (
    _join_first,
    _poll,
    _start_client,
    _try,
    planet_template,
)

ROWS = tuple(
    f"{kind}@{name}"
    for name in (VIEWER, SOURCE)
    for kind in ("land-close", "walk-into", "walked-into", "fly-close")
)


class Watch:
    """A's height over the spot's ground, on its node and in its client."""

    def __init__(self, bench, api, api_b, ground: float):
        self.bench, self.api, self.ground = bench, api, ground
        self.api_b = api_b
        self.rows, self.stop = [], threading.Event()
        self.thread = threading.Thread(target=self.run, daemon=True)

    def run(self) -> None:
        started = time.monotonic()
        while not self.stop.is_set():
            row = _try(lambda: source_row(self.bench)) or {}
            mine = _try(self.api.get_character) or {}
            other = _try(self.api_b.get_character) or {}
            place, own = row.get("position"), mine.get("position")
            theirs = other.get("position")
            self.rows.append(
                {
                    "t": round(time.monotonic() - started, 2),
                    "node": place and round(place[1] - self.ground, 2),
                    "nodeXZ": place and [round(place[0], 1), round(place[2], 1)],
                    "nodeState": row.get("movementState"),
                    "speed": row.get("speed"),
                    "gate": row.get("clientGate"),
                    "client": own and round(own[1] - self.ground, 2),
                    "clientState": mine.get("state"),
                    # 1: upright, 0: lies, -1: head down (the site is at the planet's +Y pole)
                    "clientUp": (mine.get("up") or [0, None])[1],
                    "nodeJetpack": row.get("jetpackOn"),
                    "proxy": [
                        row.get(k)
                        for k in (
                            "physicsEnabled",
                            "hasProxy",
                            "inWorld",
                            "physicsActive",
                            "isStatic",
                        )
                    ],
                    "jetpack": mine.get("jetpack"),
                    "health": mine.get("health"),
                    "b": theirs
                    and [
                        round(theirs[1] - self.ground, 2),
                        round(theirs[0], 1),
                        round(theirs[2], 1),
                    ],
                }
            )
            time.sleep(0.1)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, *_):
        self.stop.set()
        self.thread.join(timeout=10)


def run(bench) -> None:
    rows = sys.argv[1].split(",") if len(sys.argv) > 1 else ROWS
    repeats = int(sys.argv[2]) if len(sys.argv) > 2 else 8
    planet_template(bench)
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    bench.cluster.handover_config(CONFIG)
    site = Site(bench)
    api, _ = _join_first(bench)
    for _ in range(3):
        if _poll(lambda: steers(bench), 15, interval=1):
            break
        api, _ = _join_first(bench)
    api_b = _start_client(bench, B, 24159)
    bench.wait_spawned(B)
    bench.ensure_gameplay_focus(B)
    b_row = _character_rows(bench)[B]
    home = site.at(0, 0, 1.0)
    teleport(bench, b_row["Node"], B, home)
    station = int(
        node(
            bench,
            b_row["Node"],
            f"/trash-test-spawn?x={home[0] + 3}&y={home[1]}&z={home[2]}&static=true"
            f"&owner={b_row.get('Identity') or 0}",
            "POST",
        )["grid"]
    )
    carrier = wait_until(
        lambda: (unit := _unit_of(bench, b_row["Node"], station))
        and (_character_rows(bench).get(B) or {}).get("Carrier") == unit
        and unit,
        75,
        "B aboard its station",
    )
    spot = site.at(0, -1.6, 0.5)
    ground = spot[1] - 0.5
    high = site.at(0, -40, 30.0)
    b_node = ""

    def hover(at) -> None:
        jetpack(api, True)
        teleport(bench, SOURCE, A, at)
        _poll(lambda: gap(api.get_character()["position"], at) < 1.5, 10, interval=0.3)
        time.sleep(1.5)

    def on_foot(at) -> None:
        hover(add(at, [0.0, 1.5, 0.0]))
        jetpack(api, False)
        time.sleep(2)

    def b_home() -> None:
        """B back at its place beside the station, on foot."""
        for _ in range(3):
            if gap(api_b.get_character()["position"], home) < 2.5:
                return
            jetpack(api_b, True)
            teleport(bench, b_node, B, home)
            time.sleep(1)
            jetpack(api_b, False)
            time.sleep(2)

    def once(kind: str) -> None:
        if kind == "land-close":
            teleport(bench, SOURCE, A, spot)
            _poll(
                lambda: gap(api.get_character()["position"], spot) < 3, 10, interval=0.5
            )
            jetpack(api, False)
        elif kind == "fly-close":
            api.character_move_to(
                *add(spot, [0.0, 1.5, 0.0]), speed="fly", timeout=20, reach=1.0
            )
            jetpack(api, False)
        elif kind == "walk-into":
            at = api_b.get_character()["position"]
            api.character_move_to(*at, speed="walk", timeout=6, reach=0.1)
        elif kind == "walked-into":
            at = api.get_character()["position"]
            api_b.character_move_to(*at, speed="walk", timeout=6, reach=0.1)

    for row in rows:
        kind, name = row.split("@")
        if name != b_node:
            _move_unit(bench, carrier, name)
            wait_until(
                lambda: (_character_rows(bench).get(B) or {}).get("Node") == name,
                75,
                f"B's body on {name}",
            )
            b_node = name
            time.sleep(3)
        falls, lows = [], []
        for turn in range(repeats):
            b_home()
            if kind.endswith("-close"):
                hover(high)
            else:
                on_foot(site.at(0, -6 if kind == "walk-into" else -5, 0.0))
            with Watch(bench, api, api_b, ground) as watch:
                once(kind)
                time.sleep(6)
            low = min(r["node"] for r in watch.rows if r["node"] is not None)
            low_b = min(r["b"][0] for r in watch.rows if r["b"])
            lows.append([low, low_b])
            bench.record(f"{kind}-{name}-{turn}", watch.rows)
            if min(low, low_b) < -5:
                falls.append(turn)
        ghosts = {"ghostOfA": bool(ghost(bench))}
        print(
            f"  {row}: falls {len(falls)} of {repeats}, lowest [A, B] {lows} {ghosts}",
            flush=True,
        )
        bench.check(
            f"{row}: A and B stay on the ground",
            not falls,
            json.dumps({"falls": falls, "lowest": lows} | ghosts),
        )
    bench.exercised(falls="counted")


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-character-push")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    result = bench_module.run_scenario(
        run,
        "P2-CHARACTER-PUSH",
        "SE-3032: a player close by pushes nobody through the terrain",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": result.passed, "error": result.error, "results": str(results)}
        )
    )
    print(f"{sum(c.passed for c in result.checks)}/{len(result.checks)} checks passed")
    return 0 if result.passed else 1


if __name__ == "__main__":
    sys.exit(main())
