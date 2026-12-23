"""SE-3032: does a player on foot fall through the terrain?

    python Test/character_fall_scenario.py [ROWS] [REPEATS]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture, ONE stock client on node-1 and nobody else, so there is no ghost of it and
node-2 shows nothing. Seen in the hits scenario: after A had flown to and fro over the range, the script put it 0.5 m
over the ground and switched its jetpack off, and the body fell through the terrain for up to 1,660 m.

Each row brings A down to the ground REPEATS times and then watches it for 6 s, ten times a second, on node-1 and in
its own client. Below the ground by 5 m is a fall.

weave-teleport   as the hits scenario did: flown left and right, then teleported to the spot, jetpack off
hover-teleport   the same without the flight before it
weave-high       as weave-teleport, but put 10 m over the ground: room to come upright on the way down
weave-long       as weave-teleport, flown to and fro for as long as the hits scenario did before a landing
respawn-weave    as weave-long, each time with a new body that was teleported here from its respawn ship: the order of
                 the hits scenario, whose first landing after A's death was the one that fell
head-teleport    pitched head down first, then teleported to the spot, jetpack off
head-high        the same, 10 m over the ground
head-dive        a player: flies head first into the ground with its own controls, jetpack off while pressed against it
own-flight       a player: flies down to the spot with its own controls, jetpack off
drop             a player: jetpack off 30 m over the ground, falls down
walk             a player: walks 25 m over the ground and back
"""

from __future__ import annotations

import json
import sys
import threading
import time
from datetime import datetime, timezone

import bench as bench_module
from character_units_scenario import commit_suicide
from ghost_characters_scenario import (
    A,
    CONFIG,
    SOURCE,
    Site,
    add,
    gap,
    jetpack,
    source_row,
    steers,
    teleport,
)
from scenarios_planet import _join_first, _poll, _try, planet_template

ROWS = (
    "weave-teleport",
    "hover-teleport",
    "weave-high",
    "weave-long",
    "respawn-weave",
    "head-teleport",
    "head-high",
    "head-dive",
    "own-flight",
    "drop",
    "walk",
)


class Watch:
    """A's height over the spot's ground, on its node and in its client."""

    def __init__(self, bench, api, ground: float):
        self.bench, self.api, self.ground = bench, api, ground
        self.rows, self.stop = [], threading.Event()
        self.thread = threading.Thread(target=self.run, daemon=True)

    def run(self) -> None:
        started = time.monotonic()
        while not self.stop.is_set():
            row = _try(lambda: source_row(self.bench)) or {}
            mine = _try(self.api.get_character) or {}
            place, own = row.get("position"), mine.get("position")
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
    spot = site.at(0, -1.6, 0.5)
    ground = spot[1] - 0.5
    high = site.at(0, -40, 30.0)
    tilts: list[float] = []

    def hover(at) -> None:
        jetpack(api, True)
        teleport(bench, SOURCE, A, at)
        _poll(lambda: gap(api.get_character()["position"], at) < 1.5, 10, interval=0.3)
        time.sleep(1.5)

    def head_down() -> float:
        """Pitches A forward on the jetpack until its head points down; returns how far (-1: straight down)."""
        for _ in range(12):
            me = api.get_character()
            if me["up"][1] < -0.85:
                break
            ahead = [f - u for f, u in zip(me["forward"], me["up"])]
            api.character_look_at(*add(me["position"], [50 * v for v in ahead]))
        return round(api.get_character()["up"][1], 2)

    def weave(moves: int) -> None:
        here, side = api.get_character()["position"], 6.0
        for _ in range(moves):
            api.character_move_to(*add(here, [side, 0.0, 0.0]), speed="fly", timeout=2)
            side = -side

    def once(kind: str) -> None:
        if kind == "walk":
            for dz in (-26.6, -1.6):
                at = site.at(0, dz, 0.0)
                api.character_move_to(*at, speed="walk", timeout=20)
            return
        if kind in ("drop", "head-dive"):
            hover(add(spot, [0.0, 29.5 if kind == "drop" else 7.5, 0.0]))
        else:
            hover(high)
        if "weave" in kind:
            weave(3 if kind in ("weave-teleport", "weave-high") else 9)
            tilts.append(round(api.get_character()["up"][1], 2))
        if kind.startswith("head"):
            tilts.append(head_down())
        if kind == "head-dive":
            # Up in the body's frame is down now.
            api.set_input_state(keys=["Space"], mode="override")
            time.sleep(4)
            api.clear_input_state()
        if kind.endswith(("teleport", "-high", "-long", "respawn-weave")):
            at = add(spot, [0.0, 9.5, 0.0]) if kind.endswith("-high") else spot
            teleport(bench, SOURCE, A, at)
            _poll(
                lambda: gap(api.get_character()["position"], at) < 3, 10, interval=0.5
            )
        if kind == "own-flight":
            api.character_move_to(
                *add(spot, [0.0, 1.5, 0.0]), speed="fly", timeout=20, reach=1.0
            )
        jetpack(api, False)

    for kind in rows:
        falls, lows = [], []
        tilts.clear()
        for turn in range(repeats):
            if not source_row(bench) or api.get_character().get("state") == "dead":
                bench.wait_spawned(A, 120)
                api, _ = _join_first(bench)
            if kind == "respawn-weave":
                commit_suicide(api)
                time.sleep(3)
                bench.wait_spawned(A, 120)
                for _ in range(3):
                    if source_row(bench) and _poll(
                        lambda: steers(bench), 15, interval=1
                    ):
                        break
                    api, _ = _join_first(bench)
            if kind == "walk":
                hover(add(spot, [0.0, 1.0, 0.0]))
                jetpack(api, False)
                time.sleep(2)
            floor = min(ground, site.at(0, -26.6)[1]) if kind == "walk" else ground
            with Watch(bench, api, floor) as watch:
                once(kind)
                time.sleep(6)
            low = min(r["node"] for r in watch.rows if r["node"] is not None)
            lows.append(low)
            bench.record(f"{kind}-{turn}", watch.rows)
            # Far away at the start: where A spawned.
            if (
                low < -5
                and watch.rows[-1]["node"] is not None
                and watch.rows[-1]["node"] < -5
            ):
                falls.append(turn)
                hover(add(spot, [0.0, 10.0, 0.0]))
        print(
            f"  {kind}: falls {len(falls)} of {repeats}, lowest {lows} up {tilts}",
            flush=True,
        )
        # head-teleport is known to fall: the teleport puts the head into the ground. Only counted.
        bench.check(
            (
                f"{kind}: A stays on the ground"
                if kind != "head-teleport"
                else f"{kind}: counted"
            ),
            kind == "head-teleport" or not falls,
            json.dumps({"falls": falls, "lowest": lows, "up": tilts}),
        )
    bench.exercised(falls="counted")


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-character-fall")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    run.regular_nodes = 2
    result = bench_module.run_scenario(
        run,
        "P2-CHARACTER-FALL",
        "SE-3032: a player on foot stays on the terrain",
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
