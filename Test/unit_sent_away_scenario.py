"""SE-3364: a unit moved off an overloaded node doesn't come straight back for a player who is only nearer.

    python Test/unit_sent_away_scenario.py   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2 in space, one stock client on foot whose body stays on node-2 (hop off). A station of node-2 is 1.5 km
from the player, and other stations, pinned there, put node-2 over its load budget. The quiet time is 60 s instead of 300.

  spread    the station goes to node-1 for load, and node-2 keeps its ghost
  nearer    the player is 300 m from it, within the near range: it stays on node-1. Before SE-3364 it came back at once
  in reach  the player stands at it: it comes to node-2, and the player's grinder works on it. A ghost refuses the grinder
  over      moved away again, with the player 300 m from it: it comes once the quiet time is over

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import sys
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import ClusterError, wait_until
from ghost_character_hits_scenario import equip
from ghost_money_scenario import GRINDER, Rig as MoneyRig
from ghost_seat_request_scenario import CONFIG, N1, N2, SITE
from scenarios_core import _join, _lines, _unpin
from scenarios_planet import CLIENT_ID, _poll, _try

QUIET_SECONDS = 60
FAR_METERS, NEARER_METERS = 1500, 300
SETTINGS = {
    **CONFIG,
    "unit.contactSeconds": "7",
    "unit.groupMoves": "false",
    "unit.spreadSeconds": "2",
    "unit.moveCostUs": "1",
    "unit.loadMoveQuietSeconds": str(QUIET_SECONDS),
}


class Rig(MoneyRig):
    def away(self, station: dict, meters: float) -> None:
        x, y, z = station["grind"]
        self.move(x, y + meters, z)

    def simulated(self, name: str, station: dict) -> bool:
        return (
            self.owner(station["unit"]) == name
            and (_try(lambda: self.state_of(name, station)) or {}).get("copy") is False
        )

    def report(self, name: str) -> float:
        """The load the node reports, which the budget is for. It is more than the sum of its units'."""
        return self.node(name, "/cluster/partitions")["unitsLoadUs"]

    def load(self, unit: int) -> float:
        rows = self.bench.cluster.get("/admin/v1/units").get("data") or []
        return next((r.get("loadUs") or 0 for r in rows if int(r["unit"]) == unit), 0)

    def spread(self, station: dict, name: str, timeout: float) -> None:
        """The station goes to node-1 for load; the other steps need it there."""
        started = time.monotonic()
        self.away(station, FAR_METERS)
        gone = _poll(lambda: self.simulated(N1, station), timeout, interval=0.5)
        seconds = round(time.monotonic() - started, 1)
        self.check(
            f"{name}: the station goes to node-1 for load", gone, {"seconds": seconds}
        )
        if not gone:
            raise ClusterError(
                f"{name}: the station did not move: {self.seen(station)}"
            )

    def seen(self, station: dict) -> dict:
        """What placement sees of the station and the player."""
        rows = self.bench.cluster.get("/admin/v1/units").get("data") or []
        return {
            "station": next(
                (r for r in rows if int(r["unit"]) == station["unit"]), None
            ),
            "player": self.row(),
            "load": {name: self.report(name) for name in (N1, N2)},
        }

    def watch(self, station: dict, seconds: float) -> list[str]:
        """The station's owners over the time, each named once in a row."""
        owners: list[str] = []
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            now = self.owner(station["unit"])
            if not owners or owners[-1] != now:
                owners.append(now)
            time.sleep(0.5)
        return owners


def run(bench) -> None:
    rig = Rig(bench)
    rig.api = _join(bench)
    bench.record("config", bench.cluster.handover_config(SETTINGS))
    wait_until(lambda: rig.row().get("Node"), 60, "the client's character row")
    rig.to_node2()
    bench.cluster.handover_config(SETTINGS)
    # The world is creative, where a grinder takes a block at once.
    for name in (N1, N2):
        rig.node(name, "/body-blast-test-mode?survival=true", "POST")
    rig.poster = rig.row()["Identity"]
    equip(bench, N2, rig.api, CLIENT_ID, GRINDER)
    station = rig.station(N2)
    unit = station["unit"]
    rig.away(station, FAR_METERS)
    others = []
    for i in range(12):
        grid = rig.node(
            N2,
            f"/shadow-test-spawn?x={SITE[0]}&y={SITE[1] - 20000}&z={SITE[2] + 300 * i}&owner=0&name=se3364-{i}",
            "POST",
        )["grid"]
        if not _poll(lambda: rig.owner(grid) == N2, 30):
            bench.cluster.post(f"/registry/units/create?unit={grid}&node={N2}")
        bench.cluster.post(f"/registry/units/pin?unit={grid}&node={N2}")
        others.append(grid)
    time.sleep(25)  # the loads settle (the node smooths them over 10 s)
    # The most and the least of 20 s: the loads of small stations are uneven.
    seen = []
    for _ in range(20):
        seen.append((rig.report(N1), rig.report(N2), rig.load(unit)))
        time.sleep(1)
    there, here = max(x[0] for x in seen), min(x[1] for x in seen)
    station_load = max(x[2] for x in seen)
    low, high = (there + station_load) / 0.85, here - station_load
    budget = (low + high) / 2
    rig.check(
        "SETUP: a budget node-2 is over without the station, and node-1 has room for it",
        station_load > 0 and high > 1.2 * low,
        {"station": station_load, N1: there, N2: here, "budget": budget},
    )
    bench.cluster.handover_config({"unit.nodeLoadUs": str(budget)})
    _unpin(bench, unit)

    rig.spread(station, "spread", 60)
    rig.away(station, NEARER_METERS)
    owners = rig.watch(station, 30)
    state = rig.state_of(N2, station)
    rig.check(
        f"nearer: the player is {NEARER_METERS} m away for 30 s, and it stays on node-1",
        owners == [N1],
        owners,
    )
    rig.check("nearer: node-2 has its ghost", state.get("copy") is True, state)

    started = time.monotonic()
    rig.stand(station, station["grind"])
    came = _poll(lambda: rig.simulated(N2, station), 30, interval=0.25)
    rig.check(
        "in reach: it comes to the player's node",
        came,
        {"seconds": round(time.monotonic() - started, 1)},
    )
    before = rig.state_of(N2, station).get("grind")
    rig.tool(station, GRINDER, station["grind"])
    after = _poll(
        lambda: (now := rig.state_of(N2, station).get("grind")) != before and [now], 10
    )
    rig.check(
        "in reach: the player's grinder works on it",
        after and after[0] < before,
        [before, after],
    )

    rig.spread(station, "over", QUIET_SECONDS + 60)
    arrived = time.monotonic()
    rig.away(station, NEARER_METERS)
    _poll(lambda: rig.simulated(N2, station), QUIET_SECONDS + 60, interval=0.5)
    seconds = round(time.monotonic() - arrived, 1)
    rig.check(
        f"over: with the player {NEARER_METERS} m away it comes after the {QUIET_SECONDS} s",
        QUIET_SECONDS - 10 < seconds < QUIET_SECONDS + 30,
        {"seconds": seconds},
    )
    lines = _lines(bench, "gateway", rf"Unit placement: unit {unit} ")
    bench.record("gateway-placement", lines)
    rig.check(
        "the Gateway's log says why it stays",
        any("gave it away for load" in str(line) for line in lines),
        lines[-6:],
    )
    bench.exercised(budget=budget)


run.regular_nodes = 2


def main() -> int:
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-sent-away")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)
    outcome = bench_module.run_scenario(
        run,
        "P2-UNIT-SENT-AWAY",
        "SE-3364: a unit moved away for load stays for a player who is only nearer",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAIL ")
            + item.label
            + (f"  [{item.detail[:600]}]" if item.detail else "")
        )
    if outcome.error:
        print("ERROR " + str(outcome.error))
    print(f"{'PASS' if outcome.passed else 'FAIL'} results: {results}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
