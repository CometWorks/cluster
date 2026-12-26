"""Phase 1 core: the control run and the shared helpers of the scenario modules.

``P1-CTL`` boots node-1, node-2 and the World Authority on a split world, joins one headless client on
node-1 and ends with the client-side proof the other scenarios reuse: the client's character is alive,
the survival kit near it is replicated, and a power change the client makes to it replicates back.
``p1_manual`` (the mixed-build bench's MIX-HND) moves the unit the client rides to node-2 in between.

The cluster is units only (SE-2946). The helpers keep their partition-era names where the meaning
carried over: ``_owners`` reads the Registry's unit rows, ``_partitions`` the units a node simulates,
``_client_partition`` the unit a client rides, and ``_move_unit`` replaces the forced handover.
"""

from __future__ import annotations

import json
import math
import re
import time
import uuid
from pathlib import Path

from cluster import ClusterError, wait_until

CLIENT_ID = 1234567890
HANDOVER_TIMEOUT = 75


# -- shared plumbing ------------------------------------------------------------------------


def _nodes(bench) -> dict:
    return {node.node_id: node for node in bench.cluster.config.nodes}


def _log(bench, name: str) -> Path:
    return bench.run_root / f"{name}.log"


def _log_files(bench, name: str) -> list[Path]:
    """Where a process's lines land: its stdout log, and for a node also the game log in its data
    dir - plugin loggers such as DirectTransport's write only there. Rotated stdout logs of an
    earlier start of the same node are included (oldest first), and so are the game logs of a
    warm restart onto a fresh data root (``<name>-data-restart``)."""
    files = sorted(bench.run_root.glob(f"{name}.log.*")) + [_log(bench, name)]
    for data in (f"{name}-data", f"{name}-data-restart"):
        files += sorted((bench.run_root / data).glob("SpaceEngineersDedicated_*.log"))
    return [path for path in files if path.is_file()]


def _lines(bench, name: str, pattern: str) -> list[str]:
    expression = re.compile(pattern)
    return [line for path in _log_files(bench, name)
            for line in path.read_text(errors="replace").splitlines() if expression.search(line)]


def _wait_line(bench, name: str, pattern: str, timeout: float = HANDOVER_TIMEOUT) -> str:
    return wait_until(lambda: next(iter(_lines(bench, name, pattern)), None), timeout,
                      f"{name}.log line /{pattern}/")


def _move_unit(bench, unit: int, target: str = "node-2", timeout: float = HANDOVER_TIMEOUT) -> dict:
    """Moves a unit to `target` and keeps it there: pins it (POST /registry/units/pin), so placement grants it to
    `target`, the owner flips it and placement never moves it on. Needs unit.placement on, the default. Players
    aboard go with it. Returns the Registry's row once `target` owns the unit and simulates it."""
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node={target}")

    def moved():
        row = next((r for r in _owners(bench) if r["Unit"] == unit), None)
        if not row or row["Node"] != target or row["Grant"]:
            return None
        return row if bench.node_units(target).get(unit, {}).get("role") == "sim" else None

    return wait_until(moved, timeout, f"unit {unit} to move to {target}")


def _unpin(bench, unit: int) -> None:
    """Gives a unit moved by _move_unit back to placement."""
    bench.cluster.post(f"/registry/units/pin?unit={unit}&node=")


def _unit_of(bench, node_id: str, entity: int) -> int:
    """The unit a grid belongs to as `node_id` knows it (GET /cluster/partition-of), 0 when none."""
    return bench.cluster.node(node_id, f"/partition-of?entity={entity}").get("unit") or 0


def _character_rows(bench) -> dict[int, dict]:
    """Client id -> its character row in the Registry: Node (the body's node), Character, Carrier (the unit the
    body rides, 0 alone), Dead."""
    rows = bench.cluster.get("/registry/character-units").get("rows") or {}
    return {int(client): row for client, row in rows.items()}


def _client_node(bench, client: int = CLIENT_ID) -> str | None:
    """The node that holds the client's body, as it last reported it."""
    return (_character_rows(bench).get(client) or {}).get("Node") or None


def _put_client_on(bench, client: int, node: str, timeout: float = HANDOVER_TIMEOUT) -> dict:
    """Moves a spawned client's body, and its session with it, to `node`; returns its character row there.

    No route asks the Gateway to send a body alone (it does so only in drains and the region tier), so the body
    rides a unit there (_move_unit). When it rides none, or one another client rides too, it is teleported to a
    spot of its own far from the world's grids, and the test plugin spawns a one-block station of its player
    beside it, which it then stands on."""
    def row_with(predicate):
        row = _character_rows(bench).get(client) or {}
        return row if row.get("Character") and not row.get("Dead") and predicate(row) else None

    row = wait_until(lambda: row_with(lambda _: True), timeout, f"client {client}'s character row")
    if row["Node"] == node:
        return row
    carrier = row.get("Carrier") or 0
    shared = any(other != client and other_row.get("Carrier") == carrier
                 for other, other_row in _character_rows(bench).items())
    if not carrier or shared:
        source = row["Node"]
        x, y, z = 2_000_000.0 + (client % 1000) * 1000.0, 0.0, 2_000_000.0
        bench.cluster.node(source, f"/teleport?client={client}&x={x}&y={y}&z={z}", "POST")
        grid = int(bench.cluster.node(
            source, f"/trash-test-spawn?x={x + 2}&y={y}&z={z}&static=true&owner={row.get('Identity') or 0}",
            "POST")["grid"])
        carrier = wait_until(
            lambda: (lambda unit: unit if unit and row_with(lambda r: r.get("Carrier") == unit) else None)(
                _unit_of(bench, source, grid)),
            timeout, f"client {client} aboard the station {grid} on {source}")
    _move_unit(bench, carrier, node, timeout)
    return wait_until(lambda: row_with(lambda r: r.get("Node") == node), timeout, f"client {client}'s body on {node}")


def _partitions(bench, node_id: str) -> list[dict]:
    """Each simulated unit with its grids and the players riding it."""
    riders: dict[int, list[int]] = {}
    for client, row in _character_rows(bench).items():
        if row.get("Carrier") and row.get("Node") == node_id:
            riders.setdefault(row["Carrier"], []).append(client)
    rows = bench.cluster.node(node_id, "/lifecycle-test-units")
    for row in rows:
        row["clients"] = riders.get(row["id"], [])
    return rows


def _offline_grids(bench) -> dict[int, list[int]]:
    """Unit to grid IDs. An incomplete list cannot prove a deleted grid stayed gone."""
    def complete():
        answer = bench.cluster.get("/registry/units/offline/grids")
        return answer if not answer["unknown"] else None

    answer = wait_until(complete, 45, "current grid lists for every offline unit")
    grids: dict[int, list[int]] = {}
    for row in answer["grids"]:
        grids.setdefault(row["unit"], []).append(row["grid"]["id"])
    return grids


def _owners(bench) -> list[dict]:
    """The Registry's unit rows as {"Unit", "Node", "Epoch", "Offline", "Grant"}: Node is the owner (None while the
    unit is offline), Grant the target of a flip in progress (None without one)."""
    return [{"Unit": row["Unit"], "Node": None if row.get("Offline") else (row.get("Owner") or {}).get("Node"),
             "Epoch": row.get("Epoch"), "Offline": bool(row.get("Offline")),
             "Grant": ((row.get("Grant") or {}).get("Target") or {}).get("Node")}
            for row in bench.cluster.get("/registry/units")]


def _client_partition(partitions: list[dict], client: int = CLIENT_ID) -> int | None:
    """The unit of `partitions` (from _partitions) the client rides, None when it rides none of them."""
    return next((p["id"] for p in partitions if client in (p.get("clients") or [])), None)


def _character(api) -> dict | None:
    try:
        character = api.get_character()
    except Exception:  # noqa: BLE001 - no local character is an answer, not an error
        return None
    return character if character and character.get("state") != "dead" else None


def _join(
    bench,
    api_name: str = "01-spawned",
    client_id: int = CLIENT_ID,
    *,
    initial_config=None,
):
    bench.start_cluster(nodes=["node-1", "node-2", "wa-1"])
    if initial_config:
        bench.record("initial-config", bench.cluster.handover_config(initial_config))
    api = bench.start_client(client_id)
    bench.wait_spawned(client_id)
    bench.ensure_gameplay_focus(client_id)
    bench.screenshot(client_id, api_name)
    return api


def _grid_ops(api, body: dict) -> dict:
    return api._post("/v1/grids/ops", body)


def _survival_kit_round_trip(bench, api) -> None:
    """The common ending: alive, the survival kit replicated, and a power change replicates back."""
    bench.check("the client's character is alive", _character(api) is not None)
    kit = wait_until(lambda: next(iter(api.find_nearby_blocks(block_type="SurvivalKit", max_distance=100, limit=1)), None),
                     HANDOVER_TIMEOUT, "a replicated survival kit near the client")
    bench.record("survival-kit", kit)
    result = _grid_ops(api, {"sets": [{"type": "enabled", "gridId": kit["gridId"], "min": kit["min"], "value": False}]})
    bench.record("disable-kit", result)
    bench.check("the survival kit power action succeeds", bool(result["sets"][0].get("success")), json.dumps(result)[:300])
    # 45 s: the change must replicate, and under load the replication stream lags past 15 s.
    read = {"gets": [{"type": "block", "gridId": kit["gridId"], "min": kit["min"]}]}
    last = {}

    def disabled():
        nonlocal last
        last = _grid_ops(api, read)["gets"][0]
        return last.get("success") and last.get("data", {}).get("enabled") is False

    try:
        wait_until(disabled, 45, "the survival kit to read back disabled")
        replicated = True
    except ClusterError:
        replicated = False
    bench.record("read-kit", last)
    bench.check("the survival kit power change replicates back to the client", replicated, json.dumps(last)[:300])
    bench.screenshot(CLIENT_ID, "99-after")


def _client_moved_to_node2(bench) -> None:
    node2 = _nodes(bench)["node-2"]
    try:
        wait_until(lambda: _client_node(bench) == "node-2", HANDOVER_TIMEOUT, "the client's body on node-2")
        bench.check("node-2 holds the client's body", True)
    except ClusterError as error:
        bench.check("node-2 holds the client's body", False, str(error))
    for label, name, pattern in (
            ("the Gateway connected the client's backend on node-2", "gateway",
             rf"Connected backend {re.escape(node2.backend)} as client {CLIENT_ID}"),
            ("node-2 accepted the client", "node-2", rf"Accepted client {CLIENT_ID}")):
        try:
            line = _wait_line(bench, name, pattern)
            bench.check(label, True, line[-200:])
        except ClusterError as error:
            bench.check(label, False, str(error))


def _no_reconnect(bench, label: str) -> None:
    bench.check(f"{label}: the Gateway accepted the client exactly once",
                len(_lines(bench, "gateway", rf"Accepted client {CLIENT_ID}\b")) == 1)
    bench.check(f"{label}: the client never disconnected",
                not _lines(bench, "gateway", rf"Client {CLIENT_ID} disconnected"))


def _level(api) -> None:
    """Rolls the floating body upright, as a player does with Q and E. It keeps its tilt across a node change and a ride
    in a seat, and every aim adds a little: from a lying body's eyes the look goes past a seat."""
    key, last = "E", -2.0
    for _ in range(60):
        body = _character(api) or {}
        if body.get("state") != "flying" or body["up"][1] > 0.97:
            break
        (x, y, z), (ahead, climb, side) = body["position"], body["forward"]
        if abs(climb) > 0.1:
            flat = math.hypot(ahead, side) or 1
            try:
                api.character_look_at(x + 100 * ahead / flat, y, z + 100 * side / flat, tolerance=2)
            except Exception:  # noqa: BLE001 - the body lies: it looks up a bit better after the next turn
                pass
            last = -2.0
            continue
        if body["up"][1] < last - 0.01:
            key = "Q" if key == "E" else "E"
        last = body["up"][1]
        api.set_input_state(keys=[key], mode="override")
        time.sleep(0.15)
        api.clear_input_state()
        time.sleep(0.15)


def _utc(at: float) -> str:
    return time.strftime("%H:%M:%S", time.gmtime(at)) + f".{int(at * 1000) % 1000:03d}"


def _use_seat(bench, api, seat) -> bool:
    """Sits down in a seat within reach. The look goes to a few points of the block, as arriving isn't aiming and a
    cockpit has an inventory as well: its use opens a window, and nobody moves until that is closed."""
    x, y, z = seat
    for up in (0, -0.4, 0.4, -0.8):
        api.character_look_at(x, y + up, z)
        time.sleep(0.4)
        asked = time.time()
        answer = api.character_use() or {}
        if not answer.get("used"):
            continue
        kind = str((answer.get("target") or {}).get("type"))
        try:
            sits = wait_until(lambda: (_character(api) or {}).get("state") == "sitting",
                              2 if "Inventory" in kind else 8, "the character to sit")
            print(f"SEAT {kind} used at {_utc(asked)}, sits after {time.time() - asked:.1f} s", flush=True)
            return sits
        except ClusterError:
            print(f"SEAT {kind} used at {_utc(asked)}, doesn't sit", flush=True)
            bench.dismiss_blocking_screens(next(c for c, a in bench.apis.items() if a is api))
    return False


def _enter_nearest_cockpit(bench, api, speed: str = "walk") -> dict:
    cockpit = next(iter(api.find_nearby_blocks(block_type="Cockpit", max_distance=10, limit=1)), None)
    if cockpit is None:
        raise ClusterError("no cockpit within 10 m of the client")
    bench.last_cockpit = cockpit["entityId"]
    x, y, z = cockpit["worldPosition"]
    # Within reach there is nothing to walk. A floating body flies there, which brakes, and stops short of the seat:
    # walked against it, it only drifts off.
    move = None
    for _ in range(4):
        if _use_seat(bench, api, (x, y, z)):
            break
        _level(api)
        floats = (_character(api) or {}).get("jetpack")
        move = api.character_move_to(
            x, y, z, speed="fly" if floats else speed, timeout=30, reach=2.4 if floats else 2.0
        )
        bench.record("cockpit-move", move)
    else:
        _use_seat(bench, api, (x, y, z))
    state = (_character(api) or {}).get("state")
    if state != "sitting":
        raise ClusterError(f"the character did not enter the cockpit (state={state}, cockpit={cockpit}, move={move})")
    bench.check("the client entered the cockpit", True, json.dumps({k: cockpit[k] for k in ("entityId", "gridId")}))
    return cockpit


# -- scenarios ------------------------------------------------------------------------------


def p1_ctl(bench) -> None:
    """Control run: the client joins node-1 and stays there."""
    api = _join(bench)
    _survival_kit_round_trip(bench, api)
    bench.check("the client stayed on node-1", _client_node(bench) == "node-1",
                json.dumps(_character_rows(bench).get(CLIENT_ID)))
    _no_reconnect(bench, "control")
    bench.exercised(route="node-1 only")


def p1_manual(bench) -> None:
    """The unit the client rides moves to node-2 on request, and the client goes with it."""
    api = _join(bench)
    unit = _client_partition(_partitions(bench, "node-1"))
    if unit is None:
        raise ClusterError("the client rides no unit on node-1: "
                           + json.dumps(_character_rows(bench).get(CLIENT_ID))[:300])
    bench.record("move", _move_unit(bench, unit, "node-2"))
    _client_moved_to_node2(bench)
    _survival_kit_round_trip(bench, api)
    bench.exercised(route="node-1 -> node-2 (manual)", unit=unit)


SCENARIOS_CORE = {
    "P1-CTL": (p1_ctl, "client control run on node-1", "3"),
}
