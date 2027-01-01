"""SE-2911: a respawn at a medical room of a unit that isn't simulated on the player's node.

    python Test/unit_respawn_scenario.py [--cases offline,elsewhere,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Each case spawns a station with a medical room on node-1 (ShadowTestHarness, medbay=1),
makes it a unit of node-1, and has a player of its own on node-2: an identity on every role, bound at the World
Authority as a join binds it, and a bodiless player on node-2 (UnitRespawnTestRoutes). The respawn request goes through
the node's own respawn route (/respawn-test-request, the prefix the client's request runs). Placement is on, with
refusal and wait timers in seconds:

  offline     the unit is offline: node-2 summons it, placement loads it on node-2, the player is alive there within
              10 s of the request
  elsewhere   the unit is simulated on node-1 (node-2 may hold a ghost of it): node-2's own list leaves the room out,
              the World Authority's lists it as unit:ID, placement moves the unit to node-2 and the player is alive
              there within 10 s
  refused     the room is switched off: the World Authority refuses, and after respawns.refusalGraceSeconds the node
              gives the request up and shows the respawn screen again (the log line "respawn pending refused")
  pinned      the unit is pinned to node-1, so it never comes: after respawns.unitWaitSeconds the node gives up the
              same way
  idle        SE-2970: placement asked the idle unit to unload and node-1 still prepares the park (it profiles the
              unit for offline.observeSeconds, 40 s here) when the respawn is requested. The summons withdraws the
              unload, node-1 never parks the unit, placement moves it to node-2 and the player is alive there within
              35 s (each placement decision for a unit comes 10 s after the last). Without the Keep the unit
              parks, goes offline and loads on node-2 only after that.
              This case needs the survival copy of the world, which the scenario then runs on: a creative world's
              offline profile is complete at once, so its owner parks a unit as soon as it is asked.
  retiring    SE-2981, SE-3231: node-1 is recycled, as a rotation does, and placement grants its idle station to the
              drain's receiver, the hot spare. The respawn is requested right after that. The summons gets the unit
              by a grant to node-2: the player is alive within 20 s and the unit never goes offline. (Before
              SE-3231 the station was asked to unload, and the summons' grant dropped that unload.) Runs alone
              (--cases retiring): it needs node control with a hot spare, and node-1 leaves. It needs the survival
              world like idle.
  neighbor    SE-3020: a second station stands 50 m from the first one on node-1, a unit of its own. The respawn's
              summons takes it along (unit.respawnNeighborMeters, 50 m): the Gateway's log names it, and node-2
              simulates both units within 15 s of the request. This rig has no client, so the body hovering beside
              the two stations on node-1, which then hops to node-2, is not part of the case.

Before the fix a unit's room wasn't in the World Authority's list at all: every case stayed pending for 5 minutes and
the client's respawn screen hung.

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import os
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_core import _lines

N1, N2, WA = "node-1", "node-2", "wa-1"
CASES = ["offline", "elsewhere", "refused", "pinned", "idle", "neighbor"]
# Runs alone, with a hot spare: node-1 is recycled in it.
ROTATION_CASE = "retiring"
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "flip.leadMs": "300",
    "offline.observeSeconds": "5",
    # No player is near the stations: keep placement from unloading them while a case runs.
    "unit.idleSeconds": "3600",
    "unit.summonSeconds": "60",
    "respawns.refusalGraceSeconds": "5",
    "respawns.unitWaitSeconds": "20",
}
ALIVE_SECONDS = 10
# The idle case: the unit is idle after 3 s and its owner profiles it for 40 s before it parks. The unload is withdrawn
# 10 s after it was asked at the earliest and the grant comes 10 s after that (placement's decision spacing).
IDLE_CONFIG = {
    "unit.idleSeconds": "3",
    "offline.observeSeconds": "40",
    "offline.unknownBlocks": "Mean",
    "respawns.unitWaitSeconds": "60",
}
IDLE_ALIVE_SECONDS = 35
# The retiring case: the grant to node-2 comes 10 s after the one to the hot spare at the earliest (placement's decision
# spacing), the flip and the respawn take a few seconds more.
RETIRING_CONFIG = {
    "offline.observeSeconds": "40",
    "offline.unknownBlocks": "Mean",
    "respawns.unitWaitSeconds": "150",
}
RETIRING_ALIVE_SECONDS = 20
# The neighbor case: the second station's center is this far from the first one's, clear of its 40 m box (units that touch
# at rest are merged into one) but in reach of the summons. Both units are on node-2 this long after the request.
NEIGHBOR_OFFSET = 50
NEIGHBOR_SECONDS = 15
STEAM_BASE = int(os.environ.get("CLIENT_ID_BASE", "76561199500010300")) + 50


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def units(bench, name: str, grid: int) -> dict:
    for row in node(bench, name, "/units"):
        if row["unit"] == grid:
            return row
    return {"unit": grid, "role": "ghost", "epoch": 0}


def row(bench, grid: int) -> dict:
    return next(r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid)


def station(bench, name: str, grid: int) -> dict:
    return node(bench, name, f"/shadow-test-state?grid={grid}")


def wa_point(bench, room: int) -> dict | None:
    return next(
        (
            p
            for p in node(bench, N2, "/respawn-points")["points"]
            if p["RespawnEntityId"] == room
        ),
        None,
    )


def refusals(bench, steam: int) -> list[str]:
    log = bench.run_root / f"{N2}.log"
    if not log.exists():
        return []
    return [
        line.strip()
        for line in log.read_text(errors="replace").splitlines()
        if "respawn pending refused" in line and f"user={steam}" in line
    ]


class Case:
    def __init__(self, bench, name: str, index: int):
        self.bench, self.name = bench, name
        self.x = index * 20000.0
        spawned = node(
            bench,
            N1,
            f"/shadow-test-spawn?x={self.x}&y=0&z=0&owner=0&medbay=1",
            "POST",
        )
        self.grid, self.room = spawned["grid"], spawned["medbay"]
        self.check(
            "the station has a medical room", self.room != 0, json.dumps(spawned)
        )
        bench.cluster.post(f"/registry/units/create?unit={self.grid}&node={N1}")
        wait_until(
            lambda: units(bench, N1, self.grid)["role"] == "sim",
            30,
            f"{name}: node-1 owns the unit",
        )
        try:
            wait_until(
                lambda: any(
                    r["Unit"] == self.grid
                    for r in bench.cluster.get("/registry/units/respawns")
                ),
                30,
                f"{name}: node-1 reports the unit's medical room",
            )
        except (
            Exception
        ) as exception:  # noqa: BLE001 - a build before SE-2911 has no such route
            self.check(
                "node-1 reports the unit's medical room", False, str(exception)[:200]
            )
        self.steam = STEAM_BASE + index
        made = node(
            bench,
            WA,
            f"/bot-ship-test-identity?name=se2911-{name}&steamId={self.steam}",
            "POST",
        )
        self.identity = made["identityId"]
        for role in (N1, N2):
            node(
                bench,
                role,
                f"/bot-ship-test-identity?name=se2911-{name}&steamId={self.steam}"
                f"&identityId={self.identity}",
                "POST",
            )
        bound = node(
            bench,
            WA,
            f"/unit-respawn-test-bind?steamId={self.steam}&identityId={self.identity}",
            "POST",
        )
        self.check(
            "the player is bound at the World Authority",
            bound["bound"],
            json.dumps(bound),
        )
        player = node(
            bench,
            N2,
            f"/unit-respawn-test-player?steamId={self.steam}&identityId={self.identity}",
            "POST",
        )
        self.check(
            "a bodiless player on node-2",
            player["identityId"] == self.identity and player["character"] == 0,
            json.dumps(player),
        )

    def check(self, label: str, ok: bool, detail: str = "") -> bool:
        self.bench.check(f"{self.name}: {label}", ok, detail)
        return ok

    def listed(self, origin: str) -> dict:
        """The World Authority's point for the room; a failed check (and an empty point) when it never lists it, and
        the case goes on: before SE-2911 no unit room was listed, and the respawn hung.
        """
        try:
            return wait_until(
                lambda: (p := wa_point(self.bench, self.room))
                and p["Origin"] == origin
                and p,
                30,
                f"{self.name}: the World Authority lists the room as {origin}",
            )
        except Exception as exception:  # noqa: BLE001
            self.check(
                f"the World Authority lists the room as {origin}", False, str(exception)
            )
            return {}

    def request(self) -> float:
        started = time.monotonic()
        routed = node(
            self.bench,
            N2,
            f"/respawn-test-request?userId={self.steam}&respawnEntityId={self.room}",
            "POST",
        )
        self.check("node-2 routes the request", routed["routed"], json.dumps(routed))
        return started

    def player(self) -> dict:
        return node(self.bench, N2, f"/respawn-test-player?userId={self.steam}")

    def alive_on_node2(
        self, started: float, within: float = ALIVE_SECONDS, patience: float = 60
    ) -> None:
        def alive():
            p = self.player()
            return p if p.get("character") and p.get("dead") is False else None

        try:
            p = wait_until(
                alive, patience, f"{self.name}: the player is alive on node-2"
            )
        except Exception as exception:  # noqa: BLE001
            pending = node(
                self.bench, N2, f"/unit-respawn-test-pending?steamId={self.steam}"
            )["pending"]
            self.check(
                "the player is alive on node-2",
                False,
                f"{exception}; still pending: {pending}",
            )
            return
        seconds = time.monotonic() - started
        self.bench.record(f"{self.name}-respawn", {"seconds": seconds, "player": p})
        self.check(
            f"alive on node-2 within {within:.0f} s",
            seconds <= within,
            f"{seconds:.1f} s",
        )
        u = units(self.bench, N2, self.grid)
        self.check("node-2 simulates the unit", u["role"] == "sim", json.dumps(u))
        self.check(
            "nothing pending",
            not node(
                self.bench, N2, f"/unit-respawn-test-pending?steamId={self.steam}"
            )["pending"],
        )

    def refused(self, started: float, reason: str, within: float) -> None:
        try:
            lines = wait_until(
                lambda: refusals(self.bench, self.steam),
                within + 30,
                f"{self.name}: node-2 refuses the respawn",
            )
        except Exception as exception:  # noqa: BLE001
            self.check(f"refused ({reason})", False, str(exception))
            return
        seconds = time.monotonic() - started
        self.bench.record(f"{self.name}-refusal", {"seconds": seconds, "lines": lines})
        self.check(
            f"refused ({reason}) within {within + 10:.0f} s",
            any(f"reason={reason}" in line for line in lines)
            and seconds <= within + 10,
            f"{seconds:.1f} s: {lines[-1]}",
        )
        self.check(
            "the request is no longer pending",
            not node(
                self.bench, N2, f"/unit-respawn-test-pending?steamId={self.steam}"
            )["pending"],
        )
        self.check("the player has no body", not self.player().get("character"))


def case_offline(bench, case: Case) -> None:
    bench.cluster.post(f"/registry/units/unload?unit={case.grid}")
    wait_until(
        lambda: row(bench, case.grid)["Offline"], 60, "offline: the unit goes offline"
    )
    case.listed(f"unit:{case.grid}")
    case.alive_on_node2(case.request())


def case_elsewhere(bench, case: Case) -> None:
    point = case.listed(f"unit:{case.grid}")
    case.check("the room is working", point.get("Working", False), json.dumps(point))
    ghost = station(bench, N2, case.grid)
    local = node(bench, N2, f"/unit-respawn-test-local?identityId={case.identity}")
    bench.record("elsewhere-node2-before", {"station": ghost, "local": local})
    case.check(
        "node-2's own list leaves out the room of a unit it doesn't simulate"
        + (" (a ghost here)" if ghost.get("ghost") else ""),
        all(p["room"] != case.room for p in local),
        json.dumps(local),
    )
    case.alive_on_node2(case.request())


def case_refused(bench, case: Case) -> None:
    node(bench, N1, f"/respawn-test-enable?entity={case.room}&enabled=false", "POST")
    wait_until(
        lambda: (p := wa_point(bench, case.room)) and not p["Working"],
        30,
        "refused: the World Authority sees the room off",
    )
    case.refused(
        case.request(), "point-refused", float(CONFIG["respawns.refusalGraceSeconds"])
    )


def case_pinned(bench, case: Case) -> None:
    bench.cluster.post(f"/registry/units/pin?unit={case.grid}&node={N1}")
    try:
        case.listed(f"unit:{case.grid}")
        case.refused(
            case.request(), "unit-not-here", float(CONFIG["respawns.unitWaitSeconds"])
        )
        case.check(
            "the pinned unit stayed on node-1",
            row(bench, case.grid)["Owner"]["Node"] == N1,
        )
    finally:
        bench.cluster.post(f"/registry/units/pin?unit={case.grid}&node=")


def case_idle(bench, case: Case) -> None:
    parks = node(bench, N1, "/unit-flips")["offline"]["parks"]
    bench.cluster.handover_config(IDLE_CONFIG)
    try:
        asked = wait_until(
            lambda: row(bench, case.grid)["Unload"],
            60,
            "idle: placement asks the idle unit to unload",
            interval=0.2,
        )
        case.listed(f"unit:{case.grid}")
        started = case.request()
        kept = rf"unit {case.grid} kept loaded \(unload {asked} withdrawn\): pinned or summoned to {N2}"
        try:
            wait_until(
                lambda: _lines(bench, "gateway", kept),
                20,
                "idle: the summons withdraws the unload",
            )
        except Exception:  # noqa: BLE001 - the check below reports it
            pass
        case.check(
            f"the summons withdrew the pending idle unload {asked}",
            bool(_lines(bench, "gateway", kept)),
            json.dumps(row(bench, case.grid))[:300],
        )
        case.alive_on_node2(started, IDLE_ALIVE_SECONDS)
        now = row(bench, case.grid)
        case.check(
            "node-1 never parked the unit and it never went offline",
            node(bench, N1, "/unit-flips")["offline"]["parks"] == parks
            and now["Unloads"] == asked
            and not now["Offline"],
            json.dumps(
                {"parks": node(bench, N1, "/unit-flips")["offline"], "row": now}
            )[:400],
        )
    finally:
        bench.cluster.handover_config({key: CONFIG.get(key) for key in IDLE_CONFIG})


def case_retiring(bench, case: Case) -> None:
    bench.cluster.handover_config(RETIRING_CONFIG)
    bench.record(
        "retiring-remove",
        bench.cluster.nodes_stop(
            "recycle", N1, reason="SE-2981: a respawn at a retiring node's station"
        ),
    )
    drained = rf"unit {case.grid} granted to .*: its node {N1} retires.* to the drain's receiver"
    wait_until(
        lambda: _lines(bench, "gateway", drained),
        60,
        "retiring: placement grants the retiring node's unit to the drain's receiver",
        interval=0.2,
    )
    case.listed(f"unit:{case.grid}")
    started = case.request()
    case.alive_on_node2(started, RETIRING_ALIVE_SECONDS, patience=150)
    # node-2 simulates the unit a heartbeat before its row says so.
    wait_until(
        lambda: row(bench, case.grid)["Owner"]["Node"] == N2,
        10,
        "retiring: node-2 owns the unit",
    )
    now = row(bench, case.grid)
    granted = _lines(bench, "gateway", rf"unit {case.grid} granted to {N2} .*summoned")
    offline = _lines(bench, "gateway", rf"Unit {case.grid}: offline at epoch")
    case.check(
        "the summons got the unit by a grant, and nothing asked it to unload",
        bool(granted) and not now["Unloads"],
        json.dumps({"granted": granted[-1:], "row": now})[:400],
    )
    case.check(
        "the unit never went offline and was never kept on the retiring node",
        not offline
        and not _lines(bench, "gateway", rf"unit {case.grid} kept loaded")
        and now["Owner"]["Node"] == N2,
        json.dumps({"offline": offline[-1:], "row": now})[:400],
    )


def case_neighbor(bench, case: Case) -> None:
    yard = node(
        bench,
        N1,
        f"/shadow-test-spawn?x={case.x + NEIGHBOR_OFFSET}&y=0&z=0&owner=0",
        "POST",
    )["grid"]
    bench.cluster.post(f"/registry/units/create?unit={yard}&node={N1}")
    wait_until(
        lambda: units(bench, N1, yard)["role"] == "sim",
        30,
        "neighbor: node-1 owns the second station",
    )
    # The summons takes the units whose place the Gateway has. No route shows that; the node samples places once a second
    # and sends them with its next heartbeat.
    time.sleep(3)
    case.check(
        "the two stations are two units of node-1",
        row(bench, case.grid)["Owner"]["Node"] == N1
        and row(bench, yard)["Owner"]["Node"] == N1,
    )
    case.listed(f"unit:{case.grid}")
    started = case.request()
    case.alive_on_node2(started)

    def both():
        return all(
            units(bench, N2, unit)["role"] == "sim" for unit in (case.grid, yard)
        )

    try:
        wait_until(both, 60, "neighbor: node-2 simulates both stations")
    except Exception as exception:  # noqa: BLE001
        case.check("node-2 simulates both stations", False, str(exception))
        return
    seconds = time.monotonic() - started
    case.check(
        f"node-2 simulates both stations within {NEIGHBOR_SECONDS} s",
        seconds <= NEIGHBOR_SECONDS,
        f"{seconds:.1f} s",
    )
    # A player alive on node-2 pulls the second station there too, later; the log line says the summons took it.
    taken = _lines(
        bench,
        "gateway",
        rf"unit {case.grid}'s respawn summons takes its neighbors within 50 m to {N2}: {yard}\b",
    )
    case.check("the summons took the second station along", bool(taken))


def run(bench, selected: list[str]) -> None:
    if "idle" in selected or ROTATION_CASE in selected:
        bench.cluster.config.world_template = bench_module.survival_template(bench)
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            case = Case(bench, name, index)
            globals()["case_" + name](bench, case)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
    bench.record("respawn-status-node2", node(bench, N2, "/respawn-points")["units"])


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in [*CASES, ROTATION_CASE]]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    if ROTATION_CASE in selected and len(selected) > 1:
        parser.error(f"the case {ROTATION_CASE} runs alone")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-respawn")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 2
    if ROTATION_CASE in selected:
        scenario.node_control = True
        scenario.spare_nodes = 1
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-RESPAWN",
        "SE-2911: a respawn at a medical room of a unit simulated elsewhere or offline",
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
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
