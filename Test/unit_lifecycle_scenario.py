"""SE-2939: every grid is a unit. One case per way a grid appears on a node, plus merge, delete and loose entities.

    python Test/unit_lifecycle_scenario.py [--cases built,pasted,...]   (Test/'s virtualenv, host.env done)

WA + node-1 + node-2, no client, unit.lifecycle on with a 500 ms unit pass and 2 s unit saves. Every case makes its
grids on node-1 through the server path the game action runs (Test/ClusterTestPlugin UnitLifecycleTestRoutes and the
node's own routes) and checks that each new grid ends up in a unit: a Registry row owned by node-1 and the grid counted
in that unit on node-1.

  built         one armor block placed in space, static and dynamic (MyCubeBuilder.SpawnStaticGrid/SpawnDynamicGrid,
                what a client's build request runs)
  pasted        a three-block grid pasted (MyCubeGrid.TryPasteGrid_Implementation, locally invoked)
  welded        a rotor base built on a unit's grid the way a projector's weld builds it (BuildBlockRequestInternal,
                isProjection): its top part is a new grid and joins the unit
  split         armor-reactor-armor-armor, the reactor removed: the split-off part is a new unit, the rest keeps its own
  npc           a cargo ship prefab spawned by the node (POST /cluster/spawn-execute, MyPrefabManager)
  encounter     a global encounter prefab (GE_Ambush), the same path
  drop          a drop container prefab (Container_MK-1), the same path
  pod           the space respawn ship prefab (RespawnSpace), the same path
  storage       a cargo grid stored at a Services terminal and taken back (MyGridsStorageSessionComponent)
  lobby         a lobby station uploaded as a blueprint (PUT /admin/v1/lobby blueprintXml): created as any new grid
                is, it is a unit of its own (SE-2945), and the lobby's anchor names that unit
  merge         a station and a ship docked by connector (the ship moved in from 10 m): one unit, the other row ends
  reconcile     SE-2965: the same dock while node-1's reconciles reach its game thread 3 s late (unit-fault
                reconcileDelayMs), so one queued for the unit that ends runs after the merge: both grids stay, and the
                unit's next save holds both
  delete        an admin grid delete of a unit's last grid ends the row; a later save is answered 410
  delete-loaded SE-2994: a parked unit is loaded and its only grid is deleted before the new owner's first save
                (unit.saveSeconds is 30 for this case): the row ends at once, and a later load brings nothing back
  delete-flipped SE-2994: the same right after a flip to node-2
  delete-parking SE-3005: the game closes the unit's only grid after the owner took an unload and before it parked
                (unit-fault parkDelayMs holds the park back): the owner parks nothing, the row ends and the unit
                never goes offline with an empty save
  resting       a small ship resting unlocked on a static pad in a gravity generator's field: one unit with the pad;
                unloaded and loaded, the ship is back where it rested and stays at rest; moved 40 m away, it splits
                into its own unit
  loose         a floating object, a bag and a logged-off body next to a unit are adopted by it; unloaded and loaded
                again, the unit brings them back

Opt-in (not in the default run):

  dormancy      gap 12: a regular node that holds no unit and no client may run at dormant.hz (4). On the node
                the bench world's grids left without a unit (a third regular node): its frame rate
                with a unit loaded (the resting case's pad and ship) over 30 s, whether it goes dormant again once the unit is unloaded, and whether it
                wakes before the unit's load lands (the node log's dormant= lines against marks the rig writes)
  asleep        SE-3463, in the planet world, so run it alone: small wrecks fall asleep on the ground and keep the
                acceleration of their last step. They count as at rest, so their units go offline without the wait
                for offline.observeSeconds plus a minute

Prints a line per check and PASS or FAIL.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timezone

import bench as bench_module
import scenarios_core
from cluster import ClusterError, wait_until
from scenarios_planet import planet_template

N1, N2, WA = "node-1", "node-2", "wa-1"
CASES = [
    "built",
    "pasted",
    "welded",
    "split",
    "npc",
    "encounter",
    "drop",
    "pod",
    "storage",
    "lobby",
    "merge",
    "reconcile",
    "delete",
    "delete-loaded",
    "delete-flipped",
    "delete-parking",
    "resting",
    "loose",
]
CONFIG = {
    "offline.enabled": "false",
    # The cases load and unload the units themselves and check node-1 holds them: placement (on by default since
    # SE-2946) would move or unload them.
    "unit.placement": "false",
    "unit.lifecycle": "true",
    "unit.lifecycleMs": "500",
    "unit.saveSeconds": "2",
    "unit.saveMaxSeconds": "2",
    "offline.observeSeconds": "5",
}
WRECKS = 12
# Cases run only when named in --cases.
OPT_IN = ["dormancy", "asleep"]
PREFABS = {
    "npc": "C00_Builder_Hauler",
    "encounter": "GE_Ambush",
    "drop": "Container_MK-1",
    "pod": "RespawnSpace",
}


def node(bench, name: str, path: str, method: str = "GET", timeout: float = 120):
    return bench.cluster.node(name, path, method, timeout=timeout)


def node_body(bench, name: str, path: str, body: dict, timeout: float = 120):
    control = next(n.control for n in bench.cluster.config.nodes if n.node_id == name)
    return bench.cluster._request(
        "POST", f"/cluster{path}", control, timeout, body=body
    )


def admin(bench, path: str, method: str = "GET", body=None) -> dict:
    headers = {"Idempotency-Key": str(uuid.uuid4())} if method != "GET" else None
    answer = bench.cluster._request(
        method,
        "/admin/v1" + path,
        bench.cluster.config.gateway_control,
        60,
        body=body,
        headers=headers,
    )
    return answer.get("data", answer) if isinstance(answer, dict) else answer


def state(bench, ids, name: str = N1) -> dict[int, dict]:
    query = ",".join(str(i) for i in ids)
    rows = node(bench, name, f"/lifecycle-test-state?ids={query}")["entities"]
    return {row["id"]: row for row in rows}


def near(bench, at, radius: float, name: str = N1) -> list[dict]:
    x, y, z = at
    return node(
        bench, name, f"/lifecycle-test-loose?x={x}&y={y}&z={z}&radius={radius}"
    )["loose"]


def rows(bench) -> dict[int, dict]:
    return {r["Unit"]: r for r in bench.cluster.get("/registry/units")}


def owned_units(bench, name: str) -> list[int]:
    """The online units the node owns."""
    return sorted(
        unit
        for unit, row in rows(bench).items()
        if not row.get("Offline") and row.get("Owner", {}).get("Node") == name
    )


def result(bench, token: str, timeout: float = 30) -> list[int]:
    grids = wait_until(
        lambda: (r := node(bench, N1, f"/lifecycle-test-result?token={token}"))["done"]
        and r["grids"],
        timeout,
        f"the grids of {token}",
    )
    return [g for g in grids if g]


class Case:
    def __init__(self, bench, name: str, index: int):
        self.bench = bench
        self.name = name
        self.at = (100000.0 + index * 5000.0, 0.0, 0.0)

    def point(self, dx: float = 0.0, dy: float = 0.0, dz: float = 0.0) -> str:
        x, y, z = self.at
        return f"x={x + dx}&y={y + dy}&z={z + dz}"

    def check(self, label: str, ok: bool, detail: str = "") -> bool:
        self.bench.check(f"{self.name}: {label}", ok, detail)
        return ok

    def record(self, label: str, data) -> None:
        self.bench.record(f"{self.name}-{label}", data)

    def units_of(self, grids: list[int], timeout: float = 30) -> dict[int, int]:
        """Waits until each grid counts in a unit of node-1 with a Registry row owned by node-1. Returns grid -> unit
        (0 for a grid that never got one).
        """

        def ready():
            seen = state(self.bench, grids)
            table = rows(self.bench)
            done = {}
            for grid in grids:
                entry = seen[grid]
                row = table.get(entry["unit"])
                if (
                    entry["exists"]
                    and entry["unit"]
                    and not entry["isNew"]
                    and row
                    and row["Owner"]["Node"] == N1
                ):
                    done[grid] = entry["unit"]
            return done if len(done) == len(grids) else None

        try:
            found = wait_until(ready, timeout, f"{self.name}: the grids are units")
        except ClusterError:
            found = None
        seen = state(self.bench, grids)
        table = rows(self.bench)
        self.record(
            "units",
            {
                "grids": grids,
                "state": seen,
                "rows": {g: table.get(seen[g]["unit"]) for g in grids},
            },
        )
        for grid in grids:
            entry = seen[grid]
            row = table.get(entry["unit"]) or {}
            self.check(
                f"grid {grid} is in unit {entry['unit']}, a Registry row of node-1",
                bool(found)
                and grid in found
                and row.get("Owner", {}).get("Node") == N1,
                json.dumps({"entry": entry, "row": row})[:400],
            )
            self.check(
                f"grid {grid} is counted in its unit on node-1",
                grid in (entry["unitGrids"] or []),
                json.dumps(entry["unitGrids"]),
            )
        return {grid: seen[grid]["unit"] for grid in grids}


# ---------------------------------------------------------------------------- cases


def case_built(bench, case: Case) -> None:
    grids = []
    for static, dx in (("true", 0), ("false", 50)):
        token = node(
            bench, N1, f"/lifecycle-test-build?{case.point(dx)}&static={static}", "POST"
        )["token"]
        grids += result(bench, token)
    case.check("two grids built", len(grids) == 2, json.dumps(grids))
    units = case.units_of(grids)
    case.check(
        "each built grid is a unit of its own, named after it",
        all(units[g] == g for g in grids),
        json.dumps(units),
    )


def case_pasted(bench, case: Case) -> None:
    token = node(bench, N1, f"/lifecycle-test-paste?{case.point()}", "POST")["token"]
    grids = result(bench, token)
    case.check("the paste added a grid", len(grids) == 1, json.dumps(grids))
    if grids:
        units = case.units_of(grids)
        case.check("the pasted grid is a unit of its own", units[grids[0]] == grids[0])


def case_welded(bench, case: Case) -> None:
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (base,) = result(bench, token)
    unit = case.units_of([base])[base]
    welded = node(bench, N1, f"/lifecycle-test-weld?grid={base}", "POST")
    case.record("weld", welded)
    top = welded["top"] or next(iter(welded["added"]), 0)
    if not case.check(
        "the rotor base was built and its top added as a new grid",
        top != 0,
        json.dumps(welded),
    ):
        return
    units = case.units_of([base, top])
    case.check(
        "the top joined the base's unit",
        units[top] == unit and units[base] == unit,
        json.dumps({"unit": unit, "units": units}),
    )
    case.check("the top's own id has no Registry row", top not in rows(bench))


def case_split(bench, case: Case) -> None:
    bar = node(bench, N1, f"/lifecycle-test-bar?{case.point()}", "POST")
    grid = bar["grid"]
    unit = case.units_of([grid])[grid]
    case.check("the bar is a unit of its own", unit == grid, json.dumps(bar))
    known = {e["id"] for e in near(bench, case.at, 100)}
    removed = node(bench, N1, f"/test-remove-block?entity={bar['middle']}", "POST")
    case.record("removed", removed)
    split = wait_until(
        lambda: [
            e["id"]
            for e in near(bench, case.at, 100)
            if e["type"] == "MyCubeGrid" and e["id"] not in known
        ],
        30,
        "split: the split-off grid appears",
    )
    case.check("one grid split off", len(split) == 1, json.dumps(split))
    units = case.units_of([grid, *split])
    case.check("the rest keeps its unit", units[grid] == unit, json.dumps(units))
    new = split[0]
    case.check(
        "the split-off part is a new unit named after it",
        units[new] == new and new != unit,
        json.dumps(units),
    )


def spawn_prefab(bench, case: Case, prefab: str) -> list[int]:
    operation = str(uuid.uuid4())
    x, y, z = case.at
    request = {
        "OperationId": operation,
        "Origin": N1,
        "PrefabName": prefab,
        "TargetClient": 0,
        "X": x,
        "Y": y,
        "Z": z,
        "OwnerId": 0,
        "BeaconName": None,
    }
    first = node_body(bench, N1, "/spawn-execute", request)
    case.record("spawn", first)
    outcome = wait_until(
        lambda: (r := node(bench, N1, f"/spawn-result?operation={operation}"))
        and not r.get("Pending")
        and r,
        60,
        f"{case.name}: the prefab spawn completes",
    )
    case.record("spawn-result", outcome)
    grids = outcome.get("GridEntityIds") or []
    case.check(
        f"prefab {prefab} spawned",
        outcome.get("Success") and grids,
        json.dumps(outcome),
    )
    return grids


def prefab_case(bench, case: Case) -> None:
    grids = spawn_prefab(bench, case, PREFABS[case.name])
    if grids:
        case.units_of(grids)


case_npc = case_encounter = case_drop = case_pod = prefab_case


def case_storage(bench, case: Case) -> None:
    from scenarios_blocks import (
        TERMINAL,
        _identity,
        _request_result,
        block_catalog,
        spawn,
    )

    owner = _identity(bench, "se2939-storage")
    catalog = block_catalog()
    answer = spawn(
        bench,
        [
            {"key": TERMINAL, **catalog[TERMINAL]},
            {"key": "ship", **catalog["CargoContainer"]},
        ],
        owner,
        spacing=60,
    )
    built = {row["key"]: row for row in answer["built"]}
    terminal, ship = built[TERMINAL], built["ship"]
    case.units_of([terminal["grid"], ship["grid"]])
    request = node(
        bench,
        N1,
        f"/block-test-store-grid?terminal={terminal['block']}&grid={ship['grid']}&owner={owner}",
        "POST",
    )["request"]
    stored = _request_result(bench, N1, request)
    if not case.check("the ship is stored", stored == "Success", str(stored)):
        return
    listing = node(bench, N1, "/block-test-stored-grids")["grids"]
    case.record("listing", listing)
    stored_id = listing[-1]["id"]
    position = state(bench, [terminal["grid"]])[terminal["grid"]]["position"]
    before = {e["id"] for e in near(bench, position, 500)}
    request = node(
        bench,
        N1,
        f"/block-test-retrieve-grid?terminal={terminal['block']}&id={stored_id}&owner={owner}",
        "POST",
    )["request"]
    taken = _request_result(bench, N1, request)
    if not case.check("the ship is taken from storage", taken == "Success", str(taken)):
        return
    new = wait_until(
        lambda: [
            e["id"]
            for e in near(bench, position, 500)
            if e["type"] == "MyCubeGrid" and e["id"] not in before
        ],
        30,
        "storage: the taken ship appears",
    )
    units = case.units_of(new)
    case.check(
        "the taken ship is a unit of its own",
        all(units[g] == g for g in new),
        json.dumps(units),
    )


LOBBY_BLUEPRINT = """<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShipBlueprints>
    <ShipBlueprint xsi:type="MyObjectBuilder_ShipBlueprintDefinition">
      <Id Type="MyObjectBuilder_ShipBlueprintDefinition" Subtype="se2939-lobby" />
      <DisplayName>se2939-lobby</DisplayName>
      <CubeGrids>
        <CubeGrid>
          <SubtypeName />
          <EntityId>119393939393939</EntityId>
          <PersistentFlags>CastShadows InScene</PersistentFlags>
          <PositionAndOrientation>
            <Position x="0" y="0" z="0" />
            <Forward x="0" y="0" z="-1" />
            <Up x="0" y="1" z="0" />
            <Orientation><X>0</X><Y>0</Y><Z>0</Z><W>1</W></Orientation>
          </PositionAndOrientation>
          <GridSizeEnum>Large</GridSizeEnum>
          <CubeBlocks>
            <MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">
              <SubtypeName>LargeBlockArmorBlock</SubtypeName>
            </MyObjectBuilder_CubeBlock>
            <MyObjectBuilder_CubeBlock xsi:type="MyObjectBuilder_CubeBlock">
              <SubtypeName>LargeBlockArmorBlock</SubtypeName>
              <Min x="1" y="0" z="0" />
            </MyObjectBuilder_CubeBlock>
          </CubeBlocks>
          <DisplayName>se2939-lobby</DisplayName>
          <IsStatic>true</IsStatic>
        </CubeGrid>
      </CubeGrids>
    </ShipBlueprint>
  </ShipBlueprints>
</Definitions>
"""


def case_lobby(bench, case: Case) -> None:
    # The Registry refuses a site while a unit has no place yet, like the ship the storage case has just taken.
    wait_until(
        lambda: (admin(bench, "/lobby/site") or {}).get("position"),
        30,
        "lobby: every unit has reported its place",
    )
    revision = int((admin(bench, "/lobby") or {}).get("revision") or 0)
    started = admin(
        bench,
        "/lobby",
        "PUT",
        {"expectedRevision": revision, "blueprintXml": LOBBY_BLUEPRINT},
    )
    case.record("set", started)
    try:
        operation = wait_until(
            lambda: (o := admin(bench, "/operations/" + started["operationId"])).get(
                "state"
            )
            != "Running"
            and o,
            # The Gateway gives up on a placement after 5 minutes: wait past that for its error.
            330,
            "lobby: the operation finished",
        )
    except ClusterError:
        operation = admin(bench, "/operations/" + started["operationId"])
    lobby = admin(bench, "/lobby")
    case.record("operation", {"operation": operation, "lobby": lobby})
    grid = int(((lobby or {}).get("anchor") or {}).get("gridId") or 0)
    if not case.check(
        "the lobby station was created",
        grid != 0 and operation.get("state") == "Succeeded",
        json.dumps({"operation": operation, "lobby": lobby})[:500],
    ):
        return
    holder = N1 if state(bench, [grid], N1)[grid]["exists"] else N2
    entry = state(bench, [grid], holder)[grid]
    case.record("station", {"node": holder, "entry": entry})
    # SE-2945: the lobby station is a unit like every new grid (lobbyUnit=v1); until then the node added it outside the
    # units (GhostGrids.AddOutsideUnits), where nothing held it.
    case.check(
        f"the station is a unit of its own on {holder}",
        entry["exists"] and entry["unit"] == grid and grid in rows(bench),
        json.dumps(entry),
    )
    anchor = (lobby or {}).get("anchor") or {}
    case.check(
        "the lobby's anchor names the unit",
        anchor.get("unit") == grid,
        json.dumps(anchor),
    )


def case_merge(bench, case: Case) -> None:
    # The ship starts 10 m above its docking spot: at rest within unit.restJoinMeters it would be in the station's
    # unit from the start.
    pair = node(bench, N1, f"/lifecycle-test-pair?{case.point()}&lift=10", "POST")
    case.record("pair", pair)
    station, ship = pair["station"], pair["ship"]
    units = case.units_of([station, ship])
    case.check(
        "station and ship start as two units",
        units[station] == station and units[ship] == ship,
        json.dumps(units),
    )
    node(bench, N1, f"/lifecycle-test-move?grid={ship}&dx=0&dy=-10&dz=0", "POST")

    def docked():
        node(
            bench,
            N1,
            f"/lifecycle-test-connect?connector={pair['shipConnector']}",
            "POST",
        )
        group = state(bench, [station])[station]["group"]
        return set(group) == {station, ship} and group

    wait_until(docked, 60, "merge: the connectors lock")
    keeper, other = min(station, ship), max(station, ship)
    wait_until(lambda: other not in rows(bench), 30, f"merge: the row of {other} ends")
    units = case.units_of([station, ship])
    case.check(
        f"both grids are in unit {keeper}",
        units[station] == keeper and units[ship] == keeper,
        json.dumps(units),
    )
    case.check(f"the row of {other} ended", other not in rows(bench))
    case.check(
        "node-1 no longer holds the ended unit",
        all(u["unit"] != other for u in node(bench, N1, "/units")),
    )


def unit_save(bench, unit: int) -> tuple[int, int]:
    """The stamp of the unit's auto-save at the Registry and how many entities it holds."""
    config = bench.cluster.config
    request = urllib.request.Request(
        f"http://{config.gateway_bind}/registry/units/save?unit={unit}"
    )
    if token := config.admin_token():
        request.add_header("Authorization", "Bearer " + token)
    with urllib.request.urlopen(request, timeout=30) as response:
        return int(response.headers["X-Unit-Stamp"]), int(
            response.headers["X-Unit-Grids"]
        )


def case_reconcile(bench, case: Case) -> None:
    pair = node(bench, N1, f"/lifecycle-test-pair?{case.point()}&lift=10", "POST")
    case.record("pair", pair)
    station, ship = pair["station"], pair["ship"]
    units = case.units_of([station, ship])
    case.check(
        "station and ship start as two units",
        units[station] == station and units[ship] == ship,
        json.dumps(units),
    )
    keeper, other = min(station, ship), max(station, ship)
    delay = 3.0
    # Every heartbeat answer queues a reconcile per unit. Held back 3 s, the ones queued for the unit that ends
    # in the merge run after node-1 applied it.
    node(bench, N1, f"/unit-fault?reconcileDelayMs={int(delay * 1000)}", "POST")
    try:
        node(bench, N1, f"/lifecycle-test-move?grid={ship}&dx=0&dy=-10&dz=0", "POST")

        def docked():
            node(
                bench,
                N1,
                f"/lifecycle-test-connect?connector={pair['shipConnector']}",
                "POST",
            )
            group = state(bench, [station])[station]["group"]
            return set(group) == {station, ship} and group

        wait_until(docked, 60, "reconcile: the connectors lock")
        wait_until(
            lambda: other not in rows(bench), 30, f"reconcile: the row of {other} ends"
        )
        wait_until(
            lambda: all(u["unit"] != other for u in node(bench, N1, "/units")),
            30,
            f"reconcile: node-1 applied the merge of {other}",
        )
        time.sleep(delay + 2)
    finally:
        node(bench, N1, "/unit-fault?reconcileDelayMs=0", "POST")
    seen = state(bench, [station, ship])
    case.record("after", seen)
    case.check(
        "the station and the ship are still simulated on node-1",
        seen[station]["exists"] and seen[ship]["exists"],
        json.dumps({g: seen[g]["exists"] for g in (station, ship)}),
    )
    case.check(
        f"both grids are in unit {keeper}",
        seen[station]["unit"] == keeper
        and seen[ship]["unit"] == keeper
        and set(seen[keeper]["unitGrids"]) == {station, ship},
        json.dumps({g: [seen[g]["unit"], seen[g]["unitGrids"]] for g in seen}),
    )
    closed = scenarios_core._lines(bench, N1, rf"unit {other} is owned elsewhere")
    case.check(
        "no late reconcile closed the ended unit's grid", not closed, json.dumps(closed)
    )
    stamp, _ = unit_save(bench, keeper)
    try:
        wait_until(
            lambda: unit_save(bench, keeper)[0] > stamp,
            30,
            f"reconcile: the next save of {keeper}",
        )
    except ClusterError:
        pass
    saved = unit_save(bench, keeper)
    case.check(
        f"the next save of unit {keeper} holds the station and the ship",
        saved[0] > stamp and saved[1] == 2,
        f"stamp {stamp} -> {saved[0]}, {saved[1]} entities",
    )


def case_delete(bench, case: Case) -> None:
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = case.units_of([grid])[grid]
    row = rows(bench)[unit]
    name = state(bench, [grid])[grid]["name"]
    # The control body is the raw name; with no body the route reads name= from the query.
    deleted = node(
        bench,
        N1,
        f"/grid-delete?{urllib.parse.urlencode({'entityId': grid, 'name': name})}",
        "POST",
    )
    case.record("delete", deleted)
    case.check(
        "the admin delete removed the grid",
        deleted.get("deleted") is True,
        json.dumps(deleted),
    )
    try:
        wait_until(lambda: unit not in rows(bench), 30, "delete: the unit's row ends")
    except ClusterError:
        pass
    case.check(
        "the unit's row ended",
        unit not in rows(bench),
        json.dumps(rows(bench).get(unit)),
    )
    url = (
        f"http://{bench.cluster.config.gateway_bind}/registry/units/save?unit={unit}&node={N1}"
        f"&epoch={row['Epoch']}&stamp={int(time.time() * 1000)}&wall={int(datetime.now(timezone.utc).timestamp() * 1000)}"
        f"&grids=1"
    )
    request = urllib.request.Request(url, data=b"\x1f\x8b", method="POST")
    token = bench.cluster.config.admin_token()
    if token:
        request.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            status = response.status
    except urllib.error.HTTPError as error:
        status = error.code
    case.check(
        "a later save of the ended unit is answered 410", status == 410, str(status)
    )


def delete_before_first_save(bench, case: Case, flip: bool) -> None:
    """SE-2994: the unit's new owner (a load of the parked unit, or a flip) loses the unit's only grid to a delete
    before it saved the unit at its epoch. The Registry's end guard has to take that end.
    """
    on = N2 if flip else N1
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = case.units_of([grid])[grid]
    name = state(bench, [grid])[grid]["name"]
    # The next periodic save is far away: only the delay of a new owner's first save could pass, and the delete is
    # sooner than that.
    # The node's delete route waits gridDelete.linkSettleSeconds (60) after an arrival; a client's delete, a grinder
    # or a plugin's close doesn't, and this delete stands for those.
    bench.cluster.handover_config(
        {"unit.saveSeconds": "30", "gridDelete.linkSettleSeconds": "0"}
    )
    try:
        if flip:
            grant = bench.cluster.post(
                f"/registry/units/grant?unit={unit}&target={N2}"
            )["grant"]
            wait_until(
                lambda: any(
                    u["unit"] == unit and u["role"] == "shadow" and u["epoch"] == grant
                    for u in node(bench, N2, "/units")
                ),
                30,
                f"{case.name}: node-2 holds the shadow",
            )
            time.sleep(1.0)
            node(bench, N1, f"/unit-flip?unit={unit}", "POST")
        else:
            bench.cluster.post(f"/registry/units/unload?unit={unit}")
            wait_until(
                lambda: rows(bench)[unit].get("Offline")
                and not state(bench, [grid])[grid]["exists"],
                90,
                f"{case.name}: the unit is parked",
            )
            bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
        epoch = rows(bench)[unit]["Epoch"]
        query = urllib.parse.urlencode({"entityId": grid, "name": name})
        started = time.monotonic()

        def delete():
            owned = any(
                u["unit"] == unit and u["role"] == "sim"
                for u in node(bench, on, "/units")
            )
            if not owned:
                return None
            answer = node(bench, on, f"/grid-delete?{query}", "POST")
            return answer if answer.get("deleted") else None

        deleted = wait_until(
            delete, 60, f"{case.name}: {on} runs the unit and deletes its grid", 0.05
        )
        took = time.monotonic() - started
        case.record("delete", {"answer": deleted, "seconds": took, "epoch": epoch})
        case.check(
            f"the grid is deleted on {on} within 4 s, before the first save",
            took < 4.0,
            f"{took:.2f} s",
        )
        try:
            wait_until(
                lambda: unit not in rows(bench), 30, f"{case.name}: the unit's row ends"
            )
        except ClusterError:
            pass
        row = rows(bench).get(unit)
        case.record("row", row)
        case.check(
            "the unit's row ended (the end guard took the delete)",
            row is None,
            json.dumps(row)[:300],
        )
        if row is not None and row.get("Offline"):
            # What a player would see: the deleted grid is back with the next load.
            bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
            try:
                wait_until(
                    lambda: state(bench, [grid])[grid]["exists"],
                    60,
                    f"{case.name}: the deleted grid comes back",
                )
            except ClusterError:
                pass
        else:
            # A load or summons still pending for the unit finds nothing to load: no row, no save.
            try:
                bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
                refused = False
            except ClusterError as error:
                refused = True
                case.record("load-after-end", str(error))
            case.check("a load of the ended unit is refused", refused)
            time.sleep(3)
        # SE-2997: after a flip the former owner keeps the unit's grids as ghosts. The Registry names the ended
        # unit's grids in the next heartbeats and the ghost goes.
        ended = time.monotonic()
        try:
            wait_until(
                lambda: not any(
                    node(bench, n, f"/shadow-test-state?grid={grid}")["present"]
                    for n in (N1, N2)
                ),
                15,
                f"{case.name}: no node shows the deleted grid",
                0.25,
            )
        except ClusterError:
            pass
        seen = {n: node(bench, n, f"/shadow-test-state?grid={grid}") for n in (N1, N2)}
        numbers = {
            "seconds": time.monotonic() - ended,
            "after": {
                n: {k: s.get(k) for k in ("present", "ghost")} for n, s in seen.items()
            },
        }
        case.record("afterwards", numbers)
        case.check(
            "no node simulates or shows the deleted grid within 15 s of its end",
            not any(s["present"] for s in seen.values()),
            json.dumps(numbers),
        )
    finally:
        bench.cluster.handover_config(
            {
                "unit.saveSeconds": CONFIG["unit.saveSeconds"],
                "gridDelete.linkSettleSeconds": None,
            }
        )


def case_delete_loaded(bench, case: Case) -> None:
    delete_before_first_save(bench, case, flip=False)


def case_delete_flipped(bench, case: Case) -> None:
    delete_before_first_save(bench, case, flip=True)


def case_delete_parking(bench, case: Case) -> None:
    """SE-3005: the unit's only grid is closed by the game between the unload its owner took and the park. The park
    saved an empty state and the Registry took the unit offline with it, for good.
    """
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = case.units_of([grid])[grid]

    def role() -> str:
        return next(
            (u["role"] for u in node(bench, N1, "/units") if u["unit"] == unit), "ghost"
        )

    # The park runs this long after node-1 took the unload: the window a sweep or a player's delete falls into.
    node(bench, N1, "/unit-fault?parkDelayMs=8000", "POST")
    try:
        bench.cluster.post(f"/registry/units/unload?unit={unit}")
        wait_until(
            lambda: role() == "parked",
            90,
            f"{case.name}: node-1 takes the unload",
            0.1,
        )
        closed = node(bench, N1, f"/lifecycle-test-close?grid={grid}", "POST")
        case.record("closed", closed)
        seen = []

        def settled():
            row = rows(bench).get(unit)
            seen.append(row and {k: row.get(k) for k in ("Epoch", "Offline", "Unload")})
            return row is None or row.get("Offline")

        try:
            wait_until(settled, 60, f"{case.name}: the unit's row ends", 0.25)
        except ClusterError:
            pass
    finally:
        node(bench, N1, "/unit-fault?parkDelayMs=0", "POST")
    row = rows(bench).get(unit)
    case.record("row", {"row": row, "seen": seen[-5:], "role": role()})
    case.check(
        "the unit never went offline with nothing saved",
        not any(entry and entry.get("Offline") for entry in seen),
        json.dumps(seen[-3:]),
    )
    case.check(
        "the unit's row ended",
        row is None,
        json.dumps(row),
    )
    case.check(
        "node-1 forgot the unit",
        role() == "ghost",
        role(),
    )
    parks = node(bench, N1, "/unit-flips").get("offline") or {}
    case.record("offline", parks)
    case.check(
        "node-1 holds no parked copy of it",
        not any(p.get("unit") == unit for p in parks.get("parked") or []),
        json.dumps(parks)[:300],
    )


def case_resting(bench, case: Case) -> None:
    made = node(bench, N1, f"/lifecycle-test-rest?{case.point()}", "POST")
    case.record("made", made)
    pad, ship = made["pad"], made["ship"]
    case.check(
        "the pad's gravity generator and the ship's artificial mass work",
        bool((made.get("generator") or {}).get("working"))
        and bool((made.get("mass") or {}).get("working")),
        json.dumps(made),
    )

    x, y, z = case.at

    def rested():
        entry = state(bench, [ship])[ship]
        fell = entry["position"][1] < y + 1.65
        return (
            entry if fell and entry["speed"] < 0.05 and entry["spin"] < 0.05 else None
        )

    try:
        rest = wait_until(
            rested, 30, "resting: the ship falls and comes to rest on the pad"
        )
    except ClusterError:
        rest = state(bench, [ship])[ship]
    case.check(
        "the ship rests on the pad (fell 0.3 m, speed near 0)",
        rest["speed"] < 0.05 and abs(rest["position"][1] - (y + 1.5)) < 0.3,
        json.dumps({k: rest[k] for k in ("position", "speed", "spin")}),
    )
    case.units_of([pad, ship])
    try:
        wait_until(
            lambda: (s := state(bench, [pad, ship]))[ship]["unit"]
            and s[ship]["unit"] == s[pad]["unit"]
            and not s[ship]["isNew"],
            30,
            "resting: the ship joins the pad's unit",
        )
    except ClusterError:
        pass
    seen = state(bench, [pad, ship])
    unit = seen[pad]["unit"]
    table = rows(bench)
    case.record(
        "joined", {"state": seen, "rows": {u: table.get(u) for u in (pad, ship)}}
    )
    case.check(
        f"pad and ship are one unit {unit}, one Registry row",
        unit != 0
        and seen[ship]["unit"] == unit
        and unit in table
        and ({pad, ship} - {unit}).isdisjoint(table),
        json.dumps(
            {"units": {g: seen[g]["unit"] for g in (pad, ship)}, "rows": sorted(table)}
        ),
    )
    before = state(bench, [ship])[ship]
    time.sleep(3)  # a periodic save with the ship at rest
    bench.cluster.post(f"/registry/units/unload?unit={unit}")
    try:
        wait_until(
            lambda: rows(bench)[unit].get("Offline")
            and not any(e["exists"] for e in state(bench, [pad, ship]).values()),
            90,
            "resting: the unit leaves node-1",
        )
        parked = True
    except ClusterError:
        parked = False
    case.check(
        "unloaded: pad and ship left node-1",
        parked,
        json.dumps(rows(bench).get(unit))[:300],
    )
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
    try:
        wait_until(
            lambda: all(e["exists"] for e in state(bench, [pad, ship]).values()),
            90,
            "resting: the unit comes back",
        )
    except ClusterError:
        pass
    loaded = state(bench, [ship])[ship]
    time.sleep(10)
    after = state(bench, [pad, ship])
    later = after[ship]

    def apart(a, b):
        if not a["position"] or not b["position"]:
            return float("inf")
        return sum((p - q) ** 2 for p, q in zip(a["position"], b["position"])) ** 0.5

    numbers = {
        "rested": before["position"],
        "loaded": loaded["position"],
        "after10s": later["position"],
        "movedAtLoad": apart(before, loaded),
        "moved10s": apart(before, later),
        "speed": later["speed"],
        "spin": later["spin"],
        "units": {g: after[g]["unit"] for g in (pad, ship)},
    }
    case.record("reloaded", numbers)
    case.check(
        "loaded: the ship is back within 0.5 m of where it rested",
        apart(before, loaded) < 0.5,
        json.dumps(numbers),
    )
    case.check(
        "loaded: 10 s later it is still there, at rest (no fall through the pad)",
        apart(before, later) < 0.5 and later["speed"] < 0.05,
        json.dumps(numbers),
    )
    case.check(
        "loaded: pad and ship are still one unit",
        after[pad]["unit"] == unit and after[ship]["unit"] == unit,
        json.dumps(numbers["units"]),
    )
    # Lift off: 40 m away the ship is out of the field (20 m) and 30 m from the pad, past unit.restLeaveMeters.
    moved = node(bench, N1, f"/lifecycle-test-move?grid={ship}&dx=40&dy=0&dz=0", "POST")
    case.record("moved", moved)
    try:
        wait_until(
            lambda: (s := state(bench, [pad, ship]))[ship]["unit"] not in (0, unit)
            and s[ship]["unit"] in rows(bench),
            30,
            "resting: the ship splits off",
        )
    except ClusterError:
        pass
    split = case.units_of([pad, ship])
    case.check(
        "lifted 40 m away, the ship is a unit of its own and the pad keeps its unit",
        split[pad] == unit and split[ship] not in (0, unit),
        json.dumps(split),
    )


def case_asleep(bench, case: Case) -> None:
    """SE-3463: grids that fell asleep while resting have an offline profile, so their units unload without the wait for
    offline.observeSeconds plus a minute."""
    ships = node(bench, N1, f"/lifecycle-test-wrecks?count={WRECKS}", "POST")["wrecks"]
    try:
        wait_until(
            lambda: not any(e["active"] for e in state(bench, ships).values()),
            90,
            "asleep: the ships fall asleep",
        )
    except ClusterError:
        pass
    seen = state(bench, ships)
    keys = ("active", "speed", "spin", "acceleration", "unready")
    case.record("ships", {s: {k: seen[s][k] for k in keys} for s in ships})
    asleep = [s for s in ships if not seen[s]["active"]]
    case.check(
        "a ship fell asleep with the acceleration of its last step",
        any(seen[s]["acceleration"] > 0.05 for s in asleep),
        json.dumps([[seen[s]["active"], seen[s]["acceleration"]] for s in ships]),
    )
    case.check(
        "no ship asleep counts as moving",
        bool(asleep) and all(seen[s]["unready"] is None for s in asleep),
        json.dumps([seen[s]["unready"] for s in asleep]),
    )
    units = sorted(set(case.units_of(ships).values()) - {0})
    for unit in units:
        bench.cluster.post(f"/registry/units/unload?unit={unit}")
    start = time.monotonic()
    left: dict[int, float] = {}

    def gone():
        table = rows(bench)
        for unit in units:
            if unit not in left and table.get(unit, {}).get("Offline"):
                left[unit] = round(time.monotonic() - start, 1)
        return len(left) == len(units)

    try:
        wait_until(gone, 120, "asleep: the units go offline")
    except ClusterError:
        pass
    print(f"ASLEEP unload seconds {json.dumps(sorted(left.values()))}", flush=True)
    case.check(
        "the units go offline within 30 s",
        len(left) == len(units) and max(left.values()) < 30,
        json.dumps(left),
    )


def frames(bench, name: str = N1) -> dict:
    return node(bench, name, "/lifecycle-test-frames")


def frame_rate(bench, seconds: float, name: str = N1) -> dict:
    """The node's gameplay frames per second over ``seconds``, with its dormant flag sampled every 2 s."""
    first = frames(bench, name)
    samples = [first["dormant"]]
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        time.sleep(min(2.0, max(0.0, end - time.monotonic())))
        samples.append(frames(bench, name)["dormant"])
    last = frames(bench, name)
    elapsed = (last["utcMs"] - first["utcMs"]) / 1000.0
    return {
        "fps": round((last["frame"] - first["frame"]) / elapsed, 2) if elapsed else 0,
        "frames": last["frame"] - first["frame"],
        "seconds": round(elapsed, 2),
        "dormantSamples": f"{sum(samples)}/{len(samples)}",
        "hz": last["hz"],
        "hasUnits": last["hasUnits"],
    }


def mark(bench, text: str, name: str = N1) -> None:
    node(
        bench,
        name,
        f"/lifecycle-test-mark?{urllib.parse.urlencode({'text': text})}",
        "POST",
    )


def case_dormancy(bench, case: Case) -> None:
    # The bench world's own grids are units of node-1 and node-2, and a node that holds a unit stays awake. With
    # dormancy selected the bench starts a third regular node, which holds none: the case's node.
    regular = [n.node_id for n in bench.cluster.config.nodes if n.node_id != WA]
    held_by = {name: owned_units(bench, name) for name in regular}
    case.record("units", held_by)
    free = [name for name in regular if not held_by[name]]
    if not case.check(
        "a regular node holds no unit",
        bool(free),
        json.dumps({k: len(v) for k, v in held_by.items()}),
    ):
        return
    on = free[0]
    print(f"    the case runs on {on}", flush=True)
    try:
        wait_until(
            lambda: frames(bench, on)["dormant"], 60, f"dormancy: {on} goes dormant"
        )
    except ClusterError:
        pass
    empty = frame_rate(bench, 10, on)
    case.record("empty", empty)
    case.check(
        f"empty, {on} is dormant at about 4 fps", empty["fps"] < 6, json.dumps(empty)
    )
    # A small ship resting on a pad in a gravity field (the resting case's fixture): one unit, a dynamic grid whose
    # artificial mass the field pulls every frame. A spawn needs no other grid on the node, which a build does.
    mark(bench, "build start", on)
    made = node(bench, on, f"/lifecycle-test-rest?{case.point()}", "POST")
    case.record("made", made)
    pad, grid = made["pad"], made["ship"]

    def held():
        seen = state(bench, [pad, grid], on)
        unit = seen[pad]["unit"]
        row = rows(bench).get(unit) or {}
        return (
            unit
            if unit
            and seen[grid]["unit"] == unit
            and row.get("Owner", {}).get("Node") == on
            else None
        )

    try:
        unit = wait_until(held, 60, f"dormancy: pad and ship are one unit of {on}")
    except ClusterError:
        unit = 0
    if not case.check(f"pad {pad} and ship {grid} are unit {unit} of {on}", unit != 0):
        return
    mark(bench, f"unit {unit} held", on)
    time.sleep(5)
    loaded_rate = frame_rate(bench, 30, on)
    case.record("held", loaded_rate)
    case.check(
        f"with a unit loaded {on} runs at full rate (over 30 fps, never dormant)",
        loaded_rate["fps"] > 30 and loaded_rate["dormantSamples"].startswith("0/"),
        json.dumps(loaded_rate),
    )
    mark(bench, f"unload start {unit}", on)
    bench.cluster.post(f"/registry/units/unload?unit={unit}")
    try:
        wait_until(
            lambda: rows(bench)[unit].get("Offline")
            and not state(bench, [grid], on)[grid]["exists"],
            90,
            f"dormancy: the unit leaves {on}",
        )
    except ClusterError:
        pass
    mark(bench, f"unloaded {unit}", on)
    try:
        wait_until(
            lambda: frames(bench, on)["dormant"], 60, f"dormancy: {on} dormant again"
        )
        dormant_again = True
    except ClusterError:
        dormant_again = False
    unloaded = frame_rate(bench, 10, on)
    case.record("unloaded", unloaded)
    case.check(
        f"unloaded, {on} is dormant again",
        dormant_again and unloaded["fps"] < 6,
        json.dumps(unloaded),
    )
    was_dormant = frames(bench, on)["dormant"]
    mark(bench, f"load start {unit}", on)
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={on}")
    try:
        wait_until(
            lambda: state(bench, [grid], on)[grid]["exists"],
            90,
            "dormancy: the unit is back",
        )
    except ClusterError:
        pass
    mark(bench, f"load seen {unit}", on)
    loaded = frame_rate(bench, 10, on)
    case.record("loaded", loaded)
    lines = sorted(
        {
            line
            for line in scenarios_core._lines(
                bench,
                on,
                r"\[ClusterPlugin\] dormant=|\[ClusterTestPlugin\] mark: "
                + rf"|unit {unit} simulated here from",
            )
            if " - Thread: " not in line
        }
    )
    case.record("log", lines)
    for line in lines:
        print("    log: " + line[:200], flush=True)
    start = next(
        (i for i, l in enumerate(lines) if f"mark: load start {unit}" in l), -1
    )
    landed = next(
        (
            i
            for i, l in enumerate(lines)
            if i > start >= 0 and f"unit {unit} simulated here from" in l
        ),
        -1,
    )
    woke = next(
        (i for i, l in enumerate(lines) if i > start >= 0 and "dormant=false" in l), -1
    )
    case.check(
        f"the load wakes {on} before the unit lands",
        start >= 0 and landed > start and (not was_dormant or start < woke < landed),
        json.dumps(
            {
                "dormantAtStart": was_dormant,
                "start": start,
                "woke": woke,
                "landed": landed,
            }
        ),
    )
    case.check(
        f"after the load {on} runs at full rate",
        loaded["fps"] > 30,
        json.dumps(loaded),
    )
    after = owned_units(bench, on)
    case.check(
        f"{on} holds no unit but {unit}", after == [unit], json.dumps(after)[:300]
    )


def case_loose(bench, case: Case) -> None:
    token = node(
        bench, N1, f"/lifecycle-test-build?{case.point()}&static=true", "POST"
    )["token"]
    (grid,) = result(bench, token)
    unit = case.units_of([grid])[grid]
    node(bench, N1, f"/test-spawn-floating?{case.point(dx=6)}", "POST")
    bag = node(bench, N1, f"/bag-test-spawn?{case.point(dy=6)}&count=1", "POST")[
        "bags"
    ][0]
    # Review finding 3: a body rides only the unit it stands on (its grid box grown by 3 m); one 25 m away is a body
    # alone (SE-2940's own save) and stays on the node when the unit unloads.
    body = node(bench, N1, f"/lifecycle-test-body?{case.point(dz=2)}", "POST")
    lone = node(bench, N1, f"/lifecycle-test-body?{case.point(dz=25)}", "POST")
    case.record("body", {"carried": body, "lone": lone})
    lone_id = int(lone.get("body") or 0)
    # Review finding 8: a bag past unit.looseMeters (1000 m) rides the nearest unit as a far rider, which the owner
    # reports to the Registry by position.
    far = node(bench, N1, f"/bag-test-spawn?{case.point(dy=1500)}&count=1", "POST")[
        "bags"
    ][0]

    def adopted():
        found = [
            e
            for e in near(bench, case.at, 40)
            if e["type"] != "MyCubeGrid" and e["id"] != lone_id
        ]
        kinds = {e["type"] for e in found if e["adoptedBy"] == unit}
        return (
            found
            if {"MyFloatingObject", "MyInventoryBagEntity", "MyCharacter"} <= kinds
            else None
        )

    try:
        loose = wait_until(
            adopted,
            30,
            "loose: the unit adopts the floating object, the bag and the body",
        )
    except ClusterError:
        loose = [
            e
            for e in near(bench, case.at, 40)
            if e["type"] != "MyCubeGrid" and e["id"] != lone_id
        ]
    case.record("adopted", loose)
    lone_state = state(bench, [lone_id])[lone_id] if lone_id else {}
    case.check(
        "a body 25 m from the unit is not adopted",
        lone_id != 0 and lone_state.get("exists") and lone_state.get("adoptedBy") == 0,
        json.dumps(lone_state)[:300],
    )

    def far_rider():
        entry = state(bench, [far])[far]
        riders = bench.cluster.get("/registry/units/riders") or {}
        x, y, z = case.at
        listed = any(
            abs(r[0] - x) < 10 and abs(r[1] - (y + 1500)) < 10 and abs(r[2] - z) < 10
            for r in riders.get(str(unit)) or []
        )
        return (entry, riders) if entry["adoptedBy"] == unit and listed else None

    try:
        far_entry, riders = wait_until(
            far_rider, 30, "loose: the far bag rides the unit as a far rider"
        )
        far_ok = True
    except ClusterError:
        far_entry, riders = state(bench, [far])[far], bench.cluster.get(
            "/registry/units/riders"
        )
        far_ok = False
    case.record("far-bag", {"entry": far_entry, "riders": riders})
    case.check(
        f"a bag 1.5 km away is adopted by unit {unit} and listed in /registry/units/riders",
        far_ok,
        json.dumps({"entry": far_entry, "riders": riders})[:400],
    )
    for kind in ("MyFloatingObject", "MyInventoryBagEntity", "MyCharacter"):
        rows_of = [e for e in loose if e["type"] == kind]
        case.check(
            f"the {kind} is adopted by unit {unit}",
            bool(rows_of) and all(e["adoptedBy"] == unit for e in rows_of),
            json.dumps(rows_of)[:300],
        )
    case.check("the bag is the one spawned", bag in {e["id"] for e in loose})
    # Let a periodic save carry the adopted entities, then park the unit and load it again.
    time.sleep(4)
    ids = {e["id"] for e in loose}
    bench.cluster.post(f"/registry/units/unload?unit={unit}")
    try:
        wait_until(
            lambda: rows(bench)[unit].get("Offline")
            and not state(bench, [grid])[grid]["exists"]
            and not ids & {e["id"] for e in near(bench, case.at, 40)},
            90,
            "loose: the unit and its loose entities leave node-1",
        )
        parked = True
    except ClusterError:
        parked = False
    case.check(
        "unloaded: the grid and the adopted entities left node-1",
        parked,
        json.dumps(
            {
                "grid": state(bench, [grid])[grid]["exists"],
                "stayed": [e for e in near(bench, case.at, 40) if e["id"] in ids],
                "row": rows(bench)[unit],
            }
        )[:1500],
    )
    case.check(
        "unloaded: the lone body stays on node-1",
        lone_id != 0 and state(bench, [lone_id])[lone_id]["exists"],
        str(lone_id),
    )
    bench.cluster.post(f"/registry/units/load?unit={unit}&node={N1}")
    try:
        wait_until(
            lambda: state(bench, [grid])[grid]["exists"]
            and ids <= {e["id"] for e in near(bench, case.at, 40)},
            90,
            "loose: the unit comes back with its loose entities",
        )
    except ClusterError:
        pass
    back = near(bench, case.at, 40)
    case.record("back", back)
    case.check(
        "loaded: the grid and the adopted entities are back on node-1",
        state(bench, [grid])[grid]["exists"] and ids <= {e["id"] for e in back},
        json.dumps({"missing": sorted(ids - {e["id"] for e in back}), "back": back})[
            :400
        ],
    )


def run(bench, selected: list[str]) -> None:
    if "asleep" in selected:
        planet_template(bench)
    bench.start_cluster()
    bench.record("config", bench.cluster.handover_config(CONFIG))
    for index, name in enumerate(selected, start=1):
        print(f"--- case {name}", flush=True)
        case = Case(bench, name, index)
        try:
            globals()["case_" + name.replace("-", "_")](bench, case)
        except (
            Exception
        ) as exception:  # noqa: BLE001 - one case failing must not hide the others
            bench.check(
                f"{name}: ran to the end",
                False,
                f"{type(exception).__name__}: {exception}",
            )
    for name in (N1, N2):
        bench.record(
            f"{name}-lifecycle", node(bench, name, "/unit-flips").get("lifecycle")
        )
    bench.record("registry-units", bench.cluster.get("/registry/units"))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cases", default=",".join(CASES))
    args = parser.parse_args()
    selected = [name for name in args.cases.split(",") if name]
    unknown = [name for name in selected if name not in CASES + OPT_IN]
    if unknown:
        parser.error(f"unknown cases {unknown}")
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-unit-lifecycle")
    results = bench_module.HOST.results / label
    results.mkdir(parents=True, exist_ok=True)

    def scenario(bench):
        run(bench, selected)

    scenario.regular_nodes = 3 if "dormancy" in selected else 2
    outcome = bench_module.run_scenario(
        scenario, "P2-UNIT-LIFECYCLE", "SE-2939: every grid is a unit", "2", results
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
