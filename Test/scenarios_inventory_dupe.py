"""SE-2052: stacks listed twice in an inventory on a client after its partition moved node.

``P3-HND-INV-DUPE`` - one client beside a fixture grid whose cargo container holds stacks of mixed kinds (ore, an
ingot, plates, a tool), with gaps in its item ids: the first stacks were taken out again, as play does. The client
has the container open. Then ``SE2052_HANDOVERS`` handovers of the partition between two nodes; after each one the
target node takes a stack out and puts the same kind back in, and changes the amount of another. After every step
the client must list the container as the node has it: the same stacks, by item id, kind and amount. Reported live
on 2026-11-28: a player's inventory listed some stacks twice (173 plates twice, a tool twice, ...).

The same steps run on the client's own character inventory, as far as the bench can see it: the node's items and
item ids, and the node's record of what the client holds (ClientItems), before and after each handover. Remote
reads no character inventory, so there the client's own list is not compared.

Knobs: SE2052_HANDOVERS (2), SE2052_DISTANCE (12 m: the fixture's offset from the client).
"""

from __future__ import annotations

import json
import os
import time

from scenarios_core import CLIENT_ID
from scenarios_redeliver import _poll, _require, _try
from scenarios_redeliver import _xyz
from scenarios_stale_view import (
    _client_node,
    _handover,
    _open,
    _partitions_of,
    _setup,
    _sit,
)

HANDOVERS = int(os.environ.get("SE2052_HANDOVERS", "2"))
NODES = ("node-1", "node-2")
STACKS = (
    ("Ore", "Stone", 50),
    ("Ore", "Ice", 40),
    ("Component", "SteelPlate", 173),
    ("Component", "Motor", 12),
    ("PhysicalGunObject", "AngleGrinder2Item", 1),
    ("Ingot", "Uranium", 5),
    ("Component", "Girder", 14),
)


def _node(bench, path: str, method: str = "GET"):
    for node in NODES:
        answer = _try(lambda: bench.cluster.node(node, path, method))
        if answer and answer.get("entity"):
            return node, answer
    return None, None


def _state(bench, entity: int) -> dict | None:
    return _node(bench, f"/inv-dupe-test-state?entity={entity}&client={CLIENT_ID}")[1]


def _add(bench, entity: int, kind: str, subtype: str, amount: float) -> dict:
    return _node(
        bench,
        f"/inv-dupe-test-add?entity={entity}&client={CLIENT_ID}&type={kind}&subtype={subtype}"
        f"&amount={amount}",
        "POST",
    )[1]


def _remove(bench, entity: int, item: int) -> dict:
    return _node(
        bench,
        f"/inv-dupe-test-remove?entity={entity}&client={CLIENT_ID}&itemId={item}",
        "POST",
    )[1]


def _rows(items) -> list[tuple]:
    """(item id, subtype, amount) of a node's item rows (amount) or the client's (amountRaw, 1e6 per unit)."""
    return [
        (
            item["itemId"],
            item.get("subtype") or item.get("subtypeId"),
            round(item["amount"] if "amount" in item else item["amountRaw"] / 1e6, 3),
        )
        for item in items or []
    ]


def _client_rows(api, grid: int, cell) -> list[tuple] | None:
    answer = _try(lambda: api.get_inventory(grid, tuple(cell)))
    return None if answer is None else _rows(answer.get("items"))


def _same(
    bench, api, entity: int, grid: int, cell, label: str, timeout: float = 20
) -> bool:
    """The client lists the container as the node has it (ids, kinds, amounts, order), within ``timeout``."""
    got = _poll(
        lambda: (lambda node, client: client if client == node else None)(
            _rows((_state(bench, entity) or {}).get("items")),
            _client_rows(api, grid, cell),
        ),
        timeout,
        interval=1,
    )
    state = _state(bench, entity)
    client = _client_rows(api, grid, cell)
    bench.record(label, {"node": state, "client": client})
    return bench.check(
        f"{label}: the client lists the container as the node has it",
        got is not None,
        json.dumps(
            {
                "node": _rows((state or {}).get("items")),
                "client": client,
                "record": (state or {}).get("clientData"),
            }
        )[:1500],
    )


def _gapped(bench, entity: int, label: str) -> dict:
    """Fills the inventory with STACKS and takes the first two out again, so its item ids have gaps."""
    for kind, subtype, amount in STACKS:
        _add(bench, entity, kind, subtype, amount)
    state = _state(bench, entity)
    for row in (state or {}).get("items", [])[:2]:
        _remove(bench, entity, row["itemId"])
    state = _state(bench, entity)
    bench.record(label, state)
    return state


def _churn(bench, entity: int, label: str) -> None:
    """On the node that has it: the plate stack out and back in, more uranium."""
    state = _state(bench, entity)
    plate = next(row for row in state["items"] if row["subtype"] == "SteelPlate")
    _remove(bench, entity, plate["itemId"])
    time.sleep(1)
    _add(bench, entity, "Component", "SteelPlate", plate["amount"])
    _add(bench, entity, "Ingot", "Uranium", 1)
    bench.record(label, _state(bench, entity))


def p3_hnd_inv_dupe(bench) -> None:
    """SE-2052: a container's stacks on the client, and the client's character inventory, across handovers."""
    api, fixture, grid = _setup(bench)
    cargo = fixture["blocks"]["cargo"]
    block, cell, position = int(cargo["block"]), cargo["min"], cargo["position"]
    body = int(api.get_character()["entityId"])
    _require(
        bench, "the node has the client's character", _state(bench, body), str(body)
    )

    before = _gapped(bench, block, "10-container")
    _require(
        bench,
        "the container's item ids have gaps",
        before and before["items"][0]["itemId"] != 0,
        json.dumps(before)[:500],
    )
    carried = _gapped(bench, body, "11-character")
    _require(
        bench,
        "the character's item ids have gaps",
        carried and len(carried["items"]) >= len(STACKS) - 2,
        json.dumps(carried)[:500],
    )
    _require(
        bench,
        "the client could open the cargo container",
        _open(bench, api, block, position, "12"),
    )
    _require(
        bench,
        "CONTROL: the open container lists the node's items",
        _same(bench, api, block, grid, cell, "13-control"),
        "",
    )

    for index in range(1, HANDOVERS + 1):
        ids = {
            "container": [row["itemId"] for row in _state(bench, block)["items"]],
            "character": [row["itemId"] for row in _state(bench, body)["items"]],
        }
        target = _handover(bench, api, grid, index)
        node, state = _node(
            bench, f"/inv-dupe-test-state?entity={body}&client={CLIENT_ID}"
        )
        bench.record(f"2{index}-character-after", state)
        bench.check(
            f"handover {index}: {target} has the character's stacks under the item ids the source had",
            [row["itemId"] for row in (state or {}).get("items", [])]
            == ids["character"],
            json.dumps(
                {"source": ids["character"], "target": (state or {}).get("items")}
            )[:800],
        )
        record = [
            row["itemId"]
            for row in ((state or {}).get("clientData") or {}).get("items", [])
        ]
        bench.check(
            f"handover {index}: {target}'s record of the client's character items has the source's item ids",
            record == ids["character"],
            json.dumps({"source": ids["character"], "record": record})[:800],
        )
        after = _state(bench, block)
        bench.check(
            f"handover {index}: {target} has the container's stacks under the item ids the source had",
            [row["itemId"] for row in after["items"]] == ids["container"],
            json.dumps({"source": ids["container"], "target": after["items"]})[:800],
        )
        _same(bench, api, block, grid, cell, f"3{index}-after-handover")
        _churn(bench, block, f"4{index}-churn")
        _churn(bench, body, f"4{index}-churn-character")
        _same(bench, api, block, grid, cell, f"5{index}-after-churn")

    bench.exercised(
        grid=grid, handovers=HANDOVERS, node=(_client_node(bench) or ("?",))[0]
    )


p3_hnd_inv_dupe.administrators = [CLIENT_ID]


def p3_hnd_inv_dupe_seated(bench) -> None:
    """SE-2052: the client's character inventory when it sits in a grid still streaming to it at the handover."""
    api, fixture, grid = _setup(bench)
    body = int(api.get_character()["entityId"])
    _require(
        bench, "the node has the client's character", _state(bench, body), str(body)
    )
    _gapped(bench, body, "10-character")
    for round_ in range(3):
        _churn(bench, body, f"11-churn-{round_}")
    time.sleep(2)
    source = _client_node(bench)[0]
    x, y, z = _xyz(api.get_character().get("position"))
    ship = bench.cluster.node(
        source, f"/stale-view-test-spawn?x={x - 12}&y={y + 2}&z={z}", "POST"
    )
    ship_grid = int(ship["grid"])
    bench.record("12-ship", ship)
    _require(
        bench,
        "the ship rides the client's partition",
        _poll(
            lambda: (
                lambda place, owners: (
                    place if place and owners.get(ship_grid) == place else None
                )
            )(_client_node(bench), _partitions_of(bench, ship_grid)),
            180,
            3,
        ),
        json.dumps(_partitions_of(bench, ship_grid)),
    )
    held = bench.cluster.node(
        source,
        f"/lag-cargo-test-hold-acks?client={CLIENT_ID}&grid={ship_grid}&children=false",
        "POST",
    )
    bench.record("13-hold", held)
    seat = ship["blocks"]["seat"]["position"]
    _require(bench, "the client sits in the ship's seat", _sit(bench, api, seat, "14"))
    before = _state(bench, body)
    bench.record("15-before", before)
    sent = (before.get("clientData") or {}).get("messageId", 0)
    _require(
        bench,
        "the source has sent the character's inventory deltas",
        sent > 0,
        json.dumps(before)[:500],
    )
    _require(
        bench,
        "CONTROL: the client lists the grinder the node has",
        _lists(api, "AngleGrinder2Item"),
    )
    target = _handover(bench, api, ship_grid, 1)
    bench.cluster.node(
        source,
        f"/lag-cargo-test-hold-acks?client={CLIENT_ID}&grid={ship_grid}&armed=false",
        "POST",
    )
    redelivered = _lines_of(
        bench, target, rf"client_view_redeliver_subtree client={CLIENT_ID} "
    )
    bench.record("20-redeliver", redelivered)
    print(
        f"  [INFO] {target}: {redelivered[-1].split('client_view_redeliver_subtree')[-1].strip() if redelivered else 'no subtree redeliver'}"
    )
    after = _state(bench, body)
    bench.record("21-after", after)
    # What the client lists: Remote's equip finds a tool only in the client's own copy of the inventory.
    grinder = next(
        row for row in after["items"] if row["subtype"] == "AngleGrinder2Item"
    )
    _remove(bench, body, grinder["itemId"])
    _add(bench, body, "PhysicalGunObject", "HandDrill2Item", 1)
    bench.record("22-changed", _state(bench, body))
    listed = _poll(lambda: _lists(api, "HandDrill2Item") or None, 20, 1)
    bench.check(
        "a tool the target puts into the character shows on the client",
        bool(listed),
        json.dumps(
            {
                "node": _rows(_state(bench, body)["items"]),
                "record": _state(bench, body).get("clientData"),
            }
        )[:900],
    )
    gone = _poll(lambda: not _lists(api, "AngleGrinder2Item") or None, 20, 1)
    bench.check(
        "a tool the target takes out of the character leaves the client's list",
        bool(gone),
        json.dumps(_state(bench, body).get("clientData"))[:600],
    )
    if _client_character_rows(api) is not None:
        _same_character(bench, api, body, "24-after-changes")
        for round_ in range(3):
            _churn(bench, body, f"25-churn-{round_}")
        _same_character(bench, api, body, "26-after-churn")
        _handover(bench, api, ship_grid, 2)
        _churn(bench, body, "27-churn")
        _same_character(bench, api, body, "28-after-handover-2")
    bench.exercised(grid=ship_grid, sent=sent, node=target)


def _same_character(bench, api, body: int, label: str) -> bool:
    """The client lists its character inventory as the node has it (ids, kinds, amounts, order), within 20 s."""
    got = _poll(
        lambda: (lambda node, client: client if client == node else None)(
            _rows((_state(bench, body) or {}).get("items")), _client_character_rows(api)
        ),
        20,
        1,
    )
    state = _state(bench, body)
    bench.record(label, {"node": state, "client": _client_character_rows(api)})
    return bench.check(
        f"{label}: the client lists its character inventory as the node has it",
        got is not None,
        json.dumps(
            {
                "node": _rows((state or {}).get("items")),
                "client": _client_character_rows(api),
                "record": (state or {}).get("clientData"),
            }
        )[:1500],
    )


def _lists(api, tool: str) -> bool:
    """Whether the client's own copy of its character inventory lists the tool (Remote's equip looks there)."""
    try:
        return bool(api.character_equip(tool).get("requested"))
    except Exception:  # noqa: BLE001 - ITEM_NOT_FOUND: not listed
        return False


def _lines_of(bench, node: str, pattern: str) -> list[str]:
    from scenarios_core import _lines

    return _lines(bench, node, pattern)


p3_hnd_inv_dupe_seated.administrators = [CLIENT_ID]

SCENARIOS_INVENTORY_DUPE = {
    "P3-HND-INV-DUPE-SEATED": (
        p3_hnd_inv_dupe_seated,
        "the client's character inventory, seated in a grid still streaming to it at the handover (SE-2052)",
        "3",
    ),
    "P3-HND-INV-DUPE": (
        p3_hnd_inv_dupe,
        "an inventory's stacks on the client across handovers, by item id (SE-2052)",
        "3",
    ),
}


# -- soak: random changes and handovers on a far client -------------------------------------------

SOAK_ROUNDS = int(os.environ.get("SE2052_ROUNDS", "12"))
SOAK_SEED = int(os.environ.get("SE2052_SEED", "2052"))
SOAK_RTT = float(os.environ.get("SE2052_RTT", "180"))
KINDS = (
    ("Component", "SteelPlate"),
    ("Component", "Motor"),
    ("Ingot", "Uranium"),
    ("Ore", "Stone"),
    ("PhysicalGunObject", "AngleGrinder2Item"),
    ("PhysicalGunObject", "HandDrill2Item"),
    ("PhysicalGunObject", "Welder2Item"),
    ("Component", "Girder"),
)


def _client_character_rows(api) -> list[tuple] | None:
    # Remote's GET /v1/character/inventory: the client's own copy of its character inventory
    answer = _try(lambda: api._get("/v1/character/inventory"))
    return None if answer is None else _rows(answer.get("items"))


def _views_soak(bench, api, body: int, block: int, grid: int, cell) -> dict:
    return {
        "character": {
            "node": _rows((_state(bench, body) or {}).get("items")),
            "client": _client_character_rows(api),
        },
        "container": {
            "node": _rows((_state(bench, block) or {}).get("items")),
            "client": _client_rows(api, grid, cell),
        },
    }


def _settled(views: dict) -> bool:
    return all(view["node"] == view["client"] for view in views.values())


def _random_change(bench, rng, entity: int) -> str:
    state = _state(bench, entity) or {"items": []}
    if state["items"] and rng.random() < 0.4:
        row = rng.choice(state["items"])
        _remove(bench, entity, row["itemId"])
        return f"-{row['subtype']}#{row['itemId']}"
    kind, subtype = rng.choice(KINDS)
    amount = 1 if kind == "PhysicalGunObject" else rng.choice((5, 12, 173))
    _add(bench, entity, kind, subtype, amount)
    return f"+{subtype}x{amount}"


def p3_hnd_inv_soak(bench) -> None:
    """SE-2052: random inventory changes around handovers on a far client; its lists must match the node's."""
    import random

    from scenarios_lag_cargo import _with_devtools

    if SOAK_RTT > 0:
        _with_devtools(bench)
    rng = random.Random(SOAK_SEED)
    api, fixture, grid = _setup(bench)
    cargo = fixture["blocks"]["cargo"]
    block, cell, position = int(cargo["block"]), cargo["min"], cargo["position"]
    body = int(api.get_character()["entityId"])
    _require(
        bench,
        "Remote lists the client's character inventory",
        _client_character_rows(api) is not None,
    )
    _gapped(bench, body, "10-character")
    _gapped(bench, block, "10-container")
    _require(
        bench,
        "the client could open the cargo container",
        _open(bench, api, block, position, "11"),
    )
    first = _poll(
        lambda: (lambda v: v if _settled(v) else None)(
            _views_soak(bench, api, body, block, grid, cell)
        ),
        30,
        1,
    )
    _require(
        bench,
        "CONTROL: the client lists both inventories as the node has them",
        first,
        json.dumps(_views_soak(bench, api, body, block, grid, cell))[:900],
    )
    wrong = 0
    for index in range(1, SOAK_ROUNDS + 1):
        changes = [
            _random_change(bench, rng, rng.choice((body, block)))
            for _ in range(rng.randint(1, 4))
        ]
        time.sleep(rng.choice((0.0, 0.1, 0.3, 0.6, 1.0)))
        _handover(bench, api, grid, index)
        more = [
            _random_change(bench, rng, rng.choice((body, block)))
            for _ in range(rng.randint(0, 2))
        ]
        views = _poll(
            lambda: (lambda v: v if _settled(v) else None)(
                _views_soak(bench, api, body, block, grid, cell)
            ),
            20,
            1,
        ) or _views_soak(bench, api, body, block, grid, cell)
        bench.record(
            f"2{index:02d}-round",
            {
                "changes": changes,
                "after": more,
                "views": views,
                "record": (_state(bench, body) or {}).get("clientData"),
            },
        )
        ok = _settled(views)
        wrong += not ok
        bench.check(
            f"round {index} ({' '.join(changes)} | {' '.join(more)}): the client lists both inventories as the node has them",
            ok,
            json.dumps({k: v for k, v in views.items() if v["node"] != v["client"]})[
                :1200
            ],
        )
    bench.exercised(rounds=SOAK_ROUNDS, wrong=wrong, seed=SOAK_SEED, rtt=SOAK_RTT)


p3_hnd_inv_soak.administrators = [CLIENT_ID]


def p3_inv_eject(bench) -> None:
    """SE-2052: the client's character inventory after the ship it sits in is closed under it, then a handover."""
    api, fixture, grid = _setup(bench)
    cargo = fixture["blocks"]["cargo"]
    block, cell = int(cargo["block"]), cargo["min"]
    body = int(api.get_character()["entityId"])
    _require(
        bench,
        "Remote lists the client's character inventory",
        _client_character_rows(api) is not None,
    )
    _gapped(bench, body, "10-character")
    source = _client_node(bench)[0]
    x, y, z = _xyz(api.get_character().get("position"))
    ship = bench.cluster.node(
        source, f"/stale-view-test-spawn?x={x - 12}&y={y + 2}&z={z}", "POST"
    )
    ship_grid = int(ship["grid"])
    _require(
        bench,
        "the client sits in the ship's seat",
        _sit(bench, api, ship["blocks"]["seat"]["position"], "11"),
    )
    for round_ in range(2):
        _churn(bench, body, f"12-churn-{round_}")

    def same(label: str) -> bool:
        got = _poll(
            lambda: (lambda node, client: client if client == node else None)(
                _rows((_state(bench, body) or {}).get("items")),
                _client_character_rows(api),
            ),
            20,
            1,
        )
        state = _state(bench, body)
        bench.record(label, {"node": state, "client": _client_character_rows(api)})
        return bench.check(
            f"{label}: the client lists its character inventory as the node has it",
            got is not None,
            json.dumps(
                {
                    "node": _rows((state or {}).get("items")),
                    "client": _client_character_rows(api),
                    "record": (state or {}).get("clientData"),
                }
            )[:1500],
        )

    same("13-seated")
    bench.record(
        "14-close", _node(bench, f"/inv-dupe-test-close?entity={ship_grid}", "POST")
    )
    time.sleep(3)
    same("15-ejected")
    _churn(bench, body, "16-churn")
    same("17-after-churn")
    _handover(bench, api, grid, 1)
    _churn(bench, body, "18-churn")
    same("19-after-handover")
    bench.exercised(grid=ship_grid)


p3_inv_eject.administrators = [CLIENT_ID]
SCENARIOS_INVENTORY_DUPE["P3-INV-EJECT"] = (
    p3_inv_eject,
    "the client's character inventory after its ship is closed under it (SE-2052)",
    "3",
)


def p3_inv_repair(bench) -> None:
    """SE-2052: the client's character inventory after the node lost it from the client's view and the child repair
    added it back (the live trace: client_view_adopt_dropped, then client_view_child_repair of a character).
    """
    api, fixture, grid = _setup(bench)
    body = int(api.get_character()["entityId"])
    _require(
        bench,
        "Remote lists the client's character inventory",
        _client_character_rows(api) is not None,
    )
    _gapped(bench, body, "10-character")
    for round_ in range(3):
        _churn(bench, body, f"11-churn-{round_}")
    _same_character(bench, api, body, "12-control")
    node = _client_node(bench)[0]
    before = _state(bench, body)
    forgot = bench.cluster.node(
        node, f"/inv-dupe-test-forget?entity={body}&client={CLIENT_ID}", "POST"
    )
    bench.record("13-forget", {"before": before, "forget": forgot})
    _require(
        bench,
        "the node dropped the character's inventory from the client's view",
        forgot.get("held") and not forgot.get("holds"),
        json.dumps(forgot),
    )
    back = _poll(lambda: (_state(bench, body) or {}).get("clientHolds") or None, 30, 1)
    _require(
        bench,
        "the child repair added it back",
        back,
        json.dumps(_state(bench, body))[:400],
    )
    bench.record("14-repaired", _state(bench, body))
    _churn(bench, body, "15-churn")
    _same_character(bench, api, body, "16-after-repair")
    sent = (before.get("clientData") or {}).get("messageId", 0)
    for round_ in range(12):
        _churn(bench, body, f"17-churn-{round_}")
        if ((_state(bench, body) or {}).get("clientData") or {}).get(
            "messageId", 0
        ) > sent + 2:
            break
    time.sleep(2)
    _same_character(bench, api, body, "18-past-the-old-ids")
    plates = [
        row for row in _client_character_rows(api) or [] if row[1] == "SteelPlate"
    ]
    bench.check(
        "the client lists one plate stack, as the node has",
        len(plates) == 1,
        json.dumps(plates),
    )
    bench.exercised(node=node, sent=sent)


p3_inv_repair.administrators = [CLIENT_ID]
SCENARIOS_INVENTORY_DUPE["P3-INV-REPAIR"] = (
    p3_inv_repair,
    "the client's character inventory after the node drops it from the view and repairs it (SE-2052)",
    "3",
)
SCENARIOS_INVENTORY_DUPE["P3-HND-INV-SOAK"] = (
    p3_hnd_inv_soak,
    "random inventory changes around handovers on a far client (SE-2052)",
    "3",
)
