"""SE-2849: what a unit or a body gets back when it starts on a node: its landing gear's lock and its jetpack.

    python Test/arrival_repairs_scenario.py [--cases gears,jetpack]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 on the Earth fixture, declared Survival (a Creative suit never runs out of power).

  gears     no client needed. Three ships of node-1: one locked to the ground, one that stands on the ground and was
            unlocked again, one locked to an asteroid. They are unloaded and loaded on node-2, unloaded and loaded there
            again, flipped to node-1 with their grids built again (ghost.keepEntity off), and the whole cluster stops
            cleanly and starts. After each start the locked ones are locked to the same body and have not moved, and
            the unlocked one is unlocked.
  jetpack   a client flies in the planet's gravity and its body changes nodes ten times: after each change the jetpack
            is on at the server and at the client, and the body has not fallen. Then: switched off by the player
            3 s after a change, it stays off; off before a change, it stays off; with an empty tank it stays off.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from flip_scenario import LEASE_SECONDS
from ghost_characters_scenario import Site, fly_to, jetpack, source_row, steers, tap
from scenarios_core import CLIENT_ID, _lines
from scenarios_planet import _join_first, _poll, _try, planet_template

N1, N2 = "node-1", "node-2"
CASES = ["gears", "jetpack"]
CONFIG = {
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    # The test moves the units and the body itself.
    "unit.idleSeconds": "3600",
    "unit.summonSeconds": "10",
    "character.hopMeters": "0",
    "character.hopAtMeters": "0",
}
HOPS = 10


def node(bench, name: str, path: str, method: str = "GET"):
    return bench.cluster.node(name, path, method)


def row(bench, unit: int) -> dict:
    rows = bench.cluster.get("/registry/units")
    return next((r for r in rows if r.get("Unit") == unit), {})


# ---------------------------------------------------------------- gears


def ship_state(bench, name: str, grid: int) -> dict:
    state = node(bench, name, f"/dock-handover-test-state?grids={grid}")
    return state["grids"][str(grid)]


def lock(bench, name: str, grid: int, on: bool) -> dict:
    path = f"/gear-test-lock?grid={grid}&on={str(on).lower()}"
    return node(bench, name, path, "POST")["grids"][str(grid)]


def spawn_ship(bench, at: list, label: str) -> int:
    query = f"x={at[0]}&y={at[1]}&z={at[2]}&name={label}"
    return node(bench, N1, f"/gear-test-spawn?{query}", "POST")["grid"]


def locked(state: dict) -> bool:
    return bool(state.get("exists")) and all(
        gear["lockMode"] == "Locked" for gear in state["gears"]
    )


def spawn_locked(bench, at: list, label: str) -> tuple[int, dict]:
    """A ship over a point, lowered 5 cm at a time until its gear locks to what is below."""
    grid = spawn_ship(bench, [at[0], at[1] + 6.6, at[2]], label)
    state = {}
    for _ in range(40):
        state = lock(bench, N1, grid, True)
        if locked(state):
            break
        if state["speed"] < 0.05:
            path = f"/test-position?entity={grid}&relativeTo={grid}&x=0&y=-0.05&z=0"
            node(bench, N1, path, "POST")
        time.sleep(0.3)
    bench.check(f"gears: {label} is locked", locked(state), json.dumps(state)[:400])
    return grid, state


def take_offline(bench, grids: list[int]) -> None:
    for grid in grids:
        bench.cluster.post(f"/registry/units/unload?unit={grid}")
    wait_until(
        lambda: all(row(bench, grid).get("Offline") for grid in grids),
        90,
        "gears: the units are offline",
    )


def load(bench, grids: list[int], name: str) -> None:
    for grid in grids:
        bench.cluster.post(f"/registry/units/load?unit={grid}&node={name}")
    on_node(bench, grids, name)


def on_node(bench, grids: list[int], name: str | None) -> None:
    def simulated() -> bool:
        for grid in grids:
            owner = name or (row(bench, grid).get("Owner") or {}).get("Node")
            if not owner or (row(bench, grid).get("Owner") or {}).get("Node") != owner:
                return False
            state = _try(lambda: ship_state(bench, owner, grid)) or {}
            if not state.get("exists") or not state.get("physics"):
                return False
        return True

    wait_until(simulated, 180, f"gears: the units are simulated on {name or 'a node'}")


def case_gears(bench) -> None:
    site = Site(bench)
    ground, at_ground = spawn_locked(bench, site.at(40, 0), "ship on the ground")
    loose, _ = spawn_locked(bench, site.at(-40, 0), "ship to unlock")
    at_loose = lock(bench, N1, loose, False)
    rock = [site.origin[0], site.origin[1] + 300000.0, site.origin[2]]
    path = f"/voxel-test-spawn-asteroid?x={rock[0]}&y={rock[1]}&z={rock[2]}&radius=60"
    asteroid = node(bench, N1, path, "POST")
    bench.record("asteroid", asteroid)
    space, at_space = None, {}
    for step in range(0, 80):
        # The rock's top: the first height, from outside, where a gear finds something.
        height = 80 - step * 1.0
        if space is None:
            space = spawn_ship(
                bench, [rock[0], rock[1] + height + 6.25, rock[2]], "ship on the rock"
            )
        else:
            path = f"/test-position?entity={space}&relativeTo={space}&x=0&y=-1&z=0"
            node(bench, N1, path, "POST")
        time.sleep(0.2)
        at_space = lock(bench, N1, space, True)
        if locked(at_space):
            break
    bench.check(
        "gears: the ship on the rock is locked",
        locked(at_space),
        json.dumps(at_space)[:400],
    )
    ships = {"ground": ground, "unlocked": loose, "asteroid": space}
    before = {"ground": at_ground, "unlocked": at_loose, "asteroid": at_space}
    grids = list(ships.values())
    time.sleep(5)
    for name, grid in ships.items():
        wait_until(lambda: row(bench, grid), 30, f"gears: {name} is a unit")
        before[name] = ship_state(bench, N1, grid)
    bench.record("gears-before", {"ships": ships, "states": before})

    def verify(leg: str) -> None:
        time.sleep(8)  # vanilla retries four times, and drops the lock after them
        now = {}
        for name, grid in ships.items():
            owner = row(bench, grid)["Owner"]["Node"]
            now[name] = ship_state(bench, owner, grid) | {"node": owner}
        bench.record(f"gears-{leg.replace(' ', '-')}", now)
        for name in ("ground", "asteroid"):
            was, state = before[name], now[name]
            moved = math.dist(was["position"], state["position"])
            bench.check(
                f"gears: {leg}: the ship on the {name} is locked to the same body and has not moved",
                locked(state)
                and state["gears"][0]["attached"] == was["gears"][0]["attached"]
                and moved < 0.25,
                json.dumps(
                    {
                        "moved": round(moved, 3),
                        "was": was["gears"],
                        "now": state["gears"],
                        "node": state["node"],
                    }
                ),
            )
        bench.check(
            f"gears: {leg}: the unlocked ship is not locked",
            not locked(now["unlocked"]),
            json.dumps(now["unlocked"]["gears"]),
        )

    take_offline(bench, grids)
    load(bench, grids, N2)
    verify("loaded on node-2")
    take_offline(bench, grids)
    load(bench, grids, N2)
    verify("loaded there again")
    bench.cluster.handover_config({"ghost.keepEntity": "false"})
    for grid in grids:
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node={N1}")
    on_node(bench, grids, N1)
    for grid in grids:
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node=")
    verify("flipped to node-1")
    bench.cluster.handover_config({"ghost.keepEntity": "true"})
    time.sleep(6)
    stopped = bench.cluster.stop(grace=240)
    bench.check("gears: the cluster stops cleanly", bool(stopped))
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    bench.cluster.handover_config(CONFIG)
    for grid in grids:
        if row(bench, grid).get("Offline"):
            bench.cluster.post(f"/registry/units/load?unit={grid}&node={N1}")
    on_node(bench, grids, None)
    verify("after a clean restart")
    bench.record(
        "gears-log",
        {
            name: _lines(bench, name, r"landing gears locked again")[-20:]
            for name in (N1, N2)
        },
    )


# ---------------------------------------------------------------- jetpack


def body_node(bench) -> str:
    rows = bench.cluster.get("/registry/character-units").get("rows") or {}
    return (rows.get(str(CLIENT_ID)) or {}).get("Node")


def hop(bench) -> tuple[str, float]:
    """The body goes alone to the other node; returns it and the time of its arrival."""
    source = body_node(bench)
    target = N1 if source == N2 else N2
    bench.cluster.post(
        f"/registry/character-units/follow?client={CLIENT_ID}&source={source}&target={target}&unit=0&grant=-1"
    )
    wait_until(
        lambda: source_row(bench, target),
        30,
        f"jetpack: the body is on {target}",
        0.05,
    )
    return target, time.monotonic()


def samples(bench, api, name: str, seconds: float) -> dict:
    """The jetpack as the node and the client have it, and how far the body fell."""
    started = time.monotonic()
    server, client, heights = [], [], []
    while time.monotonic() - started < seconds:
        at = round(time.monotonic() - started, 1)
        body = _try(lambda: source_row(bench, name)) or {}
        own = _try(api.get_character) or {}
        if body:
            server.append((at, bool(body.get("jetpackOn"))))
            heights.append(body["position"][1])
        if own:
            client.append((at, bool(own.get("jetpack"))))
        time.sleep(0.1)
    return {
        "server": {"first": server[:1], "last": server[-1:]},
        "client": {"first": client[:1], "last": client[-1:]},
        "serverOffS": [at for at, on in server if not on][:10],
        "serverOnS": [at for at, on in server if on][:10],
        "clientOffS": [at for at, on in client if not on][:10],
        "fellM": round(heights[0] - min(heights), 1) if heights else None,
        "on": bool(server and client and server[-1][1] and client[-1][1]),
        "off": bool(server and client and not server[-1][1] and not client[-1][1]),
    }


def suit(bench, name: str, **changes) -> dict:
    query = "".join(f"&{key}={value}" for key, value in changes.items())
    return node(bench, name, f"/body-test?client={CLIENT_ID}{query}", "POST")


def case_jetpack(bench) -> None:
    api, _ = _join_first(bench)
    for _ in range(3):
        if _poll(lambda: steers(bench, body_node(bench)), 15, interval=1):
            break
        api, _ = _join_first(bench)
    site = Site(bench)
    here = body_node(bench)
    suit(bench, here, hydrogen=1)
    fly_to(bench, api, site.at(0, 0, 60), here)
    bench.check(
        "jetpack: the client flies in the planet's gravity",
        bool(source_row(bench, here).get("jetpackOn"))
        and bool(api.get_character().get("jetpack")),
        json.dumps(source_row(bench, here))[:400],
    )
    legs = []
    for _ in range(HOPS):
        suit(bench, body_node(bench), hydrogen=1)
        target, _ = hop(bench)
        leg = {"to": target} | samples(bench, api, target, 5)
        print("HOP " + json.dumps(leg), flush=True)
        legs.append(leg)
        if not leg["on"]:
            fly_to(bench, api, site.at(0, 0, 60), target)
    bench.record("jetpack-hops", legs)
    for label, bad in (
        ("on at the server and the client 5 s after it", lambda leg: not leg["on"]),
        ("never off at the server", lambda leg: leg["serverOffS"]),
        ("the body doesn't fall", lambda leg: (leg["fellM"] or 0) > 2),
    ):
        failed = [leg for leg in legs if bad(leg)]
        bench.check(
            f"jetpack: {HOPS} changes of node: {label}",
            not failed,
            f"{len(failed)} of {HOPS}: {json.dumps(failed[:2])}"[:700],
        )

    # Low over the ground, for the landings.
    here = body_node(bench)
    fly_to(bench, api, site.at(0, 0, 3), here)
    suit(bench, here, hydrogen=1)
    target, arrived = hop(bench)
    time.sleep(max(0.0, 3 - (time.monotonic() - arrived)))
    for _ in range(3):
        if not api.get_character().get("jetpack"):
            break
        tap(api, "X")
        time.sleep(0.5)
    time.sleep(1)
    leg = samples(bench, api, target, 22)
    bench.record("jetpack-switched-off", leg)
    bench.check(
        "jetpack: switched off by the player 3 s after a change, it stays off for 22 s",
        leg["off"] and not leg["serverOnS"],
        json.dumps(leg),
    )

    target, _ = hop(bench)
    leg = samples(bench, api, target, 8)
    bench.record("jetpack-was-off", leg)
    bench.check(
        "jetpack: off before a change, it stays off",
        leg["off"] and not leg["serverOnS"],
        json.dumps(leg),
    )

    suit(bench, target, hydrogen=1)
    fly_to(bench, api, site.at(0, 0, 3), target)
    suit(bench, target, hydrogen=0)
    dry = source_row(bench, target)
    target, _ = hop(bench)
    leg = samples(bench, api, target, 22) | {
        "atTheHop": dry.get("jetpackOn"),
        "suit": node(bench, target, f"/body-test?client={CLIENT_ID}"),
    }
    bench.record("jetpack-empty-tank", leg)
    bench.check(
        "jetpack: with an empty tank it stays off",
        leg["off"] and not [at for at in leg["serverOnS"] if at > 1],
        json.dumps(leg)[:700],
    )
    bench.record(
        "jetpack-log",
        {name: _lines(bench, name, r"jetpack_resynced")[-30:] for name in (N1, N2)},
    )


def run(bench, selected: list[str]) -> None:
    world = planet_template(bench)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = world / name
        text = path.read_text()
        path.write_text(text.replace("<GameMode>Creative<", "<GameMode>Survival<"))
    bench.start_cluster(nodes=[N1, N2, "wa-1"])
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for name in selected:
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name](bench)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}"[:500],
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    selected = [name for name in parser.parse_args().cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    os.environ.setdefault("CLUSTER_LEASE_TTL_SECONDS", LEASE_SECONDS)
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-arrival-repairs")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-ARRIVAL-REPAIRS",
        "SE-2849: a landing gear's lock and a jetpack survive a start on a node",
        "2",
        results,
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
