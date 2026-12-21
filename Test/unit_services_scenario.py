"""SE-2941: units in the World Authority's ledgers, ghost copies out of the PCU, contract offers and ship storage.

    python Test/unit_services_scenario.py [--cases offline-pcu,ghost-pcu,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client. Each case spawns a station on node-1 (ShadowTestHarness, built by a player identity
with a bank account) and makes it a unit of node-1. A ghost on node-2 is the shadow of a grant to node-2, then the
plain ghost the withdrawn grant leaves.

  offline-pcu      the unit is unloaded (offline): the World Authority's PCU ledger still counts its blocks, under the
                   offline origin, and the cluster-wide total holds
  ghost-pcu        node-2 holds a shadow, then a ghost of the unit: node-2's report leaves the copy out, the total
                   counts the unit once, and node-2's own limit verdict sees the same total
  offline-antenna  a unit with a broadcasting antenna is unloaded: the antenna stays in the World Authority's antenna
                   graph with the origin unit:ID
  offline-jump     the jump obstacle query of a departure node gets the offline unit's grid box from the World Authority
  contract-ghost   an offer posted at the unit's contract block: node-2's shadow doesn't offer it as well, and after a
                   flip to node-2 the cluster offers it once, on node-2
  ghost-store      node-2 stores node-1's unit at a Services terminal through its ghost: refused, the unit keeps flying
                   on node-1 and no stored copy appears
  offline-safezone a unit with a safe zone that is on is unloaded: the World Authority's safe zone ledger keeps the
                   zone under the offline origin, and node-2 still lists it
  cleaner-unit     an ownerless 8-block armor wreck is a unit of node-1: the wreckage cleaner removes it
                   (cleanup.wreckSeconds 10) and its log line names the unit
  remote-pull      node-1's partition-of answers the unit of a unit grid: the remote pull's summons look it up there.
                   The pull itself needs a client with antenna reach on node-2, which this rig has none of
  rest-join        two static stations 0.5 m apart, each made a unit of node-1, join one unit (SE-2939's rest rule):
                   the Registry's voxel reset occupancy keeps a sphere around both, online and once it is unloaded
  npc-census       an ownerless wreck is a unit of node-1: the Registry's NPC census lists it online and node-1 has a
                   census snapshot; after a flip to node-2 its unvisited seconds go on from where node-1 left them;
                   unloaded, it is listed offline
  antenna-scan     node-1 simulates a unit with an antenna and holds the proxy of a node-2 unit's antenna 50 km away:
                   the proxy scan throttle sees node-1's unit sphere and bands the proxy (it doesn't own nothing)
  voxel-loose      loose iron ore 250 m and 2 km from an edited asteroid: the World Authority resets the asteroid on
                   every node and node-1 removes the near ore, which rides no partition; the far ore stays

--partitions-off runs on a world on units alone: the fixture world starts in partitions, stops, and is converted
(SE-2944's converter: plan, to-units, apply), which removes its partition rows and sets partitions.enabled false
(SE-2943's switch); the cluster then starts again on units. The last three cases are SE-2941's units-only gaps: with partitions off the census answered 503 (no NPC spawns, no bot
ship cleanup, unvisited counts restarting after a flip), every proxy scanned at the vanilla rate, and the voxel reset
occupancy stayed incomplete, so no reset ran and no loose ore was removed.

Before SE-2941 an offline unit dropped out of the PCU ledger, the antenna graph and the jump obstacles, a copy counted
its blocks a second time, adopted the unit's offers and could be stored. Its safe zone dropped out of the ledger, the
cleaners skipped a unit as "partition not owned here", and a pull of a unit grid ended as "partition-unknown".

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import random
import subprocess
import time
from datetime import datetime, timezone

import bench as bench_module
from cluster import wait_until
from scenarios_blocks import _identity, _request_result

N1, N2, WA = "node-1", "node-2", "wa-1"
CASES = [
    "offline-pcu",
    "ghost-pcu",
    "offline-antenna",
    "offline-jump",
    "contract-ghost",
    "ghost-store",
    "offline-safezone",
    "cleaner-unit",
    "remote-pull",
    "rest-join",
    "npc-census",
    "antenna-scan",
    "voxel-loose",
]
CONFIG = {
    "offline.enabled": "false",
    "shadow.intervalMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "flip.leadMs": "300",
    "offline.observeSeconds": "5",
    # Grants stay grants: placement would move a granted unit to the shadow's node at once.
    "unit.placement": "false",
    # npc-census: the ownerless wreck must outlive its unvisited count.
    "cleanup.unownedMinutes": "600",
}
SETTLE = 45  # seconds: a node reports its usage every second, the units' ledgers go every 5 s, the WA polls every 5 s
REFUSED_LINE = "a copy of a unit simulated on another node"
WRECK_SECONDS = 10


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def units(bench, name: str, grid: int) -> dict:
    for row in node(bench, name, "/units"):
        if row["unit"] == grid:
            return row
    return {"unit": grid, "role": "ghost", "epoch": 0}


def row(bench, grid: int) -> dict:
    return next(r for r in bench.cluster.get("/registry/units") if r["Unit"] == grid)


def poll(predicate, timeout: float):
    """wait_until that answers None on a timeout, so the check that follows records what it saw."""
    try:
        return wait_until(predicate, timeout, "condition")
    except Exception:  # noqa: BLE001
        return None


def ledgers(bench):
    try:
        return bench.cluster.get("/registry/unit-ledgers")
    except (
        Exception
    ) as exception:  # noqa: BLE001 - a Registry before SE-2941 has no such route
        return str(exception)[:200]


class Fixture:
    def __init__(self, bench, owner: int):
        self.bench, self.owner = bench, owner

    def pcu(self, at: str = WA) -> dict:
        """The owner's pool as ``at`` sees it: per origin of the merged ledger, the total and the local part."""
        status = node(self.bench, at, f"/pcu-test-status?owner={self.owner}")
        ledger = status["ledger"]
        origins = {
            r["origin"]: sum(
                p["PcuBuilt"] for p in r["pools"] if p["Key"] == ledger["key"]
            )
            for r in ledger["nodes"]
        }
        return {
            "origins": origins,
            "local": status["localPcuBuilt"] or 0,
            "remote": ledger["remotePcuBuilt"],
            "total": (status["localPcuBuilt"] or 0) + ledger["remotePcuBuilt"],
        }

    def steady_pcu(self, at: str = WA) -> dict:
        """Two equal readings 3 s apart: the reports in between have arrived."""

        def same():
            first = self.pcu(at)
            time.sleep(3)
            second = self.pcu(at)
            return second if first == second else None

        return poll(same, 30) or self.pcu(at)

    def station(self, name: str, index: int, extras: str = "") -> dict:
        spawned = node(
            self.bench,
            N1,
            f"/shadow-test-spawn?x={index * 20000.0}&y=0&z=50000&owner={self.owner}&pb=0{extras}",
            "POST",
        )
        self.bench.record(f"{name}-spawned", spawned)
        grid = spawned["grid"]
        self.bench.cluster.post(f"/registry/units/create?unit={grid}&node={N1}")
        wait_until(
            lambda: units(self.bench, N1, grid)["role"] == "sim",
            30,
            f"{name}: node-1 owns the unit",
        )
        wait_until(
            lambda: node(self.bench, N1, f"/partition-of?entity={grid}")["partition"]
            == 0,
            30,
            f"{name}: the station leaves its partition",
        )
        return spawned

    def unload(self, name: str, grid: int) -> None:
        # The owner reports a unit's ledger every 5 s, when it changed: two rounds, so the Registry has it.
        time.sleep(12)
        self.bench.cluster.post(f"/registry/units/unload?unit={grid}")
        wait_until(
            lambda: row(self.bench, grid)["Offline"],
            60,
            f"{name}: the unit goes offline",
        )
        wait_until(
            lambda: not node(self.bench, N1, f"/shadow-test-state?grid={grid}")[
                "present"
            ],
            30,
            f"{name}: node-1 closed the unit's grid",
        )

    def grant(self, name: str, grid: int) -> int:
        grant = self.bench.cluster.post(
            f"/registry/units/grant?unit={grid}&target={N2}"
        )["grant"]
        wait_until(
            lambda: (u := units(self.bench, N2, grid))["role"] == "shadow"
            and u["epoch"] == grant,
            30,
            f"{name}: node-2 holds the shadow of grant {grant}",
        )
        wait_until(
            lambda: node(self.bench, N2, f"/shadow-test-state?grid={grid}")["present"],
            30,
            f"{name}: node-2 built the shadow",
        )
        return grant

    def withdraw(self, name: str, grid: int) -> None:
        self.bench.cluster.post(f"/registry/units/withdraw?unit={grid}")
        wait_until(
            lambda: units(self.bench, N2, grid)["role"] == "ghost"
            and (s := node(self.bench, N2, f"/shadow-test-state?grid={grid}"))[
                "present"
            ]
            and s["ghost"],
            30,
            f"{name}: node-2 keeps a plain ghost",
        )


def case_offline_pcu(bench, fx: Fixture, index: int) -> None:
    before = fx.steady_pcu()
    spawned = fx.station("offline-pcu", index)
    grid, unit_pcu = spawned["grid"], spawned["pcu"]
    online = (
        poll(
            lambda: (p := fx.pcu())["total"] == before["total"] + unit_pcu and p, SETTLE
        )
        or fx.pcu()
    )
    bench.check(
        "offline-pcu: the World Authority counts the unit simulated on node-1",
        online["total"] == before["total"] + unit_pcu,
        json.dumps({"unitPcu": unit_pcu, "before": before, "online": online}),
    )
    fx.unload("offline-pcu", grid)
    # A converted world (--partitions-off) has offline units of its own under the same origin.
    parked = online["origins"].get("offline:partitions", 0)
    offline = (
        poll(
            lambda: (p := fx.pcu())["origins"].get("offline:partitions", 0)
            == parked + unit_pcu
            and p["total"] == online["total"]
            and p,
            SETTLE,
        )
        or fx.pcu()
    )
    bench.record(
        "offline-pcu",
        {
            "unitPcu": unit_pcu,
            "before": before,
            "online": online,
            "offline": offline,
            "ledgers": ledgers(bench),
        },
    )
    bench.check(
        f"offline-pcu: the offline unit's {unit_pcu} PCU stay in the World Authority's ledger (offline origin)",
        offline["origins"].get("offline:partitions", 0) == parked + unit_pcu,
        json.dumps(offline),
    )
    bench.check(
        "offline-pcu: the cluster-wide total holds through the unload",
        offline["total"] == online["total"],
        f"online {online['total']}, offline {offline['total']}",
    )
    # node-2 has it from the World Authority's next snapshot.
    seen = poll(
        lambda: (p := fx.pcu(N2))["total"] == online["total"] and p, SETTLE
    ) or fx.pcu(N2)
    bench.check(
        "offline-pcu: node-2's verdict total holds too",
        seen["total"] == online["total"],
        json.dumps(seen),
    )


def case_ghost_pcu(bench, fx: Fixture, index: int) -> None:
    spawned = fx.station("ghost-pcu", index)
    grid, unit_pcu = spawned["grid"], spawned["pcu"]
    time.sleep(3)
    sim = fx.steady_pcu()
    node2 = sim["origins"].get(N2, 0)
    numbers = {"unitPcu": unit_pcu, "sim": sim}
    for copy, make in (("shadow", fx.grant), ("ghost", fx.withdraw)):
        make(f"ghost-pcu {copy}", grid)
        time.sleep(3)
        seen = fx.steady_pcu()
        view = fx.pcu(N2)
        numbers[copy] = {"wa": seen, "node2": view}
        added = seen["origins"].get(N2, 0) - node2
        bench.check(
            f"ghost-pcu: node-2's report leaves its {copy} out ({added} PCU added, the unit has {unit_pcu})",
            added == 0,
            json.dumps(seen),
        )
        bench.check(
            f"ghost-pcu: with a {copy} on node-2 the cluster counts the unit once",
            seen["total"] == sim["total"],
            f"simulated only {sim['total']}, with the {copy} {seen['total']}",
        )
        bench.check(
            f"ghost-pcu: node-2's own verdict total counts the unit once ({copy})",
            view["total"] == sim["total"],
            json.dumps(view),
        )
    bench.record("ghost-pcu", numbers)


def case_offline_antenna(bench, fx: Fixture, index: int) -> None:
    spawned = fx.station("offline-antenna", index, "&antenna=1")
    grid, antenna = spawned["grid"], spawned["antenna"]

    def entry():
        return next(
            (
                e
                for e in node(bench, WA, "/antenna-graph")["entries"]
                if e["AntennaEntityId"] == antenna
            ),
            None,
        )

    online = poll(entry, SETTLE)
    bench.check(
        "offline-antenna: the World Authority's graph has the antenna from node-1",
        bool(online) and online["Origin"] == N1,
        json.dumps(online),
    )
    fx.unload("offline-antenna", grid)
    origin = f"unit:{grid}"
    moved = poll(lambda: (e := entry()) and e["Origin"] == origin and e, SETTLE)
    time.sleep(15)
    later = entry()
    bench.record(
        "offline-antenna",
        {"online": online, "offline": moved, "later": later, "ledgers": ledgers(bench)},
    )
    bench.check(
        f"offline-antenna: the offline unit's antenna stays in the graph as {origin}",
        bool(moved),
        json.dumps(later),
    )
    bench.check(
        "offline-antenna: and is still there 15 s later",
        bool(later) and later["Origin"] == origin,
        json.dumps(later),
    )


def case_offline_jump(bench, fx: Fixture, index: int) -> None:
    spawned = fx.station("offline-jump", index)
    grid = spawned["grid"]
    centre = (index * 20000.0, 0.0, 50000.0)
    box = "&".join(
        f"{axis}{end}={value + (500 if end else -500)}"
        for end in (0, 1)
        for axis, value in zip("xyz", centre)
    )

    def query():
        return node(bench, N1, f"/jump-obstacle-test-query?{box}")

    def holds(rows) -> bool:
        """A box that overlaps 30 m around the station's origin."""
        return any(
            all(r[i] <= centre[i] + 30 and r[i + 3] >= centre[i] - 30 for i in range(3))
            for r in rows or []
        )

    online = query()
    bench.check(
        "offline-jump: node-1 answers with the unit's box while it simulates it",
        holds((online["nodes"].get(N1) or {}).get("rows")),
        json.dumps(online),
    )
    fx.unload("offline-jump", grid)
    offline = (
        poll(
            lambda: (q := query())
            and holds((q["nodes"].get(WA) or {}).get("rows"))
            and q,
            SETTLE,
        )
        or query()
    )
    bench.record(
        "offline-jump",
        {"online": online, "offline": offline, "ledgers": ledgers(bench)},
    )
    bench.check(
        "offline-jump: the World Authority answers the jump query with the offline unit's box",
        holds((offline["nodes"].get(WA) or {}).get("rows")),
        json.dumps(offline),
    )


def offers(bench, name: str, block: int) -> dict:
    try:
        return node(bench, name, f"/contract-test-offers?block={block}")
    except Exception as exception:  # noqa: BLE001
        return {"error": str(exception)[:200], "contracts": []}


def case_contract_ghost(bench, fx: Fixture, index: int) -> None:
    spawned = fx.station("contract-ghost", index, "&contract=1")
    grid, block = spawned["grid"], spawned["contract"]
    posted = node(bench, N1, f"/contract-test-post?block={block}&reward=1000", "POST")
    contract = posted["contractId"]
    bench.check(
        "contract-ghost: an offer is posted at the unit's block on node-1",
        posted["success"],
        json.dumps(posted),
    )
    fx.grant("contract-ghost", grid)
    time.sleep(5)
    shadow = {name: offers(bench, name, block) for name in (N1, N2)}
    bench.check(
        "contract-ghost: node-1 offers it, node-2's shadow doesn't",
        contract in shadow[N1]["contracts"]
        and shadow[N2].get("here")
        and contract not in shadow[N2]["contracts"],
        json.dumps(shadow),
    )
    node(bench, N1, f"/unit-flip?unit={grid}", "POST")
    wait_until(
        lambda: units(bench, N2, grid)["role"] == "sim",
        60,
        "contract-ghost: node-2 simulates the unit",
    )
    flipped = poll(
        lambda: (o := {name: offers(bench, name, block) for name in (N1, N2)})[N2][
            "contracts"
        ].count(contract)
        == 1
        and o,
        30,
    )
    time.sleep(5)
    after = {name: offers(bench, name, block) for name in (N1, N2)}
    bench.record(
        "contract-ghost",
        {"contract": contract, "shadow": shadow, "flipped": flipped, "after": after},
    )
    bench.check(
        "contract-ghost: after the flip node-2 offers it once",
        after[N2]["contracts"].count(contract) == 1,
        json.dumps(after),
    )
    bench.check(
        "contract-ghost: and node-1 no longer does",
        contract not in after[N1]["contracts"],
        json.dumps(after),
    )


def log_lines(bench, name: str, text: str) -> list[str]:
    log = bench.run_root / f"{name}.log"
    if not log.exists():
        return []
    return [
        line.strip()
        for line in log.read_text(errors="replace").splitlines()
        if text in line
    ]


def refusals(bench) -> list[str]:
    return log_lines(bench, N2, REFUSED_LINE)


def case_ghost_store(bench, fx: Fixture, index: int) -> None:
    hangar = node(
        bench,
        N2,
        f"/shadow-test-spawn?x={index * 20000.0}&y=0&z=-50000&owner={fx.owner}&pb=0&terminal=1",
        "POST",
    )
    bench.record("ghost-store-hangar", hangar)
    bench.cluster.post(f"/registry/units/create?unit={hangar['grid']}&node={N2}")
    wait_until(
        lambda: units(bench, N2, hangar["grid"])["role"] == "sim",
        30,
        "ghost-store: node-2 owns the hangar",
    )
    spawned = fx.station("ghost-store", index)
    grid = spawned["grid"]
    fx.grant("ghost-store", grid)
    fx.withdraw("ghost-store", grid)
    request = node(
        bench,
        N2,
        f"/block-test-store-grid?terminal={hangar['terminal']}&grid={grid}&owner={fx.owner}",
        "POST",
    )["request"]
    result = _request_result(bench, N2, request, 60)
    time.sleep(3)
    stored = node(bench, N2, "/block-test-stored-grids")["grids"]
    on_node1 = node(bench, N1, f"/shadow-test-state?grid={grid}")
    lines = refusals(bench)
    bench.record(
        "ghost-store",
        {
            "result": result,
            "stored": stored,
            "node1": on_node1,
            "unit": units(bench, N1, grid),
            "lines": lines,
        },
    )
    bench.check(
        "ghost-store: node-2 refuses to store the ghost",
        result not in (None, "Success"),
        str(result),
    )
    bench.check(
        "ghost-store: no stored copy of the unit on node-2",
        not any(g["name"] == "shadow-station" for g in stored),
        json.dumps(stored),
    )
    bench.check(
        "ghost-store: the unit runs on in node-1",
        on_node1["present"] and units(bench, N1, grid)["role"] == "sim",
        json.dumps(on_node1),
    )
    bench.check(
        f"ghost-store: node-2's log says '{REFUSED_LINE}'", bool(lines), str(lines[-1:])
    )


def case_offline_safezone(bench, fx: Fixture, index: int) -> None:
    spawned = fx.station("offline-safezone", index, "&safezone=1")
    grid, block = spawned["grid"], spawned["safezone"]
    on = node(bench, N1, f"/block-test-safezone-on?block={block}", "POST")
    bench.record("offline-safezone-on", on)
    views = {}

    def under(name: str, origin: str) -> bool:
        views[name] = node(bench, name, "/safe-zone-ledger")
        return any(
            z["i"] == block
            for r in views[name]["status"]["nodes"]
            if r["origin"] == origin
            for z in r["zones"]
        )

    online = poll(lambda: under(WA, N1), SETTLE)
    bench.check(
        "offline-safezone: the World Authority's ledger has the zone from node-1",
        bool(online) and on.get("enabled") is True,
        json.dumps({"on": on, "wa": views.get(WA)}),
    )
    fx.unload("offline-safezone", grid)
    offline = poll(lambda: under(WA, "offline:partitions"), SETTLE)
    remote = poll(
        lambda: any(
            z["block"] == block for z in node(bench, N2, "/safe-zone-ledger")["remote"]
        ),
        SETTLE,
    )
    bench.record(
        "offline-safezone",
        {"block": block, "views": views, "ledgers": ledgers(bench)},
    )
    bench.check(
        "offline-safezone: the offline unit's zone stays in the World Authority's ledger (offline origin)",
        bool(offline),
        json.dumps(views.get(WA)),
    )
    bench.check(
        "offline-safezone: node-2 still lists the zone",
        bool(remote),
        json.dumps(node(bench, N2, "/safe-zone-ledger")["remote"]),
    )


def case_cleaner_unit(bench, fx: Fixture, index: int) -> None:
    wreck = node(
        bench,
        N1,
        f"/trash-test-spawn?x={index * 20000.0}&y=0&z=-50000&blocks=8&builtBy=0",
        "POST",
    )
    bench.record("cleaner-unit-spawned", wreck)
    grid = int(wreck["grid"])
    bench.cluster.post(f"/registry/units/create?unit={grid}&node={N1}")
    wait_until(
        lambda: units(bench, N1, grid)["role"] == "sim",
        30,
        "cleaner-unit: node-1 owns the unit",
    )
    wait_until(
        lambda: node(bench, N1, f"/partition-of?entity={grid}")["partition"] == 0,
        30,
        "cleaner-unit: the wreck leaves its partition",
    )
    # Only now: in its partition the wreck would go before it is a unit.
    bench.record(
        "cleaner-unit-config",
        bench.cluster.handover_config({"cleanup.wreckSeconds": str(WRECK_SECONDS)}),
    )
    try:
        gone = poll(
            lambda: not node(bench, N1, f"/shadow-test-state?grid={grid}")["present"],
            WRECK_SECONDS + 50,
        )
    finally:
        bench.cluster.handover_config({"cleanup.wreckSeconds": "0"})
    lines = log_lines(bench, N1, f"wreck cleanup removed grid {grid} ")
    skips = log_lines(bench, N1, "wreck cleanup")[-3:]
    bench.record(
        "cleaner-unit",
        {"grid": grid, "gone": bool(gone), "lines": lines, "skips": skips},
    )
    bench.check(
        f"cleaner-unit: the wreckage cleaner removes the unit wreck on node-1 within {WRECK_SECONDS + 50} s",
        bool(gone),
        str(skips),
    )
    bench.check(
        f"cleaner-unit: its log line names 'unit {grid}'",
        any(f"in unit {grid}:" in line for line in lines),
        str(lines[-1:] or skips),
    )


def case_remote_pull(bench, fx: Fixture, index: int) -> None:
    grid = fx.station("remote-pull", index)["grid"]
    of = node(bench, N1, f"/partition-of?entity={grid}")
    bench.record("remote-pull", of)
    bench.check(
        "remote-pull: node-1's partition-of answers the unit of a unit grid (no partition)",
        of.get("partition") == 0 and of.get("unit") == grid,
        json.dumps(of),
    )


def covers(sphere, grids: list[dict], loose: float) -> bool:
    """The sphere, less the unit.looseMeters the Registry grows it by, holds each grid's bounding sphere (1 m slack)."""
    x, y, z, radius = sphere[:4]
    return all(
        sum((a - b) ** 2 for a, b in zip((x, y, z), g["center"])) ** 0.5 + g["radius"]
        <= radius - loose + 1
        for g in grids
    )


def case_rest_join(bench, fx: Fixture, index: int) -> None:
    first = fx.station("rest-join a", index)
    # The armor row is one block deep (2.5 m): 3 m further along z leaves a 0.5 m gap, inside unit.restJoinMeters.
    spawned = node(
        bench,
        N1,
        f"/shadow-test-spawn?x={index * 20000.0}&y=0&z=50003&owner={fx.owner}&pb=0",
        "POST",
    )
    bench.record("rest-join-spawned", {"first": first, "second": spawned})
    grids = [first, spawned]
    ids = [g["grid"] for g in grids]
    bench.cluster.post(f"/registry/units/create?unit={ids[1]}&node={N1}")

    def joined():
        seen = node(bench, N1, f"/lifecycle-test-state?ids={ids[0]},{ids[1]}")[
            "entities"
        ]
        found = {e["id"]: e["unit"] for e in seen}
        return found[ids[0]] == found[ids[1]] != 0 and found[ids[0]]

    unit = poll(joined, 60)
    bench.check(
        "rest-join: the two stations 0.5 m apart are one unit",
        bool(unit),
        json.dumps(node(bench, N1, f"/lifecycle-test-state?ids={ids[0]},{ids[1]}")),
    )
    if not unit:
        return
    config = bench.cluster.handover_config()
    loose = float((config.get("config") or config).get("unit.looseMeters") or 1000)

    def occupancy():
        return bench.cluster.get("/registry/voxel-reset-occupancy")

    def held():
        return any(covers(s, grids, loose) for s in occupancy()["spheres"])

    online = poll(held, SETTLE)
    rows = {"online": row(bench, unit)}
    bench.check(
        "rest-join: the voxel reset occupancy holds a sphere around both stations",
        bool(online),
        json.dumps({"grids": grids, "row": rows["online"], "loose": loose})[:600],
    )
    bench.cluster.post(f"/registry/units/unload?unit={unit}")
    gone = poll(
        lambda: row(bench, unit)["Offline"]
        and not any(
            node(bench, N1, f"/shadow-test-state?grid={g}")["present"] for g in ids
        ),
        90,
    )
    rows["offline"] = row(bench, unit)
    bench.check(
        "rest-join: unloaded, both stations leave node-1", bool(gone), str(rows)[:400]
    )
    offline = poll(held, SETTLE)
    bench.record(
        "rest-join",
        {
            "unit": unit,
            "grids": grids,
            "loose": loose,
            "rows": rows,
            "occupancy": occupancy(),
        },
    )
    bench.check(
        "rest-join: the offline unit's sphere still covers both stations",
        bool(offline),
        json.dumps(rows["offline"])[:400],
    )


def census(bench):
    try:
        return bench.cluster.get("/registry/npc-census")
    except (
        Exception
    ) as exception:  # noqa: BLE001 - 503 with partitions off before SE-2941
        return str(exception)[:200]


def census_or_none(bench):
    answer = census(bench)
    return answer if isinstance(answer, dict) else None


def census_row(bench, grid: int):
    answer = census(bench)
    if not isinstance(answer, dict):
        return None
    return next((g for g in answer.get("grids", []) if g["id"] == grid), None)


def case_npc_census(bench, fx: Fixture, index: int) -> None:
    wreck = node(
        bench,
        N1,
        f"/trash-test-spawn?x={index * 20000.0}&y=0&z=-50000&blocks=8&builtBy=0",
        "POST",
    )
    bench.record("npc-census-spawned", wreck)
    grid = int(wreck["grid"])
    bench.cluster.post(f"/registry/units/create?unit={grid}&node={N1}")
    wait_until(
        lambda: units(bench, N1, grid)["role"] == "sim",
        30,
        "npc-census: node-1 owns the unit",
    )
    online = poll(
        lambda: (r := census_row(bench, grid)) and not r.get("o") and r, SETTLE
    )
    bench.check(
        "npc-census: the Registry's census lists the unit's ownerless grid as online",
        bool(online),
        json.dumps(census(bench))[:400],
    )
    snapshots = log_lines(bench, N1, "npcCensus online=")
    failures = log_lines(bench, N1, "NPC census poll failed")
    bench.check(
        "npc-census: node-1 has a census snapshot (the mod-mes slots answer a count, not -1)",
        bool(snapshots),
        str((failures or snapshots)[-1:]),
    )
    # The owner reports unvisited seconds with its motion reports, once a minute.
    waited = poll(lambda: (r := census_row(bench, grid)) and r["u"] >= 30 and r, 150)
    before = (waited or census_row(bench, grid) or {}).get("u", 0)
    # The nodes poll the census every 5 s: node-2 seeds from its snapshot, so the flip waits until it has this count.
    poll(
        lambda: (node(bench, N2, f"/npc-census?grid={grid}").get("snapshot") or 0)
        >= before,
        30,
    )
    fx.grant("npc-census", grid)
    node(bench, N1, f"/unit-flip?unit={grid}", "POST")
    flipped = poll(lambda: units(bench, N2, grid)["role"] == "sim", 60)
    # node-2 reports the unit at once, seeded from the census it polled.
    views = {"flip": {n: node(bench, n, f"/npc-census?grid={grid}") for n in (N1, N2)}}
    time.sleep(20)
    views["later"] = {n: node(bench, n, f"/npc-census?grid={grid}") for n in (N1, N2)}
    bench.record("npc-census-views", views)
    after = (census_row(bench, grid) or {}).get("u", -1)
    bench.check(
        "npc-census: after a flip to node-2 the unvisited seconds go on from node-1's",
        bool(flipped) and before >= 30 and after >= before,
        f"before={before} after={after} flipped={bool(flipped)}",
    )
    bench.cluster.post(f"/registry/units/unload?unit={grid}")
    offline = poll(
        lambda: row(bench, grid)["Offline"]
        and (r := census_row(bench, grid))
        and r.get("o")
        and r,
        90,
    )
    bench.record(
        "npc-census",
        {
            "grid": grid,
            "online": online,
            "before": before,
            "after": after,
            "offline": offline,
            "snapshots": snapshots[-2:],
            "failures": failures[-2:],
        },
    )
    bench.check(
        "npc-census: unloaded, the census lists it offline with its unvisited seconds",
        bool(offline) and offline["u"] >= before,
        json.dumps(offline),
    )


def scan(bench, name: str) -> dict:
    line = node(bench, name, "/antenna-graph").get("scan") or ""
    return {k: v for k, v in (part.split("=", 1) for part in line.split()[1:])}


def case_antenna_scan(bench, fx: Fixture, index: int) -> None:
    fx.station("antenna-scan", index, "&antenna=1")
    far = node(
        bench,
        N2,
        f"/shadow-test-spawn?x={index * 20000.0 + 50000}&y=0&z=50000&owner={fx.owner}&pb=0&antenna=1",
        "POST",
    )
    bench.record("antenna-scan-far", far)
    bench.cluster.post(f"/registry/units/create?unit={far['grid']}&node={N2}")
    wait_until(
        lambda: units(bench, N2, far["grid"])["role"] == "sim",
        30,
        "antenna-scan: node-2 owns the far unit",
    )

    def scanned(state: dict) -> int:
        return sum(int(state.get(k, 0)) for k in ("near", "far", "distant", "skipped"))

    def banding():
        first = scan(bench, N1)
        time.sleep(5)
        second = scan(bench, N1)
        return (
            second.get("ownsNothing") == "False"
            and int(second.get("unitSpheres", 0)) >= 1
            and scanned(second) > scanned(first)
            and second
        )

    seen = poll(banding, SETTLE)
    state = scan(bench, N1)
    bench.record("antenna-scan", {"seen": seen, "state": state})
    bench.check(
        "antenna-scan: node-1's proxy scan throttle sees its unit sphere and bands the proxies",
        bool(seen),
        json.dumps(state),
    )


def case_voxel_loose(bench, fx: Fixture, index: int) -> None:
    from scenarios_planet import _query, _write
    from scenarios_voxel_reset import _hashes

    at = (3_000_000 + index * 100_000, 3_000_000, 3_000_000)
    spawn = node(
        bench,
        WA,
        "/voxel-test-spawn-asteroid?x={}&y={}&z={}&radius=60&seed=7".format(*at),
        "POST",
    )
    bench.record("voxel-loose-asteroid", spawn)
    query = _query(spawn["name"], 40, 40, 40, 4)
    wait_until(
        lambda: (h := _hashes(bench, query))
        and None not in h.values()
        and len(set(h.values())) == 1,
        120,
        "voxel-loose: the asteroid everywhere",
    )
    pristine = _hashes(bench, query)[N1]
    edited = _write(bench, N1, query, 0, 1)["hash"]
    wait_until(
        lambda: set(_hashes(bench, query).values()) == {edited},
        120,
        "voxel-loose: the edit reached node-2 and the WA",
    )
    spots = {
        "near": (at[0] + 250, at[1], at[2]),
        "far": (at[0] + 2000, at[1], at[2]),
    }

    def floating(name):
        x, y, z = spots[name]
        return node(bench, N1, f"/test-floating?x={x}&y={y}&z={z}&radius=20")[
            "floating"
        ]

    for name, (x, y, z) in spots.items():
        node(bench, N1, f"/test-spawn-floating?x={x}&y={y}&z={z}", "POST")
    ids = {
        name: wait_until(lambda n=name: floating(n) or None, 60, f"ore {name}")
        for name in spots
    }
    bench.record("voxel-loose-ore", ids)
    bench.cluster.handover_config(
        {
            "voxelReset.enabled": "true",
            "voxelReset.ageSeconds": "5",
            "voxelReset.scanSeconds": "2",
            "voxelReset.gridMeters": "300",
            "voxelReset.playerMeters": "1000",
            "voxelReset.statusSeconds": "5",
        }
    )
    try:
        reset = poll(lambda: set(_hashes(bench, query).values()) == {pristine}, 120)
        gone = poll(lambda: not floating("near"), 30)
    finally:
        bench.cluster.handover_config({"voxelReset.enabled": "false"})
    left = {name: floating(name) for name in spots}
    occupancy = bench.cluster.get("/registry/voxel-reset-occupancy")
    bench.record(
        "voxel-loose",
        {
            "reset": bool(reset),
            "left": left,
            "occupancy": {
                k: occupancy.get(k) for k in ("complete", "reason", "ageSeconds")
            },
            "lines": log_lines(bench, N1, "voxel_reset_loose ")[-3:],
        },
    )
    bench.check(
        "voxel-loose: the asteroid with loose ore 250 m away is back to the generated voxels everywhere",
        bool(reset),
        json.dumps(
            {"hashes": _hashes(bench, query), "occupancy": occupancy.get("reason")}
        ),
    )
    bench.check(
        "voxel-loose: node-1 removed the ore 250 m from the asteroid",
        bool(gone) and not left["near"],
        json.dumps(left),
    )
    bench.check(
        "voxel-loose: the ore 2 km out stays",
        set(left["far"]) == set(ids["far"]),
        json.dumps(left),
    )


def tool(bench, arguments: list[str], label: str) -> subprocess.CompletedProcess:
    package = bench_module.HOST.package
    executable = {
        "registry": ["dotnet", str(package / "registry/ClusterRegistry.dll")],
        "world": ["dotnet", str(package / "tools/MagnetarWorld/MagnetarWorld.dll")],
    }[label]
    done = subprocess.run(
        executable + arguments,
        capture_output=True,
        text=True,
        env=bench.cluster._tool_env(),
        timeout=1800,
    )
    step = arguments[1] if arguments[0] == "--convert-units" else arguments[0]
    bench.record(
        f"convert-{label}-{step}.log",
        f"$ {' '.join(executable + arguments)}\nexit {done.returncode}\n{done.stdout}{done.stderr}",
    )
    return done


def start_units_only(bench) -> None:
    """The fixture world converted to units (units_only_region_scenario.py's setup, one host, no clients)."""
    bench.start_cluster()
    bench.cluster.handover_config({"unit.lifecycle": "false"})
    # SE-2941: NPC grids and an encounter the partition era counts, to find in the census after the conversion.
    npc = node(
        bench,
        N1,
        "/trash-test-spawn?x=-300000&y=0&z=-300000&blocks=8&npc=true&encounter=-1",
        "POST",
    )
    wreck = node(
        bench,
        N1,
        "/trash-test-spawn?x=-300000&y=0&z=-301000&blocks=8&builtBy=0",
        "POST",
    )
    spawned = {int(npc["grid"]), int(wreck["grid"])}
    before = poll(
        lambda: (c := census_or_none(bench))
        and spawned <= {g["id"] for g in c["grids"]}
        and c,
        120,
    )
    bench.record(
        "convert-census-before", {"spawned": sorted(spawned), "census": before}
    )
    bench.cluster.post("/automatic/pause")
    time.sleep(10)
    if not bench.check(
        "setup: the partition cluster stops cleanly", bench.cluster.stop(grace=240)
    ):
        raise RuntimeError("the partition cluster did not stop cleanly")
    registry = bench.cluster.config.root / "gateway-registry"
    work = bench.run_root.parent / f"{bench.run_root.name}-convert"
    subprocess.run(["rm", "-rf", str(work)], check=False)
    work.mkdir(parents=True)
    plan = work / "plan.json"
    for arguments, label in (
        (["--convert-units", "plan", str(registry), str(plan)], "registry"),
        (["to-units", str(plan), str(work / "out")], "world"),
        (["--convert-units", "apply", str(registry), str(work / "out")], "registry"),
    ):
        done = tool(bench, arguments, label)
        if not bench.check(
            f"setup: {label} {arguments[0]} {arguments[1]}",
            done.returncode == 0,
            (done.stdout + done.stderr).strip()[-400:],
        ):
            raise RuntimeError(f"{label} {arguments[0]} {arguments[1]} failed")
    bench.cluster.start()
    bench.cluster.wait_ready(serving=True)
    # Before any unit loads (nothing is near a player): the census counts what the partition era counted.
    after = census_or_none(bench) or {}
    bench.record("convert-census-after", after)
    if before:
        ids = lambda c: sorted(g["id"] for g in c.get("grids", []))
        bench.check(
            "setup: the census after the conversion lists the grids it listed before, offline, before any unit loads",
            ids(after) == ids(before)
            and all(g.get("o") for g in after.get("grids", []))
            and after.get("offline", 0) == before["online"] + before["offline"],
            json.dumps({"before": before, "after": after})[:600],
        )
        bench.check(
            "setup: and the encounters it listed",
            sorted(after.get("encounters") or {})
            == sorted(before.get("encounters") or {})
            and len(before.get("encounters") or {}) > 0,
            json.dumps(
                {"before": before.get("encounters"), "after": after.get("encounters")}
            ),
        )
    else:
        bench.check(
            "setup: the partition-era census lists the spawned NPC grids", False
        )
    # The census backfill reads a unit's rows from its save as the conversion took them from the offline rows.
    unit = int(npc["grid"])  # a lone grid's unit has its id
    read = node(bench, N1, f"/npc-census?unit={unit}")
    row = next((g for g in after.get("grids", []) if g["id"] == int(npc["grid"])), {})
    bench.check(
        "setup: the backfill's read of the NPC grid's unit save gives the converted row's kind and its encounter",
        any(
            r["id"] == row.get("id") and r["k"] == row.get("k")
            for r in read.get("saved") or []
        )
        and set(read.get("savedEncounters") or {})
        == set(before.get("encounters") or {}),
        json.dumps({"read": read, "row": row})[:600],
    )
    bench.cluster.post("/automatic/resume")
    # Off only for the conversion: a world on units runs the unit lifecycle (rest joins, loose riders).
    bench.cluster.handover_config({"unit.lifecycle": "true"})
    got = bench.cluster.handover_config()
    values = got.get("values") or got.get("Values") or got
    bench.check(
        "setup: the converted world runs with partitions.enabled false",
        str(values.get("partitions.enabled", "")).lower() == "false",
        json.dumps(values)[:300],
    )


def run(bench, selected: list[str], partitions_off: bool = False) -> None:
    if partitions_off:
        start_units_only(bench)
    else:
        bench.start_cluster()
    bench.record(
        "config",
        bench.cluster.handover_config(dict(CONFIG, **{"voxelReset.enabled": "false"})),
    )
    # The balancer keeps the fixtures where they are (flip_scenario.py).
    bench.cluster.post(
        "/balance/cost-model?BalanceRiskTolerance=1000&ColocationEngageFraction=0.1"
    )
    fx = Fixture(bench, _identity(bench, f"se2941-owner-{random.randrange(10 ** 6)}"))
    bench.record("owner", fx.owner)
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        try:
            globals()["case_" + name.replace("-", "_")](bench, fx, index)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
    bench.record("unit-ledgers", ledgers(bench))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    parser.add_argument("--partitions-off", action="store_true")
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-services")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected, args.partitions_off)

    scenario.regular_nodes = 2
    outcome = bench_module.run_scenario(
        scenario,
        "P2-UNIT-SERVICES",
        "SE-2941: offline units in the ledgers, ghost copies out of the PCU, contract offers, ship storage, cleaners, pull",
        "2",
        results,
    )
    print(
        json.dumps(
            {"passed": outcome.passed, "error": outcome.error, "results": str(results)}
        )
    )
    for check in outcome.checks:
        print(
            f"{'PASS' if check.passed else 'FAIL'} {check.label} | {str(check.detail)[:300]}"
        )
    print(
        f"{sum(c.passed for c in outcome.checks)}/{len(outcome.checks)} checks passed"
    )
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
