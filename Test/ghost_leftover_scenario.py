"""SE-3169: a player who comes to where a ship once was must not meet the copy the ship left behind.

    python Test/ghost_leftover_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 + node-3 in space, one stock client whose body stays on node-2 (hop off). The station of
the first two parts starts on node-2, 40 km from the player, moves to node-1 and is unloaded: node-2 once had it and
nobody was near.

  gone on   the station is loaded on node-3 and moved 8 km away. Then the player comes to the old place. Neither node-2
            nor the client may have it there, and grinding and shooting a block there must change nothing
  parked    the station stays offline until the player comes: it is loaded on node-2 near the player. Until then
            node-2 has no copy of it, and then the player can grind and shoot it
  passed on the station goes from node-2 by way of node-1 to node-3 without ever being offline, and 8 km away. node-1's
            copy is dropped. What the player meets at the old place is measured, not checked: this fix does not cover it
  crash     the player on node-2 looks at a station of node-1. That node is killed and the station is loaded on node-3:
            it must stay on node-2 and for the client until then

Before the fix node-2 kept its ghost of the first two for good. Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import json
import random
import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from ghost_character_hits_scenario import RIFLE, equip, hand
from ghost_money_scenario import GRINDER, Rig as MoneyRig
from ghost_seat_request_scenario import CONFIG, N1, N2
from scenarios_blocks import _identity
from scenarios_core import _move_unit, _unpin
from scenarios_planet import CLIENT_ID, _poll, _try

N3 = "node-3"
FAR_SITES = 20  # 2 km each
GONE_SECONDS = 90  # OFFLINE_GONE_SECONDS in ghost_end_scenario.py
AWAY_METERS = 8000
#: Longer than the client takes to get a grid it comes near.
LOOK_SECONDS = 15
# node-2 drops its ghost of a dead node's station when the Registry declares the node dead, up to about 1 s before
# node-3 has the station, and asks for the new one every 3 s. A look comes every 0.3 s.
SWITCH_SECONDS = 5


class Rig(MoneyRig):
    def left_behind(self) -> dict:
        """A station that left node-2 for node-1 and went offline there."""
        self.sites += FAR_SITES
        station = self.station(N2)
        unit = station["unit"]
        _move_unit(self.bench, unit, N1)
        _unpin(self.bench, unit)
        self.bench.cluster.post(f"/registry/units/unload?unit={unit}")
        wait_until(lambda: self.unit_row(unit)["Offline"], 60, "the unit is offline")
        time.sleep(GONE_SECONDS)
        return station

    def unit_row(self, unit: int) -> dict:
        rows = self.bench.cluster.get("/registry/units")
        return next(row for row in rows if row["Unit"] == unit)

    def shown(self, station: dict) -> bool:
        """Whether the client has the station."""
        block = {
            "target": "fat_block",
            "entityId": station["contractBlock"],
            "method": "GetObjectBuilder",
        }
        return bool(_try(lambda: self.api.call([block]).call(0)["xml"]))

    def go(self, station: dict) -> None:
        x, y, z = station["grind"]
        self.move(x, y - 1.0, z + 2.6)

    def use(self, station: dict, subtype: str) -> None:
        """The player's own hand tool or rifle, aimed at the armor block."""
        equip(self.bench, N2, self.api, CLIENT_ID, subtype)
        self.go(station)
        time.sleep(1)
        # In survival the rifle needs a magazine.
        mode = "/body-blast-test-mode?survival="
        self.node(N2, mode + str(subtype != RIFLE).lower(), "POST")
        hand(self.bench, self.api, station["grind"], subtype, 3)
        self.node(N2, mode + "true", "POST")
        time.sleep(3)

    def act(self, station: dict, owner: str) -> dict:
        """What grinding and shooting change, at the station's node and on node-2."""

        def look() -> dict:
            here, there = (self.state_of(name, station) for name in (N2, owner))
            keys = ("present", "copy", "grind", "blocks")
            return {
                "node-2": {key: here.get(key) for key in keys},
                "owner": {key: there.get(key) for key in keys},
                "plates": (here.get("body") or {}).get("SteelPlate", 0),
            }

        result = {}
        for name, step in (
            ("grind", lambda: self.use(station, GRINDER)),
            ("shoot", lambda: self.use(station, RIFLE)),
        ):
            before, error = look(), None
            try:
                step()
            except Exception as exception:  # noqa: BLE001 - no grid to ask, or no tool
                error = str(exception)[:160]
            time.sleep(2)
            after = look()
            result[name] = {
                "changed": before != after,
                "before": before,
                "after": after,
                "error": error,
            }
            print("ACT", station["grid"], name, json.dumps(result[name]), flush=True)
        return result


def gone_on(rig: Rig) -> None:
    station = rig.left_behind()
    rig.check(
        "gone on: node-2 dropped its copy of the offline station",
        not rig.state_of(N2, station)["present"],
        rig.state_of(N2, station),
    )
    unit, grid = station["unit"], station["grid"]
    rig.bench.cluster.post(f"/registry/units/load?unit={unit}&node={N3}")
    rig.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N3}")
    wait_until(
        lambda: rig.state_of(N3, station).get("copy") is False,
        60,
        "node-3 simulates the station",
    )
    rig.node(N3, f"/lifecycle-test-move?grid={grid}&dx=0&dy={AWAY_METERS}&dz=0", "POST")
    time.sleep(5)
    rig.go(station)
    seen = _poll(lambda: rig.shown(station), LOOK_SECONDS)
    rig.bench.screenshot(CLIENT_ID, "gone-on-old-place")
    here = rig.state_of(N2, station)
    rig.check("gone on: the player doesn't see it at its old place", not seen)
    rig.check("gone on: node-2 has no copy of it", not here["present"], here)
    acts = rig.act(station, N3)
    for name, act in acts.items():
        rig.check(f"gone on: {name} changes nothing", not act["changed"], act)


def parked(rig: Rig) -> None:
    station = rig.left_behind()
    before = rig.state_of(N2, station)
    rig.check(
        "parked: node-2 has no copy before the player comes",
        not before["present"],
        before,
    )
    rig.go(station)
    started, copies, real = time.monotonic(), 0, None
    while time.monotonic() - started < 60:
        now = rig.state_of(N2, station)
        copies += bool(now["present"] and now["copy"])
        if now["present"] and not now["copy"]:
            real = round(time.monotonic() - started, 1)
            break
        time.sleep(0.25)
    rig.check(
        "parked: the station is loaded on node-2 near the player, with no copy before",
        real is not None and copies == 0,
        {"seconds": real, "looks with a copy": copies},
    )
    rig.check(
        "parked: the player sees it",
        _poll(lambda: rig.shown(station), 30),
    )
    acts = rig.act(station, N2)
    for name, act in acts.items():
        rig.check(f"parked: {name} works at the real station", act["changed"], act)


def passed_on(rig: Rig) -> None:
    rig.sites += FAR_SITES
    station = rig.station(N2)
    unit = station["unit"]
    _move_unit(rig.bench, unit, N1)
    _move_unit(rig.bench, unit, N3)
    # node-2's copy follows the one on node-1 while that lives. It ends with its lease once a player was near it there.
    rig.node(N1, f"/ghost-watch?grid={station['grid']}", "DELETE")
    rig.node(
        N3,
        f"/lifecycle-test-move?grid={station['grid']}&dx=0&dy={AWAY_METERS}&dz=0",
        "POST",
    )
    time.sleep(10)
    rig.go(station)
    started, samples = time.monotonic(), []
    while time.monotonic() - started < 120:
        sample = [rig.state_of(N2, station)["present"], rig.shown(station)]
        if not samples or samples[-1][1:] != sample:
            samples.append([round(time.monotonic() - started, 1), *sample])
        time.sleep(1)
    rig.bench.record("passed-on", samples)
    print("SHOW passed on: seconds, node-2 has a copy, client has it", samples)
    # Only at the old place: a copy there says how close it still is.
    acts = rig.act(station, N3) if samples[-1][1] else {}
    print("SHOW passed on:", {k: act["changed"] for k, act in acts.items()}, flush=True)


def crash(rig: Rig) -> None:
    rig.sites += FAR_SITES
    station = rig.station(N1)
    unit = station["unit"]
    rig.go(station)
    wait_until(lambda: rig.shown(station), 60, "the client has the station")
    time.sleep(5)
    rig.bench.cluster.kill(N1)
    rig.bench.cluster.post(f"/registry/units/pin?unit={unit}&node={N3}")
    started = time.monotonic()
    gone, hidden, offline, loaded = [], [], None, None
    while (now := time.monotonic() - started) < 120:
        if not rig.state_of(N2, station)["present"]:
            gone.append(round(now, 1))
        if not rig.shown(station):
            hidden.append(round(now, 1))
        row = rig.unit_row(unit)
        if row["Offline"] and offline is None:
            offline = round(now, 1)
        if (
            loaded is None
            and row["Owner"]["Node"] == N3
            and rig.state_of(N3, station).get("copy") is False
        ):
            loaded = round(now, 1)
        if loaded is not None and now > loaded + 20:
            break
        time.sleep(0.25)
    detail = {
        "offlineAt": offline,
        "loadedAt": loaded,
        "goneOnNode2": gone[:3] + gone[-1:],
        "goneOnClient": hidden[:3] + hidden[-1:],
    }
    rig.check("crash: node-3 loads the station", loaded is not None, detail)
    # node-2 replaces its ghost of the dead node's station by one of node-3's then, in 1 to 4 s, before SE-3169 too.
    for where, times in (("on node-2", gone), ("for the client", hidden)):
        rig.check(
            f"crash: {where} it is gone for {SWITCH_SECONDS} s at most, once node-3 has it",
            loaded is not None
            and (
                not times
                or times[0] >= loaded - 2
                and times[-1] - times[0] <= SWITCH_SECONDS
            ),
            detail,
        )


def run(bench) -> None:
    rig = Rig(bench)
    bench.start_cluster()
    rig.api = bench.start_client(CLIENT_ID)
    bench.wait_spawned(CLIENT_ID)
    bench.ensure_gameplay_focus(CLIENT_ID)
    bench.record("config", bench.cluster.handover_config(CONFIG))
    wait_until(lambda: rig.row().get("Node"), 60, "the client's character row")
    rig.to_node2()
    for name in (N1, N2, N3):
        rig.node(name, "/body-blast-test-mode?survival=true", "POST")
    rig.poster = _identity(bench, f"se3169-poster-{random.randrange(10**6)}")
    for part in (
        gone_on,
        parked,
        passed_on,
        crash,
    ):  # the crash last: node-1 stays dead
        try:
            part(rig)
        except Exception as exception:  # noqa: BLE001 - the other part stands alone
            rig.check(f"{part.__name__}: ran to its end", False, repr(exception))
        if part is not crash:
            rig.to_node2()


run.regular_nodes = 3


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-ghost-leftover")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-GHOST-LEFTOVER",
        "SE-3169: the copy a ship left behind, and a player",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("ok     " if item.passed else "FAILED ")
            + item.label
            + (f" - {item.detail}" if item.detail else "")
        )
    if outcome.error:
        print("ERROR " + str(outcome.error))
    print("PASS" if outcome.passed else "FAIL")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
